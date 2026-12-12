"""Unit tests for UIInteractionManager."""

from unittest.mock import MagicMock

import pytest

from gamelifter.adb import AdbCommandResult, AdbInterface
from gamelifter.device import DeviceManager, DeviceState, DeviceSummary
from gamelifter.exceptions import (
    AdbCommandError,
    AdbTimeoutError,
    DeviceNotFoundError,
    InteractionError,
    InvalidCoordinatesError,
    InvalidElementError,
    UnsupportedKeyError,
)
from gamelifter.interactions import (
    AndroidKey,
    InteractionAction,
    UIInteractionManager,
)
from gamelifter.screen import DisplayOrientation, ScreenCaptureManager, ScreenInfo
from gamelifter.ui import ElementBounds, UIElement


def _cmd_res(stdout: str = "", returncode: int = 0) -> AdbCommandResult:
    return AdbCommandResult(
        args=("adb", "shell", "input"),
        returncode=returncode,
        stdout=stdout,
        stderr="",
        duration_ms=85.0,
    )


def _make_element(
    *,
    bounds: ElementBounds | None = ElementBounds(100, 200, 300, 400),
    clickable: bool | None = True,
    enabled: bool | None = True,
    visible_to_user: bool | None = True,
) -> UIElement:
    return UIElement(
        index=0,
        text="OK",
        content_desc=None,
        resource_id="android:id/button1",
        class_name="android.widget.Button",
        package="com.example.app",
        bounds=bounds,
        clickable=clickable,
        enabled=enabled,
        focusable=True,
        focused=False,
        scrollable=False,
        checkable=False,
        checked=False,
        selected=False,
        visible_to_user=visible_to_user,
        children=(),
    )


def _make_manager(
    serial: str = "emulator-5554",
    orientation: DisplayOrientation = DisplayOrientation.PORTRAIT,
) -> tuple[UIInteractionManager, MagicMock, MagicMock, MagicMock]:
    adb = MagicMock(spec=AdbInterface)
    dm = MagicMock(spec=DeviceManager)
    dm.ensure_device_ready.return_value = DeviceSummary(
        serial=serial,
        state=DeviceState.DEVICE,
        is_emulator=True,
    )
    screen = MagicMock(spec=ScreenCaptureManager)
    screen.get_screen_info.return_value = ScreenInfo(
        serial=serial,
        width=1080,
        height=2400,
        density=420,
        rotation=0 if orientation == DisplayOrientation.PORTRAIT else 1,
        orientation=orientation,
    )
    manager = UIInteractionManager(
        adb=adb,
        device_manager=dm,
        screen_manager=screen,
        serial=serial,
    )
    return manager, adb, dm, screen


def test_tap_success_returns_structured_result() -> None:
    manager, adb, dm, _ = _make_manager()
    adb.shell.return_value = _cmd_res()

    res = manager.tap(540, 1200)

    dm.ensure_device_ready.assert_called_once_with("emulator-5554")
    adb.shell.assert_called_once_with(["input", "tap", "540", "1200"], serial="emulator-5554")
    assert res.action == InteractionAction.TAP
    assert res.serial == "emulator-5554"
    assert res.success is True
    assert res.x == 540
    assert res.y == 1200
    assert res.duration_ms == 85.0
    assert res.error is None


@pytest.mark.parametrize(
    ("x", "y"),
    [
        (-1, 100),
        (100, -5),
        (1080, 100),
        (100, 2400),
        (True, 100),
        (10.5, 100),
    ],
)
def test_tap_invalid_or_out_of_bounds_coordinates_raises(x: int | float | bool, y: int) -> None:
    manager, adb, _, _ = _make_manager()

    with pytest.raises(InvalidCoordinatesError):
        manager.tap(x, y)  # type: ignore[arg-type]

    adb.shell.assert_not_called()


def test_tap_respects_landscape_screen_bounds() -> None:
    manager, adb, _, _ = _make_manager(orientation=DisplayOrientation.LANDSCAPE)
    adb.shell.return_value = _cmd_res()

    # In landscape, active width is 2400 and height is 1080
    res = manager.tap(2000, 500)
    assert res.success is True

    with pytest.raises(InvalidCoordinatesError):
        manager.tap(500, 1100)


