# GameLifter SDK – Phase 1: Requirement Understanding & Architecture

**Document Status:** Phase 1 Deliverable (Requirements & Architecture Only)  
**Scope:** External Android Game Automation (No APK modification, no game source access, no Unity, no AI agents)

---

## Legend: Confirmed vs. Proposed

Throughout this document, statements are categorized to distinguish fixed project constraints from proposed engineering designs:

- **[Confirmed Requirement]**: Explicitly established by the project brief and scope constraints.
- **[Proposed Design Decision]**: Recommended architecture, component boundary, technology choice, or API shape proposed in Phase 1 for review and sign-off before Phase 2.
- **[Open Question]**: Ambiguity or decision point that must be finalized before implementation begins.

---

## 1. Project Overview

**GameLifter SDK** is a reusable, external automation SDK for Android games installed on physical Android devices or Android emulators. **[Confirmed Requirement]**

Key project constraints:
- **No game source code access**: The SDK operates strictly as a black-box external controller. **[Confirmed Requirement]**
- **No APK modification or in-game integration**: Game APKs must not be decompiled, patched, repackaged, or bundled with an embedded SDK. **[Confirmed Requirement]**
- **External Android environment execution**: All discovery, inspection, capture, and input operations occur externally through standard Android debugging and host-side tooling. **[Confirmed Requirement]**
- **Android-only scope**: Unity-specific tooling or in-engine Unity integrations are out of scope for current development. **[Confirmed Requirement]**
- **No AI agent functionality**: Agentic planning, LLM decision-making, and autonomous reasoning are excluded from the SDK in this phase. **[Confirmed Requirement]**

---

## 2. Purpose of the SDK

### 2.1 Why We Are Building This SDK
Automating external Android games typically devolves into brittle, one-off shell scripts wrapping `adb` commands, hardcoded pixel coordinates, and ad-hoc screenshot comparisons. GameLifter SDK is being built to provide a **clean, standardized, reusable programmatic foundation** for connecting to Android devices/emulators, managing game lifecycles, observing game state (via UI hierarchy or screen capture), and dispatching reliable input events.

### 2.2 Problem It Solves
Without a dedicated SDK, automation consumers must repeatedly solve low-level infrastructure problems:
- Managing ADB device discovery, connection drops, and multiple connected targets.
- Translating logical actions into device-specific screen coordinates across varying resolutions, densities, and orientations.
- Handling the fact that many Android games do not expose standard Android View hierarchies.
- Parsing unstructured `adb` stdout/stderr outputs and handling transient failures inconsistently.
- Debugging failures without structured execution results, timing data, or diagnostic artifacts.

### 2.3 Why Reusable SDK Capabilities Matter
A reusable SDK decouples **automation mechanics** (how to talk to Android, capture screens, find elements, and inject inputs) from **automation workflows** (what a test suite, QA harness, or external controller wants to do in a specific game). This yields:
- **Consistency**: Uniform error handling, logging, and result structures across projects.
- **Portability**: Scripts written against the SDK can target emulators or physical devices with minimal or no changes.
- **Maintainability**: Improvements to capture speed, input reliability, or Android OS compatibility benefit all consumers.

### 2.4 Responsibility Boundaries

| In Scope (Inside the SDK) | Out of Scope (Outside the SDK) |
| :--- | :--- |
| Device & emulator discovery, connection, and health checks | Modifying, decompiling, or repackaging game APKs |
| Device metadata, screen resolution, and orientation retrieval | Injecting code or libraries into the game process |
| Installed package discovery and game launch/stop/state management | Root-only memory reading/writing or anti-cheat bypassing |
| Screenshot capture and image delivery | AI agents, LLM orchestration, or autonomous decision-making |
| Android UI hierarchy inspection (where exposed by the app) | Game-specific test cases, assertions, or business workflows |
| Host-side visual element discovery primitives (e.g., template/region matching) | CI/CD pipeline orchestration or device-farm provisioning |
| Input injection (tap, swipe, key events, text input) | Unity engine instrumentation or Unity-specific protocols |
| Structured command execution results, logging, and diagnostics | |

---

## 3. Scope and Boundaries

This section evaluates the feasibility of each required capability for external Android games, detailing what it does, why it is required, how it can be implemented, and its limitations.

### 3.1 Android Device and Emulator Connection
1. **What it does**: Discovers available Android physical devices (USB or TCP/IP) and running emulators, establishes a target session by serial/address, and verifies connectivity.
2. **Why it is required**: Every automation operation requires a bound, reachable target device or emulator.
3. **How it can be implemented**: Via the ADB client/server protocol (`adb devices`, `adb connect <host>:<port>`, `adb -s <serial> get-state`).
4. **Limitations with external games**: Requires USB Debugging (Developer Options) enabled on physical devices and host authorization (RSA key prompt). Wireless ADB connections can drop on network changes or device sleep.

