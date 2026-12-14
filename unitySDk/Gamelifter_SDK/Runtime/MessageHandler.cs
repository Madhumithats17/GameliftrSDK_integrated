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

        public readonly object LogSubscriptionLock = new object();
        public volatile bool IsLogSubscribed;
        public long LastSentLogSequence;
        public long LogSubscriptionGeneration;
        public volatile bool IsLogSendInFlight;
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
        public const int MaxUiOffset = 10000;
        public const int MaxUiLocatorFieldLength = 512;
        public const int MaxUiLocatorPathLength = 4096;
        public const int MaxUiValueLength = 4096;
        public const int MaxUiActionLength = 128;
        public const int MaxUiArgumentsJsonLength = 16384;
        public const int MaxCommandResultLength = 16384;
        public const int DefaultLogsLimit = 32;
        public const int MinLogsLimit = 1;
        public const int MaxLogsLimit = 64;
        public const int MaxOutgoingLogBatchBytes = 512 * 1024;
        private const int LogPageEnvelopeReserveBytes = 1024;
        private const string TruncatedSuffix = " ...[TRUNCATED]";

        public const string AuthenticateMethod = "authenticate";
        public const string PingMethod = "ping";
        public const string HierarchyChildrenMethod = "hierarchy.children";
        public const string UiFindMethod = "ui.find";
        public const string UiGetMethod = "ui.get";
        public const string UiClickMethod = "ui.click";
        public const string UiSetTextMethod = "ui.setText";
        public const string UiSetValueMethod = "ui.setValue";
        public const string UiInvokeMethod = "ui.invoke";
        public const string LogsGetMethod = "logs.get";
        public const string LogsSubscribeMethod = "logs.subscribe";
        public const string LogsUnsubscribeMethod = "logs.unsubscribe";
        public const string CommandsListMethod = "commands.list";
        public const string CommandsDescribeMethod = "commands.describe";
        public const string CommandsExecuteMethod = "commands.execute";
        public const string LogEventName = "logs";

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

            if (string.Equals(method, HierarchyChildrenMethod, StringComparison.Ordinal))
            {
                return HandleHierarchyChildren(validatedId, payload);
            }

            if (string.Equals(method, UiFindMethod, StringComparison.Ordinal))
            {
                return HandleUiFind(validatedId, payload, session);
            }

            if (string.Equals(method, UiGetMethod, StringComparison.Ordinal))
            {
                return HandleUiGet(validatedId, payload, session);
            }

            if (string.Equals(method, UiClickMethod, StringComparison.Ordinal))
            {
                return HandleUiClick(validatedId, payload, session);
            }

            if (string.Equals(method, UiSetTextMethod, StringComparison.Ordinal))
            {
                return HandleUiSetText(validatedId, payload, session);
            }

            if (string.Equals(method, UiSetValueMethod, StringComparison.Ordinal))
            {
                return HandleUiSetValue(validatedId, payload, session);
            }

            if (string.Equals(method, UiInvokeMethod, StringComparison.Ordinal))
            {
                return HandleUiInvoke(validatedId, payload, session);
            }

            if (string.Equals(method, LogsGetMethod, StringComparison.Ordinal))
            {
                return HandleLogsGet(validatedId, payload);
            }

            if (string.Equals(method, LogsSubscribeMethod, StringComparison.Ordinal))
            {
                return HandleLogsSubscribe(validatedId, payload, session);
            }

            if (string.Equals(method, LogsUnsubscribeMethod, StringComparison.Ordinal))
            {
                return HandleLogsUnsubscribe(validatedId, session);
            }

            if (string.Equals(method, CommandsListMethod, StringComparison.Ordinal))
            {
                return HandleCommandsList(validatedId);
            }

            if (string.Equals(method, CommandsDescribeMethod, StringComparison.Ordinal))
            {
                return HandleCommandsDescribe(validatedId, payload);
            }

            if (string.Equals(method, CommandsExecuteMethod, StringComparison.Ordinal))
            {
                return HandleCommandsExecute(validatedId, payload, session);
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

        private string HandleHierarchyChildren(string requestId, Dictionary<string, object> payload)
        {
            if (_discoveryProvider == null)
            {
                RecordSDKLog(GameLogService.LevelError, "hierarchy.children failed: discovery provider is not configured.");
                return CreateErrorResponseJson(
                    requestId,
                    "PROVIDER_UNAVAILABLE: GameObject discovery provider is not configured.");
            }

            if (!TryGetOptionalInt(payload, "parentId", 0, int.MinValue, int.MaxValue, out int parentId, out string parentIdError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'hierarchy.children' parentId: " + parentIdError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + parentIdError);
            }

            if (!TryGetOptionalInt(payload, "offset", 0, 0, int.MaxValue, out int offset, out string offsetError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'hierarchy.children' offset: " + offsetError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + offsetError);
            }

            HierarchyPage page;
            try
            {
                page = _discoveryProvider.GetChildren(parentId, offset);
            }
            catch (KeyNotFoundException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, "hierarchy.children target not found: " + ex.Message);
                return CreateErrorResponseJson(requestId, "NOT_FOUND: " + ex.Message);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, "hierarchy.children invalid argument: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + ex.Message);
            }
            catch (Exception ex)
            {
                RecordSDKLog(GameLogService.LevelError, "hierarchy.children failed: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INTERNAL_ERROR: " + ex.Message);
            }

            return CreateSuccessResponseJson(requestId, SerializeHierarchyPage(page));
        }

        private string HandleUiFind(string requestId, Dictionary<string, object> payload, ClientSession session)
        {
            if (_uiDiscoveryProvider == null)
            {
                RecordSDKLog(GameLogService.LevelError, "ui.find failed: UI discovery provider is not configured.");
                return CreateErrorResponseJson(
                    requestId,
                    "PROVIDER_UNAVAILABLE: UI discovery provider is not configured.");
            }

            if (!ValidateOptionalSessionId(payload, session, out string sessionError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.find' sessionId: " + sessionError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + sessionError);
            }

            if (!TryGetOptionalInt(payload, "offset", 0, 0, MaxUiOffset, out int offset, out string offsetError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.find' offset: " + offsetError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + offsetError);
            }

            string snapshotId = null;
            if (payload.TryGetValue("snapshotId", out object rawSnapshotId) && rawSnapshotId != null)
            {
                if (!(rawSnapshotId is string snapshotStr))
                {
                    return CreateErrorResponseJson(requestId, "INVALID_REQUEST: Field 'snapshotId' must be a string.");
                }
                snapshotId = snapshotStr.Trim();
            }

            if (!TryParseUiLocator(payload, false, out UILocator locator, out string locatorError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.find' locator: " + locatorError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + locatorError);
            }

            ProtocolUIPage page;
            try
            {
                page = _uiDiscoveryProvider.FindProtocolUIElements(locator, offset, session.SessionId, snapshotId);
            }
            catch (KeyNotFoundException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, "ui.find snapshot not found: " + ex.Message);
                return CreateErrorResponseJson(requestId, "NOT_FOUND: " + ex.Message);
            }
            catch (ArgumentException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, "ui.find invalid argument: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + ex.Message);
            }
            catch (Exception ex)
            {
                RecordSDKLog(GameLogService.LevelError, "ui.find failed: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INTERNAL_ERROR: " + ex.Message);
            }

            return CreateSuccessResponseJson(requestId, SerializeProtocolUIPage(page));
        }

        private string HandleUiGet(string requestId, Dictionary<string, object> payload, ClientSession session)
        {
            if (_uiDiscoveryProvider == null)
            {
                RecordSDKLog(GameLogService.LevelError, "ui.get failed: UI discovery provider is not configured.");
                return CreateErrorResponseJson(
                    requestId,
                    "PROVIDER_UNAVAILABLE: UI discovery provider is not configured.");
            }

            if (!ValidateOptionalSessionId(payload, session, out string sessionError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.get' sessionId: " + sessionError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + sessionError);
            }

            if (!TryParseUiLocator(payload, true, out UILocator locator, out string locatorError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.get' locator: " + locatorError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + locatorError);
            }

            ProtocolUIElement element;
            try
            {
                element = _uiDiscoveryProvider.GetProtocolUIElement(locator);
            }
            catch (KeyNotFoundException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, "ui.get element not found: " + ex.Message);
                return CreateErrorResponseJson(requestId, "NOT_FOUND: " + ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, "ui.get ambiguous match: " + ex.Message);
                return CreateErrorResponseJson(requestId, "AMBIGUOUS_MATCH: " + ex.Message);
            }
            catch (ArgumentException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, "ui.get invalid argument: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + ex.Message);
            }
            catch (Exception ex)
            {
                RecordSDKLog(GameLogService.LevelError, "ui.get failed: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INTERNAL_ERROR: " + ex.Message);
            }

            return CreateSuccessResponseJson(requestId, SerializeProtocolUIElement(element));
        }

        private string HandleUiClick(string requestId, Dictionary<string, object> payload, ClientSession session)
        {
            return ExecuteUiInteractionWithLocator(
                UiClickMethod,
                requestId,
                payload,
                session,
                UnityUIInteractionProvider.OpClick,
                null);
        }

        private string HandleUiSetText(string requestId, Dictionary<string, object> payload, ClientSession session)
        {
            if (!payload.TryGetValue("value", out object rawValue) || rawValue == null)
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.setText' request: missing 'value' field.");
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: Missing required 'value' field.");
            }

            if (!(rawValue is string textValue))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.setText' request: 'value' must be a string.");
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: Field 'value' must be a string.");
            }

            if (textValue.Length > MaxUiValueLength)
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.setText' request: 'value' exceeds max length.");
                return CreateErrorResponseJson(
                    requestId,
                    "INVALID_REQUEST: Field 'value' exceeds " + MaxUiValueLength + " characters.");
            }

            return ExecuteUiInteractionWithLocator(
                UiSetTextMethod,
                requestId,
                payload,
                session,
                UnityUIInteractionProvider.OpSetText,
                textValue);
        }

        private string HandleUiSetValue(string requestId, Dictionary<string, object> payload, ClientSession session)
        {
            if (!payload.TryGetValue("value", out object rawValue) || rawValue == null)
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.setValue' request: missing 'value' field.");
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: Missing required 'value' field.");
            }

            if (!(rawValue is string valueStr))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.setValue' request: 'value' must be a string.");
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: Field 'value' must be a string.");
            }

            if (string.IsNullOrWhiteSpace(valueStr))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.setValue' request: 'value' cannot be empty.");
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: Field 'value' cannot be empty.");
            }

            if (valueStr.Length > MaxUiValueLength)
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.setValue' request: 'value' exceeds max length.");
                return CreateErrorResponseJson(
                    requestId,
                    "INVALID_REQUEST: Field 'value' exceeds " + MaxUiValueLength + " characters.");
            }

            return ExecuteUiInteractionWithLocator(
                UiSetValueMethod,
                requestId,
                payload,
                session,
                UnityUIInteractionProvider.OpSetValue,
                valueStr);
        }

        private string HandleUiInvoke(string requestId, Dictionary<string, object> payload, ClientSession session)
        {
            if (_uiDiscoveryProvider == null || _uiInteractionProvider == null)
            {
                RecordSDKLog(GameLogService.LevelError, "ui.invoke failed: UI discovery or interaction provider is not configured.");
                return CreateErrorResponseJson(
                    requestId,
                    "PROVIDER_UNAVAILABLE: UI discovery or interaction provider is not configured.");
            }

            if (!ValidateRequiredSessionId(payload, session, out string sessionError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.invoke' sessionId: " + sessionError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + sessionError);
            }

            if (!TryParseUiLocator(payload, true, out UILocator locator, out string locatorError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.invoke' locator: " + locatorError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + locatorError);
            }

            if (!TryGetValidatedString(payload, "action", MaxUiActionLength, out string rawAction, out string actionError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.invoke' action: " + actionError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + actionError);
            }

            string actionName;
            try
            {
                actionName = GameLifter.SDK.CustomCommandRegistry.ValidateAndNormalizeCommandName(rawAction);
            }
            catch (ArgumentException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'ui.invoke' action: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + ex.Message);
            }

            string argumentsJson = "{}";
            if (payload.TryGetValue("argumentsJson", out object rawArgs) && rawArgs != null)
            {
                if (!(rawArgs is string argsStr))
                {
                    return CreateErrorResponseJson(requestId, "INVALID_REQUEST: Field 'argumentsJson' must be a string.");
                }
                if (argsStr.Length > MaxUiArgumentsJsonLength)
                {
                    return CreateErrorResponseJson(
                        requestId,
                        "INVALID_REQUEST: Field 'argumentsJson' exceeds " + MaxUiArgumentsJsonLength + " characters.");
                }
                if (string.IsNullOrWhiteSpace(argsStr))
                {
                    return CreateErrorResponseJson(requestId, "INVALID_REQUEST: Field 'argumentsJson' cannot be whitespace.");
                }
                try
                {
                    Protocol10Json.Parse(argsStr);
                }
                catch (Exception ex)
                {
                    return CreateErrorResponseJson(requestId, "INVALID_REQUEST: Malformed 'argumentsJson': " + ex.Message);
                }
                argumentsJson = argsStr;
            }

            ProtocolUIElement element;
            try
            {
                element = _uiDiscoveryProvider.GetProtocolUIElement(locator);
            }
            catch (KeyNotFoundException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, "ui.invoke element not found: " + ex.Message);
                return CreateErrorResponseJson(requestId, "NOT_FOUND: " + ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, "ui.invoke ambiguous match: " + ex.Message);
                return CreateErrorResponseJson(requestId, "AMBIGUOUS_MATCH: " + ex.Message);
            }
            catch (ArgumentException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, "ui.invoke invalid argument: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + ex.Message);
            }
            catch (Exception ex)
            {
                RecordSDKLog(GameLogService.LevelError, "ui.invoke lookup failed: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INTERNAL_ERROR: " + ex.Message);
            }

            UIInteractionOutcome outcome;
            try
            {
                outcome = _uiInteractionProvider.InvokeAction(element.instanceId, element.path, actionName, argumentsJson);
            }
            catch (Exception ex)
            {
                RecordSDKLog(GameLogService.LevelError, "ui.invoke execution exception: " + ex.Message);
                return CreateErrorResponseJson(requestId, "REQUEST_FAILED: " + ex.Message);
            }

            if (outcome == null || !outcome.success)
            {
                string errMsg = outcome != null && !string.IsNullOrWhiteSpace(outcome.error)
                    ? outcome.error
                    : "UI invoke failed.";
                RecordSDKLog(GameLogService.LevelWarning, "ui.invoke failed: " + errMsg);
                return CreateErrorResponseJson(requestId, "REQUEST_FAILED: " + errMsg);
            }

            return CreateSuccessResponseJson(
                requestId,
                new Dictionary<string, object>(StringComparer.Ordinal) { { "accepted", true } });
        }

        private string ExecuteUiInteractionWithLocator(
            string methodName,
            string requestId,
            Dictionary<string, object> payload,
            ClientSession session,
            string operation,
            string value)
        {
            if (_uiDiscoveryProvider == null || _uiInteractionProvider == null)
            {
                RecordSDKLog(GameLogService.LevelError, methodName + " failed: UI discovery or interaction provider is not configured.");
                return CreateErrorResponseJson(
                    requestId,
                    "PROVIDER_UNAVAILABLE: UI discovery or interaction provider is not configured.");
            }

            if (!ValidateRequiredSessionId(payload, session, out string sessionError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid '" + methodName + "' sessionId: " + sessionError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + sessionError);
            }

            if (!TryParseUiLocator(payload, true, out UILocator locator, out string locatorError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid '" + methodName + "' locator: " + locatorError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + locatorError);
            }

            ProtocolUIElement element;
            try
            {
                element = _uiDiscoveryProvider.GetProtocolUIElement(locator);
            }
            catch (KeyNotFoundException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, methodName + " element not found: " + ex.Message);
                return CreateErrorResponseJson(requestId, "NOT_FOUND: " + ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, methodName + " ambiguous match: " + ex.Message);
                return CreateErrorResponseJson(requestId, "AMBIGUOUS_MATCH: " + ex.Message);
            }
            catch (ArgumentException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, methodName + " invalid argument: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + ex.Message);
            }
            catch (Exception ex)
            {
                RecordSDKLog(GameLogService.LevelError, methodName + " lookup failed: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INTERNAL_ERROR: " + ex.Message);
            }

            UIInteractionOutcome outcome;
            try
            {
                outcome = _uiInteractionProvider.ExecuteInteraction(element.instanceId, element.path, operation, value);
            }
            catch (Exception ex)
            {
                RecordSDKLog(GameLogService.LevelError, methodName + " execution exception: " + ex.Message);
                return CreateErrorResponseJson(requestId, "REQUEST_FAILED: " + ex.Message);
            }

            if (outcome == null || !outcome.success)
            {
                string errMsg = outcome != null && !string.IsNullOrWhiteSpace(outcome.error)
                    ? outcome.error
                    : "UI interaction failed.";
                RecordSDKLog(GameLogService.LevelWarning, methodName + " failed: " + errMsg);
                return CreateErrorResponseJson(requestId, "REQUEST_FAILED: " + errMsg);
            }

            return CreateSuccessResponseJson(
                requestId,
                new Dictionary<string, object>(StringComparer.Ordinal) { { "accepted", true } });
        }

        private string HandleLogsGet(string requestId, Dictionary<string, object> payload)
        {
            if (_logProvider == null)
            {
                return CreateErrorResponseJson(
                    requestId,
                    "PROVIDER_UNAVAILABLE: Log provider is not configured.");
            }

            if (!TryGetOptionalLong(payload, "afterSequence", 0, 0, long.MaxValue, out long afterSequence, out string seqError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'logs.get' afterSequence: " + seqError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + seqError);
            }

            if (!TryGetOptionalInt(payload, "limit", DefaultLogsLimit, MinLogsLimit, MaxLogsLimit, out int limit, out string limitError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'logs.get' limit: " + limitError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + limitError);
            }

            SequencedLogPage page;
            try
            {
                page = _logProvider.GetLogsAfter(afterSequence, limit);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, "logs.get invalid argument: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + ex.Message);
            }
            catch (Exception ex)
            {
                RecordSDKLog(GameLogService.LevelError, "logs.get failed: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INTERNAL_ERROR: " + ex.Message);
            }

            SequencedLogPage boundedPage = BuildBoundedLogPage(page, MaxOutgoingLogBatchBytes);
            return CreateSuccessResponseJson(requestId, SerializeSequencedLogPage(boundedPage));
        }

        private string HandleLogsSubscribe(string requestId, Dictionary<string, object> payload, ClientSession session)
        {
            if (_logProvider == null)
            {
                return CreateErrorResponseJson(
                    requestId,
                    "PROVIDER_UNAVAILABLE: Log provider is not configured.");
            }

            if (!TryGetOptionalLong(payload, "afterSequence", 0, 0, long.MaxValue, out long afterSequence, out string seqError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'logs.subscribe' afterSequence: " + seqError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + seqError);
            }

            lock (session.LogSubscriptionLock)
            {
                session.IsLogSubscribed = true;
                session.LastSentLogSequence = afterSequence;
                session.LogSubscriptionGeneration++;
            }

            return CreateSuccessResponseJson(
                requestId,
                new Dictionary<string, object>(StringComparer.Ordinal) { { "accepted", true } });
        }

        private string HandleLogsUnsubscribe(string requestId, ClientSession session)
        {
            if (_logProvider == null)
            {
                return CreateErrorResponseJson(
                    requestId,
                    "PROVIDER_UNAVAILABLE: Log provider is not configured.");
            }

            lock (session.LogSubscriptionLock)
            {
                session.IsLogSubscribed = false;
                session.LogSubscriptionGeneration++;
            }

            return CreateSuccessResponseJson(
                requestId,
                new Dictionary<string, object>(StringComparer.Ordinal) { { "accepted", true } });
        }

        private string HandleCommandsList(string requestId)
        {
            if (_customCommandRegistry == null)
            {
                return CreateErrorResponseJson(
                    requestId,
                    "PROVIDER_UNAVAILABLE: Custom command registry is not configured.");
            }

            string[] commands;
            try
            {
                commands = _customCommandRegistry.ListCommands() ?? new string[0];
            }
            catch (Exception ex)
            {
                RecordSDKLog(GameLogService.LevelError, "commands.list failed: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INTERNAL_ERROR: " + ex.Message);
            }

            return CreateSuccessResponseJson(
                requestId,
                new Dictionary<string, object>(StringComparer.Ordinal) { { "commands", commands } });
        }

        private string HandleCommandsDescribe(string requestId, Dictionary<string, object> payload)
        {
            if (_customCommandRegistry == null)
            {
                return CreateErrorResponseJson(
                    requestId,
                    "PROVIDER_UNAVAILABLE: Custom command registry is not configured.");
            }

            string filterCommand = null;
            if (payload.TryGetValue("command", out object rawCommand) && rawCommand != null)
            {
                if (!(rawCommand is string cmdStr) || string.IsNullOrWhiteSpace(cmdStr))
                {
                    return CreateErrorResponseJson(requestId, "INVALID_REQUEST: Field 'command' must be a non-empty string.");
                }
                filterCommand = cmdStr.Trim();
            }

            CustomCommandDescriptor[] descriptors;
            try
            {
                descriptors = _customCommandRegistry.DescribeCommands() ?? new CustomCommandDescriptor[0];
            }
            catch (Exception ex)
            {
                RecordSDKLog(GameLogService.LevelError, "commands.describe failed: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INTERNAL_ERROR: " + ex.Message);
            }

            var serialized = new List<object>();
            for (int i = 0; i < descriptors.Length; i++)
            {
                CustomCommandDescriptor d = descriptors[i];
                if (d == null)
                {
                    continue;
                }
                if (filterCommand != null && !string.Equals(d.name, filterCommand, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                serialized.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "name", d.name ?? string.Empty },
                    { "description", d.description ?? string.Empty },
                    { "readOnly", d.readOnly },
                    { "argumentsSchemaJson", string.IsNullOrWhiteSpace(d.argumentsSchemaJson) ? "{}" : d.argumentsSchemaJson },
                    { "resultSchemaJson", string.IsNullOrWhiteSpace(d.resultSchemaJson) ? "{}" : d.resultSchemaJson }
                });
            }

            if (filterCommand != null && serialized.Count == 0)
            {
                return CreateErrorResponseJson(requestId, "NOT_FOUND: Command '" + filterCommand + "' is not registered.");
            }

            return CreateSuccessResponseJson(
                requestId,
                new Dictionary<string, object>(StringComparer.Ordinal) { { "commands", serialized } });
        }

        private string HandleCommandsExecute(string requestId, Dictionary<string, object> payload, ClientSession session)
        {
            if (_customCommandRegistry == null)
            {
                return CreateErrorResponseJson(
                    requestId,
                    "PROVIDER_UNAVAILABLE: Custom command registry is not configured.");
            }

            if (!ValidateRequiredSessionId(payload, session, out string sessionError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'commands.execute' sessionId: " + sessionError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + sessionError);
            }

            if (!TryGetValidatedString(payload, "command", GameLifter.SDK.CustomCommandRegistry.MaxCommandNameLength, out string rawCommand, out string cmdError))
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'commands.execute' command: " + cmdError);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + cmdError);
            }

            string commandName;
            try
            {
                commandName = GameLifter.SDK.CustomCommandRegistry.ValidateAndNormalizeCommandName(rawCommand);
            }
            catch (ArgumentException ex)
            {
                RecordSDKLog(GameLogService.LevelWarning, "Invalid 'commands.execute' command: " + ex.Message);
                return CreateErrorResponseJson(requestId, "INVALID_REQUEST: " + ex.Message);
            }

            string argumentsJson = "{}";
            if (payload.TryGetValue("argumentsJson", out object rawArgs) && rawArgs != null)
            {
                if (!(rawArgs is string argsStr))
                {
                    return CreateErrorResponseJson(requestId, "INVALID_REQUEST: Field 'argumentsJson' must be a string.");
                }
                if (argsStr.Length > MaxUiArgumentsJsonLength)
                {
                    return CreateErrorResponseJson(
                        requestId,
                        "INVALID_REQUEST: Field 'argumentsJson' exceeds " + MaxUiArgumentsJsonLength + " characters.");
                }
                if (string.IsNullOrWhiteSpace(argsStr))
                {
                    return CreateErrorResponseJson(requestId, "INVALID_REQUEST: Field 'argumentsJson' cannot be whitespace.");
                }
                try
                {
                    Protocol10Json.Parse(argsStr);
                }
                catch (Exception ex)
                {
                    return CreateErrorResponseJson(requestId, "INVALID_REQUEST: Malformed 'argumentsJson': " + ex.Message);
                }
                argumentsJson = argsStr;
            }

            if (!_customCommandRegistry.IsCommandRegistered(commandName))
            {
                return CreateErrorResponseJson(
                    requestId,
                    "NOT_FOUND: Command '" + commandName + "' is not registered.");
            }

            CustomCommandResult outcome;
            try
            {
                outcome = _customCommandRegistry.ExecuteCommand(new CustomCommandContext
                {
                    id = requestId,
                    command = commandName,
                    parameters = argumentsJson
                });
            }
            catch (Exception ex)
            {
                RecordSDKLog(GameLogService.LevelError, "commands.execute exception: " + ex.Message);
                return CreateErrorResponseJson(requestId, "REQUEST_FAILED: " + ex.Message);
            }

            if (outcome == null || !outcome.success)
            {
                string errMsg = outcome != null && !string.IsNullOrWhiteSpace(outcome.error)
                    ? outcome.error
                    : "Custom command execution failed.";
                RecordSDKLog(GameLogService.LevelWarning, "commands.execute failed: " + errMsg);
                return CreateErrorResponseJson(requestId, "REQUEST_FAILED: " + errMsg);
            }

            string resultValue = outcome.result ?? string.Empty;
            if (resultValue.Length > MaxCommandResultLength)
            {
                RecordSDKLog(GameLogService.LevelError, "commands.execute result exceeded max length.");
                return CreateErrorResponseJson(
                    requestId,
                    "REQUEST_FAILED: Command result exceeds " + MaxCommandResultLength + " characters.");
            }

            return CreateSuccessResponseJson(
                requestId,
                new Dictionary<string, object>(StringComparer.Ordinal) { { "value", resultValue } });
        }

        /// <summary>
        /// Builds a Protocol 1.0 asynchronous <c>logs</c> push event JSON payload for a subscribed client
        /// on the Unity main thread, or returns null when no new entries are available.
        /// Does not advance <see cref="ClientSession.LastSentLogSequence"/>; the caller advances it only
        /// after the WebSocket frame has been transmitted successfully.
        /// </summary>
        public string TryBuildLogPushEventJson(ClientSession session, out long batchLastSequence)
        {
            batchLastSequence = 0;
            if (_logProvider == null || session == null || !session.IsAuthenticated || !session.IsLogSubscribed)
            {
                return null;
            }

            long cursor;
            lock (session.LogSubscriptionLock)
            {
                if (!session.IsLogSubscribed)
                {
                    return null;
                }
                cursor = session.LastSentLogSequence;
            }

            SequencedLogPage page = _logProvider.GetLogsAfter(cursor, MaxLogsLimit);
            SequencedLogPage boundedPage = BuildBoundedLogPage(page, MaxOutgoingLogBatchBytes);
            if (boundedPage == null || boundedPage.entries == null || boundedPage.entries.Length == 0)
            {
                return null;
            }

            batchLastSequence = boundedPage.entries[boundedPage.entries.Length - 1].sequence;
            var eventEnvelope = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "eventName", LogEventName },
                { "data", SerializeSequencedLogPage(boundedPage) }
            };
            return Protocol10Json.Serialize(eventEnvelope);
        }

        internal static SequencedLogPage BuildBoundedLogPage(SequencedLogPage page, int maxBytes)
        {
            if (page == null || page.entries == null || page.entries.Length == 0)
            {
                return page;
            }

            int budget = Math.Max(2048, maxBytes - LogPageEnvelopeReserveBytes);
            var accepted = new List<SequencedLogEntry>(page.entries.Length);
            int usedBytes = 0;
            bool truncatedByBatchBudget = false;

            for (int i = 0; i < page.entries.Length; i++)
            {
                SequencedLogEntry entry = page.entries[i];
                if (entry == null)
                {
                    continue;
                }

                int entryBytes = EstimateSerializedLogEntryBytes(entry);
                if (accepted.Count > 0 && (usedBytes + entryBytes + 1) > budget)
                {
                    truncatedByBatchBudget = true;
                    break;
                }

                if (accepted.Count == 0 && entryBytes > budget)
                {
                    entry = TruncateOversizedSingleEntry(entry, budget);
                    entryBytes = EstimateSerializedLogEntryBytes(entry);
                }

                accepted.Add(entry);
                usedBytes += entryBytes + (accepted.Count > 1 ? 1 : 0);
            }

            if (!truncatedByBatchBudget && accepted.Count == page.entries.Length)
            {
                bool anyModified = false;
                for (int i = 0; i < accepted.Count; i++)
                {
                    if (!ReferenceEquals(accepted[i], page.entries[i]))
                    {
                        anyModified = true;
                        break;
                    }
                }
                if (!anyModified)
                {
                    return page;
                }
            }

            long nextSeq = accepted.Count > 0
                ? accepted[accepted.Count - 1].sequence
                : page.nextSequence;

            return new SequencedLogPage
            {
                entries = accepted.ToArray(),
                firstAvailableSequence = page.firstAvailableSequence,
                lastSequence = page.lastSequence,
                nextSequence = nextSeq,
                gap = page.gap,
                hasMore = page.hasMore || truncatedByBatchBudget
            };
        }

        private static int EstimateSerializedLogEntryBytes(SequencedLogEntry entry)
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "sequence", entry.sequence },
                { "utc", entry.utc ?? string.Empty },
                { "level", entry.level ?? GameLogService.LevelInfo },
                { "type", entry.type ?? "Log" },
                { "message", entry.message ?? string.Empty },
                { "stackTrace", entry.stackTrace ?? string.Empty },
                { "threadId", entry.threadId }
            };
            return Encoding.UTF8.GetByteCount(Protocol10Json.Serialize(dict));
        }

        private static SequencedLogEntry TruncateOversizedSingleEntry(SequencedLogEntry entry, int budgetBytes)
        {
            string msg = entry.message ?? string.Empty;
            string stack = entry.stackTrace ?? string.Empty;

            // First try trimming stackTrace while preserving message as much as possible.
            var clone = new SequencedLogEntry
            {
                sequence = entry.sequence,
                utc = entry.utc,
                level = entry.level,
                type = entry.type,
                message = msg,
                stackTrace = string.Empty,
                threadId = entry.threadId
            };

            int baseBytesWithoutStack = EstimateSerializedLogEntryBytes(clone);
            if (baseBytesWithoutStack + TruncatedSuffix.Length < budgetBytes && stack.Length > 0)
            {
                int remainingChars = Math.Max(0, (budgetBytes - baseBytesWithoutStack) / 2 - TruncatedSuffix.Length);
                if (remainingChars > 0)
                {
                    int take = Math.Min(stack.Length, remainingChars);
                    clone.stackTrace = stack.Substring(0, take) + TruncatedSuffix;
                    return clone;
                }
            }

            // If message alone still exceeds budget, truncate message safely until serialized bytes fit.
            clone.stackTrace = string.Empty;
            int maxMsgChars = Math.Max(64, (budgetBytes / 2) - TruncatedSuffix.Length);
            if (msg.Length > maxMsgChars)
            {
                clone.message = msg.Substring(0, maxMsgChars) + TruncatedSuffix;
            }
            while (EstimateSerializedLogEntryBytes(clone) > budgetBytes && clone.message.Length > TruncatedSuffix.Length + 16)
            {
                int currentContentLen = clone.message.Length - TruncatedSuffix.Length;
                int nextLen = Math.Max(16, currentContentLen / 2);
                clone.message = msg.Substring(0, nextLen) + TruncatedSuffix;
            }
            return clone;
        }

        private static Dictionary<string, object> SerializeSequencedLogPage(SequencedLogPage page)
        {
            var serializedEntries = new List<object>();
            if (page != null && page.entries != null)
            {
                for (int i = 0; i < page.entries.Length; i++)
                {
                    SequencedLogEntry entry = page.entries[i];
                    if (entry == null)
                    {
                        continue;
                    }

                    serializedEntries.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "sequence", entry.sequence },
                        { "utc", entry.utc ?? string.Empty },
                        { "level", entry.level ?? GameLogService.LevelInfo },
                        { "type", entry.type ?? "Log" },
                        { "message", entry.message ?? string.Empty },
                        { "stackTrace", entry.stackTrace ?? string.Empty },
                        { "threadId", entry.threadId }
                    });
                }
            }

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "entries", serializedEntries },
                { "firstAvailableSequence", page != null ? page.firstAvailableSequence : 0L },
                { "lastSequence", page != null ? page.lastSequence : 0L },
                { "nextSequence", page != null ? page.nextSequence : 0L },
                { "gap", page != null && page.gap },
                { "hasMore", page != null && page.hasMore }
            };
        }

        private static Dictionary<string, object> SerializeProtocolUIPage(ProtocolUIPage page)
        {
            var serializedElements = new List<object>();
            if (page != null && page.elements != null)
            {
                for (int i = 0; i < page.elements.Length; i++)
                {
                    if (page.elements[i] != null)
                    {
                        serializedElements.Add(SerializeProtocolUIElement(page.elements[i]));
                    }
                }
            }

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "elements", serializedElements },
                { "nextOffset", page != null ? page.nextOffset : 0 },
                { "hasMore", page != null && page.hasMore },
                { "sessionId", page != null ? (page.sessionId ?? string.Empty) : string.Empty },
                { "snapshotId", page != null ? (page.snapshotId ?? string.Empty) : string.Empty },
                { "capturedAt", page != null ? (page.capturedAt ?? string.Empty) : string.Empty },
                { "applicationId", page != null ? (page.applicationId ?? string.Empty) : string.Empty },
                { "buildId", page != null ? (page.buildId ?? string.Empty) : string.Empty },
                { "coverage", page != null ? (page.coverage ?? string.Empty) : string.Empty },
                { "complete", page != null && page.complete },
                { "truncated", page != null && page.truncated }
            };
        }

        private static Dictionary<string, object> SerializeProtocolUIElement(ProtocolUIElement element)
        {
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "instanceId", element.instanceId },
                { "framework", element.framework ?? string.Empty },
                { "automationId", element.automationId ?? string.Empty },
                { "path", element.path ?? string.Empty },
                { "name", element.name ?? string.Empty },
                { "type", element.type ?? string.Empty },
                { "text", element.text ?? string.Empty },
                { "value", element.value ?? string.Empty },
                { "active", element.active },
                { "interactable", element.interactable },
                { "visible", element.visible },
                { "actions", element.actions ?? new string[0] },
                { "customActions", null }
            };
        }

        private static Dictionary<string, object> SerializeHierarchyPage(HierarchyPage page)
        {
            var serializedNodes = new List<object>();
            if (page != null && page.nodes != null)
            {
                for (int i = 0; i < page.nodes.Length; i++)
                {
                    HierarchyNode node = page.nodes[i];
                    if (node == null)
                    {
                        continue;
                    }

                    HierarchyVector3 pos = node.position ?? new HierarchyVector3();
                    var posDict = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "x", pos.x },
                        { "y", pos.y },
                        { "z", pos.z }
                    };

                    serializedNodes.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "instanceId", node.instanceId },
                        { "parentId", node.parentId },
                        { "name", node.name ?? string.Empty },
                        { "scene", node.scene ?? string.Empty },
                        { "active", node.active },
                        { "childCount", node.childCount },
                        { "components", node.components ?? new string[0] },
                        { "position", posDict }
                    });
                }
            }

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "nodes", serializedNodes },
                { "nextOffset", page != null ? page.nextOffset : 0 },
                { "hasMore", page != null && page.hasMore }
            };
        }

        private Dictionary<string, object> BuildSessionInfo(ClientSession session)
        {
            string appId = SafeGetApplicationId();
            string appVersion = SafeGetApplicationVersion();
            var capabilities = new List<string> { AuthenticateMethod, PingMethod };
            if (_discoveryProvider != null)
            {
                capabilities.Add(HierarchyChildrenMethod);
            }
            if (_uiDiscoveryProvider != null)
            {
                capabilities.Add(UiFindMethod);
                capabilities.Add(UiGetMethod);
                if (_uiInteractionProvider != null)
                {
                    capabilities.Add(UiClickMethod);
                    capabilities.Add(UiSetTextMethod);
                    capabilities.Add(UiSetValueMethod);
                    capabilities.Add(UiInvokeMethod);
                }
            }
            if (_logProvider != null)
            {
                capabilities.Add(LogsGetMethod);
                capabilities.Add(LogsSubscribeMethod);
                capabilities.Add(LogsUnsubscribeMethod);
            }
            if (_customCommandRegistry != null)
            {
                capabilities.Add(CommandsListMethod);
                capabilities.Add(CommandsDescribeMethod);
                capabilities.Add(CommandsExecuteMethod);
            }

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "protocolVersion", ProtocolVersion },
                { "sessionId", session.SessionId },
                { "sdkVersion", SdkVersion },
                { "applicationId", appId },
                { "buildId", appVersion },
                { "applicationVersion", appVersion },
                { "capabilities", capabilities.ToArray() }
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

        private static bool TryGetOptionalInt(
            Dictionary<string, object> payload,
            string key,
            int defaultValue,
            int minValue,
            int maxValue,
            out int result,
            out string error)
        {
            result = defaultValue;
            error = null;

            if (!payload.TryGetValue(key, out object rawValue) || rawValue == null)
            {
                return true;
            }

            long longVal;
            if (rawValue is long l)
            {
                longVal = l;
            }
            else if (rawValue is int i)
            {
                longVal = i;
            }
            else
            {
                error = "Field '" + key + "' must be an integer.";
                return false;
            }

            if (longVal < minValue || longVal > maxValue)
            {
                error = "Field '" + key + "' must be between " + minValue + " and " + maxValue + ".";
                return false;
            }

            result = (int)longVal;
            return true;
        }

        private static bool TryGetOptionalLong(
            Dictionary<string, object> payload,
            string key,
            long defaultValue,
            long minValue,
            long maxValue,
            out long result,
            out string error)
        {
            result = defaultValue;
            error = null;

            if (!payload.TryGetValue(key, out object rawValue) || rawValue == null)
            {
                return true;
            }

            long longVal;
            if (rawValue is long l)
            {
                longVal = l;
            }
            else if (rawValue is int i)
            {
                longVal = i;
            }
            else
            {
                error = "Field '" + key + "' must be an integer.";
                return false;
            }

            if (longVal < minValue || longVal > maxValue)
            {
                error = "Field '" + key + "' must be between " + minValue + " and " + maxValue + ".";
                return false;
            }

            result = longVal;
            return true;
        }

        private static bool ValidateRequiredSessionId(
            Dictionary<string, object> payload,
            ClientSession session,
            out string error)
        {
            if (!payload.TryGetValue("sessionId", out object rawSessionId) || rawSessionId == null)
            {
                error = "Missing required 'sessionId' field.";
                return false;
            }

            return ValidateOptionalSessionId(payload, session, out error);
        }

        private static bool ValidateOptionalSessionId(
            Dictionary<string, object> payload,
            ClientSession session,
            out string error)
        {
            error = null;
            if (!payload.TryGetValue("sessionId", out object rawSessionId) || rawSessionId == null)
            {
                return true;
            }

            if (!(rawSessionId is string sessionIdStr) || string.IsNullOrWhiteSpace(sessionIdStr))
            {
                error = "Field 'sessionId' must be a non-empty string.";
                return false;
            }

            if (!string.Equals(sessionIdStr.Trim(), session.SessionId, StringComparison.Ordinal))
            {
                error = "Field 'sessionId' does not match the active session.";
                return false;
            }

            return true;
        }

        private static bool TryParseUiLocator(
            Dictionary<string, object> payload,
            bool required,
            out UILocator locator,
            out string error)
        {
            locator = null;
            error = null;

            if (!payload.TryGetValue("locator", out object rawLocator) || rawLocator == null)
            {
                if (required)
                {
                    error = "Missing required 'locator' object.";
                    return false;
                }
                return true;
            }

            if (!(rawLocator is Dictionary<string, object> locatorDict))
            {
                error = "Field 'locator' must be a JSON object.";
                return false;
            }

            if (!TryGetOptionalLocatorString(locatorDict, "framework", MaxUiLocatorFieldLength, out string framework, out error) ||
                !TryGetOptionalLocatorString(locatorDict, "automationId", MaxUiLocatorFieldLength, out string automationId, out error) ||
                !TryGetOptionalLocatorString(locatorDict, "path", MaxUiLocatorPathLength, out string path, out error) ||
                !TryGetOptionalLocatorString(locatorDict, "name", MaxUiLocatorFieldLength, out string name, out error) ||
                !TryGetOptionalLocatorString(locatorDict, "text", MaxUiLocatorFieldLength, out string text, out error) ||
                !TryGetOptionalLocatorString(locatorDict, "type", MaxUiLocatorFieldLength, out string type, out error) ||
                !TryGetOptionalInt(locatorDict, "instanceId", 0, int.MinValue, int.MaxValue, out int instanceId, out error))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(framework) &&
                !string.Equals(framework, "ugui", StringComparison.Ordinal) &&
                !string.Equals(framework, "uitoolkit", StringComparison.Ordinal) &&
                !string.Equals(framework, "custom", StringComparison.Ordinal))
            {
                error = "Locator 'framework' must be one of: ugui, uitoolkit, custom.";
                return false;
            }

            locator = new UILocator
            {
                framework = framework,
                automationId = automationId,
                path = path,
                name = name,
                text = text,
                type = type,
                instanceId = instanceId
            };

            if (required && locator.IsEmpty())
            {
                error = "Locator must specify at least one search criterion.";
                return false;
            }

            return true;
        }

        private static bool TryGetOptionalLocatorString(
            Dictionary<string, object> locatorDict,
            string key,
            int maxLength,
            out string value,
            out string error)
        {
            value = null;
            error = null;

            if (!locatorDict.TryGetValue(key, out object raw) || raw == null)
            {
                return true;
            }

            if (!(raw is string strVal))
            {
                error = "Locator '" + key + "' must be a string.";
                return false;
            }

            if (strVal.Length > maxLength)
            {
                error = "Locator '" + key + "' exceeds " + maxLength + " characters.";
                return false;
            }

            value = strVal;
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
                    return "[REDACTED] unparseable message containing token";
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