def test_tap_element_uses_center_coordinates() -> None:
    manager, adb, _, _ = _make_manager()
    adb.shell.return_value = _cmd_res()
    el = _make_element(bounds=ElementBounds(100, 200, 300, 400))

    res = manager.tap_element(el)

    assert res.action == InteractionAction.TAP_ELEMENT
    assert res.x == 200
    assert res.y == 300
    adb.shell.assert_called_once_with(["input", "tap", "200", "300"], serial="emulator-5554")


def test_tap_element_rejects_missing_invalid_or_non_interactable_elements() -> None:
    manager, adb, _, _ = _make_manager()

    with pytest.raises(InvalidElementError, match="missing"):
        manager.tap_element(_make_element(bounds=None))

    with pytest.raises(InvalidElementError, match="invalid bounds"):
        manager.tap_element(_make_element(bounds=ElementBounds(100, 100, 100, 200)))

    with pytest.raises(InvalidElementError, match="disabled"):
        manager.tap_element(_make_element(enabled=False))

    with pytest.raises(InvalidElementError, match="not visible"):
        manager.tap_element(_make_element(visible_to_user=False))

    with pytest.raises(InvalidElementError, match="clickable"):
        manager.tap_element(_make_element(clickable=False))

    adb.shell.assert_not_called()


def test_tap_element_allows_non_clickable_when_explicitly_requested() -> None:
    manager, adb, _, _ = _make_manager()
    adb.shell.return_value = _cmd_res()
    el = _make_element(clickable=False)

    res = manager.tap_element(el, require_clickable=False)
    assert res.success is True
    assert (res.x, res.y) == (200, 300)


def test_swipe_success_and_invalid_inputs() -> None:
    manager, adb, _, _ = _make_manager()
    adb.shell.return_value = _cmd_res()

    res = manager.swipe(500, 1800, 500, 600, duration_ms=400)
    assert res.action == InteractionAction.SWIPE
    assert (res.x, res.y, res.end_x, res.end_y) == (500, 1800, 500, 600)
    assert res.swipe_duration_ms == 400
    adb.shell.assert_called_once_with(
        ["input", "swipe", "500", "1800", "500", "600", "400"],
        serial="emulator-5554",
    )

    with pytest.raises(InteractionError, match="duration_ms"):
        manager.swipe(100, 100, 200, 200, duration_ms=0)

    with pytest.raises(InvalidCoordinatesError, match="End coordinates"):
        manager.swipe(100, 100, 5000, 200, duration_ms=300)


@pytest.mark.parametrize(
    ("key_input", "expected_keycode"),
    [
        (AndroidKey.BACK, "KEYCODE_BACK"),
        ("back", "KEYCODE_BACK"),
        ("KEYCODE_HOME", "KEYCODE_HOME"),
        ("ENTER", "KEYCODE_ENTER"),
    ],
)
def test_press_key_supported_keys(key_input: AndroidKey | str, expected_keycode: str) -> None:
    manager, adb, _, _ = _make_manager()
    adb.shell.return_value = _cmd_res()

    res = manager.press_key(key_input)
    assert res.action == InteractionAction.KEY_EVENT
    assert res.key == expected_keycode
    adb.shell.assert_called_once_with(
        ["input", "keyevent", expected_keycode],
        serial="emulator-5554",
    )


@pytest.mark.parametrize("bad_key", ["VOLUME_UP", "KEYCODE_POWER", "BACK; rm -rf /", ""])
def test_press_key_unsupported_raises(bad_key: str) -> None:
    manager, adb, _, _ = _make_manager()

    with pytest.raises(UnsupportedKeyError):
        manager.press_key(bad_key)

    adb.shell.assert_not_called()


def test_device_selection_and_adb_errors_propagate() -> None:
    manager, adb, dm, _ = _make_manager(serial="emulator-5554")

    dm.ensure_device_ready.side_effect = DeviceNotFoundError("missing-dev")
    with pytest.raises(DeviceNotFoundError):
        manager.tap(100, 100, serial="missing-dev")

    dm.ensure_device_ready.side_effect = None
    adb.shell.side_effect = AdbCommandError(("adb", "shell"), 1, "input failed")
    with pytest.raises(AdbCommandError):
        manager.tap(100, 100)

    adb.shell.side_effect = AdbTimeoutError(("adb", "shell"), 15.0)
    with pytest.raises(AdbTimeoutError):
        manager.press_key(AndroidKey.BACK)

