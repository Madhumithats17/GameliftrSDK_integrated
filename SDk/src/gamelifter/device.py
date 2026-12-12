"""Android device and emulator discovery and metadata retrieval."""

from __future__ import annotations

from dataclasses import dataclass
from enum import Enum

from gamelifter.adb import AdbInterface
from gamelifter.exceptions import DeviceConnectionError, DeviceNotFoundError
from gamelifter.logging import get_logger

_logger = get_logger("device")


class DeviceState(str, Enum):
    """Connection states reported by ADB or inferred when a device is missing."""

    DEVICE = "device"
    OFFLINE = "offline"
    UNAUTHORIZED = "unauthorized"
    DISCONNECTED = "disconnected"
    UNKNOWN = "unknown"


@dataclass(frozen=True)
class DeviceSummary:
    """Summary of a device or emulator returned by `adb devices -l`."""

    serial: str
    state: DeviceState
    is_emulator: bool
    model: str | None = None
    product: str | None = None
    device: str | None = None
    transport_id: str | None = None


@dataclass(frozen=True)
class DeviceInfo:
    """Basic device metadata retrieved from Android system properties."""

    serial: str
    state: DeviceState
    is_emulator: bool
    model: str | None
    manufacturer: str | None
    android_version: str | None
    api_level: int | None
    abi: str | None


def _parse_state(raw_state: str) -> DeviceState:
    normalized = raw_state.strip().lower()
    for state in DeviceState:
        if state.value == normalized:
            return state
    return DeviceState.UNKNOWN


def _state_guidance(state: DeviceState) -> str:
    if state == DeviceState.UNAUTHORIZED:
        return "Accept the USB debugging authorization prompt on the device."
    if state == DeviceState.OFFLINE:
        return "Device is offline; reconnect USB/emulator or restart ADB server."
    if state == DeviceState.DISCONNECTED:
        return "Device is disconnected; verify USB/TCP connection or emulator status."
    return "Verify device debugging connection."


class DeviceManager:
    """Discovers connected Android devices/emulators and retrieves basic info."""

    def __init__(self, adb: AdbInterface) -> None:
        self._adb = adb

    def list_devices(self) -> list[DeviceSummary]:
        """List all devices and emulators currently visible to ADB."""
        result = self._adb.execute(["devices", "-l"])
        devices: list[DeviceSummary] = []

        for raw_line in result.stdout.splitlines():
            line = raw_line.strip()
            if not line:
                continue
            if line.startswith("List of devices attached") or line.startswith("*"):
                continue

            parts = line.split()
            if len(parts) < 2:
                _logger.debug("Skipping unrecognized adb devices line: %s", line)
                continue

            serial = parts[0]
            state = _parse_state(parts[1])
            metadata: dict[str, str] = {}
            for token in parts[2:]:
                if ":" in token:
                    key, value = token.split(":", 1)
                    metadata[key] = value

            devices.append(
                DeviceSummary(
                    serial=serial,
                    state=state,
                    is_emulator=serial.startswith("emulator-"),
                    model=metadata.get("model"),
                    product=metadata.get("product"),
                    device=metadata.get("device"),
                    transport_id=metadata.get("transport_id"),
                )
            )

        _logger.info("Discovered %d Android device(s)/emulator(s)", len(devices))
        return devices

    def get_device_state(self, serial: str) -> DeviceState:
        """Return the current connection state for `serial`, or `DISCONNECTED` if absent."""
        for dev in self.list_devices():
            if dev.serial == serial:
                return dev.state
        return DeviceState.DISCONNECTED

    def ensure_device_ready(self, serial: str) -> DeviceSummary:
        """Verify that `serial` is visible and in the `device` (ready) state.

        Raises:
            DeviceNotFoundError: If no device with `serial` is listed by ADB.
            DeviceConnectionError: If the device is offline, unauthorized, or not ready.
        """
        for dev in self.list_devices():
            if dev.serial == serial:
                if dev.state != DeviceState.DEVICE:
                    raise DeviceConnectionError(
                        serial=serial,
                        state=dev.state.value,
                        guidance=_state_guidance(dev.state),
                    )
                return dev
        raise DeviceNotFoundError(serial)

    def get_device_info(self, serial: str) -> DeviceInfo:
        """Retrieve basic hardware/OS metadata for a ready device or emulator."""
        summary = self.ensure_device_ready(serial)

        model = self._getprop(serial, "ro.product.model") or summary.model
        manufacturer = self._getprop(serial, "ro.product.manufacturer")
        android_version = self._getprop(serial, "ro.build.version.release")
        raw_api = self._getprop(serial, "ro.build.version.sdk")
        abi = self._getprop(serial, "ro.product.cpu.abi")

        api_level: int | None = None
        if raw_api is not None and raw_api.isdigit():
            api_level = int(raw_api)

        return DeviceInfo(
            serial=summary.serial,
            state=summary.state,
            is_emulator=summary.is_emulator,
            model=model,
            manufacturer=manufacturer,
            android_version=android_version,
            api_level=api_level,
            abi=abi,
        )

    def _getprop(self, serial: str, prop: str) -> str | None:
        result = self._adb.shell(["getprop", prop], serial=serial)
        value = result.stdout.strip()
        return value if value else None

    def forward_port(
        self,
        serial: str,
        local_port: int,
        remote_port: int | None = None,
        *,
        no_rebind: bool = False,
        timeout: float | None = None,
    ) -> int:
        """Verify `serial` is ready and forward `local_port` to `remote_port`."""
        self.ensure_device_ready(serial)
        target_remote = local_port if remote_port is None else remote_port
        return self._adb.forward_port(
            local_port,
            target_remote,
            serial=serial,
            no_rebind=no_rebind,
            timeout=timeout,
        )

    def remove_port_forward(
        self,
        serial: str,
        local_port: int,
        *,
        timeout: float | None = None,
    ) -> None:
        """Verify `serial` is ready and remove the `local_port` forward."""
        self.ensure_device_ready(serial)
        self._adb.remove_port_forward(local_port, serial=serial, timeout=timeout)

