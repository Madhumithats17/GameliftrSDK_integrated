"""Screen capture and display observation via ADB."""

from __future__ import annotations

import re
import struct
from dataclasses import dataclass
from datetime import datetime, timezone
from enum import Enum
from pathlib import Path

from gamelifter.adb import AdbInterface
from gamelifter.device import DeviceManager
from gamelifter.exceptions import InvalidScreenshotError, ScreenCaptureError
from gamelifter.logging import get_logger

_logger = get_logger("screen")

_PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"
_PNG_IEND_CHUNK = b"\x00\x00\x00\x00IEND\xaeB`\x82"
_WM_SIZE_RE = re.compile(r"(\d+)\s*x\s*(\d+)")
_WM_DENSITY_RE = re.compile(r"(\d+)")
_ROTATION_RE = re.compile(r"(?:SurfaceOrientation|mCurrentRotation|rotation)\s*[:=]\s*(\d)")


class DisplayOrientation(str, Enum):
    """Logical screen orientation inferred from display rotation and dimensions."""

    PORTRAIT = "portrait"
    LANDSCAPE = "landscape"
    UNKNOWN = "unknown"


@dataclass(frozen=True)
class ScreenInfo:
    """Display dimensions, density, and rotation reported by Android WindowManager/Display."""

    serial: str
    width: int | None
    height: int | None
    density: int | None
    rotation: int | None
    orientation: DisplayOrientation


@dataclass(frozen=True)
class ScreenshotResult:
    """Validated screenshot capture metadata and host file location."""

    serial: str
    file_path: Path
    width: int
    height: int
    image_format: str
    file_size: int
    duration_ms: float
    timestamp: datetime


def validate_png_bytes(data: bytes) -> tuple[int, int, str]:
    """Validate raw PNG bytes using the PNG specification without external image libraries.

    Returns:
        Tuple of `(width, height, "PNG")`.

    Raises:
        InvalidScreenshotError: If data is empty, truncated, corrupted, or not PNG.
    """
    if not data:
        raise InvalidScreenshotError("Captured screenshot data is empty.")

    if len(data) < 24 or not data.startswith(_PNG_SIGNATURE):
        raise InvalidScreenshotError(
            "Unsupported or corrupted screenshot data: missing valid PNG signature."
        )

    ihdr_len = struct.unpack(">I", data[8:12])[0]
    ihdr_type = data[12:16]
    if ihdr_type != b"IHDR" or ihdr_len != 13:
        raise InvalidScreenshotError("Corrupted PNG screenshot: invalid IHDR header.")

    width, height = struct.unpack(">II", data[16:24])
    if width <= 0 or height <= 0:
        raise InvalidScreenshotError(
            f"Corrupted PNG screenshot: invalid dimensions {width}x{height}."
        )

    if not data.endswith(_PNG_IEND_CHUNK):
        raise InvalidScreenshotError("Corrupted or truncated PNG screenshot: missing IEND trailer.")

    return width, height, "PNG"


def validate_screenshot_file(file_path: Path) -> tuple[int, int, str, int]:
    """Verify a saved screenshot file exists, is non-empty, and decodes as valid PNG."""
    if not file_path.exists() or not file_path.is_file():
        raise InvalidScreenshotError(f"Screenshot file does not exist: '{file_path}'")

    file_size = file_path.stat().st_size
    if file_size <= 0:
        raise InvalidScreenshotError(f"Screenshot file is empty: '{file_path}'")

    data = file_path.read_bytes()
    width, height, image_format = validate_png_bytes(data)
    return width, height, image_format, file_size


def _parse_wm_size(output: str) -> tuple[int | None, int | None]:
    override: tuple[int, int] | None = None
    physical: tuple[int, int] | None = None
    for line in output.splitlines():
        match = _WM_SIZE_RE.search(line)
        if not match:
            continue
        dims = (int(match.group(1)), int(match.group(2)))
        if "Override size" in line:
            override = dims
        elif "Physical size" in line:
            physical = dims
        elif physical is None:
            physical = dims
    chosen = override or physical
    return chosen if chosen is not None else (None, None)


def _parse_wm_density(output: str) -> int | None:
    override: int | None = None
    physical: int | None = None
    for line in output.splitlines():
        match = _WM_DENSITY_RE.search(line)
        if not match:
            continue
        val = int(match.group(1))
        if "Override density" in line:
            override = val
        elif "Physical density" in line:
            physical = val
        elif physical is None:
            physical = val
    return override if override is not None else physical


