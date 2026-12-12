"""Transport-independent models and helpers for Unity GameLifter SDK Protocol 1.0."""

from __future__ import annotations

import json
import math
import uuid
from dataclasses import dataclass, field
from typing import Any

from gamelifter.exceptions import UnityProtocolError

PROTOCOL_VERSION = "1.0"
MAX_REQUEST_ID_LENGTH = 64
MAX_METHOD_LENGTH = 64
MAX_COMMAND_NAME_LENGTH = 128
MAX_COMMAND_DESCRIPTION_LENGTH = 512
MAX_ARGUMENTS_SCHEMA_LENGTH = 4096
MAX_RESULT_SCHEMA_LENGTH = 16384
MAX_COMMAND_ARGUMENTS_LENGTH = 16384
MAX_COMMAND_RESULT_LENGTH = 16384
MIN_LOG_LIMIT = 1
MAX_LOG_LIMIT = 64
MAX_UI_LOCATOR_FIELD_LENGTH = 512
MAX_UI_LOCATOR_PATH_LENGTH = 4096
MAX_UI_OFFSET = 10000
MAX_UI_VALUE_LENGTH = 4096
VALID_UI_FRAMEWORKS = frozenset({"ugui", "uitoolkit", "custom"})
LOG_EVENT_NAME = "logs"
_REDACTED_VALUE = "[REDACTED]"
_SENSITIVE_KEYS = frozenset({"token"})


def generate_request_id() -> str:
    """Generate a unique Protocol 1.0 request ID (1..64 characters)."""
    return uuid.uuid4().hex


def validate_request_id(request_id: str) -> str:
    """Validate a Protocol 1.0 request ID (non-empty string, 1..64 characters)."""
    if not isinstance(request_id, str):
        raise UnityProtocolError(
            f"Request id must be a string, got {type(request_id).__name__}."
        )
    cleaned = request_id.strip()
    if not cleaned or len(cleaned) > MAX_REQUEST_ID_LENGTH:
        raise UnityProtocolError(
            f"Request id must be between 1 and {MAX_REQUEST_ID_LENGTH} characters."
        )
    return cleaned


def _validate_method(method: str) -> str:
    if not isinstance(method, str):
        raise UnityProtocolError(
            f"Request method must be a string, got {type(method).__name__}."
        )
    cleaned = method.strip()
    if not cleaned or len(cleaned) > MAX_METHOD_LENGTH:
        raise UnityProtocolError(
            f"Request method must be between 1 and {MAX_METHOD_LENGTH} characters."
        )
    return cleaned


def validate_command_name(command: str) -> str:
    """Validate a Unity custom command name (non-empty string, 1..128 characters)."""
    if not isinstance(command, str):
        raise UnityProtocolError(
            f"Command name must be a string, got {type(command).__name__}."
        )
    cleaned = command.strip()
    if not cleaned or len(cleaned) > MAX_COMMAND_NAME_LENGTH:
        raise UnityProtocolError(
            f"Command name must be between 1 and {MAX_COMMAND_NAME_LENGTH} characters."
        )
    return cleaned


def serialize_command_arguments(arguments: dict[str, Any] | str | None) -> str:
    """Serialize command arguments to a Protocol 1.0 `argumentsJson` string (<= 16,384 chars)."""
    if arguments is None:
        serialized = "{}"
    elif isinstance(arguments, dict):
        try:
            serialized = json.dumps(arguments, separators=(",", ":"))
        except (TypeError, ValueError) as exc:
            raise UnityProtocolError(
                f"Command arguments could not be serialized to JSON: {exc}"
            ) from exc
    elif isinstance(arguments, str):
        serialized = arguments if arguments.strip() else "{}"
    else:
        raise UnityProtocolError(
            f"Command arguments must be a dict, str, or None, got {type(arguments).__name__}."
        )

    if len(serialized) > MAX_COMMAND_ARGUMENTS_LENGTH:
        raise UnityProtocolError(
            f"Command argumentsJson exceeds {MAX_COMMAND_ARGUMENTS_LENGTH} characters "
            f"(got {len(serialized)})."
        )
    return serialized


