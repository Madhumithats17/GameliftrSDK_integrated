"""Custom exception hierarchy for GameLifter SDK."""

from __future__ import annotations


class GameLifterError(Exception):
    """Base exception for all GameLifter SDK errors."""


class ConfigurationError(GameLifterError):
    """Raised when SDK configuration is invalid."""


class AdbNotFoundError(GameLifterError):
    """Raised when the ADB executable cannot be located or is invalid."""


class AdbTimeoutError(GameLifterError):
    """Raised when an ADB command exceeds the configured timeout."""

    def __init__(self, args: tuple[str, ...], timeout: float) -> None:
        self.args_tuple = args
        self.timeout = timeout
        cmd = " ".join(args)
        super().__init__(f"ADB command timed out after {timeout:.2f}s: {cmd}")


class AdbCommandError(GameLifterError):
    """Raised when an ADB command exits with a non-zero status code."""

    def __init__(self, args: tuple[str, ...], returncode: int, stderr: str) -> None:
        self.args_tuple = args
        self.returncode = returncode
        self.stderr = stderr.strip()
        cmd = " ".join(args)
        detail = f": {self.stderr}" if self.stderr else ""
        super().__init__(f"ADB command failed (exit={returncode}): {cmd}{detail}")


class DeviceNotFoundError(GameLifterError):
    """Raised when a requested Android device or emulator serial is not found."""

    def __init__(self, serial: str) -> None:
        self.serial = serial
        super().__init__(f"Android device or emulator not found: '{serial}'")


class DeviceConnectionError(GameLifterError):
    """Raised when a target device is present but not ready (offline/unauthorized/disconnected)."""

    def __init__(self, serial: str, state: str, guidance: str | None = None) -> None:
        self.serial = serial
        self.state = state
        msg = f"Device '{serial}' is not ready (state={state})."
        if guidance:
            msg = f"{msg} {guidance}"
        super().__init__(msg)


class InvalidPackageNameError(GameLifterError):
    """Raised when an Android package name is empty or syntactically invalid."""

    def __init__(self, package_name: str) -> None:
        self.package_name = package_name
        super().__init__(f"Invalid Android package name: '{package_name}'")


class PackageNotFoundError(GameLifterError):
    """Raised when a requested Android package is not installed on the target device."""

    def __init__(self, package_name: str, serial: str) -> None:
        self.package_name = package_name
        self.serial = serial
        super().__init__(f"Package '{package_name}' is not installed on device '{serial}'")


class ApplicationLaunchError(GameLifterError):
    """Raised when an installed application cannot be launched."""

    def __init__(self, package_name: str, reason: str) -> None:
        self.package_name = package_name
        self.reason = reason
        super().__init__(f"Failed to launch package '{package_name}': {reason}")


class ScreenCaptureError(GameLifterError):
    """Raised when capturing or saving a device screenshot fails."""


class InvalidScreenshotError(ScreenCaptureError):
    """Raised when a captured screenshot is missing, empty, corrupted, or unsupported."""


class UIHierarchyError(GameLifterError):
    """Raised when dumping or retrieving the Android UI hierarchy fails."""


class UIHierarchyParseError(UIHierarchyError):
    """Raised when the retrieved UI hierarchy XML or element attributes are malformed."""


class InteractionError(GameLifterError):
    """Base exception for UI interaction errors."""


class InvalidCoordinatesError(InteractionError):
    """Raised when tap or swipe coordinates are invalid or outside screen bounds."""


class InvalidElementError(InteractionError):
    """Raised when a UI element cannot safely be interacted with."""


class UnsupportedKeyError(InteractionError):
    """Raised when an unsupported Android key event is requested."""


class UnityConnectionError(GameLifterError):
    """Raised when connecting to or communicating with the Unity SDK WebSocket fails."""


class UnityAuthenticationError(GameLifterError):
    """Raised when authentication with the Unity SDK fails or is rejected."""


class UnityProtocolError(GameLifterError):
    """Raised when a Unity SDK message violates Protocol 1.0 structure or types."""


class UnityCommandError(GameLifterError):
    """Raised when the Unity SDK returns `ok: false` for a command."""

    def __init__(
        self,
        error_code: str,
        *,
        method: str | None = None,
        request_id: str | None = None,
    ) -> None:
        self.error_code = error_code
        self.method = method
        self.request_id = request_id
        prefix = f"Unity command '{method}' failed" if method else "Unity command failed"
        super().__init__(f"{prefix}: {error_code}")


class UnityTimeoutError(GameLifterError):
    """Raised when a Unity SDK operation exceeds the configured timeout."""

    def __init__(self, operation: str, timeout: float) -> None:
        self.operation = operation
        self.timeout = timeout
        super().__init__(f"Unity SDK operation '{operation}' timed out after {timeout:.2f}s.")

