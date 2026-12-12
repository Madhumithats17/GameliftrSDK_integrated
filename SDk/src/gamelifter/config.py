"""Configuration model and validation for GameLifter SDK."""

from __future__ import annotations

import logging
from dataclasses import dataclass

from gamelifter.exceptions import ConfigurationError

_VALID_LOG_LEVELS = {"DEBUG", "INFO", "WARNING", "WARN", "ERROR", "CRITICAL"}


@dataclass(frozen=True)
class SDKConfig:
    """Configuration settings for GameLifter SDK.

    Attributes:
        adb_path: Optional path to the `adb` executable. When None, the SDK
            resolves `adb` from the system PATH at runtime.
        command_timeout: Default timeout in seconds for ADB commands.
        log_level: Logging verbosity (e.g. "INFO", "DEBUG", or logging int).
    """

    adb_path: str | None = None
    command_timeout: float = 15.0
    log_level: str | int = "INFO"
    screenshot_dir: str | None = None

    def __post_init__(self) -> None:
        self.validate()

    def validate(self) -> None:
        """Validate all configuration fields, raising ConfigurationError if invalid."""
        if self.adb_path is not None:
            if not isinstance(self.adb_path, str) or not self.adb_path.strip():
                raise ConfigurationError("adb_path must be a non-empty string or None.")

        if self.screenshot_dir is not None:
            if not isinstance(self.screenshot_dir, str) or not self.screenshot_dir.strip():
                raise ConfigurationError("screenshot_dir must be a non-empty string or None.")

        if (
            isinstance(self.command_timeout, bool)
            or not isinstance(self.command_timeout, (int, float))
            or self.command_timeout <= 0
        ):
            raise ConfigurationError("command_timeout must be a positive number.")

        self.resolved_log_level()

    def resolved_log_level(self) -> int:
        """Return the numeric Python logging level for `log_level`."""
        if isinstance(self.log_level, bool):
            raise ConfigurationError("log_level cannot be a boolean.")
        if isinstance(self.log_level, int):
            if self.log_level < 0:
                raise ConfigurationError("Numeric log_level must be >= 0.")
            return self.log_level
        if isinstance(self.log_level, str):
            normalized = self.log_level.strip().upper()
            if normalized in _VALID_LOG_LEVELS:
                return getattr(logging, "WARNING" if normalized == "WARN" else normalized)
        raise ConfigurationError(
            f"Invalid log_level '{self.log_level}'. Expected one of {sorted(_VALID_LOG_LEVELS)} or a non-negative int."
        )

