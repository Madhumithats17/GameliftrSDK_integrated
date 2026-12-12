using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace GameLifter.SDK
{
    /// <summary>
    /// Tracks the per-connection authentication and session state for an individual WebSocket client.
    /// Each connected client has its own isolated ClientSession instance.
    /// </summary>
    public class ClientSession
    {
        public volatile bool IsAuthenticated;
        public string SessionId;
        public volatile bool ShouldCloseConnection;
        public string CloseReason;
    }

    /// <summary>
    /// Parses incoming Protocol 1.0 JSON request messages (`id`, `method`, flat parameters),
    /// enforces per-client authentication and session ID retention, handles `authenticate` and `ping`,
    /// and formats Protocol 1.0 JSON responses (`id`, `ok`, `error`, `result`).
    /// </summary>
    public class MessageHandler
    {
        public const string ProtocolVersion = "1.0";
        public const string SdkVersion = "0.1.0";
        public const int MaxRequestIdLength = 64;
        public const int MaxMethodLength = 64;

        public const string AuthenticateMethod = "authenticate";
        public const string PingMethod = "ping";

        private readonly SDKSettings _settings;
        private IGameObjectDiscoveryProvider _discoveryProvider;
        private IUIDiscoveryProvider _uiDiscoveryProvider;
        private IUIInteractionProvider _uiInteractionProvider;
        private IGameLogProvider _logProvider;
        private ICustomCommandRegistry _customCommandRegistry;

        /// <summary>
        /// Gets or sets the provider responsible for executing GameObject discovery queries.
        /// </summary>
        public IGameObjectDiscoveryProvider DiscoveryProvider
        {
            get { return _discoveryProvider; }
            set { _discoveryProvider = value; }
        }

        /// <summary>
        /// Gets or sets the provider responsible for executing UI element discovery queries.
        /// </summary>
        public IUIDiscoveryProvider UIDiscoveryProvider
        {
            get { return _uiDiscoveryProvider; }
            set { _uiDiscoveryProvider = value; }
        }

        /// <summary>
        /// Gets or sets the provider responsible for executing UI element interactions.
        /// </summary>
        public IUIInteractionProvider UIInteractionProvider
        {
            get { return _uiInteractionProvider; }
            set { _uiInteractionProvider = value; }
        }

        /// <summary>
        /// Gets or sets the provider responsible for storing and retrieving SDK and game logs.
        /// </summary>
        public IGameLogProvider LogProvider
        {
            get { return _logProvider; }
            set { _logProvider = value; }
        }

        /// <summary>
        /// Gets or sets the registry responsible for storing and executing game-registered custom commands.
        /// </summary>
        public ICustomCommandRegistry CustomCommandRegistry
        {
            get { return _customCommandRegistry; }
            set { _customCommandRegistry = value; }
        }

        public MessageHandler(
            SDKSettings settings = null,
            IGameObjectDiscoveryProvider discoveryProvider = null,
            IUIDiscoveryProvider uiDiscoveryProvider = null,
            IUIInteractionProvider uiInteractionProvider = null,
            IGameLogProvider logProvider = null,
            ICustomCommandRegistry customCommandRegistry = null)
        {
            _settings = settings;
            _discoveryProvider = discoveryProvider;
            _uiDiscoveryProvider = uiDiscoveryProvider;
            _uiInteractionProvider = uiInteractionProvider;
            _logProvider = logProvider;
            _customCommandRegistry = customCommandRegistry;
        }

        /// <summary>
        /// Processes a raw Protocol 1.0 JSON message string using the client's isolated session state
        /// and returns a serialized Protocol 1.0 JSON response (`id`, `ok`, `error`, `result`).
        /// Never throws unhandled exceptions; returns a structured error JSON instead.
        /// </summary>
        public string ProcessRawMessage(string rawMessage, ClientSession session)
        {
            if (session == null)
            {
                throw new ArgumentNullException("session");
            }

            if (string.IsNullOrWhiteSpace(rawMessage))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid request: empty request message received.");
                return CreateErrorResponseJson("", "INVALID_REQUEST: Empty request message received.");
            }

            Dictionary<string, object> payload;
            try
            {
                payload = Protocol10Json.ParseObject(rawMessage.Trim());
            }
            catch (Exception ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid request: failed to parse JSON.");
                return CreateErrorResponseJson("", "INVALID_JSON: " + ex.Message);
            }

            string requestId = ExtractRawStringOrEmpty(payload, "id");
            if (!TryGetValidatedString(payload, "id", MaxRequestIdLength, out string validatedId, out string idError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid request 'id': " + idError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + idError);
            }

            if (!TryGetValidatedString(payload, "method", MaxMethodLength, out string method, out string methodError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid request 'method': " + methodError);
                return CreateErrorResponseJson(validatedId, "INVALID_REQUEST: " + methodError);
            }

            if (string.Equals(method, AuthenticateMethod, StringComparison.Ordinal))
            {
                return HandleAuthenticate(validatedId, payload, session);
            }

            if (!session.IsAuthenticated || string.IsNullOrEmpty(session.SessionId))
            {
                RecordSDKLog(GameLogService.LevelWarning, string.Format("Unauthorized method rejected: '{0}'.", method));
                return CreateErrorResponseJson(
                    validatedId,
                    "UNAUTHORIZED: Client must authenticate before executing methods.");
            }

            if (string.Equals(method, PingMethod, StringComparison.Ordinal))
            {
                return HandlePing(validatedId, session);
            }

            RecordSDKLog(GameLogService.LevelWarning, string.Format("Unsupported method '{0}' requested.", method));
            return CreateErrorResponseJson(
                validatedId,
                string.Format("UNKNOWN_METHOD: Method '{0}' is not supported.", method));
        }

        private string HandleAuthenticate(string requestId, Dictionary<string, object> payload, ClientSession session)
        {
            string expectedToken = _settings != null ? _settings.AuthToken : null;
            if (string.IsNullOrWhiteSpace(expectedToken))
            {
                session.IsAuthenticated = false;
                session.SessionId = null;
                session.ShouldCloseConnection = true;
                session.CloseReason = "Authentication configuration error";
                RecordSDKLog(GameLogService.LevelError, "Authentication failed: server authentication token is not configured.");
                return CreateErrorResponseJson(requestId, "AUTH_NOT_CONFIGURED: Server authentication token is not configured.");
            }

            if (!payload.TryGetValue("token", out object rawToken) || !(rawToken is string providedToken) || string.IsNullOrWhiteSpace(providedToken))
            {
                session.IsAuthenticated = false;
                session.SessionId = null;
                session.ShouldCloseConnection = true;
                session.CloseReason = "Authentication failed";
                RecordSDKLog(GameLogService.LevelWarning, "Authentication failure: missing or empty token.");
                return CreateErrorResponseJson(requestId, "INVALID_TOKEN: Missing or empty token.");
            }

            if (!ConstantTimeEquals(providedToken, expectedToken))
            {
                session.IsAuthenticated = false;
                session.SessionId = null;
                session.ShouldCloseConnection = true;
                session.CloseReason = "Authentication failed";
                RecordSDKLog(GameLogService.LevelWarning, "Authentication failure: invalid token provided.");
                return CreateErrorResponseJson(requestId, "INVALID_TOKEN: Authentication failed.");
            }

            session.IsAuthenticated = true;
            if (string.IsNullOrEmpty(session.SessionId))
            {
                session.SessionId = Guid.NewGuid().ToString("N");
            }
            session.ShouldCloseConnection = false;
            session.CloseReason = null;

            RecordSDKLog(GameLogService.LevelInfo, "Client authenticated successfully (sessionId=" + session.SessionId + ").");
            return CreateSuccessResponseJson(requestId, BuildSessionInfo(session));
        }

        private string HandlePing(string requestId, ClientSession session)
        {
            return CreateSuccessResponseJson(requestId, BuildSessionInfo(session));
        }

        private static Dictionary<string, object> BuildSessionInfo(ClientSession session)
        {
            string appId = SafeGetApplicationId();
            string appVersion = SafeGetApplicationVersion();

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "protocolVersion", ProtocolVersion },
                { "sessionId", session.SessionId },
                { "sdkVersion", SdkVersion },
                { "applicationId", appId },
                { "buildId", appVersion },
                { "applicationVersion", appVersion },
                { "capabilities", new[] { AuthenticateMethod, PingMethod } }
            };
        }

        private static string SafeGetApplicationId()
        {
            try
            {
                return Application.identifier ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static string SafeGetApplicationVersion()
        {
            try
            {
                return Application.version ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        public static string CreateSuccessResponseJson(string id, object result)
        {
            var envelope = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "id", id ?? string.Empty },
                { "ok", true },
                { "error", null },
                { "result", result }
            };
            return Protocol10Json.Serialize(envelope);
        }

        public static string CreateErrorResponseJson(string id, string errorMessage)
        {
            string nonEmptyError = string.IsNullOrWhiteSpace(errorMessage) ? "UNKNOWN_ERROR" : errorMessage;
            var envelope = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "id", id ?? string.Empty },
                { "ok", false },
                { "error", nonEmptyError },
                { "result", null }
            };
            return Protocol10Json.Serialize(envelope);
        }

        private static string ExtractRawStringOrEmpty(Dictionary<string, object> payload, string key)
        {
            if (payload != null && payload.TryGetValue(key, out object value) && value is string s)
            {
                return s;
            }
            return string.Empty;
        }

        private static bool TryGetValidatedString(
            Dictionary<string, object> payload,
            string key,
            int maxLength,
            out string cleaned,
            out string error)
        {
            cleaned = null;
            error = null;

            if (!payload.TryGetValue(key, out object rawValue) || rawValue == null)
            {
                error = "Missing required '" + key + "' field.";
                return false;
            }

            if (!(rawValue is string strValue))
            {
                error = "Field '" + key + "' must be a string.";
                return false;
            }

            string trimmed = strValue.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.Length > maxLength)
            {
                error = "Field '" + key + "' must be between 1 and " + maxLength + " characters.";
                return false;
            }

            cleaned = trimmed;
            return true;
        }

        private void RecordSDKLog(string level, string message)
        {
            if (_logProvider != null)
            {
                _logProvider.AddLog(level, message, GameLogService.SourceSDK);
            }
        }

        /// <summary>
        /// Performs a constant-time comparison of two strings over their UTF-8 byte representations.
        /// </summary>
        public static bool ConstantTimeEquals(string provided, string expected)
        {
            if (provided == null || expected == null)
            {
                return false;
            }

            byte[] providedBytes = Encoding.UTF8.GetBytes(provided);
            byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);

            int diff = providedBytes.Length ^ expectedBytes.Length;
            int maxLength = Math.Max(providedBytes.Length, expectedBytes.Length);

            for (int i = 0; i < maxLength; i++)
            {
                byte b1 = i < providedBytes.Length ? providedBytes[i] : (byte)0;
                byte b2 = i < expectedBytes.Length ? expectedBytes[i] : (byte)0;
                diff |= (b1 ^ b2);
            }

            return diff == 0;
        }

        /// <summary>
        /// Redacts any occurrence of the sensitive "token" value from a raw message string before logging.
        /// Ensures neither valid nor attempted tokens ever appear in Unity Console logs.
        /// </summary>
        public static string SanitizeMessageForLogging(string rawMessage)
        {
            if (string.IsNullOrEmpty(rawMessage))
            {
                return string.Empty;
            }

            try
            {
                object parsed = Protocol10Json.Parse(rawMessage);
                if (parsed is Dictionary<string, object> || parsed is List<object>)
                {
                    RedactValueInPlace(parsed);
                    return Protocol10Json.Serialize(parsed);
                }
            }
            catch (Exception)
            {
                if (rawMessage.IndexOf("\"token\"", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return "[Redacted unparseable message containing token]";
                }
                return rawMessage;
            }

            return rawMessage;
        }

        private static void RedactValueInPlace(object value)
        {
            if (value is Dictionary<string, object> dict)
            {
                var keys = new List<string>(dict.Keys);
                foreach (string key in keys)
                {
                    object child = dict[key];
                    if (string.Equals(key, "token", StringComparison.OrdinalIgnoreCase) && child != null)
                    {
                        dict[key] = "[REDACTED]";
                    }
                    else
                    {
                        RedactValueInPlace(child);
                    }
                }
            }
            else if (value is List<object> list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    RedactValueInPlace(list[i]);
                }
            }
        }
    }
}
