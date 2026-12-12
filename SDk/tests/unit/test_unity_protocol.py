"""Unit tests for Unity SDK Protocol 1.0 models, validation, and redaction."""

import json

import pytest

from gamelifter import (
    PROTOCOL_VERSION,
    GameLifterError,
    UnityAcknowledgement,
    UnityAuthenticationError,
    UnityCommandDescriptor,
    UnityCommandError,
    UnityCommandResult,
    UnityConnectionError,
    UnityHierarchyNode,
    UnityHierarchyPage,
    UnityLogEntry,
    UnityLogEvent,
    UnityLogPage,
    UnityProtocolError,
    UnityRequest,
    UnityResponse,
    UnitySessionInfo,
    UnityTimeoutError,
    UnityUIElement,
    UnityUILocator,
    UnityUIPage,
    UnityVector3,
    generate_request_id,
    parse_incoming_frame,
    redact_json_text,
    redact_payload,
    serialize_command_arguments,
    serialize_ui_value,
    validate_command_name,
    validate_request_id,
)


def test_unity_exceptions_inherit_from_gamelifter_error() -> None:
    assert issubclass(UnityConnectionError, GameLifterError)
    assert issubclass(UnityAuthenticationError, GameLifterError)
    assert issubclass(UnityProtocolError, GameLifterError)
    assert issubclass(UnityCommandError, GameLifterError)
    assert issubclass(UnityTimeoutError, GameLifterError)

    cmd_err = UnityCommandError("UNKNOWN_METHOD", method="foo.bar", request_id="req-1")
    assert cmd_err.error_code == "UNKNOWN_METHOD"
    assert cmd_err.method == "foo.bar"
    assert cmd_err.request_id == "req-1"
    assert "foo.bar" in str(cmd_err)

    timeout_err = UnityTimeoutError("ping", 5.0)
    assert timeout_err.operation == "ping"
    assert timeout_err.timeout == 5.0
    assert "5.00s" in str(timeout_err)


def test_generate_and_validate_request_id() -> None:
    req_id = generate_request_id()
    assert isinstance(req_id, str)
    assert 1 <= len(req_id) <= 64
    assert validate_request_id("  req-123  ") == "req-123"


@pytest.mark.parametrize("bad_id", ["", "   ", "a" * 65, 123, None])
def test_validate_request_id_rejects_invalid(bad_id: object) -> None:
    with pytest.raises(UnityProtocolError):
        validate_request_id(bad_id)  # type: ignore[arg-type]


def test_unity_request_construction_and_serialization() -> None:
    req = UnityRequest(
        method="authenticate",
        id="auth-1",
        params={"token": "super-secret-token-24chars"},
    )
    assert req.to_dict() == {
        "id": "auth-1",
        "method": "authenticate",
        "token": "super-secret-token-24chars",
    }
    parsed = json.loads(req.to_json())
    assert parsed["method"] == "authenticate"
    assert parsed["id"] == "auth-1"


def test_unity_request_rejects_reserved_param_override_or_invalid_method() -> None:
    with pytest.raises(UnityProtocolError):
        UnityRequest(method="ping", params={"id": "other"})

    with pytest.raises(UnityProtocolError):
        UnityRequest(method="ping", params={"method": "other"})

    with pytest.raises(UnityProtocolError):
        UnityRequest(method="   ")

    with pytest.raises(UnityProtocolError):
        UnityRequest(method="x" * 65)


def test_token_redaction_in_payload_and_json() -> None:
    req = UnityRequest(
        method="authenticate",
        id="auth-1",
        params={"token": "my-secret-qa-token-value"},
    )
    log_json = req.to_log_json()
    assert "my-secret-qa-token-value" not in log_json
    assert "[REDACTED]" in log_json

    nested = redact_payload({"nested": {"token": "abc"}, "ok": True})
    assert nested == {"nested": {"token": "[REDACTED]"}, "ok": True}

    assert "secret-123" not in redact_json_text('{"id":"1","method":"authenticate","token":"secret-123"}')
    assert "secret-123" not in redact_json_text('{"token":"secret-123"')


