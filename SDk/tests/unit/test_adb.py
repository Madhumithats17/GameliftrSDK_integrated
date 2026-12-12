"""Unit tests for AdbInterface."""

import subprocess
from pathlib import Path
from unittest.mock import MagicMock, patch

import pytest

from gamelifter.adb import AdbInterface
from gamelifter.config import SDKConfig
from gamelifter.exceptions import AdbCommandError, AdbNotFoundError, AdbTimeoutError


def test_resolve_adb_from_path() -> None:
    adb = AdbInterface(SDKConfig())
    with patch("gamelifter.adb.shutil.which", return_value="C:/Android/adb.exe"):
        assert adb.resolve_adb_path() == "C:/Android/adb.exe"


def test_resolve_adb_missing_raises() -> None:
    adb = AdbInterface(SDKConfig())
    with patch("gamelifter.adb.shutil.which", return_value=None):
        with pytest.raises(AdbNotFoundError):
            adb.resolve_adb_path()


def test_resolve_configured_adb_file(tmp_path: Path) -> None:
    fake_adb = tmp_path / "adb.exe"
    fake_adb.write_text("", encoding="utf-8")
    adb = AdbInterface(SDKConfig(adb_path=str(fake_adb)))
    assert adb.resolve_adb_path() == str(fake_adb)


def test_resolve_invalid_configured_adb_raises() -> None:
    adb = AdbInterface(SDKConfig(adb_path="/nonexistent/adb"))
    with patch("gamelifter.adb.shutil.which", return_value=None):
        with pytest.raises(AdbNotFoundError):
            adb.resolve_adb_path()


def test_execute_success_uses_safe_subprocess() -> None:
    adb = AdbInterface(SDKConfig(command_timeout=10.0))
    completed = subprocess.CompletedProcess(
        args=["adb", "-s", "emulator-5554", "get-state"],
        returncode=0,
        stdout="device\n",
        stderr="",
    )

    with (
        patch("gamelifter.adb.shutil.which", return_value="adb"),
        patch("gamelifter.adb.subprocess.run", return_value=completed) as mock_run,
    ):
        result = adb.execute(["get-state"], serial="emulator-5554")

    assert result.returncode == 0
    assert result.stdout == "device\n"
    assert result.duration_ms >= 0.0
    mock_run.assert_called_once()
    call_kwargs = mock_run.call_args.kwargs
    assert call_kwargs["shell"] is False
    assert call_kwargs["timeout"] == 10.0
    assert mock_run.call_args.args[0] == ["adb", "-s", "emulator-5554", "get-state"]


def test_execute_failure_raises_adb_command_error() -> None:
    adb = AdbInterface(SDKConfig())
    completed = subprocess.CompletedProcess(
        args=["adb", "devices"],
        returncode=1,
        stdout="",
        stderr="error: protocol fault",
    )

    with (
        patch("gamelifter.adb.shutil.which", return_value="adb"),
        patch("gamelifter.adb.subprocess.run", return_value=completed),
    ):
        with pytest.raises(AdbCommandError) as exc_info:
            adb.execute(["devices"])

    assert exc_info.value.returncode == 1
    assert "protocol fault" in str(exc_info.value)


def test_execute_failure_with_check_false_returns_result() -> None:
    adb = AdbInterface(SDKConfig())
    completed = subprocess.CompletedProcess(
        args=["adb", "devices"],
        returncode=1,
        stdout="",
        stderr="some warning",
    )

    with (
        patch("gamelifter.adb.shutil.which", return_value="adb"),
        patch("gamelifter.adb.subprocess.run", return_value=completed),
    ):
        result = adb.execute(["devices"], check=False)

    assert result.returncode == 1
    assert result.stderr == "some warning"


def test_execute_timeout_raises_adb_timeout_error() -> None:
    adb = AdbInterface(SDKConfig(command_timeout=2.5))

    with (
        patch("gamelifter.adb.shutil.which", return_value="adb"),
        patch(
            "gamelifter.adb.subprocess.run",
            side_effect=subprocess.TimeoutExpired(cmd=["adb", "devices"], timeout=2.5),
        ),
    ):
        with pytest.raises(AdbTimeoutError) as exc_info:
            adb.execute(["devices"])

    assert exc_info.value.timeout == 2.5


def test_shell_delegates_to_execute() -> None:
    adb = AdbInterface(SDKConfig())
    mock_exec = MagicMock()
    adb.execute = mock_exec  # type: ignore[method-assign]

    adb.shell(["getprop", "ro.product.model"], serial="emulator-5554")
    mock_exec.assert_called_once_with(
        ["shell", "getprop", "ro.product.model"],
        serial="emulator-5554",
        timeout=None,
        check=True,
    )


