# GameLifter Python SDK

Reusable, game-independent Python SDK for communicating with Unity games embedding the GameLifter Unity SDK (Protocol `1.0`), paired with Android Debug Bridge (ADB) device and application management.

## Architecture Overview

The SDK separates **Android host/device operations** from **Unity in-game WebSocket communication**:

- **ADB Layer (`adb.py`, `device.py`, `apps.py`, `screen.py`, `ui.py`, `interactions.py`):** Device discovery, ADB port forwarding, app lifecycle (`launch`, `stop`, `get_status`), PNG screenshot capture, Android `uiautomator` hierarchy inspection, and touch/key input injection.
- **Unity WebSocket Layer (`unity_client.py`, `unity_protocol.py`):** Synchronous Protocol `1.0` WebSocket client (`ws://127.0.0.1:8342/gamelifter`) for authentication, session management, `ping`, generic requests, command discovery/execution, game log retrieval and real-time log streaming (`logs.subscribe`/`logs.unsubscribe`), scene hierarchy traversal, and Unity UI discovery/interactions (`ugui`, `uitoolkit`, `custom`).
- **Shared Foundation (`config.py`, `exceptions.py`, `logging.py`):** Configuration validation, `GameLifterError` exception hierarchy, and structured `gamelifter.*` logging with automatic token redaction.

## Installation & Virtual Environment Setup

Requires **Python 3.10+** and Android Platform Tools (`adb`) on `PATH` (or configured via `SDKConfig.adb_path`).

```powershell
python -m venv .venv
.\.venv\Scripts\Activate.ps1
pip install -e ".[dev]"
```

Runtime dependency: `websockets>=13.0`. Development dependency: `pytest>=8.0`.

## Running Tests

```powershell
pytest
```

## Usage Examples

### 1. Android Device Management, App Lifecycle, Screenshots & UI

```python
from gamelifter import (
    AdbInterface,
    AndroidKey,
    ApplicationManager,
    DeviceManager,
    SDKConfig,
    ScreenCaptureManager,
    UIHierarchyManager,
    UIInteractionManager,
)

config = SDKConfig(command_timeout=15.0, log_level="INFO")
adb = AdbInterface(config=config)
devices = DeviceManager(adb=adb)

for dev in devices.list_devices():
    print(dev.serial, dev.state.value, "emulator=" + str(dev.is_emulator))

serial = "<device-serial>"
apps = ApplicationManager(adb=adb, device_manager=devices, serial=serial)
screen = ScreenCaptureManager(adb=adb, device_manager=devices, serial=serial)
ui = UIHierarchyManager(adb=adb, device_manager=devices, serial=serial)
interactions = UIInteractionManager(adb=adb, device_manager=devices, screen_manager=screen, serial=serial)

apps.launch("com.example.game")
shot = screen.capture()
print(shot.file_path, shot.width, shot.height, shot.image_format)

hierarchy = ui.get_hierarchy()
print("Android UI elements:", hierarchy.total_elements)

interactions.press_key(AndroidKey.BACK)
apps.stop("com.example.game")
```

### 2. ADB Port Forwarding + Unity WebSocket Communication

```python
from gamelifter import AdbInterface, DeviceManager, SDKConfig, UnityClient

adb = AdbInterface(SDKConfig())
devices = DeviceManager(adb=adb)
serial = "<device-serial>"

# Forward host port 8342 to the Unity SDK WebSocket port on the device
local_port = devices.forward_port(serial, 8342)

try:
    with UnityClient(f"ws://127.0.0.1:{local_port}/gamelifter") as client:
        # Authenticate within 10 seconds to obtain a sessionId
        session = client.authenticate("<qa-token>")
        print("Connected:", session.protocol_version, "sessionId:", client.session_id)

        # Health check
        client.ping()

        # Discover and describe registered game commands
        print("Commands:", client.list_commands())
        descriptors = client.describe_commands()
        for desc in descriptors:
            print(desc.name, "readOnly=" + str(desc.read_only))

        # Execute a registered command (sessionId is attached automatically)
        result = client.execute_command("example.command", {"key": "value"})
        print("Result:", result.value)

        # Retrieve buffered Unity/SDK logs
        log_page = client.get_logs(after_sequence=0, limit=32)
        for entry in log_page.entries:
            print(entry.sequence, entry.level, entry.message)
finally:
    devices.remove_port_forward(serial, local_port)
```

### 3. Unity Hierarchy & UI Discovery / Interaction

