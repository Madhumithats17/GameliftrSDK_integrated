using System;
using UnityEngine;

namespace GameLifter.SDK
{
    /// <summary>
    /// Primary entry point and lifecycle manager for the GameLifter SDK inside a Unity game.
    /// Can be initialized programmatically via GameLifterSDK.Initialize() or attached to a GameObject in a scene.
    /// </summary>
    public class GameLifterSDK : MonoBehaviour
    {
        private static GameLifterSDK _instance;
        private static SDKSettings _pendingSettings;
        private static IGameObjectDiscoveryProvider _pendingDiscoveryProvider;
        private static IUIDiscoveryProvider _pendingUIDiscoveryProvider;
        private static IUIInteractionProvider _pendingUIInteractionProvider;
        private static IGameLogProvider _pendingLogProvider;
        private static ICustomCommandRegistry _pendingCustomCommandRegistry;

        [SerializeField]
        private SDKSettings _settings = new SDKSettings();

        private MessageHandler _messageHandler;
        private ConnectionManager _connectionManager;
        private IGameObjectDiscoveryProvider _discoveryProvider;
        private IUIDiscoveryProvider _uiDiscoveryProvider;
        private IUIInteractionProvider _uiInteractionProvider;
        private IGameLogProvider _logProvider;
        private ICustomCommandRegistry _customCommandRegistry;
        private GameLogService _defaultLogService;
        private bool _isInitialized;

        /// <summary>
        /// Gets the active singleton instance of the GameLifterSDK, if initialized.
        /// </summary>
        public static GameLifterSDK Instance
        {
            get { return _instance; }
        }

        /// <summary>
        /// Gets the current SDK settings.
        /// </summary>
        public SDKSettings Settings
        {
            get { return _settings; }
        }

        /// <summary>
        /// Gets the message handler responsible for command routing.
        /// </summary>
        public MessageHandler MessageHandler
        {
            get { return _messageHandler; }
        }

        /// <summary>
        /// Gets or sets the GameObject discovery provider used by the 'gameobject.find' command.
        /// Defaults to <see cref="UnityGameObjectDiscoveryProvider"/>.
        /// </summary>
        public IGameObjectDiscoveryProvider DiscoveryProvider
        {
            get { return _discoveryProvider; }
            set
            {
                _discoveryProvider = value;
                if (_messageHandler != null)
                {
                    _messageHandler.DiscoveryProvider = value;
                }
            }
        }

        /// <summary>
        /// Gets or sets the UI element discovery provider used by the 'ui.find' command.
        /// Defaults to <see cref="UnityUIDiscoveryProvider"/>.
        /// </summary>
        public IUIDiscoveryProvider UIDiscoveryProvider
        {
            get { return _uiDiscoveryProvider; }
            set
            {
                _uiDiscoveryProvider = value;
                if (_messageHandler != null)
                {
                    _messageHandler.UIDiscoveryProvider = value;
                }
            }
        }

        /// <summary>
        /// Gets or sets the UI interaction provider used by the 'ui.interact' command.
        /// Defaults to <see cref="UnityUIInteractionProvider"/>.
        /// </summary>
        public IUIInteractionProvider UIInteractionProvider
        {
            get { return _uiInteractionProvider; }
            set
            {
                _uiInteractionProvider = value;
                if (_messageHandler != null)
                {
                    _messageHandler.UIInteractionProvider = value;
                }
            }
        }

        /// <summary>
        /// Gets or sets the log provider used by the 'logs.get' command.
        /// Defaults to <see cref="GameLogService"/> subscribed to Unity's Application.logMessageReceived.
        /// </summary>
        public IGameLogProvider LogProvider
        {
            get { return _logProvider; }
            set
            {
                _logProvider = value;
                if (_messageHandler != null)
                {
                    _messageHandler.LogProvider = value;
                }
            }
        }

