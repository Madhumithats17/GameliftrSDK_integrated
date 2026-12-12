"""Unit tests for UIHierarchyManager and XML hierarchy parsing."""

from unittest.mock import MagicMock

import pytest

from gamelifter.adb import AdbBinaryResult, AdbCommandResult, AdbInterface
from gamelifter.device import DeviceManager, DeviceState, DeviceSummary
from gamelifter.exceptions import (
    AdbCommandError,
    AdbTimeoutError,
    DeviceNotFoundError,
    UIHierarchyError,
    UIHierarchyParseError,
)
from gamelifter.ui import UIHierarchyManager, parse_bounds, parse_hierarchy_xml

SAMPLE_XML = """<?xml version='1.0' encoding='UTF-8' standalone='yes' ?>
<hierarchy rotation="0">
  <node index="0" text="" resource-id="" class="android.widget.FrameLayout" package="com.android.settings" content-desc="" checkable="false" checked="false" clickable="false" enabled="true" focusable="false" focused="false" scrollable="false" selected="false" bounds="[0,0][1080,2400]" visible-to-user="true">
    <node index="0" text="Network &amp; internet" resource-id="android:id/title" class="android.widget.TextView" package="com.android.settings" content-desc="Network settings" checkable="false" checked="false" clickable="true" enabled="true" focusable="true" focused="false" scrollable="false" selected="false" bounds="[100,200][500,300]" visible-to-user="true" />
    <node index="1" text="Wi-Fi" resource-id="com.android.settings:id/switch_widget" class="android.widget.Switch" package="com.android.settings" content-desc="" checkable="true" checked="true" clickable="true" enabled="true" focusable="true" focused="false" scrollable="false" selected="false" bounds="[800,400][1000,480]" />
  </node>
</hierarchy>
"""


def _cmd_res(stdout: str = "", stderr: str = "", returncode: int = 0) -> AdbCommandResult:
    return AdbCommandResult(
        args=("adb", "shell"),
        returncode=returncode,
        stdout=stdout,
        stderr=stderr,
        duration_ms=25.0,
    )


def _bin_res(data: bytes, stderr: str = "", returncode: int = 0) -> AdbBinaryResult:
    return AdbBinaryResult(
        args=("adb", "exec-out", "cat"),
        returncode=returncode,
        stdout=data,
        stderr=stderr,
        duration_ms=10.0,
    )


def _make_manager(serial: str = "emulator-5554") -> tuple[UIHierarchyManager, MagicMock, MagicMock]:
    adb = MagicMock(spec=AdbInterface)
    dm = MagicMock(spec=DeviceManager)
    dm.ensure_device_ready.return_value = DeviceSummary(
        serial=serial,
        state=DeviceState.DEVICE,
        is_emulator=True,
    )
    return UIHierarchyManager(adb=adb, device_manager=dm, serial=serial), adb, dm


def test_parse_hierarchy_nested_elements_and_attributes() -> None:
    result = parse_hierarchy_xml(SAMPLE_XML, serial="emulator-5554")

    assert result.serial == "emulator-5554"
    assert result.rotation == 0
    assert result.total_elements == 3
    assert len(result.elements) == 1

    root = result.elements[0]
    assert root.class_name == "android.widget.FrameLayout"
    assert root.text is None
    assert root.resource_id is None
    assert root.visible_to_user is True
    assert len(root.children) == 2

    first_child = root.children[0]
    assert first_child.text == "Network & internet"
    assert first_child.content_desc == "Network settings"
    assert first_child.resource_id == "android:id/title"
    assert first_child.clickable is True
    assert first_child.bounds is not None
    assert (first_child.bounds.left, first_child.bounds.top) == (100, 200)
    assert (first_child.bounds.width, first_child.bounds.height) == (400, 100)
    assert first_child.bounds.center == (300, 250)

    second_child = root.children[1]
    assert second_child.checkable is True
    assert second_child.checked is True
    # visible-to-user is absent on second_child -> must remain None
    assert second_child.visible_to_user is None


