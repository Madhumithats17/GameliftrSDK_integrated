# GameLifter SDK (UPM Package)

`com.gamelifter.sdk` is a clean, modular, and reusable Unity SDK that enables external test automation clients to communicate with a running Unity game over WebSocket using structured JSON messages (Protocol `1.0`).

## Package Structure

```text
Gamelifter_SDK/
├── Runtime/
│   ├── GameLifter.SDK.asmdef
│   ├── GameLifterSDK.cs
│   ├── ConnectionManager.cs
│   ├── MessageHandler.cs
│   ├── Protocol10Json.cs
│   ├── SDKSettings.cs
│   ├── CustomCommands.cs
│   ├── GameLogging.cs
│   ├── GameObjectDiscovery.cs
│   ├── UIDiscovery.cs
│   └── UIInteraction.cs
├── Editor/
│   ├── GameLifter.SDK.Editor.asmdef
│   └── GameLifterMenu.cs
├── Tests/
│   ├── GameLifter.SDK.Tests.asmdef
│   └── Protocol10PhaseATests.cs
├── PythonTests/
│   ├── test_phase_a_protocol10.py
│   ├── test_phase5_ui_discovery.py
│   └── test_ping_client.py
├── Samples~/
│   └── BasicBootstrap/
│       └── GameLifterBootstrapSample.cs
├── Documentation/
│   └── README.md
└── package.json
```

## Current Protocol 1.0 Status (Phase A)

Only **`authenticate`** and **`ping`** are currently exposed through the Protocol `1.0` Unity `MessageHandler`.  
Other capabilities (`commands.list`, `commands.describe`, `commands.execute`, `logs.get`, `logs.subscribe`, `logs.unsubscribe`, `hierarchy.children`, `ui.find`, `ui.get`, `ui.click`, `ui.setText`, `ui.setValue`, `ui.invoke`) are pending Protocol `1.0` integration in subsequent phases.

### 1. Importing into a Unity Project

1. Open your Unity project (`2021.3+`).
2. Open **Window > Package Manager**.
3. Click the **+** button in the top-left corner and choose **Add package from disk...**.
4. Select `unitySDk/Gamelifter_SDK/package.json` from this repository.

### 2. Initializing the SDK in Your Game

You can start the SDK in either of two ways:

- **Via Unity Editor Menu**: Click **GameLifter > Create SDK Object in Scene**, configure `AuthToken` on `GameLifterSDK`, then press **Play**.
- **Via Script**: Call `GameLifterSDK.Initialize()` from a startup script:

```csharp
using GameLifter.SDK;
using UnityEngine;

public class GameStartup : MonoBehaviour
{
    void Start()
    {
        GameLifterSDK.Initialize(new SDKSettings
        {
            Host = "127.0.0.1",
            Port = 8342,
            Path = "/gamelifter",
            AuthToken = "<QA_TOKEN>",
            DevelopmentBuildOnly = true
        });
    }
}
```

### 3. Testing with the External Python Client

With the Unity game running in Play Mode (listening on `ws://127.0.0.1:8342/gamelifter`), run the external Python Protocol `1.0` test script from the `unitySDk/Gamelifter_SDK` directory:

```powershell
python PythonTests/test_phase_a_protocol10.py --url ws://127.0.0.1:8342/gamelifter --token <QA_TOKEN>
```

#### Authenticate Request (Protocol 1.0 JSON)

```json
{
  "id": "req-1",
  "method": "authenticate",
  "token": "<QA_TOKEN>"
}
```

#### Authenticate / Ping Response (Protocol 1.0 JSON)

```json
{
  "id": "req-1",
  "ok": true,
  "error": null,
  "result": {
    "protocolVersion": "1.0",
    "sessionId": "0123456789abcdef0123456789abcdef",
    "sdkVersion": "0.1.0",
    "applicationId": "com.example.game",
    "buildId": "0.1.0",
    "applicationVersion": "0.1.0",
    "capabilities": ["authenticate", "ping"]
  }
}
```

#### Ping Request (Protocol 1.0 JSON)

```json
{
  "id": "req-2",
  "method": "ping"
}
```