### 3.2 Device Information and Status Retrieval
1. **What it does**: Retrieves device properties such as model, manufacturer, Android OS version / API level, ABI, battery/screen state, and connection status.
2. **Why it is required**: Consumers need device context for compatibility checks, environment logging, and diagnosing device-specific behavior.
3. **How it can be implemented**: ADB `getprop` queries (`ro.product.model`, `ro.build.version.release`, `ro.build.version.sdk`), `dumpsys power` / `dumpsys display` (screen wake/lock state).
4. **Limitations with external games**: Property keys and `dumpsys` output formats vary slightly across OEMs (e.g., Samsung, Xiaomi, Pixel) and Android API levels; parsing must be defensive.

### 3.3 Installed Application Discovery
1. **What it does**: Lists installed packages on the device, filters third-party vs. system apps, checks whether a target game package is installed, and resolves its launchable activity.
2. **Why it is required**: External games are identified by package name (e.g., `com.example.game`), and the SDK must verify presence and determine how to launch them without hardcoding activity names.
3. **How it can be implemented**: `adb shell pm list packages -3`, `adb shell pm path <package>`, and `adb shell cmd package resolve-activity --brief <package>` (or `dumpsys package <package>`).
4. **Limitations with external games**: Some games have multiple activities or trampoline splash activities; `resolve-activity` usually finds the launcher entry point, though edge cases may require explicit activity override.

### 3.4 Game Launch and Lifecycle Management
1. **What it does**: Launches a game, checks whether it is currently in the foreground/running, brings it to the foreground, or force-stops it.
2. **Why it is required**: Automation workflows need deterministic start/reset states and the ability to detect if a game crashed or was backgrounded.
3. **How it can be implemented**:
   - Launch: `adb shell monkey -p <package> -c android.intent.category.LAUNCHER 1` or `adb shell am start -n <package>/<activity>`.
   - Foreground check: `adb shell dumpsys activity activities` or `dumpsys window` (inspecting `mCurrentFocus` / `topResumedActivity`).
   - Stop: `adb shell am force-stop <package>`.
4. **Limitations with external games**:
   - Launch does not guarantee the game is *ready for input* (games often load assets, show splash screens, or download updates asynchronously).
   - `dumpsys` output formatting changes across Android versions (e.g., Android 10 vs. 13/14).
   - No internal callback exists to know when a game finishes loading its main menu; readiness must be inferred externally (e.g., via visual/UI polling).

### 3.5 Screenshot Capture
1. **What it does**: Captures the current rendered display frame from the device/emulator as an image (PNG/raw bitmap) for inspection, visual matching, or diagnostics.
2. **Why it is required**: Because external games rarely expose standard UI trees, screenshots are the primary mechanism for observing game state and locating interactive visual elements.
3. **How it can be implemented**:
   - Baseline: `adb exec-out screencap -p` (streams PNG directly to host stdout without writing to device storage).
   - Optional future optimization: Raw framebuffer (`screencap` uncompressed) or persistent on-device capture stream (e.g., `scrcpy`-style `MediaProjection` / `SurfaceControl` server) for higher frame rates.
4. **Limitations with external games**:
   - `adb screencap -p` typically takes ~300 ms to 1,200+ ms per frame depending on resolution, USB/TCP bandwidth, and PNG compression overhead—unsuitable for high-FPS real-time reflex games without a streaming backend.
   - Windows/apps marked with `FLAG_SECURE` (e.g., DRM content, certain login/payment overlays) return black frames.

### 3.6 Screen Resolution and Orientation Detection
1. **What it does**: Queries physical/override display dimensions (width × height in pixels), display density (DPI), and current screen rotation/orientation (portrait vs. landscape, 0/90/180/270°).
2. **Why it is required**: Accurate tap/swipe coordinate mapping and visual template matching depend on knowing the exact active coordinate space and orientation.
3. **How it can be implemented**: `adb shell wm size`, `adb shell wm density`, and `adb shell dumpsys input` / `dumpsys display` (`SurfaceOrientation` / `mCurrentRotation`).
4. **Limitations with external games**:
   - Games frequently lock orientation to landscape or portrait and may render in immersive/fullscreen mode (hiding status/navigation bars), shifting usable vs. physical bounds.
   - Coordinate space of `screencap` (rotated vs. unrotated buffer) and `input tap` must be verified to match current rotation.