def _infer_orientation(
    width: int | None, height: int | None, rotation: int | None
) -> DisplayOrientation:
    if rotation is None:
        if width is not None and height is not None:
            return DisplayOrientation.LANDSCAPE if width > height else DisplayOrientation.PORTRAIT
        return DisplayOrientation.UNKNOWN

    # Rotation 0/2 matches natural orientation; 1/3 rotates 90/270 degrees.
    natural_landscape = width is not None and height is not None and width > height
    if rotation in (0, 2):
        return DisplayOrientation.LANDSCAPE if natural_landscape else DisplayOrientation.PORTRAIT
    if rotation in (1, 3):
        return DisplayOrientation.PORTRAIT if natural_landscape else DisplayOrientation.LANDSCAPE
    return DisplayOrientation.UNKNOWN


class ScreenCaptureManager:
    """Captures device screenshots and retrieves display metadata via ADB."""

    def __init__(
        self,
        adb: AdbInterface,
        device_manager: DeviceManager,
        serial: str | None = None,
        output_dir: str | Path | None = None,
    ) -> None:
        self._adb = adb
        self._device_manager = device_manager
        self._default_serial = serial
        self._default_output_dir = Path(output_dir) if output_dir is not None else None

    def _resolve_ready_serial(self, serial: str | None) -> str:
        target = serial if serial is not None else self._default_serial
        if not target:
            raise ValueError("A device serial must be provided either at initialization or per call.")
        self._device_manager.ensure_device_ready(target)
        return target

    def _resolve_output_dir(self, output_dir: str | Path | None) -> Path:
        if output_dir is not None:
            return Path(output_dir)
        if self._default_output_dir is not None:
            return self._default_output_dir
        if self._adb.config.screenshot_dir is not None:
            return Path(self._adb.config.screenshot_dir)
        return Path("screenshots")

    def get_screen_info(self, *, serial: str | None = None) -> ScreenInfo:
        """Retrieve display resolution, density, rotation, and orientation."""
        target = self._resolve_ready_serial(serial)

        size_res = self._adb.shell(["wm", "size"], serial=target, check=False)
        width, height = _parse_wm_size(size_res.stdout) if size_res.returncode == 0 else (None, None)

        density_res = self._adb.shell(["wm", "density"], serial=target, check=False)
        density = _parse_wm_density(density_res.stdout) if density_res.returncode == 0 else None

        rotation: int | None = None
        for dump_cmd in (["dumpsys", "input"], ["dumpsys", "display"]):
            res = self._adb.shell(dump_cmd, serial=target, check=False)
            if res.returncode == 0:
                match = _ROTATION_RE.search(res.stdout)
                if match:
                    rotation = int(match.group(1))
                    break

        orientation = _infer_orientation(width, height, rotation)
        return ScreenInfo(
            serial=target,
            width=width,
            height=height,
            density=density,
            rotation=rotation,
            orientation=orientation,
        )

    def capture(
        self,
        *,
        filename: str | None = None,
        output_dir: str | Path | None = None,
        create_dirs: bool = True,
        serial: str | None = None,
    ) -> ScreenshotResult:
        """Capture the current display frame via `exec-out screencap -p`, save, and validate it."""
        target = self._resolve_ready_serial(serial)
        target_dir = self._resolve_output_dir(output_dir)

        if not target_dir.exists():
            if not create_dirs:
                raise ScreenCaptureError(f"Screenshot output directory does not exist: '{target_dir}'")
            try:
                target_dir.mkdir(parents=True, exist_ok=True)
            except OSError as exc:
                raise ScreenCaptureError(
                    f"Failed to create screenshot output directory '{target_dir}': {exc}"
                ) from exc

        timestamp = datetime.now(timezone.utc)
        if filename is not None:
            cleaned_name = filename.strip()
            if not cleaned_name:
                raise ScreenCaptureError("Screenshot filename cannot be empty.")
            resolved_name = cleaned_name
        else:
            safe_serial = re.sub(r"[^A-Za-z0-9._-]", "_", target)
            resolved_name = f"screenshot_{safe_serial}_{timestamp.strftime('%Y%m%d_%H%M%S_%f')}.png"

        file_path = target_dir / resolved_name

        # Stream PNG directly over exec-out to avoid leaving temporary files on the device.
        bin_result = self._adb.execute_binary(["exec-out", "screencap", "-p"], serial=target)
        validate_png_bytes(bin_result.stdout)

        try:
            file_path.write_bytes(bin_result.stdout)
        except OSError as exc:
            raise ScreenCaptureError(f"Failed to write screenshot to '{file_path}': {exc}") from exc

        width, height, image_format, file_size = validate_screenshot_file(file_path)

        _logger.info(
            "Captured %dx%d %s screenshot (%d bytes) from %s -> %s in %.1fms",
            width,
            height,
            image_format,
            file_size,
            target,
            file_path,
            bin_result.duration_ms,
        )

        return ScreenshotResult(
            serial=target,
            file_path=file_path,
            width=width,
            height=height,
            image_format=image_format,
            file_size=file_size,
            duration_ms=bin_result.duration_ms,
            timestamp=timestamp,
        )