        /// <summary>
        /// Gets or sets the custom command registry used for game-specific commands.
        /// Defaults to <see cref="CustomCommandRegistry"/>.
        /// </summary>
        public ICustomCommandRegistry CustomCommandRegistry
        {
            get { return _customCommandRegistry; }
            set
            {
                _customCommandRegistry = value;
                if (_messageHandler != null)
                {
                    _messageHandler.CustomCommandRegistry = value;
                }
            }
        }

        /// <summary>
        /// Returns true if the WebSocket communication endpoint is currently active and listening.
        /// </summary>
        public bool IsServerRunning
        {
            get { return _connectionManager != null && _connectionManager.IsRunning; }
        }

        /// <summary>
        /// Registers a game-specific custom command handler.
        /// Custom command handlers are executed on the Unity main thread and require an authenticated client.
        /// Rejects empty, invalid, reserved built-in, or duplicate command names.
        /// </summary>
        public void RegisterCommand(string commandName, CustomCommandHandler handler)
        {
            if (_customCommandRegistry == null)
            {
                throw new InvalidOperationException("Custom command registry is unavailable.");
            }
            _customCommandRegistry.RegisterCommand(commandName, handler);
        }

        /// <summary>
        /// Registers a game-specific custom command handler with Protocol 1.0 descriptor metadata.
        /// </summary>
        public void RegisterCommand(
            string commandName,
            CustomCommandHandler handler,
            string description,
            bool readOnly = false,
            string argumentsSchemaJson = "{}",
            string resultSchemaJson = "{}")
        {
            if (_customCommandRegistry == null)
            {
                throw new InvalidOperationException("Custom command registry is unavailable.");
            }
            _customCommandRegistry.RegisterCommand(commandName, handler, description, readOnly, argumentsSchemaJson, resultSchemaJson);
        }

        /// <summary>
        /// Unregisters a previously registered custom game command.
        /// Returns true if the command was found and removed.
        /// </summary>
        public bool UnregisterCommand(string commandName)
        {
            if (_customCommandRegistry == null)
            {
                return false;
            }
            return _customCommandRegistry.UnregisterCommand(commandName);
        }

        /// <summary>
        /// Registers a target-scoped custom UI action handler (<c>ui.invoke</c>) by instanceId.
        /// </summary>
        public void RegisterUIAction(int instanceId, string actionName, UIActionHandler handler)
        {
            if (!(_uiInteractionProvider is UnityUIInteractionProvider provider))
            {
                throw new InvalidOperationException("Default UnityUIInteractionProvider is unavailable.");
            }
            provider.RegisterAction(instanceId, actionName, handler);
        }

        /// <summary>
        /// Registers a target-scoped custom UI action handler (<c>ui.invoke</c>) by hierarchy path.
        /// </summary>
        public void RegisterUIAction(string hierarchyPath, string actionName, UIActionHandler handler)
        {
            if (!(_uiInteractionProvider is UnityUIInteractionProvider provider))
            {
                throw new InvalidOperationException("Default UnityUIInteractionProvider is unavailable.");
            }
            provider.RegisterAction(hierarchyPath, actionName, handler);
        }

        /// <summary>
        /// Unregisters a target-scoped custom UI action handler (<c>ui.invoke</c>) by instanceId.
        /// </summary>
        public bool UnregisterUIAction(int instanceId, string actionName)
        {
            return (_uiInteractionProvider is UnityUIInteractionProvider provider) && provider.UnregisterAction(instanceId, actionName);
        }

        /// <summary>
        /// Unregisters a target-scoped custom UI action handler (<c>ui.invoke</c>) by hierarchy path.
        /// </summary>
        public bool UnregisterUIAction(string hierarchyPath, string actionName)
        {
            return (_uiInteractionProvider is UnityUIInteractionProvider provider) && provider.UnregisterAction(hierarchyPath, actionName);
        }

