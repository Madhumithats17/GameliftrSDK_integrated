using System;
using UnityEngine;

namespace GameLifter.SDK
{
    /// <summary>
    /// Configuration settings for the GameLifter SDK communication endpoint.
    /// Defaults to localhost-only and development/editor builds for security.
    /// </summary>
    [Serializable]
    public class SDKSettings
    {
        [Tooltip("Host address to bind the WebSocket server to. Use 127.0.0.1 for local-only access.")]
        public string Host = "127.0.0.1";

        [Tooltip("TCP port for the WebSocket server endpoint.")]
        public int Port = 8342;

        [Tooltip("URL path for the WebSocket endpoint (e.g., '/gamelifter').")]
        public string Path = "/gamelifter";

        [Tooltip("Only allow starting the server in the Unity Editor or Development Builds.")]
        public bool DevelopmentBuildOnly = true;

        [Tooltip("Automatically start the communication server when GameLifterSDK.Initialize() is called.")]
        public bool AutoStartOnInitialize = true;

        [Tooltip("Enable verbose diagnostic logging to the Unity Console.")]
        public bool EnableDebugLogs = true;

        [Tooltip("Required authentication token that external clients must provide before executing commands.")]
        public string AuthToken = "";

        [Tooltip("Maximum time in seconds a newly connected client has to authenticate before being disconnected.")]
        public float AuthTimeoutSeconds = 10.0f;

        /// <summary>
        /// Returns the normalized URL path (always starts with '/', trimmed of trailing '/' unless root '/').
        /// </summary>
        public string GetNormalizedPath()
        {
            string normalizedPath = string.IsNullOrWhiteSpace(Path) ? "/" : Path.Trim();
            if (!normalizedPath.StartsWith("/"))
            {
                normalizedPath = "/" + normalizedPath;
            }
            if (normalizedPath.Length > 1 && normalizedPath.EndsWith("/"))
            {
                normalizedPath = normalizedPath.TrimEnd('/');
            }
            return normalizedPath;
        }

        /// <summary>
        /// Returns the WebSocket connection URL for external clients (e.g., "ws://127.0.0.1:8765/").
        /// </summary>
        public string GetWebSocketUrl()
        {
            string normalizedHost = string.IsNullOrWhiteSpace(Host) ? "127.0.0.1" : Host.Trim();
            string normalizedPath = GetNormalizedPath();
            return string.Format("ws://{0}:{1}{2}", normalizedHost, Port, normalizedPath);
        }

        /// <summary>
        /// Validates settings and throws an exception if invalid or insecure.
        /// Fails safely when AuthToken is missing or whitespace so authentication is never silently bypassed.
        /// </summary>
        public void Validate()
        {
            if (Port <= 0 || Port > 65535)
            {
                throw new ArgumentOutOfRangeException("Port", "Port must be between 1 and 65535.");
            }

            if (string.IsNullOrWhiteSpace(AuthToken))
            {
                throw new InvalidOperationException("AuthToken must be configured and non-empty before starting the GameLifter SDK server.");
            }

            if (AuthTimeoutSeconds <= 0.0f)
            {
                throw new ArgumentOutOfRangeException("AuthTimeoutSeconds", "AuthTimeoutSeconds must be greater than 0.");
            }
        }
    }
}
