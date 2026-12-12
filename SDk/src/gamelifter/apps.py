"""Android application discovery and lifecycle management via ADB."""

from __future__ import annotations

import re
from dataclasses import dataclass
from enum import Enum

from gamelifter.adb import AdbInterface
from gamelifter.device import DeviceManager
from gamelifter.exceptions import (
    ApplicationLaunchError,
    InvalidPackageNameError,
    PackageNotFoundError,
)
from gamelifter.logging import get_logger

_logger = get_logger("apps")

# Android application IDs consist of dot-separated Java-style identifiers (at least two segments).
_PACKAGE_NAME_RE = re.compile(r"^[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)+$")
_SYSTEM_PATH_PREFIXES = ("/system/", "/system_ext/", "/product/", "/vendor/", "/apex/")


class PackageFilter(str, Enum):
    """Filter options for listing installed Android packages."""

    ALL = "all"
    USER = "user"
    SYSTEM = "system"


class ApplicationState(str, Enum):
    """Observed lifecycle state of an Android application."""

    RUNNING = "running"
    STOPPED = "stopped"
    UNAVAILABLE = "unavailable"


@dataclass(frozen=True)
class ApplicationInfo:
    """Metadata for an installed Android application.

    `package_name` is the primary identifier. `app_name` may be `None` when
    pure-ADB inspection does not expose a localized label.
    """

    package_name: str
    apk_path: str | None = None
    is_system: bool | None = None
    app_name: str | None = None


@dataclass(frozen=True)
class ApplicationStatus:
    """Runtime status of an Android application on a device/emulator."""

    package_name: str
    state: ApplicationState
    pid: int | None = None
    is_foreground: bool = False
    current_activity: str | None = None


@dataclass(frozen=True)
class LaunchResult:
    """Structured result of launching an Android application."""

    package_name: str
    activity: str
    launched: bool
    duration_ms: float
    stdout: str = ""


@dataclass(frozen=True)
class StopResult:
    """Structured result of force-stopping an Android application."""

    package_name: str
    stopped: bool
    duration_ms: float


def validate_package_name(package_name: str) -> str:
    """Validate and normalize an Android package name."""
    if not isinstance(package_name, str):
        raise InvalidPackageNameError(str(package_name))
    cleaned = package_name.strip()
    if not _PACKAGE_NAME_RE.match(cleaned):
        raise InvalidPackageNameError(package_name)
    return cleaned


def _infer_is_system(apk_path: str | None) -> bool | None:
    if not apk_path:
        return None
    return apk_path.startswith(_SYSTEM_PATH_PREFIXES)


def _extract_foreground_component(dumpsys_output: str, package_name: str) -> str | None:
    """Extract `<package>/<activity>` from dumpsys window/activity focus lines."""
    pattern = re.compile(rf"\b({re.escape(package_name)}/[A-Za-z0-9_.$]+)")
    for raw_line in dumpsys_output.splitlines():
        if any(
            marker in raw_line
            for marker in ("mCurrentFocus", "mFocusedApp", "topResumedActivity", "mResumedActivity")
        ):
            match = pattern.search(raw_line)
            if match:
                return match.group(1)
    return None


