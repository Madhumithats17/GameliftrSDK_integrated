"""Android UI hierarchy inspection via ADB (`uiautomator dump`).

Bounds format:
    Android `uiautomator` reports element bounds as `[left,top][right,bottom]`
    in screen pixel coordinates relative to the current display orientation.
"""

from __future__ import annotations

import re
import time
import uuid
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from datetime import datetime, timezone
from typing import Iterator

from gamelifter.adb import AdbInterface
from gamelifter.device import DeviceManager
from gamelifter.exceptions import UIHierarchyError, UIHierarchyParseError
from gamelifter.logging import get_logger

_logger = get_logger("ui")

_BOUNDS_RE = re.compile(r"^\s*\[(-?\d+),(-?\d+)\]\[(-?\d+),(-?\d+)\]\s*$")


@dataclass(frozen=True)
class ElementBounds:
    """Screen pixel bounding box parsed from `[left,top][right,bottom]`."""

    left: int
    top: int
    right: int
    bottom: int

    @property
    def width(self) -> int:
        """Bounding box width in pixels."""
        return max(0, self.right - self.left)

    @property
    def height(self) -> int:
        """Bounding box height in pixels."""
        return max(0, self.bottom - self.top)

    @property
    def center(self) -> tuple[int, int]:
        """Integer center `(x, y)` coordinate of the bounding box."""
        return ((self.left + self.right) // 2, (self.top + self.bottom) // 2)


@dataclass(frozen=True)
class UIElement:
    """Single node in an Android `uiautomator` UI hierarchy tree."""

    index: int | None
    text: str | None
    content_desc: str | None
    resource_id: str | None
    class_name: str | None
    package: str | None
    bounds: ElementBounds | None
    clickable: bool | None
    enabled: bool | None
    focusable: bool | None
    focused: bool | None
    scrollable: bool | None
    checkable: bool | None
    checked: bool | None
    selected: bool | None
    visible_to_user: bool | None
    children: tuple[UIElement, ...] = ()


@dataclass(frozen=True)
class UIHierarchyResult:
    """Captured Android UI hierarchy with metadata and search helpers."""

    serial: str
    rotation: int | None
    raw_xml: str
    elements: tuple[UIElement, ...]
    total_elements: int
    duration_ms: float
    timestamp: datetime

    def iter_elements(self) -> Iterator[UIElement]:
        """Yield all elements in the hierarchy in depth-first pre-order."""
        stack = list(reversed(self.elements))
        while stack:
            node = stack.pop()
            yield node
            if node.children:
                stack.extend(reversed(node.children))

    def find_elements(
        self,
        *,
        text: str | None = None,
        text_contains: str | None = None,
        content_desc: str | None = None,
        content_desc_contains: str | None = None,
        resource_id: str | None = None,
        class_name: str | None = None,
        clickable: bool | None = None,
        enabled: bool | None = None,
        visible_to_user: bool | None = None,
    ) -> list[UIElement]:
        """Filter elements in this hierarchy by any combination of attributes."""
        matches: list[UIElement] = []
        for el in self.iter_elements():
            if text is not None and el.text != text:
                continue
            if text_contains is not None and (el.text is None or text_contains not in el.text):
                continue
            if content_desc is not None and el.content_desc != content_desc:
                continue
            if content_desc_contains is not None and (
                el.content_desc is None or content_desc_contains not in el.content_desc
            ):
                continue
            if resource_id is not None and el.resource_id != resource_id:
                continue
            if class_name is not None and el.class_name != class_name:
                continue
            if clickable is not None and el.clickable is not clickable:
                continue
            if enabled is not None and el.enabled is not enabled:
                continue
            if visible_to_user is not None and el.visible_to_user is not visible_to_user:
                continue
            matches.append(el)
        return matches


def parse_bounds(raw: str | None) -> ElementBounds | None:
    """Parse an Android bounds string (`[left,top][right,bottom]`).

    Returns `None` when `raw` is absent or empty. Raises `UIHierarchyParseError`
    when `raw` is non-empty but malformed.
    """
    if raw is None or not raw.strip():
        return None
    match = _BOUNDS_RE.match(raw)
    if not match:
        raise UIHierarchyParseError(f"Malformed UI element bounds: '{raw}'")
    left, top, right, bottom = (int(match.group(i)) for i in range(1, 5))
    return ElementBounds(left=left, top=top, right=right, bottom=bottom)


def _opt_str(value: str | None) -> str | None:
    if value is None or value == "":
        return None
    return value


def _opt_int(value: str | None) -> int | None:
    if value is None or not value.strip():
        return None
    try:
        return int(value)
    except ValueError:
        return None


def _opt_bool(value: str | None) -> bool | None:
    if value is None or not value.strip():
        return None
    lowered = value.strip().lower()
    if lowered == "true":
        return True
    if lowered == "false":
        return False
    return None


def _parse_node(elem: ET.Element) -> tuple[UIElement, int]:
    children_list: list[UIElement] = []
    total = 1
    for child in elem:
        if child.tag == "node":
            parsed_child, child_count = _parse_node(child)
            children_list.append(parsed_child)
            total += child_count

    attrs = elem.attrib
    node = UIElement(
        index=_opt_int(attrs.get("index")),
        text=_opt_str(attrs.get("text")),
        content_desc=_opt_str(attrs.get("content-desc")),
        resource_id=_opt_str(attrs.get("resource-id")),
        class_name=_opt_str(attrs.get("class")),
        package=_opt_str(attrs.get("package")),
        bounds=parse_bounds(attrs.get("bounds")),
        clickable=_opt_bool(attrs.get("clickable")),
        enabled=_opt_bool(attrs.get("enabled")),
        focusable=_opt_bool(attrs.get("focusable")),
        focused=_opt_bool(attrs.get("focused")),
        scrollable=_opt_bool(attrs.get("scrollable")),
        checkable=_opt_bool(attrs.get("checkable")),
        checked=_opt_bool(attrs.get("checked")),
        selected=_opt_bool(attrs.get("selected")),
        visible_to_user=_opt_bool(attrs.get("visible-to-user")),
        children=tuple(children_list),
    )
    return node, total


def parse_hierarchy_xml(
    raw_xml: str,
    *,
    serial: str,
    duration_ms: float = 0.0,
    timestamp: datetime | None = None,
) -> UIHierarchyResult:
    """Parse raw `uiautomator` XML into a `UIHierarchyResult`."""
    if not raw_xml or not raw_xml.strip():
        raise UIHierarchyError("UI hierarchy XML output is empty.")

    try:
        root = ET.fromstring(raw_xml)
    except ET.ParseError as exc:
        raise UIHierarchyParseError(f"Malformed UI hierarchy XML: {exc}") from exc

    if root.tag != "hierarchy":
        raise UIHierarchyParseError(
            f"Unexpected root XML tag '{root.tag}'; expected 'hierarchy'."
        )

    rotation = _opt_int(root.attrib.get("rotation"))
    top_elements: list[UIElement] = []
    total_elements = 0
    for child in root:
        if child.tag == "node":
            parsed_node, count = _parse_node(child)
            top_elements.append(parsed_node)
            total_elements += count

    return UIHierarchyResult(
        serial=serial,
        rotation=rotation,
        raw_xml=raw_xml,
        elements=tuple(top_elements),
        total_elements=total_elements,
        duration_ms=duration_ms,
        timestamp=timestamp or datetime.now(timezone.utc),
    )


class UIHierarchyManager:
    """Retrieves and searches the Android UI hierarchy via ADB (`uiautomator dump`)."""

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

    def get_hierarchy(self, *, serial: str | None = None) -> UIHierarchyResult:
        """Capture and parse the current Android UI hierarchy for the target device."""
        target = self._resolve_ready_serial(serial)
        remote_path = f"/data/local/tmp/gamelifter_ui_{uuid.uuid4().hex}.xml"
        timestamp = datetime.now(timezone.utc)
        start = time.perf_counter()

        try:
            dump_res = self._adb.shell(
                ["uiautomator", "dump", remote_path],
                serial=target,
                check=False,
            )
            combined = f"{dump_res.stdout}\n{dump_res.stderr}".strip()
            if dump_res.returncode != 0 or "ERROR:" in combined:
                raise UIHierarchyError(
                    f"Failed to dump UI hierarchy on '{target}': {combined or f'exit={dump_res.returncode}'}"
                )

            read_res = self._adb.execute_binary(
                ["exec-out", "cat", remote_path],
                serial=target,
                check=False,
            )
            if read_res.returncode != 0:
                raise UIHierarchyError(
                    f"Failed to retrieve UI hierarchy file '{remote_path}' from '{target}': {read_res.stderr.strip()}"
                )
            if not read_res.stdout:
                raise UIHierarchyError(
                    f"Retrieved UI hierarchy file '{remote_path}' from '{target}' is empty."
                )

            try:
                raw_xml = read_res.stdout.decode("utf-8")
            except UnicodeDecodeError as exc:
                raise UIHierarchyParseError(f"UI hierarchy XML is not valid UTF-8: {exc}") from exc

            elapsed_ms = (time.perf_counter() - start) * 1000.0
            parsed = parse_hierarchy_xml(
                raw_xml,
                serial=target,
                duration_ms=elapsed_ms,
                timestamp=timestamp,
            )
            _logger.info(
                "Captured UI hierarchy (%d element(s)) from %s in %.1fms",
                parsed.total_elements,
                target,
                elapsed_ms,
            )
            return parsed
        finally:
            try:
                self._adb.shell(["rm", "-f", remote_path], serial=target, check=False)
            except Exception as exc:  # pragma: no cover - defensive cleanup logging
                _logger.warning("Failed to clean up remote UI hierarchy file '%s': %s", remote_path, exc)

    def find_elements(
        self,
        *,
        text: str | None = None,
        text_contains: str | None = None,
        content_desc: str | None = None,
        content_desc_contains: str | None = None,
        resource_id: str | None = None,
        class_name: str | None = None,
        clickable: bool | None = None,
        enabled: bool | None = None,
        visible_to_user: bool | None = None,
        serial: str | None = None,
    ) -> list[UIElement]:
        """Capture the current hierarchy and return elements matching the given criteria."""
        hierarchy = self.get_hierarchy(serial=serial)
        return hierarchy.find_elements(
            text=text,
            text_contains=text_contains,
            content_desc=content_desc,
            content_desc_contains=content_desc_contains,
            resource_id=resource_id,
            class_name=class_name,
            clickable=clickable,
            enabled=enabled,
            visible_to_user=visible_to_user,
        )

