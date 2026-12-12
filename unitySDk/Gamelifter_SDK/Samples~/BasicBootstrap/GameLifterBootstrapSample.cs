using UnityEngine;

namespace GameLifter.SDK.Samples
{
    /// <summary>
    /// Minimal sample component showing how a game can initialize GameLifterSDK on startup with custom or default settings.
    /// </summary>
    public class GameLifterBootstrapSample : MonoBehaviour
    {
        [Tooltip("Port for the local GameLifter WebSocket endpoint.")]
        public int Port = 8342;

        [Tooltip("URL path for the local GameLifter WebSocket endpoint.")]
        public string Path = "/gamelifter";

        private void Start()
        {
            SDKSettings settings = new SDKSettings
            {
                Host = "127.0.0.1",
                Port = Port,
                Path = Path,
                DevelopmentBuildOnly = true,
                AutoStartOnInitialize = true,
                EnableDebugLogs = true
            };

            GameLifterSDK.Initialize(settings);
        }
    }
}