def redact_payload(payload: dict[str, Any]) -> dict[str, Any]:
    """Return a shallow-copied payload dict with sensitive fields redacted for logging."""
    sanitized: dict[str, Any] = {}
    for key, value in payload.items():
        if key.lower() in _SENSITIVE_KEYS and value is not None:
            sanitized[key] = _REDACTED_VALUE
        elif isinstance(value, dict):
            sanitized[key] = redact_payload(value)
        else:
            sanitized[key] = value
    return sanitized


def redact_json_text(raw_json: str) -> str:
    """Redact sensitive fields (such as `token`) from a raw JSON message string."""
    if not raw_json:
        return ""
    try:
        parsed = json.loads(raw_json)
    except (json.JSONDecodeError, TypeError):
        return "[Redacted unparseable message]" if '"token"' in raw_json.lower() else raw_json

    if isinstance(parsed, dict):
        return json.dumps(redact_payload(parsed), separators=(",", ":"))
    return raw_json


@dataclass(frozen=True)
class UnityRequest:
    """Protocol 1.0 JSON request envelope sent to the Unity GameLifter SDK."""

    method: str
    id: str = field(default_factory=generate_request_id)
    params: dict[str, Any] = field(default_factory=dict)

    def __post_init__(self) -> None:
        object.__setattr__(self, "id", validate_request_id(self.id))
        object.__setattr__(self, "method", _validate_method(self.method))
        if not isinstance(self.params, dict):
            raise UnityProtocolError("Request params must be a dictionary.")
        for reserved in ("id", "method"):
            if reserved in self.params:
                raise UnityProtocolError(
                    f"Request params cannot override reserved envelope field '{reserved}'."
                )

    def to_dict(self) -> dict[str, Any]:
        """Serialize this request to a Protocol 1.0 JSON-compatible dictionary."""
        payload: dict[str, Any] = {"id": self.id, "method": self.method}
        payload.update(self.params)
        return payload

    def to_json(self) -> str:
        """Serialize this request to a JSON string."""
        return json.dumps(self.to_dict(), separators=(",", ":"))

    def to_log_json(self) -> str:
        """Serialize this request to a JSON string with sensitive tokens redacted."""
        return json.dumps(redact_payload(self.to_dict()), separators=(",", ":"))


@dataclass(frozen=True)
class UnityResponse:
    """Protocol 1.0 JSON response envelope returned by the Unity GameLifter SDK."""

    id: str
    ok: bool
    error: str | None = None
    result: Any = None

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> UnityResponse:
        """Parse and validate a Protocol 1.0 response dictionary."""
        if not isinstance(data, dict):
            raise UnityProtocolError(
                f"Response payload must be a JSON object, got {type(data).__name__}."
            )

        raw_id = data.get("id")
        if raw_id is None:
            raise UnityProtocolError("Response is missing required 'id' field.")
        if not isinstance(raw_id, str):
            raise UnityProtocolError(
                f"Response 'id' must be a string, got {type(raw_id).__name__}."
            )

        raw_ok = data.get("ok")
        if not isinstance(raw_ok, bool):
            raise UnityProtocolError(
                f"Response 'ok' must be a boolean, got {type(raw_ok).__name__}."
            )

        raw_error = data.get("error")
        if raw_error is not None and not isinstance(raw_error, str):
            raise UnityProtocolError(
                f"Response 'error' must be a string or null, got {type(raw_error).__name__}."
            )

        if not raw_ok and (raw_error is None or not raw_error.strip()):
            raise UnityProtocolError(
                "Failed response ('ok': false) must include a non-empty 'error' code."
            )

        return cls(
            id=raw_id,
            ok=raw_ok,
            error=raw_error,
            result=data.get("result"),
        )

    @classmethod
    def from_json(cls, raw_json: str) -> UnityResponse:
        """Parse and validate a raw JSON response string."""
        if not isinstance(raw_json, str) or not raw_json.strip():
            raise UnityProtocolError("Response JSON text cannot be empty.")
        try:
            parsed = json.loads(raw_json)
        except json.JSONDecodeError as exc:
            raise UnityProtocolError(f"Malformed Unity response JSON: {exc}") from exc
        return cls.from_dict(parsed)


