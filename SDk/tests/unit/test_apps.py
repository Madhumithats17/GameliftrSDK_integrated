"""Unit tests for ApplicationManager."""

from unittest.mock import MagicMock

import pytest

from gamelifter.adb import AdbCommandResult, AdbInterface
from gamelifter.apps import (
    ApplicationManager,
    ApplicationState,
    PackageFilter,
)
from gamelifter.device import DeviceManager, DeviceState, DeviceSummary
from gamelifter.exceptions import (
    AdbCommandError,
    AdbTimeoutError,
    ApplicationLaunchError,
    InvalidPackageNameError,
    PackageNotFoundError,
)


def _res(stdout: str = "", stderr: str = "", returncode: int = 0) -> AdbCommandResult:
    return AdbCommandResult(
        args=("adb", "shell"),
        returncode=returncode,
        stdout=stdout,
        stderr=stderr,
        duration_ms=12.5,
    )


def _make_manager(serial: str = "emulator-5554") -> tuple[ApplicationManager, MagicMock, MagicMock]:
    adb = MagicMock(spec=AdbInterface)
    dm = MagicMock(spec=DeviceManager)
    dm.ensure_device_ready.return_value = DeviceSummary(
        serial=serial,
        state=DeviceState.DEVICE,
        is_emulator=True,
    )
    return ApplicationManager(adb=adb, device_manager=dm, serial=serial), adb, dm


def test_list_installed_all_parses_paths_and_system_flag() -> None:
    manager, adb, dm = _make_manager()
    adb.shell.return_value = _res(
        "package:/system/app/Settings/Settings.apk=com.android.settings\n"
        "package:/data/app/~~abc==/com.example.game-xyz==/base.apk=com.example.game\n"
    )

    apps = manager.list_installed()

    dm.ensure_device_ready.assert_called_once_with("emulator-5554")
    adb.shell.assert_called_once_with(["pm", "list", "packages", "-f"], serial="emulator-5554")
    assert len(apps) == 2
    assert apps[0].package_name == "com.android.settings"
    assert apps[0].is_system is True
    assert apps[1].package_name == "com.example.game"
    assert apps[1].apk_path == "/data/app/~~abc==/com.example.game-xyz==/base.apk"
    assert apps[1].is_system is False


@pytest.mark.parametrize(
    ("pkg_filter", "expected_flag", "expected_is_system"),
    [
        (PackageFilter.USER, "-3", False),
        (PackageFilter.SYSTEM, "-s", True),
    ],
)
def test_list_installed_with_filter(
    pkg_filter: PackageFilter, expected_flag: str, expected_is_system: bool
) -> None:
    manager, adb, _ = _make_manager()
    adb.shell.return_value = _res("package:/data/app/base.apk=com.example.app\n")

    apps = manager.list_installed(filter_by=pkg_filter)

    adb.shell.assert_called_once_with(
        ["pm", "list", "packages", "-f", expected_flag],
        serial="emulator-5554",
    )
    assert len(apps) == 1
    assert apps[0].is_system is expected_is_system


def test_get_application_returns_info() -> None:
    manager, adb, _ = _make_manager()
    adb.shell.return_value = _res("package:/data/app/com.example.game/base.apk\n")

    info = manager.get_application("com.example.game")

    assert info.package_name == "com.example.game"
    assert info.apk_path == "/data/app/com.example.game/base.apk"
    assert info.is_system is False


def test_get_application_missing_raises_package_not_found() -> None:
    manager, adb, _ = _make_manager()
    adb.shell.return_value = _res(stdout="", returncode=1)

    with pytest.raises(PackageNotFoundError):
        manager.get_application("com.missing.game")


@pytest.mark.parametrize("bad_pkg", ["", "   ", "not_a_package", "com.example;rm -rf /", "123.invalid"])
def test_invalid_package_name_raises(bad_pkg: str) -> None:
    manager, _, _ = _make_manager()

    with pytest.raises(InvalidPackageNameError):
        manager.get_application(bad_pkg)

    with pytest.raises(InvalidPackageNameError):
        manager.launch(bad_pkg)

    with pytest.raises(InvalidPackageNameError):
        manager.get_status(bad_pkg)

    with pytest.raises(InvalidPackageNameError):
        manager.stop(bad_pkg)


