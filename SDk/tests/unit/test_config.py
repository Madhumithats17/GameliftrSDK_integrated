"""Unit tests for GameLifter SDK configuration."""

import logging

import pytest

from gamelifter.config import SDKConfig
from gamelifter.exceptions import ConfigurationError


def test_default_config_is_valid() -> None:
    config = SDKConfig()
    assert config.adb_path is None
    assert config.command_timeout == 15.0
    assert config.resolved_log_level() == logging.INFO


def test_valid_custom_config() -> None:
    config = SDKConfig(adb_path="adb", command_timeout=30, log_level="debug")
    assert config.adb_path == "adb"
    assert config.command_timeout == 30
    assert config.resolved_log_level() == logging.DEBUG


@pytest.mark.parametrize("bad_path", ["", "   "])
def test_empty_adb_path_raises(bad_path: str) -> None:
    with pytest.raises(ConfigurationError):
        SDKConfig(adb_path=bad_path)


@pytest.mark.parametrize("bad_timeout", [0, -1, -0.5, True, False])
def test_invalid_timeout_raises(bad_timeout: float | bool) -> None:
    with pytest.raises(ConfigurationError):
        SDKConfig(command_timeout=bad_timeout)  # type: ignore[arg-type]


@pytest.mark.parametrize("bad_level", ["TRACE", "", -1, True])
def test_invalid_log_level_raises(bad_level: str | int | bool) -> None:
    with pytest.raises(ConfigurationError):
        SDKConfig(log_level=bad_level)  # type: ignore[arg-type]