def test_forward_port_executes_adb_forward_with_serial() -> None:
    adb = AdbInterface(SDKConfig())
    completed = subprocess.CompletedProcess(
        args=["adb", "-s", "RZCY70CLH0B", "forward", "tcp:8342", "tcp:8342"],
        returncode=0,
        stdout="8342\n",
        stderr="",
    )

    with (
        patch("gamelifter.adb.shutil.which", return_value="adb"),
        patch("gamelifter.adb.subprocess.run", return_value=completed) as mock_run,
    ):
        forwarded = adb.forward_port(8342, 8342, serial="RZCY70CLH0B")

    assert forwarded == 8342
    assert mock_run.call_args.args[0] == [
        "adb",
        "-s",
        "RZCY70CLH0B",
        "forward",
        "tcp:8342",
        "tcp:8342",
    ]


def test_forward_port_with_no_rebind_and_distinct_ports() -> None:
    adb = AdbInterface(SDKConfig())
    completed = subprocess.CompletedProcess(
        args=["adb", "-s", "emulator-5554", "forward", "--no-rebind", "tcp:23443", "tcp:8342"],
        returncode=0,
        stdout="",
        stderr="",
    )

    with (
        patch("gamelifter.adb.shutil.which", return_value="adb"),
        patch("gamelifter.adb.subprocess.run", return_value=completed) as mock_run,
    ):
        forwarded = adb.forward_port(23443, 8342, serial="emulator-5554", no_rebind=True)

    assert forwarded == 23443
    assert mock_run.call_args.args[0] == [
        "adb",
        "-s",
        "emulator-5554",
        "forward",
        "--no-rebind",
        "tcp:23443",
        "tcp:8342",
    ]


def test_remove_port_forward_executes_adb_forward_remove() -> None:
    adb = AdbInterface(SDKConfig())
    completed = subprocess.CompletedProcess(
        args=["adb", "-s", "RZCY70CLH0B", "forward", "--remove", "tcp:8342"],
        returncode=0,
        stdout="",
        stderr="",
    )

    with (
        patch("gamelifter.adb.shutil.which", return_value="adb"),
        patch("gamelifter.adb.subprocess.run", return_value=completed) as mock_run,
    ):
        adb.remove_port_forward(8342, serial="RZCY70CLH0B")

    assert mock_run.call_args.args[0] == [
        "adb",
        "-s",
        "RZCY70CLH0B",
        "forward",
        "--remove",
        "tcp:8342",
    ]


@pytest.mark.parametrize("bad_port", [0, -1, 65536, True, "8342"])
def test_forward_and_remove_reject_invalid_ports(bad_port: object) -> None:
    adb = AdbInterface(SDKConfig())
    with pytest.raises(ValueError):
        adb.forward_port(bad_port, 8342, serial="RZCY70CLH0B")  # type: ignore[arg-type]
    with pytest.raises(ValueError):
        adb.forward_port(8342, bad_port, serial="RZCY70CLH0B")  # type: ignore[arg-type]
    with pytest.raises(ValueError):
        adb.remove_port_forward(bad_port, serial="RZCY70CLH0B")  # type: ignore[arg-type]


def test_forward_port_propagates_adb_command_error() -> None:
    adb = AdbInterface(SDKConfig())
    completed = subprocess.CompletedProcess(
        args=["adb", "-s", "RZCY70CLH0B", "forward", "tcp:8342", "tcp:8342"],
        returncode=1,
        stdout="",
        stderr="error: cannot bind listener",
    )

    with (
        patch("gamelifter.adb.shutil.which", return_value="adb"),
        patch("gamelifter.adb.subprocess.run", return_value=completed),
    ):
        with pytest.raises(AdbCommandError) as exc_info:
            adb.forward_port(8342, 8342, serial="RZCY70CLH0B")

    assert "cannot bind listener" in str(exc_info.value)


def test_remove_port_forward_propagates_adb_command_error() -> None:
    adb = AdbInterface(SDKConfig())
    completed = subprocess.CompletedProcess(
        args=["adb", "-s", "RZCY70CLH0B", "forward", "--remove", "tcp:8342"],
        returncode=1,
        stdout="",
        stderr="error: listener 'tcp:8342' not found",
    )

    with (
        patch("gamelifter.adb.shutil.which", return_value="adb"),
        patch("gamelifter.adb.subprocess.run", return_value=completed),
    ):
        with pytest.raises(AdbCommandError) as exc_info:
            adb.remove_port_forward(8342, serial="RZCY70CLH0B")

    assert "not found" in str(exc_info.value)

