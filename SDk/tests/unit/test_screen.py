"""Unit tests for ScreenCaptureManager and PNG validation."""

import struct
from pathlib import Path
from unittest.mock import MagicMock

import pytest

from gamelifter.adb import AdbBinaryResult, AdbCommandResult, AdbInterface
from gamelifter.config import SDKConfig
from gamelifter.device import DeviceManager, DeviceState, DeviceSummary
from gamelifter.exceptions import (
    AdbCommandError,
    AdbTimeoutError,
    DeviceNotFoundError,
    InvalidScreenshotError,
    ScreenCaptureError,
)
from gamelifter.screen import (
    DisplayOrientation,
    ScreenCaptureManager,
    validate_png_bytes,
    validate_screenshot_file,
)


def _build_minimal_png(width: int = 1080, height: int = 2400) -> bytes:
    """Construct a minimal valid PNG byte stream (signature + IHDR + IEND)."""
    signature = b"\x89PNG\r\n\x1a\n"
    ihdr_data = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    ihdr_chunk = struct.pack(">I", 13) + b"IHDR" + ihdr_data + b"\x00\x00\x00\x00"
    iend_chunk = b"\x00\x00\x00\x00IEND\xaeB`\x82"
    return signature + ihdr_chunk + iend_chunk


def _bin_res(data: bytes, returncode: int = 0) -> AdbBinaryResult:
    return AdbBinaryResult(
        args=("adb", "-s", "emulator-5554", "exec-out", "screencap", "-p"),
        returncode=returncode,
        stdout=data,
        stderr="",
        duration_ms=250.0,
    )


def _cmd_res(stdout: str, returncode: int = 0) -> AdbCommandResult:
    return AdbCommandResult(
        args=("adb", "shell"),
        returncode=returncode,
        stdout=stdout,
        stderr="",
        duration_ms=10.0,
    )


def _make_manager(
    tmp_path: Path, serial: str = "emulator-5554"
) -> tuple[ScreenCaptureManager, MagicMock, MagicMock]:
    adb = MagicMock(spec=AdbInterface)
    adb.config = SDKConfig()
    dm = MagicMock(spec=DeviceManager)
    dm.ensure_device_ready.return_value = DeviceSummary(
        serial=serial,
        state=DeviceState.DEVICE,
        is_emulator=True,
    )
    manager = ScreenCaptureManager(adb=adb, device_manager=dm, serial=serial, output_dir=tmp_path)
    return manager, adb, dm


def test_capture_success_saves_and_validates_png(tmp_path: Path) -> None:
    manager, adb, dm = _make_manager(tmp_path)
    png_bytes = _build_minimal_png(1080, 2400)
    adb.execute_binary.return_value = _bin_res(png_bytes)

    result = manager.capture(filename="test_frame.png")

    dm.ensure_device_ready.assert_called_once_with("emulator-5554")
    adb.execute_binary.assert_called_once_with(["exec-out", "screencap", "-p"], serial="emulator-5554")
    assert result.serial == "emulator-5554"
    assert result.file_path == tmp_path / "test_frame.png"
    assert result.file_path.is_file()
    assert result.width == 1080
    assert result.height == 2400
    assert result.image_format == "PNG"
    assert result.file_size == len(png_bytes)
    assert result.duration_ms == 250.0


def test_capture_auto_creates_output_dir_and_filename(tmp_path: Path) -> None:
    nested_dir = tmp_path / "nested" / "shots"
    manager, adb, _ = _make_manager(nested_dir)
    adb.execute_binary.return_value = _bin_res(_build_minimal_png(720, 1280))

    result = manager.capture()

    assert nested_dir.is_dir()
    assert result.file_path.parent == nested_dir
    assert result.file_path.name.startswith("screenshot_emulator-5554_")
    assert result.file_path.suffix == ".png"


def test_capture_missing_output_dir_with_create_dirs_false_raises(tmp_path: Path) -> None:
    missing_dir = tmp_path / "does_not_exist"
    manager, _, _ = _make_manager(missing_dir)

    with pytest.raises(ScreenCaptureError, match="does not exist"):
        manager.capture(create_dirs=False)


def test_capture_empty_bytes_raises_invalid_screenshot(tmp_path: Path) -> None:
    manager, adb, _ = _make_manager(tmp_path)
    adb.execute_binary.return_value = _bin_res(b"")

    with pytest.raises(InvalidScreenshotError, match="empty"):
        manager.capture()


@pytest.mark.parametrize(
    "bad_bytes",
    [
        b"not a png image",
        b"\x89PNG\r\n\x1a\n" + b"\x00" * 20,  # missing IHDR / IEND
        _build_minimal_png(100, 100)[:-4],  # truncated IEND
    ],
)
def test_validate_png_bytes_rejects_corrupted_or_unsupported(bad_bytes: bytes) -> None:
    with pytest.raises(InvalidScreenshotError):
        validate_png_bytes(bad_bytes)


def test_validate_screenshot_file_missing_or_empty(tmp_path: Path) -> None:
    missing = tmp_path / "missing.png"
    with pytest.raises(InvalidScreenshotError, match="does not exist"):
        validate_screenshot_file(missing)

    empty = tmp_path / "empty.png"
    empty.write_bytes(b"")
    with pytest.raises(InvalidScreenshotError, match="empty"):
        validate_screenshot_file(empty)


def test_capture_device_selection_override_and_missing_device(tmp_path: Path) -> None:
    manager, adb, dm = _make_manager(tmp_path, serial="emulator-5554")
    adb.execute_binary.return_value = _bin_res(_build_minimal_png(1080, 2400))

    result = manager.capture(serial="device-999")
    dm.ensure_device_ready.assert_called_with("device-999")
    assert result.serial == "device-999"

    dm.ensure_device_ready.side_effect = DeviceNotFoundError("unknown-serial")
    with pytest.raises(DeviceNotFoundError):
        manager.capture(serial="unknown-serial")


def test_capture_adb_failure_and_timeout_propagate(tmp_path: Path) -> None:
    manager, adb, _ = _make_manager(tmp_path)

    adb.execute_binary.side_effect = AdbCommandError(("adb", "exec-out"), 1, "device offline")
    with pytest.raises(AdbCommandError):
        manager.capture()

    adb.execute_binary.side_effect = AdbTimeoutError(("adb", "exec-out"), 15.0)
    with pytest.raises(AdbTimeoutError):
        manager.capture()


def test_get_screen_info_parses_size_density_and_orientation(tmp_path: Path) -> None:
    manager, adb, _ = _make_manager(tmp_path)
    adb.shell.side_effect = [
        _cmd_res("Physical size: 1080x2400\n"),
        _cmd_res("Physical density: 420\n"),
        _cmd_res("  SurfaceOrientation: 1\n"),
    ]

    info = manager.get_screen_info()

    assert info.serial == "emulator-5554"
    assert info.width == 1080
    assert info.height == 2400
    assert info.density == 420
    assert info.rotation == 1
    assert info.orientation == DisplayOrientation.LANDSCAPE