class ApplicationManager:
    """Discovers installed Android applications and manages their lifecycle via ADB."""

    def __init__(
        self,
        adb: AdbInterface,
        device_manager: DeviceManager,
        serial: str | None = None,
    ) -> None:
        self._adb = adb
        self._device_manager = device_manager
        self._default_serial = serial

    def _resolve_ready_serial(self, serial: str | None) -> str:
        target = serial if serial is not None else self._default_serial
        if not target:
            raise ValueError("A device serial must be provided either at initialization or per call.")
        self._device_manager.ensure_device_ready(target)
        return target

    def list_installed(
        self,
        *,
        filter_by: PackageFilter = PackageFilter.ALL,
        serial: str | None = None,
    ) -> list[ApplicationInfo]:
        """List installed packages on the target device, optionally filtered by user/system."""
        target = self._resolve_ready_serial(serial)
        cmd = ["pm", "list", "packages", "-f"]
        if filter_by == PackageFilter.USER:
            cmd.append("-3")
        elif filter_by == PackageFilter.SYSTEM:
            cmd.append("-s")

        result = self._adb.shell(cmd, serial=target)
        apps: list[ApplicationInfo] = []

        for raw_line in result.stdout.splitlines():
            line = raw_line.strip()
            if not line.startswith("package:"):
                continue
            payload = line[len("package:") :]
            if "=" not in payload:
                continue
            apk_path, pkg_name = payload.rsplit("=", 1)
            pkg_name = pkg_name.strip()
            apk_path = apk_path.strip() or None
            if not pkg_name:
                continue

            if filter_by == PackageFilter.USER:
                is_system: bool | None = False
            elif filter_by == PackageFilter.SYSTEM:
                is_system = True
            else:
                is_system = _infer_is_system(apk_path)

            apps.append(
                ApplicationInfo(
                    package_name=pkg_name,
                    apk_path=apk_path,
                    is_system=is_system,
                )
            )

        _logger.info("Listed %d package(s) on %s (filter=%s)", len(apps), target, filter_by.value)
        return apps

    def get_application(
        self,
        package_name: str,
        *,
        serial: str | None = None,
    ) -> ApplicationInfo:
        """Retrieve metadata for a specific installed package.

        Raises:
            InvalidPackageNameError: If `package_name` is invalid.
            PackageNotFoundError: If the package is not installed on the device.
        """
        pkg = validate_package_name(package_name)
        target = self._resolve_ready_serial(serial)

        apk_path = self._get_apk_path(pkg, target)
        if apk_path is None:
            raise PackageNotFoundError(pkg, target)

        return ApplicationInfo(
            package_name=pkg,
            apk_path=apk_path,
            is_system=_infer_is_system(apk_path),
        )

    def resolve_launch_activity(
        self,
        package_name: str,
        *,
        serial: str | None = None,
    ) -> str:
        """Resolve the main launcher activity component (`pkg/activity`) for `package_name`.

        Raises:
            ApplicationLaunchError: If no launchable activity is found.
        """
        pkg = validate_package_name(package_name)
        target = self._resolve_ready_serial(serial)

        result = self._adb.shell(
            [
                "cmd",
                "package",
                "resolve-activity",
                "--brief",
                "-a",
                "android.intent.action.MAIN",
                "-c",
                "android.intent.category.LAUNCHER",
                pkg,
            ],
            serial=target,
            check=False,
        )

        lines = [line.strip() for line in result.stdout.splitlines() if line.strip()]
        for line in reversed(lines):
            if line.startswith(f"{pkg}/"):
                return line

        raise ApplicationLaunchError(
            pkg,
            "No launchable MAIN/LAUNCHER activity found for this package.",
        )

    def launch(
        self,
        package_name: str,
        *,
        activity: str | None = None,
        wait: bool = True,
        serial: str | None = None,
    ) -> LaunchResult:
        """Launch an installed application by package name.

        Verifies package existence, resolves a launchable activity (unless
        explicitly provided), and invokes `am start`.
        """
        pkg = validate_package_name(package_name)
        target = self._resolve_ready_serial(serial)

        # Ensure the package is installed before attempting resolution/launch.
        self.get_application(pkg, serial=target)

        if activity is not None:
            cleaned_activity = activity.strip()
            if not cleaned_activity:
                raise ApplicationLaunchError(pkg, "Explicit activity name cannot be empty.")
            component = (
                cleaned_activity
                if cleaned_activity.startswith(f"{pkg}/")
                else f"{pkg}/{cleaned_activity}"
            )
        else:
            component = self.resolve_launch_activity(pkg, serial=target)

        cmd = ["am", "start"]
        if wait:
            cmd.append("-W")
        cmd.extend(["-n", component])

        result = self._adb.shell(cmd, serial=target, check=False)
        combined_output = f"{result.stdout}\n{result.stderr}".strip()
        if result.returncode != 0 or "Error:" in combined_output or "Exception" in combined_output:
            raise ApplicationLaunchError(pkg, combined_output or f"am start exited with {result.returncode}")

        _logger.info("Launched %s (%s) on %s in %.1fms", pkg, component, target, result.duration_ms)
        return LaunchResult(
            package_name=pkg,
            activity=component,
            launched=True,
            duration_ms=result.duration_ms,
            stdout=result.stdout.strip(),
        )

    def get_status(
        self,
        package_name: str,
        *,
        serial: str | None = None,
    ) -> ApplicationStatus:
        """Check whether an application is unavailable, stopped, or running."""
        pkg = validate_package_name(package_name)
        target = self._resolve_ready_serial(serial)

        if self._get_apk_path(pkg, target) is None:
            return ApplicationStatus(
                package_name=pkg,
                state=ApplicationState.UNAVAILABLE,
            )

        pid_result = self._adb.shell(["pidof", pkg], serial=target, check=False)
        pid: int | None = None
        if pid_result.returncode == 0 and pid_result.stdout.strip():
            first_token = pid_result.stdout.strip().split()[0]
            if first_token.isdigit():
                pid = int(first_token)

        if pid is None:
            return ApplicationStatus(
                package_name=pkg,
                state=ApplicationState.STOPPED,
                pid=None,
                is_foreground=False,
                current_activity=None,
            )

        fg_activity: str | None = None
        win_result = self._adb.shell(["dumpsys", "window", "displays"], serial=target, check=False)
        if win_result.returncode == 0:
            fg_activity = _extract_foreground_component(win_result.stdout, pkg)

        if fg_activity is None:
            act_result = self._adb.shell(["dumpsys", "activity", "activities"], serial=target, check=False)
            if act_result.returncode == 0:
                fg_activity = _extract_foreground_component(act_result.stdout, pkg)

        return ApplicationStatus(
            package_name=pkg,
            state=ApplicationState.RUNNING,
            pid=pid,
            is_foreground=fg_activity is not None,
            current_activity=fg_activity,
        )

    def stop(
        self,
        package_name: str,
        *,
        serial: str | None = None,
    ) -> StopResult:
        """Force-stop an installed application by package name."""
        pkg = validate_package_name(package_name)
        target = self._resolve_ready_serial(serial)

        # Verify package exists so typos do not silently succeed.
        self.get_application(pkg, serial=target)

        result = self._adb.shell(["am", "force-stop", pkg], serial=target)
        _logger.info("Stopped %s on %s in %.1fms", pkg, target, result.duration_ms)
        return StopResult(
            package_name=pkg,
            stopped=True,
            duration_ms=result.duration_ms,
        )

    def _get_apk_path(self, package_name: str, serial: str) -> str | None:
        result = self._adb.shell(["pm", "path", package_name], serial=serial, check=False)
        if result.returncode != 0:
            return None
        for raw_line in result.stdout.splitlines():
            line = raw_line.strip()
            if line.startswith("package:"):
                path = line[len("package:") :].strip()
                if path:
                    return path
        return None