        /// <summary>
        /// Initializes the GameLifter SDK in the running Unity game.
        /// Creates a persistent DontDestroyOnLoad GameObject if one does not already exist.
        /// Uses _pendingSettings so that synchronous Awake() execution during AddComponent
        /// picks up the caller's customSettings before starting the server.
        /// </summary>
        public static GameLifterSDK Initialize(
            SDKSettings customSettings = null,
            IGameObjectDiscoveryProvider customDiscoveryProvider = null,
            IUIDiscoveryProvider customUIDiscoveryProvider = null,
            IUIInteractionProvider customUIInteractionProvider = null,
            IGameLogProvider customLogProvider = null,
            ICustomCommandRegistry customCommandRegistry = null)
        {
            if (_instance != null)
            {
                if (customSettings != null && !_instance._isInitialized)
                {
                    _instance._settings = customSettings;
                }
                if (customDiscoveryProvider != null)
                {
                    _instance.DiscoveryProvider = customDiscoveryProvider;
                }
                if (customUIDiscoveryProvider != null)
                {
                    _instance.UIDiscoveryProvider = customUIDiscoveryProvider;
                }
                if (customUIInteractionProvider != null)
                {
                    _instance.UIInteractionProvider = customUIInteractionProvider;
                }
                if (customLogProvider != null)
                {
                    _instance.LogProvider = customLogProvider;
                }
                if (customCommandRegistry != null)
                {
                    _instance.CustomCommandRegistry = customCommandRegistry;
                }
                _instance.SetupInternal();
                return _instance;
            }

            _pendingSettings = customSettings;
            _pendingDiscoveryProvider = customDiscoveryProvider;
            _pendingUIDiscoveryProvider = customUIDiscoveryProvider;
            _pendingUIInteractionProvider = customUIInteractionProvider;
            _pendingLogProvider = customLogProvider;
            _pendingCustomCommandRegistry = customCommandRegistry;
            try
            {
                GameObject sdkObject = new GameObject("GameLifterSDK");
                DontDestroyOnLoad(sdkObject);
                _instance = sdkObject.AddComponent<GameLifterSDK>();
                if (customSettings != null && !_instance._isInitialized)
                {
                    _instance._settings = customSettings;
                }
                if (customDiscoveryProvider != null)
                {
                    _instance.DiscoveryProvider = customDiscoveryProvider;
                }
                if (customUIDiscoveryProvider != null)
                {
                    _instance.UIDiscoveryProvider = customUIDiscoveryProvider;
                }
                if (customUIInteractionProvider != null)
                {
                    _instance.UIInteractionProvider = customUIInteractionProvider;
                }
                if (customLogProvider != null)
                {
                    _instance.LogProvider = customLogProvider;
                }
                if (customCommandRegistry != null)
                {
                    _instance.CustomCommandRegistry = customCommandRegistry;
                }
                _instance.SetupInternal();
                return _instance;
            }
            finally
            {
                _pendingSettings = null;
                _pendingDiscoveryProvider = null;
                _pendingUIDiscoveryProvider = null;
                _pendingUIInteractionProvider = null;
                _pendingLogProvider = null;
                _pendingCustomCommandRegistry = null;
            }
        }

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
            if (_pendingSettings != null)
            {
                _settings = _pendingSettings;
                _pendingSettings = null;
            }
            if (_pendingDiscoveryProvider != null)
            {
                _discoveryProvider = _pendingDiscoveryProvider;
                _pendingDiscoveryProvider = null;
            }
            if (_pendingUIDiscoveryProvider != null)
            {
                _uiDiscoveryProvider = _pendingUIDiscoveryProvider;
                _pendingUIDiscoveryProvider = null;
            }
            if (_pendingUIInteractionProvider != null)
            {
                _uiInteractionProvider = _pendingUIInteractionProvider;
                _pendingUIInteractionProvider = null;
            }
            if (_pendingLogProvider != null)
            {
                _logProvider = _pendingLogProvider;
                _pendingLogProvider = null;
            }
            if (_pendingCustomCommandRegistry != null)
            {
                _customCommandRegistry = _pendingCustomCommandRegistry;
                _pendingCustomCommandRegistry = null;
            }