@dataclass(frozen=True)
class UnitySessionInfo:
    """Session and capability metadata returned by `authenticate` and `ping`."""

    protocol_version: str
    session_id: str
    sdk_version: str | None = None
    application_id: str | None = None
    build_id: str | None = None
    application_version: str | None = None
    capabilities: tuple[str, ...] = ()

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> UnitySessionInfo:
        """Parse and validate a `GameLifterProtocol.Info` result dictionary."""
        if not isinstance(data, dict):
            raise UnityProtocolError(
                f"Session info must be a JSON object, got {type(data).__name__}."
            )

        protocol_version = data.get("protocolVersion")
        if not isinstance(protocol_version, str) or not protocol_version.strip():
            raise UnityProtocolError(
                "Session info is missing required non-empty 'protocolVersion'."
            )

        session_id = data.get("sessionId")
        if not isinstance(session_id, str) or not session_id.strip():
            raise UnityProtocolError(
                "Session info is missing required non-empty 'sessionId'."
            )

        raw_caps = data.get("capabilities", ())
        if raw_caps is None:
            caps: tuple[str, ...] = ()
        elif isinstance(raw_caps, list) and all(isinstance(c, str) for c in raw_caps):
            caps = tuple(raw_caps)
        else:
            raise UnityProtocolError("Session info 'capabilities' must be a list of strings.")

        def _opt_str(key: str) -> str | None:
            val = data.get(key)
            if val is None:
                return None
            if not isinstance(val, str):
                raise UnityProtocolError(
                    f"Session info '{key}' must be a string or null, got {type(val).__name__}."
                )
            return val

        return cls(
            protocol_version=protocol_version.strip(),
            session_id=session_id.strip(),
            sdk_version=_opt_str("sdkVersion"),
            application_id=_opt_str("applicationId"),
            build_id=_opt_str("buildId"),
            application_version=_opt_str("applicationVersion"),
            capabilities=caps,
        )


@dataclass(frozen=True)
class UnityCommandDescriptor:
    """Metadata descriptor for a described Unity command (`commands.describe`)."""

    name: str
    description: str
    read_only: bool
    arguments_schema_json: str
    result_schema_json: str

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> UnityCommandDescriptor:
        """Parse and validate a `GameLifterCommands.Descriptor` dictionary."""
        if not isinstance(data, dict):
            raise UnityProtocolError(
                f"Command descriptor must be a JSON object, got {type(data).__name__}."
            )

        name = validate_command_name(data.get("name"))  # type: ignore[arg-type]

        raw_desc = data.get("description", "")
        if raw_desc is None:
            raw_desc = ""
        if not isinstance(raw_desc, str) or len(raw_desc) > MAX_COMMAND_DESCRIPTION_LENGTH:
            raise UnityProtocolError(
                f"Command descriptor 'description' must be a string <= {MAX_COMMAND_DESCRIPTION_LENGTH} chars."
            )

        raw_read_only = data.get("readOnly")
        if not isinstance(raw_read_only, bool):
            raise UnityProtocolError(
                f"Command descriptor 'readOnly' must be a boolean, got {type(raw_read_only).__name__}."
            )

        args_schema = data.get("argumentsSchemaJson")
        if (
            not isinstance(args_schema, str)
            or not args_schema.strip()
            or len(args_schema) > MAX_ARGUMENTS_SCHEMA_LENGTH
        ):
            raise UnityProtocolError(
                f"Command descriptor 'argumentsSchemaJson' must be a non-empty string <= {MAX_ARGUMENTS_SCHEMA_LENGTH} chars."
            )

        res_schema = data.get("resultSchemaJson")
        if (
            not isinstance(res_schema, str)
            or not res_schema.strip()
            or len(res_schema) > MAX_RESULT_SCHEMA_LENGTH
        ):
            raise UnityProtocolError(
                f"Command descriptor 'resultSchemaJson' must be a non-empty string <= {MAX_RESULT_SCHEMA_LENGTH} chars."
            )

        return cls(
            name=name,
            description=raw_desc,
            read_only=raw_read_only,
            arguments_schema_json=args_schema,
            result_schema_json=res_schema,
        )


