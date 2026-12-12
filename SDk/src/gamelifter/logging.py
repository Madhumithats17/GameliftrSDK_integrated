"""Structured logging utilities for GameLifter SDK."""

from __future__ import annotations

import logging
from typing import Final

_ROOT_LOGGER_NAME: Final[str] = "gamelifter"
_LOG_FORMAT: Final[str] = "%(asctime)s | %(levelname)s | %(name)s | %(message)s"


def configure_logging(level: str | int = "INFO") -> logging.Logger:
    """Configure the GameLifter SDK logger hierarchy without modifying the root logger.

    Args:
        level: Logging level name (e.g. "DEBUG", "INFO") or numeric level.

    Returns:
        The configured `gamelifter` logger instance.
    """
    logger = logging.getLogger(_ROOT_LOGGER_NAME)
    if isinstance(level, str):
        numeric_level = getattr(logging, level.strip().upper(), logging.INFO)
    else:
        numeric_level = level

    logger.setLevel(numeric_level)

    if not logger.handlers:
        handler = logging.StreamHandler()
        handler.setFormatter(logging.Formatter(_LOG_FORMAT))
        logger.addHandler(handler)

    for handler in logger.handlers:
        handler.setLevel(numeric_level)

    logger.propagate = False
    return logger


def get_logger(name: str) -> logging.Logger:
    """Return a child logger under the `gamelifter` namespace."""
    if name.startswith(f"{_ROOT_LOGGER_NAME}."):
        return logging.getLogger(name)
    return logging.getLogger(f"{_ROOT_LOGGER_NAME}.{name}")