### 3.7 Android UI Hierarchy Inspection (Where Supported)
1. **What it does**: Dumps the active Android View / Accessibility node tree (XML) containing element bounds, resource IDs, text, content descriptions, class names, and clickable/enabled flags.
2. **Why it is required**: For hybrid games, native Android overlays (permissions dialogs, Google Play login prompts, in-app purchase sheets, native menus), UI hierarchy inspection provides fast, exact, resolution-independent element lookup.
3. **How it can be implemented**: `adb shell uiautomator dump /data/local/tmp/ui.xml` followed by reading/pulling the XML, or via an on-device `UiAutomator2` instrumentation server.
4. **Limitations with external games**:
   - **Critical limitation**: Most Android games render graphics using `SurfaceView`, `TextureView`, `GLSurfaceView`, OpenGL ES, or Vulkan. To `uiautomator`, the entire game canvas appears as a **single opaque View node** with no child buttons, labels, or coordinates.
   - `uiautomator dump` can fail or hang on actively animating screens (`ERROR: could not get idle state`).

### 3.8 Visual Game Element Discovery (Where Required)
1. **What it does**: Locates target UI elements or game states on captured screenshots using computer vision / image-processing techniques (e.g., template matching, multi-scale matching, color/region checks) and returns bounding boxes / center coordinates with confidence scores.
2. **Why it is required**: When `uiautomator` cannot see inside a game's rendering canvas, visual discovery is the only non-intrusive external method to locate buttons, icons, or screens.
3. **How it can be implemented**: Host-side image processing (e.g., OpenCV template matching `cv2.matchTemplate`, optional multi-scale pyramid matching for differing resolutions, region-of-interest cropping).
4. **Limitations with external games**:
   - Sensitive to resolution/aspect-ratio differences, dynamic lighting/animations, particle effects, localization (text changes), and theme variations.
   - Requires reference template images provided by the SDK consumer.
   - OCR (if added later) struggles with stylized game fonts.

### 3.9 Tap, Swipe, and Other Supported Input Operations
1. **What it does**: Simulates user touch and hardware inputs on the device: single tap, long press, swipe/drag, key events (Back, Home, Volume, Enter), and text entry.
2. **Why it is required**: Core mechanism for driving menus, gameplay interactions, and system dialogs.
3. **How it can be implemented**:
   - `adb shell input tap <x> <y>`
   - `adb shell input swipe <x1> <y1> <x2> <y2> [duration_ms]` (long press simulated as swipe from `(x, y)` to `(x, y)` over `duration_ms`)
   - `adb shell input keyevent <keycode>`
   - `adb shell input text <escaped_string>`
4. **Limitations with external games**:
   - `adb shell input` spawns a Java/ART process per invocation, adding ~100–300 ms overhead per command.
   - Standard `adb shell input` does **not** support true simultaneous multi-touch (e.g., pinch-to-zoom or dual-stick movement); `sendevent` can do multi-touch in theory, but `/dev/input/event*` permissions often block non-root shell access and event codes vary per device.
   - `input text` only handles ASCII reliably and requires strict shell escaping.

### 3.10 Command Execution and Result Reporting
1. **What it does**: Executes SDK operations through a unified command pipeline and returns structured result objects containing success/failure status, return payload, execution duration, timestamps, and error metadata.
2. **Why it is required**: Consumers need predictable, programmatic outcomes rather than raw exit codes or unhandled exceptions.
3. **How it can be implemented**: A Command Manager layer wrapping operations in standardized `CommandResult` structures with configurable timeouts, retries (where safe), and typed error codes.
4. **Limitations with external games**: A successful ADB command (exit code 0) only confirms the OS *received* the command (e.g., tap injected), not that the game *reacted* as expected. State verification remains a separate observation step.

### 3.11 Logging and Error Handling
1. **What it does**: Provides structured, configurable logging (levels, timestamps, device serial context, command traces) and typed exception/error hierarchies, plus optional failure artifacts (e.g., last screenshot).
2. **Why it is required**: Essential for diagnosing flaky device connections, timeout issues, or missed taps in automated runs.
3. **How it can be implemented**: Standard structured logger on the host with correlation/session IDs, redaction of sensitive paths if needed, and clear error categories (e.g., `DeviceNotFoundError`, `AdbTimeoutError`, `ElementNotFoundError`, `CaptureError`).
4. **Limitations with external games**: The SDK cannot access internal game crash logs unless the game logs to `logcat` (and even then, `logcat` filtering is noisy and non-standardized across external games).

---

## 4. Functional Requirements