@dataclass(frozen=True)
class UnityCommandResult:
    """Result payload returned by `commands.execute` (`result.value`)."""

    value: str

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> UnityCommandResult:
        """Parse and validate a `GameLifterProtocol.CommandResult` dictionary."""
        if not isinstance(data, dict):
            raise UnityProtocolError(
                f"Command result must be a JSON object, got {type(data).__name__}."
            )

        raw_value = data.get("value")
        if raw_value is None:
            value = ""
        elif isinstance(raw_value, str):
            value = raw_value
        else:
            raise UnityProtocolError(
                f"Command result 'value' must be a string or null, got {type(raw_value).__name__}."
            )

        if len(value) > MAX_COMMAND_RESULT_LENGTH:
            raise UnityProtocolError(
                f"Command result 'value' exceeds {MAX_COMMAND_RESULT_LENGTH} characters."
            )
        return cls(value=value)

    def json(self) -> Any:
        """Parse `value` as JSON when the command returns structured JSON text."""
        try:
            return json.loads(self.value)
        except json.JSONDecodeError as exc:
            raise UnityProtocolError(
                f"Command result 'value' is not valid JSON: {exc}"
            ) from exc


@dataclass(frozen=True)
class UnityLogEntry:
    """Single log entry returned by `logs.get` (`GameLifterLogEntry`)."""

    sequence: int
    utc: str
    level: str
    type: str
    message: str
    stack_trace: str
    thread_id: int

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> UnityLogEntry:
        """Parse and validate a `GameLifterLogEntry` dictionary."""
        if not isinstance(data, dict):
            raise UnityProtocolError(
                f"Log entry must be a JSON object, got {type(data).__name__}."
            )

        seq = data.get("sequence")
        if isinstance(seq, bool) or not isinstance(seq, int) or seq < 0:
            raise UnityProtocolError("Log entry 'sequence' must be a non-negative integer.")

        thread_id = data.get("threadId", 0)
        if isinstance(thread_id, bool) or not isinstance(thread_id, int):
            raise UnityProtocolError("Log entry 'threadId' must be an integer.")

        def _req_str(key: str) -> str:
            val = data.get(key)
            if not isinstance(val, str):
                raise UnityProtocolError(
                    f"Log entry '{key}' must be a string, got {type(val).__name__}."
                )
            return val

        def _opt_str(key: str) -> str:
            val = data.get(key, "")
            if val is None:
                return ""
            if not isinstance(val, str):
                raise UnityProtocolError(
                    f"Log entry '{key}' must be a string or null, got {type(val).__name__}."
                )
            return val

        return cls(
            sequence=seq,
            utc=_req_str("utc"),
            level=_req_str("level"),
            type=_opt_str("type"),
            message=_opt_str("message"),
            stack_trace=_opt_str("stackTrace"),
            thread_id=thread_id,
        )