def test_launch_resolves_activity_and_starts_app() -> None:
    manager, adb, _ = _make_manager()
    adb.shell.side_effect = [
        _res("package:/data/app/com.example.game/base.apk\n"),
        _res("priority=0 preferredOrder=0 match=0x108000\ncom.example.game/.MainActivity\n"),
        _res("Starting: Intent { cmp=com.example.game/.MainActivity }\nStatus: ok\n"),
    ]

    result = manager.launch("com.example.game")

    assert result.launched is True
    assert result.package_name == "com.example.game"
    assert result.activity == "com.example.game/.MainActivity"
    assert adb.shell.call_args_list[2].args[0] == [
        "am",
        "start",
        "-W",
        "-n",
        "com.example.game/.MainActivity",
    ]


def test_launch_missing_launchable_activity_raises() -> None:
    manager, adb, _ = _make_manager()
    adb.shell.side_effect = [
        _res("package:/system/framework/framework-res.apk\n"),
        _res("No activity found\n", returncode=0),
    ]

    with pytest.raises(ApplicationLaunchError) as exc_info:
        manager.launch("com.example.serviceonly")

    assert "No launchable" in str(exc_info.value)


def test_launch_am_start_error_raises() -> None:
    manager, adb, _ = _make_manager()
    adb.shell.side_effect = [
        _res("package:/data/app/com.example.game/base.apk\n"),
        _res("com.example.game/.MainActivity\n"),
        _res("Error: Activity class {com.example.game/.MainActivity} does not exist.\n", returncode=0),
    ]

    with pytest.raises(ApplicationLaunchError):
        manager.launch("com.example.game")


def test_get_status_running_foreground() -> None:
    manager, adb, _ = _make_manager()
    adb.shell.side_effect = [
        _res("package:/data/app/com.example.game/base.apk\n"),
        _res("4321\n"),
        _res("  mCurrentFocus=Window{abc u0 com.example.game/.MainActivity}\n"),
    ]

    status = manager.get_status("com.example.game")

    assert status.state == ApplicationState.RUNNING
    assert status.pid == 4321
    assert status.is_foreground is True
    assert status.current_activity == "com.example.game/.MainActivity"


def test_get_status_stopped() -> None:
    manager, adb, _ = _make_manager()
    adb.shell.side_effect = [
        _res("package:/data/app/com.example.game/base.apk\n"),
        _res("", returncode=1),
    ]

    status = manager.get_status("com.example.game")

    assert status.state == ApplicationState.STOPPED
    assert status.pid is None
    assert status.is_foreground is False


def test_get_status_unavailable() -> None:
    manager, adb, _ = _make_manager()
    adb.shell.return_value = _res("", returncode=1)

    status = manager.get_status("com.missing.game")

    assert status.state == ApplicationState.UNAVAILABLE
    assert status.pid is None


def test_stop_force_stops_installed_package() -> None:
    manager, adb, _ = _make_manager()
    adb.shell.side_effect = [
        _res("package:/data/app/com.example.game/base.apk\n"),
        _res(""),
    ]

    result = manager.stop("com.example.game")

    assert result.stopped is True
    assert result.package_name == "com.example.game"
    adb.shell.assert_any_call(["am", "force-stop", "com.example.game"], serial="emulator-5554")


def test_stop_missing_package_raises() -> None:
    manager, adb, _ = _make_manager()
    adb.shell.return_value = _res("", returncode=1)

    with pytest.raises(PackageNotFoundError):
        manager.stop("com.missing.game")


def test_adb_failure_and_timeout_propagate() -> None:
    manager, adb, _ = _make_manager()

    adb.shell.side_effect = AdbCommandError(("adb", "shell", "pm"), 1, "device offline")
    with pytest.raises(AdbCommandError):
        manager.list_installed()

    adb.shell.side_effect = AdbTimeoutError(("adb", "shell", "pm"), 15.0)
    with pytest.raises(AdbTimeoutError):
        manager.list_installed()