### Confirmed Functional Requirements
- **FR-1**: Connect to and target a specific physical Android device or Android emulator without modifying any installed APK.
- **FR-2**: Retrieve basic device metadata (serial, model, Android version) and connection state.
- **FR-3**: Discover installed applications by package name and launch/stop a target game.
- **FR-4**: Detect screen resolution and orientation.
- **FR-5**: Capture screenshots from the active device display.
- **FR-6**: Inspect Android UI hierarchy where supported by the target screen.
- **FR-7**: Support visual element discovery on captured screenshots for games that do not expose a standard UI hierarchy.
- **FR-8**: Execute touch and key input operations (tap, long press, swipe, keyevent, text).
- **FR-9**: Return structured command execution results with status, timing, and error details.
- **FR-10**: Emit structured logs and clear diagnostic errors.

### Proposed Functional Extensions (Post-MVP / Phase 3+)
- **FR-11 [Proposed]**: Normalized coordinate support (0.0–1.0) in addition to absolute pixel coordinates for resolution-independent scripts.
- **FR-12 [Proposed]**: Wait/poll helpers (e.g., `wait_for_element`, `wait_for_visual`) with configurable timeout and polling interval.
- **FR-13 [Proposed]**: High-FPS screen streaming backend (e.g., `scrcpy`-style server) if `adb screencap` latency proves too high for target games.

---

## 5. Non-Functional Requirements

- **NFR-1 (Non-Intrusiveness)**: Must operate without root access, custom ROMs, or APK modification on stock Android devices/emulators. **[Confirmed Requirement]**
- **NFR-2 (Cross-Platform Host Support)**: Must run on Windows, macOS, and Linux host machines. **[Proposed Design Decision]**
- **NFR-3 (Modularity)**: Components must be loosely coupled so backends (e.g., CLI ADB vs. protocol ADB, or `screencap` vs. streaming) can be swapped without breaking the public API. **[Proposed Design Decision]**
- **NFR-4 (Reliability & Timeouts)**: Every external I/O call (ADB command, screenshot, UI dump) must enforce explicit timeouts so hung devices cannot deadlock the caller. **[Proposed Design Decision]**
- **NFR-5 (Testability)**: Core SDK logic must be unit-testable via mocked ADB/device interfaces without requiring a physical device. **[Confirmed Requirement]**
- **NFR-6 (Performance Baseline)**: Input commands and screenshot captures should minimize host-side overhead (e.g., streaming PNG via `exec-out` rather than writing to `/sdcard/` and `adb pull`). **[Proposed Design Decision]**

---

## 6. Android Environment Understanding

Operating externally against Android games requires understanding how the host communicates with the Android OS and how games render and receive input.

### 6.1 Core Environment Concepts
- **Android Debug Bridge (ADB)**: A client-server-daemon architecture:
  1. **ADB Client** (host): CLI or library issuing commands.
  2. **ADB Server** (host, TCP port `5037`): Multiplexes connections to connected devices/emulators.
  3. **ADB Daemon (`adbd`)** (device/emulator): Runs as the `shell` user (non-root on production devices) and executes shell commands, file transfers, and port forwards.
- **Android Emulator**: Virtualized Android OS (AVD) managed by Android Studio / `emulator` CLI, exposed to ADB as `emulator-<port>` (e.g., `emulator-5554`). Provides deterministic resolution, snapshots, and CI friendliness, though GPU/OpenGL rendering performance depends on host hardware.
- **Android Device**: Physical hardware connected via USB or Wireless Debugging (ADB over TCP/IP). Subject to OEM power-saving, USB cable/driver stability, and non-root `shell` user permissions.
- **Application Package & Package Name**: Every Android app is uniquely identified by its application ID / package name (e.g., `com.supercell.clashroyale`). Package Manager (`pm`) tracks installed packages; Activity Manager (`am`) starts/stops components.
- **Android UI Hierarchy**: Maintained by the Android View system and exposed to `UiAutomator` via `AccessibilityNodeInfo`. Standard Android apps (and native OS dialogs like permissions or Play Store popups) expose rich trees of nodes with IDs, text, and bounds.
- **Screenshot-Based Interaction**: `SurfaceFlinger` composites all visible layers (game surface, system bars, overlays) into the display buffer. `screencap` reads this composited frame, making it universal across View-based and custom-rendered games (unless `FLAG_SECURE` is set).
- **Input Execution through ADB**: `adb shell input` injects synthetic `MotionEvent` and `KeyEvent` objects into Android's `InputManagerService`, which routes them to the focused window regardless of whether that window uses Android Views or a custom OpenGL/Vulkan surface.

### 6.2 Capability Matrix: Standard ADB vs. Additional Mechanisms