@dataclass(frozen=True)
class UnityLogPage:
    """Paginated log response returned by `logs.get` (`GameLifterLogPage`)."""

    entries: tuple[UnityLogEntry, ...]
    first_available_sequence: int
    last_sequence: int
    next_sequence: int
    gap: bool
    has_more: bool

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> UnityLogPage:
        """Parse and validate a `GameLifterLogPage` dictionary."""
        if not isinstance(data, dict):
            raise UnityProtocolError(
                f"Log page must be a JSON object, got {type(data).__name__}."
            )

        raw_entries = data.get("entries", [])
        if not isinstance(raw_entries, list):
            raise UnityProtocolError("Log page 'entries' must be a list.")
        entries = tuple(UnityLogEntry.from_dict(item) for item in raw_entries)

        def _req_int(key: str) -> int:
            val = data.get(key)
            if isinstance(val, bool) or not isinstance(val, int) or val < 0:
                raise UnityProtocolError(
                    f"Log page '{key}' must be a non-negative integer."
                )
            return val

        def _req_bool(key: str) -> bool:
            val = data.get(key)
            if not isinstance(val, bool):
                raise UnityProtocolError(
                    f"Log page '{key}' must be a boolean, got {type(val).__name__}."
                )
            return val

        return cls(
            entries=entries,
            first_available_sequence=_req_int("firstAvailableSequence"),
            last_sequence=_req_int("lastSequence"),
            next_sequence=_req_int("nextSequence"),
            gap=_req_bool("gap"),
            has_more=_req_bool("hasMore"),
        )


def serialize_ui_value(value: str | bool | int | float) -> str:
    """Serialize a `ui.setValue` input (`bool`, finite `int`/`float`, or `str`) to a bounded string."""
    if isinstance(value, bool):
        serialized = "true" if value else "false"
    elif isinstance(value, int):
        serialized = str(value)
    elif isinstance(value, float):
        if math.isnan(value) or math.isinf(value):
            raise UnityProtocolError("UI value cannot be NaN or infinity.")
        serialized = repr(value)
    elif isinstance(value, str):
        if not value.strip():
            raise UnityProtocolError("UI value string cannot be empty.")
        serialized = value
    else:
        raise UnityProtocolError(
            f"UI value must be str, bool, int, or float, got {type(value).__name__}."
        )

    if len(serialized) > MAX_UI_VALUE_LENGTH:
        raise UnityProtocolError(
            f"UI value exceeds {MAX_UI_VALUE_LENGTH} characters."
        )
    return serialized


@dataclass(frozen=True)
class UnityVector3:
    """3D position vector returned in Unity hierarchy nodes (`Vector3`)."""

    x: float
    y: float
    z: float

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> UnityVector3:
        """Parse and validate a Unity `Vector3` JSON object."""
        if not isinstance(data, dict):
            raise UnityProtocolError(
                f"Vector3 must be a JSON object, got {type(data).__name__}."
            )

        def _num(key: str) -> float:
            val = data.get(key)
            if isinstance(val, bool) or not isinstance(val, (int, float)):
                raise UnityProtocolError(
                    f"Vector3 '{key}' must be a number, got {type(val).__name__}."
                )
            return float(val)

        return cls(x=_num("x"), y=_num("y"), z=_num("z"))


@dataclass(frozen=True)
class UnityHierarchyNode:
    """Single scene/DontDestroyOnLoad GameObject node (`GameLifterProtocol.Node`)."""

    instance_id: int
    parent_id: int
    name: str
    scene: str
    active: bool
    child_count: int
    components: tuple[str, ...]
    position: UnityVector3

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> UnityHierarchyNode:
        """Parse and validate a `GameLifterProtocol.Node` dictionary."""
        if not isinstance(data, dict):
            raise UnityProtocolError(
                f"Hierarchy node must be a JSON object, got {type(data).__name__}."
            )

        def _req_int(key: str) -> int:
            val = data.get(key)
            if isinstance(val, bool) or not isinstance(val, int):
                raise UnityProtocolError(
                    f"Hierarchy node '{key}' must be an integer, got {type(val).__name__}."
                )
            return val

        def _req_str(key: str) -> str:
            val = data.get(key)
            if not isinstance(val, str):
                raise UnityProtocolError(
                    f"Hierarchy node '{key}' must be a string, got {type(val).__name__}."
                )
            return val

        active = data.get("active")
        if not isinstance(active, bool):
            raise UnityProtocolError("Hierarchy node 'active' must be a boolean.")

        raw_components = data.get("components", [])
        if raw_components is None:
            raw_components = []
        if not isinstance(raw_components, list) or not all(isinstance(c, str) for c in raw_components):
            raise UnityProtocolError("Hierarchy node 'components' must be a list of strings.")

        return cls(
            instance_id=_req_int("instanceId"),
            parent_id=_req_int("parentId"),
            name=_req_str("name"),
            scene=_req_str("scene"),
            active=active,
            child_count=_req_int("childCount"),
            components=tuple(raw_components),
            position=UnityVector3.from_dict(data.get("position", {})),
        )