def test_parse_bounds_valid_empty_and_malformed() -> None:
    assert parse_bounds(None) is None
    assert parse_bounds("") is None
    assert parse_bounds("   ") is None

    b = parse_bounds("[10,20][110,220]")
    assert b is not None
    assert b.center == (60, 120)

    with pytest.raises(UIHierarchyParseError, match="Malformed UI element bounds"):
        parse_bounds("10,20,110,220")


def test_parse_hierarchy_valid_empty_tree_vs_malformed_xml() -> None:
    empty_tree = parse_hierarchy_xml("<hierarchy rotation='0'></hierarchy>", serial="emulator-5554")
    assert empty_tree.total_elements == 0
    assert empty_tree.elements == ()

    with pytest.raises(UIHierarchyError, match="empty"):
        parse_hierarchy_xml("   ", serial="emulator-5554")

    with pytest.raises(UIHierarchyParseError, match="Malformed"):
        parse_hierarchy_xml("<hierarchy><node></hierarchy>", serial="emulator-5554")

    with pytest.raises(UIHierarchyParseError, match="Unexpected root"):
        parse_hierarchy_xml("<not_hierarchy />", serial="emulator-5554")


def test_get_hierarchy_success_and_temp_file_cleanup() -> None:
    manager, adb, dm = _make_manager()
    adb.shell.side_effect = [
        _cmd_res("UI hierchary dumped to: /data/local/tmp/gamelifter_ui_x.xml\n"),
        _cmd_res(""),  # rm -f cleanup
    ]
    adb.execute_binary.return_value = _bin_res(SAMPLE_XML.encode("utf-8"))

    result = manager.get_hierarchy()

    dm.ensure_device_ready.assert_called_once_with("emulator-5554")
    assert result.total_elements == 3
    dump_cmd = adb.shell.call_args_list[0].args[0]
    rm_cmd = adb.shell.call_args_list[1].args[0]
    assert dump_cmd[:2] == ["uiautomator", "dump"]
    assert dump_cmd[2].startswith("/data/local/tmp/gamelifter_ui_")
    assert rm_cmd == ["rm", "-f", dump_cmd[2]]


def test_get_hierarchy_dump_failure_still_cleans_up_temp_file() -> None:
    manager, adb, _ = _make_manager()
    adb.shell.side_effect = [
        _cmd_res("ERROR: could not get idle state.\n", returncode=0),
        _cmd_res(""),  # rm -f cleanup in finally
    ]

    with pytest.raises(UIHierarchyError, match="could not get idle state"):
        manager.get_hierarchy()

    assert adb.shell.call_count == 2
    assert adb.shell.call_args_list[1].args[0][:2] == ["rm", "-f"]


def test_get_hierarchy_empty_read_raises() -> None:
    manager, adb, _ = _make_manager()
    adb.shell.side_effect = [
        _cmd_res("UI hierchary dumped\n"),
        _cmd_res(""),
    ]
    adb.execute_binary.return_value = _bin_res(b"")

    with pytest.raises(UIHierarchyError, match="empty"):
        manager.get_hierarchy()


def test_find_elements_filters_correctly() -> None:
    manager, adb, _ = _make_manager()
    adb.shell.side_effect = [_cmd_res("dumped\n"), _cmd_res("")]
    adb.execute_binary.return_value = _bin_res(SAMPLE_XML.encode("utf-8"))

    matches = manager.find_elements(text_contains="Network", clickable=True)
    assert len(matches) == 1
    assert matches[0].resource_id == "android:id/title"


def test_device_selection_and_adb_errors_propagate() -> None:
    manager, adb, dm = _make_manager(serial="emulator-5554")

    dm.ensure_device_ready.side_effect = DeviceNotFoundError("missing-dev")
    with pytest.raises(DeviceNotFoundError):
        manager.get_hierarchy(serial="missing-dev")

    dm.ensure_device_ready.side_effect = None
    adb.shell.side_effect = AdbCommandError(("adb", "shell"), 1, "offline")
    with pytest.raises(AdbCommandError):
        manager.get_hierarchy()

    adb.shell.side_effect = AdbTimeoutError(("adb", "shell"), 15.0)
    with pytest.raises(AdbTimeoutError):
        manager.get_hierarchy()