```python
from gamelifter import UnityClient, UnityUILocator

with UnityClient("ws://127.0.0.1:8342/gamelifter") as client:
    client.authenticate("<qa-token>")

    # 1. Scene hierarchy traversal (parent_id=0 lists loaded scene roots)
    roots = client.get_hierarchy_children(parent_id=0, offset=0)
    for node in roots.nodes:
        print(node.instance_id, node.name, node.scene, node.position)

    # 2. Snapshot-paginated UI discovery (always sends sessionId)
    page = client.find_ui(UnityUILocator(framework="ugui"), offset=0)
    while page.has_more:
        page = client.find_ui(
            UnityUILocator(framework="ugui"),
            offset=page.next_offset,
            snapshot_id=page.snapshot_id,
        )

    # 3. Single-element lookup (requires unique match)
    play_btn = client.get_ui(UnityUILocator(automation_id="home.play", type="Button"))
    print(play_btn.name, play_btn.visible, play_btn.interactable)

    # 4. UI interactions (return UnityAcknowledgement(accepted=True) as delivery evidence only)
    ack = client.click_ui(UnityUILocator(automation_id="home.play"))
    client.set_ui_text(UnityUILocator(name="NameInput"), "PlayerOne")
    client.set_ui_value(UnityUILocator(name="VolumeSlider"), 0.75)

    # 5. Custom interaction invocation (framework="custom")
    client.invoke_ui(
        UnityUILocator(framework="custom", automation_id="debug.panel"),
        "customAction",
        {"flag": True},
    )
```

### 4. Real-Time Log Streaming

```python
from gamelifter import UnityClient

with UnityClient("ws://127.0.0.1:8342/gamelifter", max_log_events=1000) as client:
    client.authenticate("<qa-token>")

    # Subscribe to asynchronous `logs` events (auth required, no sessionId needed)
    client.subscribe_logs(after_sequence=0)

    # Normal requests still work while subscribed; interleaved log events are buffered in order
    client.ping()

    # Drain buffered events immediately (timeout=0.0) or wait up to `timeout` seconds for new ones
    events = client.read_log_events(timeout=1.0, max_events=10)
    for event in events:
        for entry in event.data.entries:
            print(entry.sequence, entry.level, entry.message)

    # Unsubscribe cleanly (or call clear_log_events() to discard buffered events)
    client.unsubscribe_logs()
```

> **Note on Acknowledgements:** `click_ui()`, `set_ui_text()`, `set_ui_value()`, and `invoke_ui()` return `UnityAcknowledgement(accepted=True)` to confirm the action was dispatched on Unity's main thread without throwing. This is **delivery evidence only**, not proof that an asynchronous game-state transition completed.

## Session, Buffering & Concurrency Behavior

- `UnityClient` requires `authenticate(token)` before sending `ping()`, `list_commands()`, `describe_commands()`, `execute_command()`, `get_logs()`, `subscribe_logs()`, `unsubscribe_logs()`, `get_hierarchy_children()`, `find_ui()`, `get_ui()`, or UI interaction methods.
- `sessionId` is automatically attached to `execute_command()`, `find_ui()`, `get_ui()`, and all mutating UI methods (`click_ui()`, `set_ui_text()`, `set_ui_value()`, `invoke_ui()`).
- `execute_command()` uses `readOnly` metadata from `describe_commands()` (undescribed commands default to mutating).
- Mid-flight timeouts, disconnects, or `REQUEST_FAILED:` callback errors on mutating commands or mutating UI actions mark `client.is_uncertain = True` and close the connection without retrying. Reconnect with a fresh `connect()` / `authenticate()` before issuing further commands.
- `COMMAND_LIMIT_RECONNECT` closes the connection cleanly before raising `UnityCommandError`.
- **Log Event Buffer:** Asynchronous `logs` events arriving during other requests are buffered in order up to `max_log_events` (default `1000`). If the buffer fills, `UnityProtocolError` is raised rather than silently dropping events. `close()` clears all buffered events.
- **Single-Threaded Synchronous Client:** `UnityClient` uses one controlled receive path and does not support concurrent calls from multiple threads on the same instance.

## Current Limitations & Pending Features

- **APK Installation:** `ApplicationManager` does not yet provide `install()` / `uninstall()`; install APKs via `adb install`.
- **Synchronous Only:** `UnityClient` is synchronous; async FastAPI callers should wrap calls or wait for an async client variant.
- **Verification Scope:** All Unity WebSocket methods are currently verified against a local mock WebSocket server implementing Protocol `1.0` (`0.2.0-preview.3`), pending real-device validation against an updated Development APK with the Unity SDK embedded.
