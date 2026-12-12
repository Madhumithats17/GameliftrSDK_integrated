"""Android UI interaction primitives (tap, element tap, swipe, key events) via ADB."""

from __future__ import annotations

from dataclasses import dataclass
from enum import Enum

from gamelifter.adb import AdbInterface
from gamelifter.device import DeviceManager
from gamelifter.exceptions import (
    InteractionError,
    InvalidCoordinatesError,
    InvalidElementError,
    UnsupportedKeyError,
)
from gamelifter.logging import get_logger
from gamelifter.screen import DisplayOrientation, ScreenCaptureManager
from gamelifter.ui import UIElement

_logger = get_logger("interactions")


class InteractionAction(str, Enum):
    """Type of UI interaction executed on the target device."""

    TAP = "tap"
    TAP_ELEMENT = "tap_element"
    SWIPE = "swipe"
    KEY_EVENT = "key_event"


class AndroidKey(str, Enum):
    """Supported Android key events mapped to `adb shell input keyevent` codes."""

    BACK = "KEYCODE_BACK"
    HOME = "KEYCODE_HOME"
    ENTER = "KEYCODE_ENTER"
    DPAD_UP = "KEYCODE_DPAD_UP"
    DPAD_DOWN = "KEYCODE_DPAD_DOWN"
    DPAD_LEFT = "KEYCODE_DPAD_LEFT"
    DPAD_RIGHT = "KEYCODE_DPAD_RIGHT"


_KEY_ALIASES: dict[str, AndroidKey] = {
    **{k.name: k for k in AndroidKey},
    **{k.value: k for k in AndroidKey},
}


@dataclass(frozen=True)
class InteractionResult:
    """Structured result for a UI interaction command."""

    action: InteractionAction
    serial: str
    success: bool
    duration_ms: float
    x: int | None = None
    y: int | None = None
    end_x: int | None = None
    end_y: int | None = None
    swipe_duration_ms: int | None = None
    key: str | None = None
    error: str | None = None


def _resolve_key(key: AndroidKey | str) -> AndroidKey:
    if isinstance(key, AndroidKey):
        return key
    if isinstance(key, str):
        normalized = key.strip().upper()
        if normalized in _KEY_ALIASES:
            return _KEY_ALIASES[normalized]
    supported = ", ".join(k.name for k in AndroidKey)
    raise UnsupportedKeyError(
        f"Unsupported key '{key}'. Supported keys: {supported}."
    )