| Operation | Possible via Standard ADB? | Additional Mechanism Needed? | Notes |
| :--- | :--- | :--- | :--- |
| Device discovery & connection | Yes (`adb devices`, `connect`) | No | Requires USB debugging enabled |
| Device info & resolution/orientation | Yes (`getprop`, `wm`, `dumpsys`) | No | Defensive parsing needed across Android versions |
| Package discovery & launch/stop | Yes (`pm`, `am`, `monkey`) | No | Game readiness still requires external polling |
| Screenshot capture | Yes (`exec-out screencap -p`) | Optional (for high FPS) | ~300–1200ms per frame; `scrcpy`/MediaProjection needed only for video/high-FPS |
| Tap, swipe, keyevent, text | Yes (`input` command) | Optional (for low latency / multi-touch) | Single-touch only; ~100–300ms per call |
| UI hierarchy inspection | Yes (`uiautomator dump`) | Optional (`UiAutomator2` server) | **Fails to see inside `SurfaceView`/OpenGL/Vulkan game canvases** |
| Visual game element discovery | **No** (ADB only captures pixels) | **Yes** (Host-side CV / OpenCV) | Essential for external games that do not expose UI trees |

> [!IMPORTANT]
> **Key Architectural Takeaway**: Never assume a game exposes its UI through the Android UI hierarchy. The SDK must treat **UI Hierarchy Inspection** and **Visual Element Discovery** as complementary strategies under a unified discovery abstraction.

---

## 7. Proposed Architecture

### 7.1 Architectural Style
**[Proposed Design Decision]**: A **layered, modular host-side SDK** communicating with the Android device/emulator over ADB.
- **Transport Layer**: Isolates ADB communication (`ADB Interface`).
- **Domain/Service Layer**: Encapsulates device state, app lifecycle, screen capture, UI/visual discovery, and input execution.
- **Orchestration & Cross-Cutting Layer**: `Command Manager` for uniform execution/results and `Logging & Diagnostics` for observability.

### 7.2 Architecture Diagram

```mermaid
flowchart TB
    Consumer["SDK Consumer (Test Runner / Automation Script)"]

    subgraph SDK["GameLifter SDK (Host-Side)"]
        API["Public SDK API (Client / Session)"]
        CM["Command Manager"]
        Log["Logging & Diagnostics"]

        subgraph Core["Core Capability Modules"]
            DM["Device Manager"]
            GM["Game / Application Manager"]
            SC["Screen Capture Manager"]
            UD["UI Discovery (UI Tree + Visual Matching)"]
            IM["Input Manager"]
        end

        ADB["ADB Interface (Transport Layer)"]
    end

    subgraph HostADB["Host Environment"]
        ADBSrv["ADB Server (TCP 5037)"]
    end

    subgraph Target["Android Device / Emulator"]
        ADBD["adbd Daemon (USB / TCP)"]
        OS["Android OS Services (pm, am, SurfaceFlinger, InputManager, UiAutomator)"]
        Game["External Android Game (Unmodified APK)"]
    end

    Consumer --> API
    API --> CM
    CM --> DM & GM & SC & UD & IM
    UD --> SC
    DM & GM & SC & IM --> ADB
    UD --> ADB
    CM -.-> Log
    ADB -.-> Log
    ADB <--> ADBSrv
    ADBSrv <-->|USB / TCP| ADBD
    ADBD <--> OS
    OS <--> Game
```

---

## 8. Component Responsibilities

### 8.1 ADB Interface
- **Responsibility**: Low-level transport wrapper around ADB (device listing, shell command execution, binary `exec-out` streaming, file pull/push, timeout enforcement).
- **Inputs**: Target device serial, shell/ADB command arguments, timeout duration.
- **Outputs**: Raw command result (exit code, stdout bytes/text, stderr text, elapsed time) or typed transport errors.
- **Interactions**: Used by `Device Manager`, `Game/Application Manager`, `Screen Capture Manager`, `UI Discovery`, and `Input Manager`. Logs traces to `Logging & Diagnostics`.
- **Phase Priority**: **Essential for initial SDK (MVP)**.

### 8.2 Device Manager
- **Responsibility**: Discovers connected devices/emulators, manages device selection/connection state, retrieves device metadata (model, OS/API level), and queries display metrics (resolution, density, orientation).
- **Inputs**: Optional device serial or TCP address.
- **Outputs**: `DeviceInfo`, `DisplayMetrics` (width, height, density, rotation), connection status.
- **Interactions**: Calls `ADB Interface`. Provides `DisplayMetrics` to `Input Manager` and `UI Discovery` (for coordinate validation/scaling).
- **Phase Priority**: **Essential for initial SDK (MVP)**.