def test_unity_response_success_and_failure_parsing() -> None:
    ok_resp = UnityResponse.from_json(
        '{"id":"1","ok":true,"error":null,"result":{"sessionId":"s-1","protocolVersion":"1.0"}}'
    )
    assert ok_resp.id == "1"
    assert ok_resp.ok is True
    assert ok_resp.error is None
    assert ok_resp.result["sessionId"] == "s-1"

    err_resp = UnityResponse.from_json(
        '{"id":"2","ok":false,"error":"AUTHENTICATION_REQUIRED"}'
    )
    assert err_resp.id == "2"
    assert err_resp.ok is False
    assert err_resp.error == "AUTHENTICATION_REQUIRED"
    assert err_resp.result is None


@pytest.mark.parametrize(
    "bad_json",
    [
        "",
        "   ",
        "{not json",
        "[]",
        '{"ok":true}',
        '{"id":123,"ok":true}',
        '{"id":"1"}',
        '{"id":"1","ok":"true"}',
        '{"id":"1","ok":false}',
        '{"id":"1","ok":false,"error":"   "}',
        '{"id":"1","ok":true,"error":123}',
    ],
)
def test_unity_response_rejects_invalid_structures(bad_json: str) -> None:
    with pytest.raises(UnityProtocolError):
        UnityResponse.from_json(bad_json)


def test_unity_session_info_parsing_and_validation() -> None:
    info = UnitySessionInfo.from_dict(
        {
            "protocolVersion": PROTOCOL_VERSION,
            "sdkVersion": "0.2.0-preview.3",
            "sessionId": "sess-abc-123",
            "applicationId": "com.indiumsoftware.hammersmashgame.automation",
            "buildId": "c1be53af768e413ead204d78e374da5e",
            "applicationVersion": "0.9.2",
            "capabilities": ["ui.find", "commands.execute"],
        }
    )
    assert info.protocol_version == "1.0"
    assert info.sdk_version == "0.2.0-preview.3"
    assert info.session_id == "sess-abc-123"
    assert info.capabilities == ("ui.find", "commands.execute")


@pytest.mark.parametrize(
    "bad_info",
    [
        {},
        {"protocolVersion": "1.0"},
        {"sessionId": "s1"},
        {"protocolVersion": "1.0", "sessionId": "s1", "capabilities": "ui.find"},
        {"protocolVersion": "1.0", "sessionId": "s1", "sdkVersion": 123},
    ],
)
def test_unity_session_info_rejects_invalid_data(bad_info: dict) -> None:
    with pytest.raises(UnityProtocolError):
        UnitySessionInfo.from_dict(bad_info)


def test_validate_command_name_and_serialize_arguments() -> None:
    assert validate_command_name("  qa.readState  ") == "qa.readState"
    with pytest.raises(UnityProtocolError):
        validate_command_name("")
    with pytest.raises(UnityProtocolError):
        validate_command_name("c" * 129)

    assert serialize_command_arguments(None) == "{}"
    assert serialize_command_arguments({"enable": True, "count": 2}) == '{"enable":true,"count":2}'
    assert serialize_command_arguments('{"a":1}') == '{"a":1}'
    assert serialize_command_arguments("   ") == "{}"

    with pytest.raises(UnityProtocolError):
        serialize_command_arguments(123)  # type: ignore[arg-type]

    with pytest.raises(UnityProtocolError, match="16384"):
        serialize_command_arguments({"big": "x" * 16385})