class UIInteractionManager:
    """Executes validated touch and key input actions via ADB."""

    def __init__(
        self,
        adb: AdbInterface,
        device_manager: DeviceManager,
        screen_manager: ScreenCaptureManager | None = None,
        serial: str | None = None,
    ) -> None:
        self._adb = adb
        self._device_manager = device_manager
        self._screen_manager = screen_manager or ScreenCaptureManager(
            adb=adb,
            device_manager=device_manager,
            serial=serial,
        )
        self._default_serial = serial

    def _resolve_ready_serial(self, serial: str | None) -> str:
        target = serial if serial is not None else self._default_serial
        if not target:
            raise ValueError("A device serial must be provided either at initialization or per call.")
        self._device_manager.ensure_device_ready(target)
        return target

    def _get_active_screen_bounds(self, serial: str) -> tuple[int, int] | None:
        info = self._screen_manager.get_screen_info(serial=serial)
        if info.width is None or info.height is None:
            return None
        if info.orientation == DisplayOrientation.LANDSCAPE and info.width < info.height:
            return (info.height, info.width)
        if info.orientation == DisplayOrientation.PORTRAIT and info.width > info.height:
            return (info.height, info.width)
        return (info.width, info.height)

    @staticmethod
    def _validate_point(
        x: int,
        y: int,
        bounds: tuple[int, int] | None,
        *,
        label: str = "Coordinates",
    ) -> None:
        if isinstance(x, bool) or isinstance(y, bool) or not isinstance(x, int) or not isinstance(y, int):
            raise InvalidCoordinatesError(f"{label} must be integers, got ({x!r}, {y!r}).")
        if x < 0 or y < 0:
            raise InvalidCoordinatesError(f"{label} cannot be negative: ({x}, {y}).")
        if bounds is not None:
            max_w, max_h = bounds
            if x >= max_w or y >= max_h:
                raise InvalidCoordinatesError(
                    f"{label} ({x}, {y}) outside active screen bounds {max_w}x{max_h}."
                )

    def tap(
        self,
        x: int,
        y: int,
        *,
        serial: str | None = None,
    ) -> InteractionResult:
        """Tap screen pixel coordinates `(x, y)` after validating device and screen bounds."""
        target = self._resolve_ready_serial(serial)
        bounds = self._get_active_screen_bounds(target)
        self._validate_point(x, y, bounds)

        res = self._adb.shell(["input", "tap", str(x), str(y)], serial=target)
        _logger.info("Tapped (%d, %d) on %s in %.1fms", x, y, target, res.duration_ms)
        return InteractionResult(
            action=InteractionAction.TAP,
            serial=target,
            success=True,
            duration_ms=res.duration_ms,
            x=x,
            y=y,
        )

    def tap_element(
        self,
        element: UIElement,
        *,
        require_clickable: bool = True,
        serial: str | None = None,
    ) -> InteractionResult:
        """Tap the center of a `UIElement` after validating its bounds and interactability."""
        if element.bounds is None:
            raise InvalidElementError("Cannot tap UI element: bounds are missing.")
        if element.bounds.width <= 0 or element.bounds.height <= 0:
            raise InvalidElementError(
                f"Cannot tap UI element: invalid bounds {element.bounds}."
            )
        if element.enabled is False:
            raise InvalidElementError("Cannot tap UI element: element is disabled (enabled=False).")
        if element.visible_to_user is False:
            raise InvalidElementError(
                "Cannot tap UI element: element is not visible to user (visible_to_user=False)."
            )
        if require_clickable and element.clickable is not True:
            raise InvalidElementError(
                f"Cannot tap UI element: clickable={element.clickable!r} "
                "(pass require_clickable=False to tap its bounds anyway)."
            )

        cx, cy = element.bounds.center
        tap_res = self.tap(cx, cy, serial=serial)
        return InteractionResult(
            action=InteractionAction.TAP_ELEMENT,
            serial=tap_res.serial,
            success=tap_res.success,
            duration_ms=tap_res.duration_ms,
            x=tap_res.x,
            y=tap_res.y,
        )

    def swipe(
        self,
        start_x: int,
        start_y: int,
        end_x: int,
        end_y: int,
        duration_ms: int = 500,
        *,
        serial: str | None = None,
    ) -> InteractionResult:
        """Perform a swipe gesture from `(start_x, start_y)` to `(end_x, end_y)`."""
        if isinstance(duration_ms, bool) or not isinstance(duration_ms, int) or duration_ms <= 0:
            raise InteractionError(f"Swipe duration_ms must be a positive integer, got {duration_ms!r}.")

        target = self._resolve_ready_serial(serial)
        bounds = self._get_active_screen_bounds(target)
        self._validate_point(start_x, start_y, bounds, label="Start coordinates")
        self._validate_point(end_x, end_y, bounds, label="End coordinates")

        res = self._adb.shell(
            [
                "input",
                "swipe",
                str(start_x),
                str(start_y),
                str(end_x),
                str(end_y),
                str(duration_ms),
            ],
            serial=target,
        )
        _logger.info(
            "Swiped (%d, %d) -> (%d, %d) over %dms on %s in %.1fms",
            start_x,
            start_y,
            end_x,
            end_y,
            duration_ms,
            target,
            res.duration_ms,
        )
        return InteractionResult(
            action=InteractionAction.SWIPE,
            serial=target,
            success=True,
            duration_ms=res.duration_ms,
            x=start_x,
            y=start_y,
            end_x=end_x,
            end_y=end_y,
            swipe_duration_ms=duration_ms,
        )

    def press_key(
        self,
        key: AndroidKey | str,
        *,
        serial: str | None = None,
    ) -> InteractionResult:
        """Send a validated Android key event via `adb shell input keyevent`."""
        resolved = _resolve_key(key)
        target = self._resolve_ready_serial(serial)

        res = self._adb.shell(["input", "keyevent", resolved.value], serial=target)
        _logger.info("Pressed key %s on %s in %.1fms", resolved.value, target, res.duration_ms)
        return InteractionResult(
            action=InteractionAction.KEY_EVENT,
            serial=target,
            success=True,
            duration_ms=res.duration_ms,
            key=resolved.value,
        )