@dataclass(frozen=True)
class UnityHierarchyPage:
    """Paginated hierarchy response (`GameLifterProtocol.HierarchyPage`)."""

    nodes: tuple[UnityHierarchyNode, ...]
    next_offset: int
    has_more: bool

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> UnityHierarchyPage:
        """Parse and validate a `GameLifterProtocol.HierarchyPage` dictionary."""
        if not isinstance(data, dict):
            raise UnityProtocolError(
                f"Hierarchy page must be a JSON object, got {type(data).__name__}."
            )

        raw_nodes = data.get("nodes")
        if not isinstance(raw_nodes, list):
            raise UnityProtocolError("Hierarchy page 'nodes' must be a list.")
        nodes = tuple(UnityHierarchyNode.from_dict(item) for item in raw_nodes)

        next_offset = data.get("nextOffset")
        if isinstance(next_offset, bool) or not isinstance(next_offset, int) or next_offset < 0:
            raise UnityProtocolError("Hierarchy page 'nextOffset' must be a non-negative integer.")

        has_more = data.get("hasMore")
        if not isinstance(has_more, bool):
            raise UnityProtocolError("Hierarchy page 'hasMore' must be a boolean.")

        return cls(nodes=nodes, next_offset=next_offset, has_more=has_more)


@dataclass(frozen=True)
class UnityUILocator:
    """Exact AND-match UI locator (`GameLifterUI.Locator`)."""

    framework: str | None = None
    automation_id: str | None = None
    path: str | None = None
    name: str | None = None
    text: str | None = None
    type: str | None = None
    instance_id: int = 0

    def __post_init__(self) -> None:
        if isinstance(self.instance_id, bool) or not isinstance(self.instance_id, int):
            raise UnityProtocolError("Locator 'instance_id' must be an integer.")

        if self.framework is not None:
            if not isinstance(self.framework, str):
                raise UnityProtocolError("Locator 'framework' must be a string or None.")
            if self.framework and self.framework not in VALID_UI_FRAMEWORKS:
                raise UnityProtocolError(
                    f"Locator 'framework' must be one of {sorted(VALID_UI_FRAMEWORKS)}, got {self.framework!r}."
                )

        for field_name in ("automation_id", "name", "text", "type"):
            val = getattr(self, field_name)
            if val is not None:
                if not isinstance(val, str):
                    raise UnityProtocolError(f"Locator '{field_name}' must be a string or None.")
                if len(val) > MAX_UI_LOCATOR_FIELD_LENGTH:
                    raise UnityProtocolError(
                        f"Locator '{field_name}' exceeds {MAX_UI_LOCATOR_FIELD_LENGTH} characters."
                    )

        if self.path is not None:
            if not isinstance(self.path, str):
                raise UnityProtocolError("Locator 'path' must be a string or None.")
            if len(self.path) > MAX_UI_LOCATOR_PATH_LENGTH:
                raise UnityProtocolError(
                    f"Locator 'path' exceeds {MAX_UI_LOCATOR_PATH_LENGTH} characters."
                )

    def is_empty(self) -> bool:
        """Return True when no locator criteria are specified."""
        return self.instance_id == 0 and not any(
            (self.framework, self.automation_id, self.path, self.name, self.text, self.type)
        )

    def to_dict(self) -> dict[str, Any]:
        """Serialize non-empty fields to the Unity `GameLifterUI.Locator` JSON shape."""
        payload: dict[str, Any] = {}
        mapping = (
            ("framework", self.framework),
            ("automationId", self.automation_id),
            ("path", self.path),
            ("name", self.name),
            ("text", self.text),
            ("type", self.type),
        )
        for key, val in mapping:
            if val:
                payload[key] = val
        if self.instance_id != 0:
            payload["instanceId"] = self.instance_id
        return payload


