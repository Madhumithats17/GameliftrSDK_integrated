"""Reusable ADB transport interface for GameLifter SDK."""

from __future__ import annotations

import shutil
import subprocess
import time
from dataclasses import dataclass
from pathlib import Path
from typing import Sequence

from gamelifter.config import SDKConfig
from gamelifter.exceptions import AdbCommandError, AdbNotFoundError, AdbTimeoutError
from gamelifter.logging import configure_logging, get_logger

_logger = get_logger("adb")


@dataclass(frozen=True)
class AdbCommandResult:
    """Structured result from an ADB subprocess invocation."""

    args: tuple[str, ...]
    returncode: int
    stdout: str
    stderr: str
    duration_ms: float


@dataclass(frozen=True)
class AdbBinaryResult:
    """Structured result from a binary ADB subprocess invocation (e.g. exec-out)."""

    args: tuple[str, ...]
    returncode: int
    stdout: bytes
    stderr: str
    duration_ms: float


class AdbInterface:
    """Safe, reusable wrapper around the Android Debug Bridge (ADB) CLI.

    All subprocess calls use `shell=False` with explicit argument lists to
    prevent shell injection and ensure consistent behavior on Windows/POSIX.
    """

    def __init__(self, config: SDKConfig | None = None) -> None:
        self._config = config or SDKConfig()
        configure_logging(self._config.resolved_log_level())
        self._resolved_adb_path: str | None = None

    @property
    def config(self) -> SDKConfig:
        """Return the active SDK configuration."""
        return self._config

    def resolve_adb_path(self) -> str:
        """Locate and validate the ADB executable path.

        Returns:
            Validated path to the `adb` executable.

        Raises:
            AdbNotFoundError: If `adb` cannot be found or the configured path is invalid.
        """
        if self._resolved_adb_path is not None:
            return self._resolved_adb_path

        configured = self._config.adb_path
        if configured is not None:
            candidate = Path(configured)
            if candidate.is_file():
                self._resolved_adb_path = str(candidate)
                return self._resolved_adb_path
            found_from_config = shutil.which(configured)
            if found_from_config:
                self._resolved_adb_path = found_from_config
                return self._resolved_adb_path
            raise AdbNotFoundError(
                f"Configured ADB executable does not exist or is not executable: '{configured}'"
            )

        found = shutil.which("adb")
        if not found:
            raise AdbNotFoundError(
                "Could not find 'adb' on system PATH. Install Android Platform Tools or set SDKConfig.adb_path."
            )

        self._resolved_adb_path = found
        return self._resolved_adb_path

    def execute(
        self,
        args: Sequence[str],
        *,
        serial: str | None = None,
        timeout: float | None = None,
        check: bool = True,
    ) -> AdbCommandResult:
        """Execute an ADB command safely without invoking a shell.

        Args:
            args: ADB subcommand and arguments (e.g. `["devices", "-l"]`).
            serial: Optional target device/emulator serial (`-s <serial>`).
            timeout: Optional timeout override in seconds.
            check: If True, raise `AdbCommandError` when exit code is non-zero.

        Returns:
            `AdbCommandResult` containing stdout, stderr, exit code, and duration.
        """
        if not args:
            raise ValueError("ADB command arguments cannot be empty.")

        effective_timeout = timeout if timeout is not None else self._config.command_timeout
        if effective_timeout <= 0:
            raise ValueError("Command timeout must be positive.")

        adb_exe = self.resolve_adb_path()
        cmd: list[str] = [adb_exe]
        if serial is not None:
            cmd.extend(["-s", serial])
        cmd.extend(args)
        cmd_tuple = tuple(cmd)

        _logger.debug("Executing ADB command: %s (timeout=%.2fs)", " ".join(cmd_tuple), effective_timeout)
        start = time.perf_counter()

        try:
            completed = subprocess.run(
                cmd,
                shell=False,
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=effective_timeout,
            )
        except FileNotFoundError as exc:
            self._resolved_adb_path = None
            _logger.error("ADB executable not found during execution: %s", adb_exe)
            raise AdbNotFoundError(f"ADB executable not found: '{adb_exe}'") from exc
        except subprocess.TimeoutExpired as exc:
            elapsed_ms = (time.perf_counter() - start) * 1000.0
            _logger.error(
                "ADB command timed out after %.2fs (elapsed=%.1fms): %s",
                effective_timeout,
                elapsed_ms,
                " ".join(cmd_tuple),
            )
            raise AdbTimeoutError(cmd_tuple, effective_timeout) from exc

        elapsed_ms = (time.perf_counter() - start) * 1000.0
        result = AdbCommandResult(
            args=cmd_tuple,
            returncode=completed.returncode,
            stdout=completed.stdout or "",
            stderr=completed.stderr or "",
            duration_ms=elapsed_ms,
        )

        if result.returncode != 0:
            _logger.error(
                "ADB command failed (exit=%d, elapsed=%.1fms): %s | stderr=%s",
                result.returncode,
                elapsed_ms,
                " ".join(cmd_tuple),
                result.stderr.strip(),
            )
            if check:
                raise AdbCommandError(cmd_tuple, result.returncode, result.stderr)
        else:
            _logger.debug("ADB command succeeded in %.1fms", elapsed_ms)

        return result

    def shell(
        self,
        command_args: Sequence[str],
        *,
        serial: str,
        timeout: float | None = None,
        check: bool = True,
    ) -> AdbCommandResult:
        """Execute an `adb -s <serial> shell ...` command safely."""
        if not command_args:
            raise ValueError("ADB shell command arguments cannot be empty.")
        return self.execute(["shell", *command_args], serial=serial, timeout=timeout, check=check)

    @staticmethod
    def _validate_tcp_port(port: int, *, label: str = "Port") -> int:
        if isinstance(port, bool) or not isinstance(port, int) or port < 1 or port > 65535:
            raise ValueError(f"{label} must be an integer between 1 and 65535, got {port!r}.")
        return port

    def forward_port(
        self,
        local_port: int,
        remote_port: int,
        *,
        serial: str | None = None,
        no_rebind: bool = False,
        timeout: float | None = None,
    ) -> int:
        """Forward a host TCP port to a device TCP port via `adb forward`."""
        local = self._validate_tcp_port(local_port, label="local_port")
        remote = self._validate_tcp_port(remote_port, label="remote_port")

        args: list[str] = ["forward"]
        if no_rebind:
            args.append("--no-rebind")
        args.extend([f"tcp:{local}", f"tcp:{remote}"])

        self.execute(args, serial=serial, timeout=timeout)
        _logger.info(
            "Configured ADB port forward tcp:%d -> tcp:%d (serial=%s)",
            local,
            remote,
            serial or "default",
        )
        return local

    def remove_port_forward(
        self,
        local_port: int,
        *,
        serial: str | None = None,
        timeout: float | None = None,
    ) -> None:
        """Remove an existing host TCP port forward via `adb forward --remove`."""
        local = self._validate_tcp_port(local_port, label="local_port")

        self.execute(["forward", "--remove", f"tcp:{local}"], serial=serial, timeout=timeout)
        _logger.info(
            "Removed ADB port forward tcp:%d (serial=%s)",
            local,
            serial or "default",
        )

    def execute_binary(
        self,
        args: Sequence[str],
        *,
        serial: str | None = None,
        timeout: float | None = None,
        check: bool = True,
    ) -> AdbBinaryResult:
        """Execute an ADB command returning raw binary stdout (e.g. `exec-out screencap -p`)."""
        if not args:
            raise ValueError("ADB command arguments cannot be empty.")

        effective_timeout = timeout if timeout is not None else self._config.command_timeout
        if effective_timeout <= 0:
            raise ValueError("Command timeout must be positive.")

        adb_exe = self.resolve_adb_path()
        cmd: list[str] = [adb_exe]
        if serial is not None:
            cmd.extend(["-s", serial])
        cmd.extend(args)
        cmd_tuple = tuple(cmd)

        _logger.debug("Executing binary ADB command: %s (timeout=%.2fs)", " ".join(cmd_tuple), effective_timeout)
        start = time.perf_counter()

        try:
            completed = subprocess.run(
                cmd,
                shell=False,
                capture_output=True,
                timeout=effective_timeout,
            )
        except FileNotFoundError as exc:
            self._resolved_adb_path = None
            _logger.error("ADB executable not found during execution: %s", adb_exe)
            raise AdbNotFoundError(f"ADB executable not found: '{adb_exe}'") from exc
        except subprocess.TimeoutExpired as exc:
            elapsed_ms = (time.perf_counter() - start) * 1000.0
            _logger.error(
                "Binary ADB command timed out after %.2fs (elapsed=%.1fms): %s",
                effective_timeout,
                elapsed_ms,
                " ".join(cmd_tuple),
            )
            raise AdbTimeoutError(cmd_tuple, effective_timeout) from exc

        elapsed_ms = (time.perf_counter() - start) * 1000.0
        stderr_text = (completed.stderr or b"").decode("utf-8", errors="replace")
        result = AdbBinaryResult(
            args=cmd_tuple,
            returncode=completed.returncode,
            stdout=completed.stdout or b"",
            stderr=stderr_text,
            duration_ms=elapsed_ms,
        )

        if result.returncode != 0:
            _logger.error(
                "Binary ADB command failed (exit=%d, elapsed=%.1fms): %s | stderr=%s",
                result.returncode,
                elapsed_ms,
                " ".join(cmd_tuple),
                result.stderr.strip(),
            )
            if check:
                raise AdbCommandError(cmd_tuple, result.returncode, result.stderr)
        else:
            _logger.debug("Binary ADB command succeeded in %.1fms (%d bytes)", elapsed_ms, len(result.stdout))

        return result