def test_unity_command_descriptor_and_result_models() -> None:
    desc = UnityCommandDescriptor.from_dict(
        {
            "name": "qa.status",
            "description": "Read status",
            "readOnly": True,
            "argumentsSchemaJson": "{}",
            "resultSchemaJson": '{"type":"object"}',
        }
    )
    assert desc.name == "qa.status"
    assert desc.read_only is True

    with pytest.raises(UnityProtocolError):
        UnityCommandDescriptor.from_dict(
            {
                "name": "qa.status",
                "description": "x" * 513,
                "readOnly": True,
                "argumentsSchemaJson": "{}",
                "resultSchemaJson": "{}",
            }
        )

    res = UnityCommandResult.from_dict({"value": '{"ready":true}'})
    assert res.json() == {"ready": True}

    with pytest.raises(UnityProtocolError, match="16384"):
        UnityCommandResult.from_dict({"value": "z" * 16385})


def test_unity_log_entry_and_page_parsing() -> None:
    page = UnityLogPage.from_dict(
        {
            "entries": [
                {
                    "sequence": 10,
                    "utc": "2026-12-11T05:00:00Z",
                    "level": "Warning",
                    "type": "Warning",
                    "message": "Low memory",
                    "stackTrace": "",
                    "threadId": 1,
                }
            ],
            "firstAvailableSequence": 5,
            "lastSequence": 12,
            "nextSequence": 10,
            "gap": False,
            "hasMore": True,
        }
    )
    assert len(page.entries) == 1
    assert isinstance(page.entries[0], UnityLogEntry)
    assert page.entries[0].sequence == 10
    assert page.entries[0].level == "Warning"
    assert page.first_available_sequence == 5
    assert page.next_sequence == 10
    assert page.gap is False
    assert page.has_more is True

    with pytest.raises(UnityProtocolError):
        UnityLogPage.from_dict({"entries": [], "firstAvailableSequence": 1, "lastSequence": 1, "nextSequence": 1, "gap": False})


def test_unity_vector3_and_hierarchy_page_parsing() -> None:
    page = UnityHierarchyPage.from_dict(
        {
            "nodes": [
                {
                    "instanceId": 1024,
                    "parentId": 0,
                    "name": "Canvas",
                    "scene": "Home",
                    "active": True,
                    "childCount": 2,
                    "components": ["UnityEngine.RectTransform", "UnityEngine.Canvas"],
                    "position": {"x": 0, "y": 1.5, "z": -2.0},
                }
            ],
            "nextOffset": 1,
            "hasMore": False,
        }
    )
    assert len(page.nodes) == 1
    node = page.nodes[0]
    assert isinstance(node, UnityHierarchyNode)
    assert node.position == UnityVector3(0.0, 1.5, -2.0)
    assert page.has_more is False

    with pytest.raises(UnityProtocolError):
        UnityVector3.from_dict({"x": True, "y": 0, "z": 0})
    with pytest.raises(UnityProtocolError):
        UnityHierarchyPage.from_dict({"nodes": [], "nextOffset": -1, "hasMore": False})


def test_unity_ui_locator_validation_and_serialization() -> None:
    empty = UnityUILocator()
    assert empty.is_empty() is True
    assert empty.to_dict() == {}

    loc = UnityUILocator(framework="ugui", automation_id="home.play", type="Button", instance_id=42)
    assert loc.is_empty() is False
    assert loc.to_dict() == {
        "framework": "ugui",
        "automationId": "home.play",
        "type": "Button",
        "instanceId": 42,
    }

    with pytest.raises(UnityProtocolError):
        UnityUILocator(framework="imgui")
    with pytest.raises(UnityProtocolError):
        UnityUILocator(name="a" * 513)
    with pytest.raises(UnityProtocolError):
        UnityUILocator(path="p" * 4097)
    with pytest.raises(UnityProtocolError):
        UnityUILocator(instance_id=True)  # type: ignore[arg-type]