@dataclass(frozen=True)
class UnityUIElement:
    """Serialized UI element descriptor (`GameLifterUI.Element`)."""

    instance_id: int
    framework: str
    automation_id: str
    path: str
    name: str
    type: str
    text: str
    value: str
    active: bool
    interactable: bool
    visible: bool
    actions: tuple[str, ...] = ()
    custom_actions: tuple[UnityCommandDescriptor, ...] = ()

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> UnityUIElement:
        """Parse and validate a `GameLifterUI.Element` dictionary."""
        if not isinstance(data, dict):
            raise UnityProtocolError(
                f"UI element must be a JSON object, got {type(data).__name__}."
            )

        instance_id = data.get("instanceId")
        if isinstance(instance_id, bool) or not isinstance(instance_id, int):
            raise UnityProtocolError("UI element 'instanceId' must be an integer.")

        def _req_str(key: str) -> str:
            val = data.get(key)
            if not isinstance(val, str):
                raise UnityProtocolError(
                    f"UI element '{key}' must be a string, got {type(val).__name__}."
                )
            return val

        def _opt_str(key: str) -> str:
            val = data.get(key, "")
            if val is None:
                return ""
            if not isinstance(val, str):
                raise UnityProtocolError(
                    f"UI element '{key}' must be a string or null, got {type(val).__name__}."
                )
            return val

        def _req_bool(key: str) -> bool:
            val = data.get(key)
            if not isinstance(val, bool):
                raise UnityProtocolError(
                    f"UI element '{key}' must be a boolean, got {type(val).__name__}."
                )
            return val

        raw_actions = data.get("actions", [])
        if raw_actions is None:
            raw_actions = []
        if not isinstance(raw_actions, list) or not all(isinstance(a, str) for a in raw_actions):
            raise UnityProtocolError("UI element 'actions' must be a list of strings.")

        raw_custom = data.get("customActions")
        if raw_custom is None:
            custom_actions: tuple[UnityCommandDescriptor, ...] = ()
        elif isinstance(raw_custom, list):
            custom_actions = tuple(UnityCommandDescriptor.from_dict(item) for item in raw_custom)
        else:
            raise UnityProtocolError("UI element 'customActions' must be a list or null.")

        return cls(
            instance_id=instance_id,
            framework=_req_str("framework"),
            automation_id=_opt_str("automationId"),
            path=_req_str("path"),
            name=_req_str("name"),
            type=_req_str("type"),
            text=_opt_str("text"),
            value=_opt_str("value"),
            active=_req_bool("active"),
            interactable=_req_bool("interactable"),
            visible=_req_bool("visible"),
            actions=tuple(raw_actions),
            custom_actions=custom_actions,
        )