### 8.3 Game / Application Manager
- **Responsibility**: Discovers installed packages, checks if a target game is installed, resolves launchable activities, launches/force-stops games, and checks foreground package status.
- **Inputs**: Package name (and optional activity name).
- **Outputs**: Installed package list, boolean install/foreground status, launch/stop completion status.
- **Interactions**: Calls `ADB Interface`.
- **Phase Priority**: **Essential for initial SDK (MVP)**.

### 8.4 Screen Capture Manager
- **Responsibility**: Captures screenshots from the device display and decodes/returns them in a usable host-side image format (bytes, PNG, or image array).
- **Inputs**: Device target, optional output format or save path.
- **Outputs**: `Screenshot` object (image bytes/array, dimensions, capture timestamp).
- **Interactions**: Calls `ADB Interface` (`exec-out screencap -p`). Consumed by `UI Discovery` and `Logging & Diagnostics` (failure snapshots).
- **Phase Priority**: **Essential for initial SDK (MVP)**.

### 8.5 UI Discovery
- **Responsibility**: Locates interactive elements using two strategies:
  1. *UI Hierarchy Strategy*: Dumps and parses `uiautomator` XML for native views/overlays.
  2. *Visual Discovery Strategy*: Performs template/image matching on screenshots from `Screen Capture Manager` to locate game elements when no UI tree exists.
- **Inputs**: Query criteria (resource ID, text, content-desc, or reference template image + confidence threshold).
- **Outputs**: List of `UIElement` / `VisualMatch` objects with bounding boxes, center `(x, y)` coordinates, and match confidence.
- **Interactions**: Calls `ADB Interface` (for `uiautomator dump`) and `Screen Capture Manager` (for visual matching). Feeds coordinates to consumers / `Input Manager`.
- **Phase Priority**: **UI Hierarchy + Basic Visual Template Matching are Essential for MVP**; advanced CV (multi-scale, OCR) can be **introduced/expanded later**.

### 8.6 Input Manager
- **Responsibility**: Translates high-level input actions (tap, long press, swipe, keyevent, text) into ADB input commands, validating coordinates against current display bounds.
- **Inputs**: Coordinates `(x, y)` or `(x1, y1, x2, y2)`, duration, keycode, or text string.
- **Outputs**: Input execution status and timing.
- **Interactions**: Calls `ADB Interface` (`input ...`) and optionally queries `Device Manager` for display bounds.
- **Phase Priority**: **Essential for initial SDK (MVP)**.

### 8.7 Command Manager
- **Responsibility**: Provides a unified execution wrapper for SDK operations—enforcing timeouts, capturing execution duration, standardizing `CommandResult` objects, and coordinating optional retry policies for transient ADB errors.
- **Inputs**: Encapsulated operation/command, timeout/retry policy.
- **Outputs**: Standardized `CommandResult` (success flag, data payload, error code/message, duration_ms, timestamp).
- **Interactions**: Wraps calls from the Public API to core modules and records telemetry via `Logging & Diagnostics`.
- **Phase Priority**: **Essential for initial SDK (MVP)** (can start lightweight and expand with retry/artifact policies later).

### 8.8 Logging and Diagnostics
- **Responsibility**: Centralized structured logging, error hierarchy definitions, and optional diagnostic artifact capture (e.g., saving screenshot on failure).
- **Inputs**: Log events, exceptions, execution metadata, optional screenshot bytes.
- **Outputs**: Formatted console/file logs and diagnostic artifacts.
- **Interactions**: Observed by all components.
- **Phase Priority**: **Core logging & typed errors are Essential for MVP**; automated failure-bundle export can be **introduced later**.

---

## 9. Technology Evaluation

This evaluation is conducted independently for external Android automation (without carrying over assumptions from any prior Unity SDK).

### 9.1 Host-Side SDK Language

| Criterion | Python (3.10+) | Kotlin / Java (JVM) | TypeScript / Node.js |
| :--- | :--- | :--- | :--- |
| **Ecosystem for Visual/CV** | **Strongest** (`opencv-python`, `Pillow`, `numpy`, `scikit-image`) | Moderate (OpenCV Java bindings require native `.dll`/`.so` setup) | Weak/Moderate (`sharp`, `opencv4nodejs` native build issues) |
| **ADB Libraries** | Good (`adbutils`, `pure-python-adb`, or `subprocess` + `adb`) | Strong (`dadb`, `ddmlib`) | Moderate (`adbkit`) |
| **Adoption in Automation/QA** | Very high in test automation, QA, and scripting | High in Android-native engineering teams | Moderate (mostly web/Appium) |
| **Developer Ergonomics** | Concise APIs, rapid prototyping, easy CLI/script integration | Strong static typing, great IDE refactoring | Good async ergonomics, but weaker CV ecosystem |