def test_unity_ui_element_page_and_acknowledgement_parsing() -> None:
    ugui_el = UnityUIElement.from_dict(
        {
            "instanceId": 3854,
            "framework": "ugui",
            "automationId": "home.play",
            "path": "ugui:Home/Canvas[0]/PlayButton[0]/@Button",
            "name": "PlayButton",
            "type": "Button",
            "text": "PLAY",
            "value": "",
            "active": True,
            "interactable": True,
            "visible": True,
            "actions": ["ui.click"],
            "customActions": None,
        }
    )
    assert ugui_el.custom_actions == ()

    custom_el = UnityUIElement.from_dict(
        {
            "instanceId": -12,
            "framework": "custom",
            "automationId": "match.debug",
            "path": "custom:Match/Debug/@CustomInteraction",
            "name": "Debug",
            "type": "CustomInteraction",
            "text": "",
            "value": "",
            "active": True,
            "interactable": True,
            "visible": True,
            "actions": ["ui.invoke"],
            "customActions": [
                {
                    "name": "freezeBots",
                    "description": "Freeze bots",
                    "readOnly": False,
                    "argumentsSchemaJson": "{}",
                    "resultSchemaJson": "{}",
                }
            ],
        }
    )
    assert len(custom_el.custom_actions) == 1
    assert custom_el.custom_actions[0].name == "freezeBots"

    ui_page = UnityUIPage.from_dict(
        {
            "elements": [ugui_el.__dict__ | {"instanceId": 3854, "automationId": "home.play", "actions": ["ui.click"], "customActions": []}],
            "nextOffset": 1,
            "hasMore": False,
            "sessionId": "sess-1",
            "snapshotId": "snap-1",
            "capturedAt": "2026-12-11T06:00:00Z",
            "applicationId": "com.example.game",
            "buildId": "b1",
            "coverage": "loaded-scenes",
            "complete": True,
            "truncated": False,
        }
    )
    assert ui_page.snapshot_id == "snap-1"
    assert ui_page.complete is True

    ack = UnityAcknowledgement.from_dict({"accepted": True})
    assert ack.accepted is True
    with pytest.raises(UnityProtocolError):
        UnityAcknowledgement.from_dict({"accepted": "yes"})


def test_serialize_ui_value_validation() -> None:
    assert serialize_ui_value(True) == "true"
    assert serialize_ui_value(False) == "false"
    assert serialize_ui_value(3) == "3"
    assert serialize_ui_value(0.5) == "0.5"
    assert serialize_ui_value("1.25") == "1.25"

    with pytest.raises(UnityProtocolError):
        serialize_ui_value("   ")
    with pytest.raises(UnityProtocolError):
        serialize_ui_value(float("nan"))
    with pytest.raises(UnityProtocolError):
        serialize_ui_value("v" * 4097)


def test_unity_log_event_and_parse_incoming_frame() -> None:
    raw_event = json.dumps(
        {
            "eventName": "logs",
            "data": {
                "entries": [
                    {
                        "sequence": 1,
                        "utc": "2026-12-11T06:00:00Z",
                        "level": "Log",
                        "type": "Log",
                        "message": "Booted",
                        "stackTrace": "",
                        "threadId": 1,
                    }
                ],
                "firstAvailableSequence": 1,
                "lastSequence": 1,
                "nextSequence": 1,
                "gap": False,
                "hasMore": False,
            },
        }
    )
    parsed_event = parse_incoming_frame(raw_event)
    assert isinstance(parsed_event, UnityLogEvent)
    assert parsed_event.event_name == "logs"
    assert parsed_event.data.entries[0].message == "Booted"

    parsed_resp = parse_incoming_frame('{"id":"r1","ok":true,"result":{}}')
    assert isinstance(parsed_resp, UnityResponse)
    assert parsed_resp.id == "r1"

    with pytest.raises(UnityProtocolError):
        parse_incoming_frame('{"eventName":"other","data":{}}')
    with pytest.raises(UnityProtocolError):
        parse_incoming_frame('{"eventName":"logs","data":"bad"}')
    with pytest.raises(UnityProtocolError):
        parse_incoming_frame('{"foo":"bar"}')