@dataclass(frozen=True)
class UnityUIPage:
    """Paginated UI discovery snapshot response (`GameLifterUI.Page`)."""

    elements: tuple[UnityUIElement, ...]
    next_offset: int
    has_more: bool
    session_id: str
    snapshot_id: str
    captured_at: str
    application_id: str
    build_id: str
    coverage: str
    complete: bool
    truncated: bool

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> UnityUIPage:
        """Parse and validate a `GameLifterUI.Page` dictionary."""
        if not isinstance(data, dict):
            raise UnityProtocolError(
                f"UI page must be a JSON object, got {type(data).__name__}."
            )

        raw_elements = data.get("elements")
        if not isinstance(raw_elements, list):
            raise UnityProtocolError("UI page 'elements' must be a list.")
        elements = tuple(UnityUIElement.from_dict(item) for item in raw_elements)

        next_offset = data.get("nextOffset")
        if isinstance(next_offset, bool) or not isinstance(next_offset, int) or next_offset < 0:
            raise UnityProtocolError("UI page 'nextOffset' must be a non-negative integer.")

        def _req_bool(key: str) -> bool:
            val = data.get(key)
            if not isinstance(val, bool):
                raise UnityProtocolError(
                    f"UI page '{key}' must be a boolean, got {type(val).__name__}."
                )
            return val

        def _opt_str(key: str) -> str:
            val = data.get(key, "")
            if val is None:
                return ""
            if not isinstance(val, str):
                raise UnityProtocolError(
                    f"UI page '{key}' must be a string or null, got {type(val).__name__}."
                )
            return val

        return cls(
            elements=elements,
            next_offset=next_offset,
            has_more=_req_bool("hasMore"),
            session_id=_opt_str("sessionId"),
            snapshot_id=_opt_str("snapshotId"),
            captured_at=_opt_str("capturedAt"),
            application_id=_opt_str("applicationId"),
            build_id=_opt_str("buildId"),
            coverage=_opt_str("coverage"),
            complete=_req_bool("complete"),
            truncated=_req_bool("truncated"),
        )


@dataclass(frozen=True)
class UnityAcknowledgement:
    """Delivery acknowledgement returned by mutating UI methods (`accepted: true`)."""

    accepted: bool

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> UnityAcknowledgement:
        """Parse and validate a `GameLifterProtocol.Acknowledgement` dictionary."""
        if not isinstance(data, dict):
            raise UnityProtocolError(
                f"Acknowledgement must be a JSON object, got {type(data).__name__}."
            )
        accepted = data.get("accepted")
        if not isinstance(accepted, bool):
            raise UnityProtocolError(
                f"Acknowledgement 'accepted' must be a boolean, got {type(accepted).__name__}."
            )
        return cls(accepted=accepted)


@dataclass(frozen=True)
class UnityLogEvent:
    """Asynchronous log push event (`GameLifterProtocol.LogEvent`)."""

    event_name: str
    data: UnityLogPage

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> UnityLogEvent:
        """Parse and validate a `GameLifterProtocol.LogEvent` dictionary."""
        if not isinstance(data, dict):
            raise UnityProtocolError(
                f"Log event must be a JSON object, got {type(data).__name__}."
            )

        event_name = data.get("eventName")
        if not isinstance(event_name, str) or not event_name.strip():
            raise UnityProtocolError("Log event is missing required non-empty 'eventName'.")
        if event_name != LOG_EVENT_NAME:
            raise UnityProtocolError(
                f"Unsupported eventName '{event_name}'; expected '{LOG_EVENT_NAME}'."
            )

        return cls(
            event_name=event_name,
            data=UnityLogPage.from_dict(data.get("data")),
        )


def parse_incoming_frame(raw_json: str) -> UnityResponse | UnityLogEvent:
    """Parse an incoming JSON text frame into a `UnityResponse` or `UnityLogEvent`."""
    if not isinstance(raw_json, str) or not raw_json.strip():
        raise UnityProtocolError("Incoming WebSocket JSON text cannot be empty.")
    try:
        parsed = json.loads(raw_json)
    except json.JSONDecodeError as exc:
        raise UnityProtocolError(f"Malformed Unity JSON frame: {exc}") from exc

    if not isinstance(parsed, dict):
        raise UnityProtocolError(
            f"Incoming Unity frame must be a JSON object, got {type(parsed).__name__}."
        )

    if "id" in parsed:
        return UnityResponse.from_dict(parsed)
    if "eventName" in parsed:
        return UnityLogEvent.from_dict(parsed)
    raise UnityProtocolError(
        "Incoming Unity frame must contain either 'id' (response) or 'eventName' (event)."
    )