            DontDestroyOnLoad(gameObject);
            SetupInternal();
        }

        private void SetupInternal()
        {
            if (_isInitialized)
            {
                return;
            }

            if (_pendingSettings != null)
            {
                _settings = _pendingSettings;
                _pendingSettings = null;
            }
            if (_pendingDiscoveryProvider != null)
            {
                _discoveryProvider = _pendingDiscoveryProvider;
                _pendingDiscoveryProvider = null;
            }
            if (_pendingUIDiscoveryProvider != null)
            {
                _uiDiscoveryProvider = _pendingUIDiscoveryProvider;
                _pendingUIDiscoveryProvider = null;
            }
            if (_pendingUIInteractionProvider != null)
            {
                _uiInteractionProvider = _pendingUIInteractionProvider;
                _pendingUIInteractionProvider = null;
            }
            if (_pendingLogProvider != null)
            {
                _logProvider = _pendingLogProvider;
                _pendingLogProvider = null;
            }
            if (_pendingCustomCommandRegistry != null)
            {
                _customCommandRegistry = _pendingCustomCommandRegistry;
                _pendingCustomCommandRegistry = null;
            }

            if (_settings == null)
            {
                _settings = new SDKSettings();
            }

            if (_settings.DevelopmentBuildOnly && !Application.isEditor && !Debug.isDebugBuild)
            {
                Debug.LogWarning("[GameLifterSDK] SDK initialization skipped because DevelopmentBuildOnly is enabled and this is a non-development build.");
                return;
            }

            if (_discoveryProvider == null)
            {
                _discoveryProvider = new UnityGameObjectDiscoveryProvider();
            }

            if (_uiDiscoveryProvider == null)
            {
                _uiDiscoveryProvider = new UnityUIDiscoveryProvider();
            }

            if (_uiInteractionProvider == null)
            {
                _uiInteractionProvider = new UnityUIInteractionProvider();
            }

            if (_logProvider == null)
            {
                _defaultLogService = new GameLogService();
                _defaultLogService.AttachUnityLogListener();
                _logProvider = _defaultLogService;
            }

            if (_customCommandRegistry == null)
            {
                _customCommandRegistry = new CustomCommandRegistry();
            }

            _messageHandler = new MessageHandler(
                _settings,
                _discoveryProvider,
                _uiDiscoveryProvider,
                _uiInteractionProvider,
                _logProvider,
                _customCommandRegistry);
            _connectionManager = new ConnectionManager(_settings, _messageHandler);
            _isInitialized = true;

            if (_settings.AutoStartOnInitialize)
            {
                StartEndpoint();
            }
        }

        /// <summary>
        /// Starts the WebSocket communication endpoint if it is not already running.
        /// </summary>
        public void StartEndpoint()
        {
            if (!_isInitialized)
            {
                SetupInternal();
            }

            if (_connectionManager == null)
            {
                return;
            }

            try
            {
                _connectionManager.StartServer();
            }
            catch (Exception ex)
            {
                Debug.LogError("[GameLifterSDK] Failed to start communication endpoint: " + ex.Message);
            }
        }

        /// <summary>
        /// Stops the WebSocket communication endpoint and flushes any remaining logs on the main thread.
        /// </summary>
        public void StopEndpoint()
        {
            if (_connectionManager != null)
            {
                _connectionManager.StopServer();
                _connectionManager.ProcessMainThreadQueue();
            }
            if (_defaultLogService != null)
            {
                _defaultLogService.DetachUnityLogListener();
            }
        }

        private void Update()
        {
            if (_connectionManager != null)
            {
                _connectionManager.ProcessMainThreadQueue();
            }
        }

        private void OnApplicationQuit()
        {
            StopEndpoint();
        }

        private void OnDestroy()
        {
            if (_instance == this)
            {
                StopEndpoint();
                _instance = null;
            }
        }
    }
}
