"""Unit tests for DeviceManager."""

from unittest.mock import MagicMock

import pytest

from gamelifter.adb import AdbCommandResult, AdbInterface
from gamelifter.device import DeviceManager, DeviceState
from gamelifter.exceptions import DeviceConnectionError, DeviceNotFoundError


def _make_result(stdout: str, args: tuple[str, ...] = ("adb", "devices", "-l")) -> AdbCommandResult:
    return AdbCommandResult(args=args, returncode=0, stdout=stdout, stderr="", duration_ms=5.0)


def test_list_devices_parses_emulator_and_physical_states() -> None:
    adb = MagicMock(spec=AdbInterface)
    adb.execute.return_value = _make_result(
        "List of devices attached\n"
        "* daemon started successfully\n"
        "emulator-5554          device product:sdk_gphone64_x86_64 model:sdk_gphone64_x86_64 device:emu64xa transport_id:1\n"
        "R58M123456A            unauthorized usb:1-1 transport_id:2\n"
        "192.168.1.40:5555      offline transport_id:3\n\n"
    )

    manager = DeviceManager(adb)
    devices = manager.list_devices()

    assert len(devices) == 3

    assert devices[0].serial == "emulator-5554"
    assert devices[0].state == DeviceState.DEVICE
    assert devices[0].is_emulator is True
    assert devices[0].model == "sdk_gphone64_x86_64"
    assert devices[0].transport_id == "1"

    assert devices[1].serial == "R58M123456A"
    assert devices[1].state == DeviceState.UNAUTHORIZED
    assert devices[1].is_emulator is False

    assert devices[2].serial == "192.168.1.40:5555"
    assert devices[2].state == DeviceState.OFFLINE


def test_get_device_state_returns_disconnected_when_missing() -> None:
    adb = MagicMock(spec=AdbInterface)
    adb.execute.return_value = _make_result("List of devices attached\n\n")

    manager = DeviceManager(adb)
    assert manager.get_device_state("emulator-5554") == DeviceState.DISCONNECTED


def test_ensure_device_ready_raises_for_unauthorized() -> None:
    adb = MagicMock(spec=AdbInterface)
    adb.execute.return_value = _make_result(
        "List of devices attached\nR58M123456A\tunauthorized\n"
    )

    manager = DeviceManager(adb)
    with pytest.raises(DeviceConnectionError) as exc_info:
        manager.ensure_device_ready("R58M123456A")

    assert exc_info.value.state == "unauthorized"
    assert "USB debugging" in str(exc_info.value)


def test_ensure_device_ready_raises_for_missing_device() -> None:
    adb = MagicMock(spec=AdbInterface)
    adb.execute.return_value = _make_result("List of devices attached\n")

    manager = DeviceManager(adb)
    with pytest.raises(DeviceNotFoundError):
        manager.ensure_device_ready("missing-serial")


def test_get_device_info_returns_parsed_properties() -> None:
    adb = MagicMock(spec=AdbInterface)
    adb.execute.return_value = _make_result(
        "List of devices attached\nemulator-5554\tdevice model:Pixel_7 transport_id:1\n"
    )

    prop_values = {
        "ro.product.model": "Pixel 7",
        "ro.product.manufacturer": "Google",
        "ro.build.version.release": "14",
        "ro.build.version.sdk": "34",
        "ro.product.cpu.abi": "x86_64",
    }

    def fake_shell(command_args: list[str], *, serial: str, timeout=None, check=True):
        prop_name = command_args[1]
        return _make_result(prop_values[prop_name] + "\n")

    adb.shell.side_effect = fake_shell

    manager = DeviceManager(adb)
    info = manager.get_device_info("emulator-5554")

    assert info.serial == "emulator-5554"
    assert info.state == DeviceState.DEVICE
    assert info.is_emulator is True
    assert info.model == "Pixel 7"
    assert info.manufacturer == "Google"
    assert info.android_version == "14"
    assert info.api_level == 34
    assert info.abi == "x86_64"


def test_device_manager_forward_and_remove_port() -> None:
    adb = MagicMock(spec=AdbInterface)
    adb.execute.return_value = _make_result(
        "List of devices attached\nRZCY70CLH0B\tdevice model:SM_M366B transport_id:3\n"
    )
    adb.forward_port.return_value = 8342

    manager = DeviceManager(adb)
    port = manager.forward_port("RZCY70CLH0B", 8342)
    assert port == 8342
    adb.forward_port.assert_called_once_with(
        8342,
        8342,
        serial="RZCY70CLH0B",
        no_rebind=False,
        timeout=None,
    )

    manager.remove_port_forward("RZCY70CLH0B", 8342)
    adb.remove_port_forward.assert_called_once_with(
        8342,
        serial="RZCY70CLH0B",
        timeout=None,
    )


def test_device_manager_forward_port_requires_ready_device() -> None:
    adb = MagicMock(spec=AdbInterface)
    adb.execute.return_value = _make_result("List of devices attached\n")

    manager = DeviceManager(adb)
    with pytest.raises(DeviceNotFoundError):
        manager.forward_port("RZCY70CLH0B", 8342)
    adb.forward_port.assert_not_called()