**Evaluation**:
- **Python** excels for an external game automation SDK because **visual element discovery (OpenCV/Pillow)** is a first-class requirement for games without UI trees, and Python's image-processing ecosystem works out of the box across Windows/macOS/Linux.
- **Kotlin/Java** is a strong alternative if the consumer ecosystem is strictly JVM-based or if an on-device Android instrumentation component is heavily coupled to the host SDK, though native OpenCV distribution is heavier.

**[Proposed Design Decision]**: **Python 3.10+** is recommended for the host-side SDK, using `pyproject.toml` + `uv` (or `pip`/`venv`) for dependency management and `pytest` + `unittest.mock` for testing.

### 9.2 On-Device Android Helper (Kotlin/Java) — Needed Now?
- **Pure Host-Side ADB (No On-Device APK)**: Zero installation footprint on the device, zero maintenance of an Android Gradle build, works immediately on any device/emulator. Trade-off: `screencap` is ~300–1200ms and `input` is ~100–300ms per call.
- **On-Device Helper (`UiAutomator2` / custom instrumentation APK in Kotlin)**: Faster persistent socket for UI dumps and input injection, but requires building, signing, installing, and maintaining an auxiliary APK on the device.

**[Proposed Design Decision]**: Start with **Pure Host-Side ADB** for Phase 2 (MVP) to minimize complexity and keep the device footprint zero. Design `ADB Interface`, `Screen Capture Manager`, and `Input Manager` behind clean interfaces so an optional on-device helper (in Kotlin) can be plugged in later if latency requirements demand it.

### 9.3 ADB Integration Approach
- **Subprocess CLI (`adb` binary)**: Most compatible across Android SDK versions, supports `exec-out screencap -p` reliably, easy to debug, requires `adb` on `PATH` (or configured path).
- **Direct ADB Protocol Library (e.g., `adbutils` in Python)**: Communicates directly with ADB Server on port `5037`, avoids spawning a new `adb.exe` client process per call, cleaner stream handling.

**[Proposed Design Decision]**: Evaluate `adbutils` (with a thin fallback/abstraction in `ADB Interface`) so the rest of the SDK is decoupled from whether transport uses `adbutils` or `subprocess`.

### 9.4 Proposed Project Structure (For Phase 2 Reference — Not Created Yet)
- Standard `src/gamelifter/` package layout with `pyproject.toml`, `tests/unit/`, `tests/integration/`, and `docs/`.
- Dependencies: Minimal core (`adbutils` or stdlib `subprocess`, `Pillow`, `opencv-python-headless`, `numpy`) with optional extras if heavy features (e.g., OCR) are added later.

---

## 10. Initial Public API Proposal

The following is a **proposed conceptual public API** (illustrated in Pythonic style) for review. No code is implemented in Phase 1.

```python
# Conceptual Public API Proposal (Illustrative — Phase 1)

# 1. Device discovery & connection
devices = GameLifter.list_devices()  # -> list[DeviceSummary]
session = GameLifter.connect(serial="emulator-5554", timeout=10.0)

# 2. Device information & display metrics
info = session.device.get_info()       # -> CommandResult[DeviceInfo] (model, os_version, api_level)
display = session.device.get_display() # -> CommandResult[DisplayMetrics] (width, height, density, rotation)

# 3. Application discovery & game lifecycle
installed = session.apps.is_installed("com.example.game")  # -> CommandResult[bool]
launch_res = session.apps.launch("com.example.game")       # -> CommandResult[None]
fg_res = session.apps.get_foreground_package()             # -> CommandResult[str]
stop_res = session.apps.stop("com.example.game")           # -> CommandResult[None]

# 4. Screen capture
shot_res = session.screen.capture(save_path="frame.png")   # -> CommandResult[Screenshot]

# 5. UI discovery (UI hierarchy + visual matching)
ui_nodes = session.ui.find_by_text("Allow")                # -> CommandResult[list[UIElement]]
ui_tree = session.ui.dump_hierarchy()                      # -> CommandResult[str] (XML)
matches = session.ui.find_visual(
    template_path="play_button.png",
    threshold=0.85,
)                                                          # -> CommandResult[list[VisualMatch]]

# 6. Input execution
tap_res = session.input.tap(x=540, y=960)                  # -> CommandResult[None]
long_res = session.input.long_press(x=540, y=960, duration_ms=800)
swipe_res = session.input.swipe(x1=200, y1=800, x2=800, y2=800, duration_ms=300)
key_res = session.input.keyevent("KEYCODE_BACK")
text_res = session.input.text("player1")

# 7. Structured execution result shape
# result.success: bool
# result.data: T | None
# result.error: SDKError | None  (code, message, details)
# result.duration_ms: float
# result.timestamp: datetime
```

---

## 11. Testing Strategy

Because GameLifter SDK cannot modify external game APKs, validation must combine **mocked unit tests**, **controlled sample apps**, and **real unmodified external games** on an emulator/device.

| Test Layer | Environment | Purpose |
| :--- | :--- | :--- |
| **Unit Tests** | Host only (mocked `ADB Interface`) | Validate command building, `dumpsys`/`wm`/`uiautomator` XML parsing, coordinate bounds checks, visual template matching on static test images, `CommandResult` wrapping, and error handling. |
| **Sample Test App** | Android Emulator (AVD) | A minimal self-built Android app (not a target game, just a test fixture) containing **both** standard Android Views (buttons/text for `uiautomator`) and a `SurfaceView`/`Canvas` screen (to deterministically test visual discovery + tap/swipe). |
| **Publicly Available External Game** | Android Emulator / Physical Device | An unmodified open-source game (e.g., *2048* or *Shattered Pixel Dungeon* from F-Droid) to validate end-to-end launch, screenshot capture, visual matching, swipe/tap gameplay, and force-stop against a real external APK. |

### Success Criteria per Major Capability
- **Device Connection & Info**: Correctly lists active emulator/device, connects by serial, and returns accurate model, API level, resolution, and orientation; raises `DeviceNotFoundError` for invalid serials.
- **App Discovery & Lifecycle**: Accurately reports installed vs. uninstalled package; launches target game and confirms foreground package; force-stops cleanly.
- **Screenshot Capture**: Returns valid, non-empty PNG/image buffer matching current display dimensions and orientation within configured timeout.
- **UI Hierarchy Inspection**: Parses `uiautomator` XML accurately on native screens and returns empty/graceful results (without crashing) on opaque `SurfaceView` screens.
- **Visual Element Discovery**: Locates a known reference template on a screenshot within ±2 px of true center when present, and returns empty match list when absent or below threshold.
- **Input Operations**: `tap`, `swipe`, `long_press`, and `keyevent` visibly trigger expected UI/canvas state changes in the sample app and external test game.
- **Command Results & Diagnostics**: Every operation returns a populated `CommandResult` with accurate `duration_ms` and structured error codes on simulated ADB failures/timeouts.

---

## 12. Technical Limitations and Risks

1. **Opaque Game Rendering (`SurfaceView` / OpenGL / Vulkan)**: Most commercial games do not expose UI nodes to `uiautomator`. Consumers must rely on visual discovery or coordinate-based interaction for in-game menus.
2. **Screenshot & Input Latency**: Standard `adb exec-out screencap -p` (~300–1200 ms) and `adb shell input` (~100–300 ms) limit automation to turn-based, menu-driven, or moderate-tempo games; real-time action games requiring <50 ms reaction loops would need a future streaming/socket backend.
3. **`FLAG_SECURE` & Anti-Cheat**: Games or OS overlays with `FLAG_SECURE` produce black screenshots. Commercial games with anti-cheat/anti-tamper systems may detect ADB debugging enabled on the device and refuse to run.
4. **Device & OEM Fragmentation**: `dumpsys` output formats vary across Android versions (API 28–35+) and OEMs; screen notches/cutouts and aspect-ratio scaling can shift visual template coordinates.
5. **No Multi-Touch via `adb shell input`**: Standard ADB `input` cannot perform simultaneous multi-finger gestures (e.g., pinch-zoom or simultaneous joystick + action button).
6. **External Game Unpredictability**: External games have asynchronous loading screens, popups, and network dependencies that the SDK cannot hook internally.

---

## 13. Questions & Decisions to Finalize Before Phase 2

1. **[Open Question] Host Language Confirmation**: Confirm whether **Python 3.10+** is approved as the primary SDK language (recommended due to OpenCV/Pillow ecosystem), or if consumers require **Kotlin/Java** or another language.
2. **[Open Question] Minimum Supported Android Version**: What is the minimum target Android API level (e.g., API 26 / Android 8.0 or API 29 / Android 10.0)?
3. **[Open Question] Zero-Install Constraint**: Confirm whether the SDK must remain strictly **zero-install on the device** (pure ADB) for Phase 2, or if installing an auxiliary helper (e.g., `UiAutomator2` server) is acceptable later for performance.
4. **[Open Question] Visual Discovery Scope for MVP**: Should Phase 2 MVP include only exact/single-scale template matching, or also multi-scale template matching and/or OCR?
5. **[Open Question] Sync vs. Async Public API**: Do consumers expect a synchronous Python API (simpler for linear automation scripts) or an `asyncio` API?
6. **[Open Question] Target Operating Systems (Host)**: Must Phase 2 CI and local execution support Windows, Linux, and macOS equally?

