"""Unit and mock WebSocket server tests for UnityClient (Protocol 1.0)."""

from __future__ import annotations

import json
import logging
import socket
import threading
import time
from collections.abc import Iterator
from contextlib import contextmanager
from typing import Callable

import pytest
from websockets.exceptions import ConnectionClosed
from websockets.sync.server import ServerConnection, serve

from gamelifter import (
    ConfigurationError,
    UnityAcknowledgement,
    UnityAuthenticationError,
    UnityClient,
    UnityCommandError,
    UnityConnectionError,
    UnityLogEvent,
    UnityProtocolError,
    UnityTimeoutError,
    UnityUILocator,
)

VALID_TOKEN = "mock-unity-qa-token-24chars"


def _make_info_result(session_id: str = "sess-001") -> dict:
    return {
        "protocolVersion": "1.0",
        "sdkVersion": "0.2.0-preview.3",
        "sessionId": session_id,
        "applicationId": "com.indiumsoftware.hammersmashgame.automation",
        "buildId": "c1be53af768e413ead204d78e374da5e",
        "applicationVersion": "0.9.2",
        "capabilities": ["ui.find", "commands.execute", "logs.get"],
    }


@contextmanager
def _mock_ws_server(
    handler: Callable[[ServerConnection], None],
) -> Iterator[str]:
    with serve(handler, "127.0.0.1", 0) as server:
        port = server.socket.getsockname()[1]
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            yield f"ws://127.0.0.1:{port}/gamelifter"
        finally:
            server.shutdown()
            thread.join(timeout=2.0)


def _standard_unity_handler(ws: ServerConnection) -> None:
    if ws.request is not None and ws.request.path != "/gamelifter":
        ws.close(1008, "Invalid path")
        return

    authed = False
    try:
        for message in ws:
            if not isinstance(message, str):
                continue
            req = json.loads(message)
            req_id = req["id"]
            method = req["method"]

            if method == "authenticate":
                if req.get("token") == VALID_TOKEN:
                    authed = True
                    ws.send(
                        json.dumps(
                            {
                                "id": req_id,
                                "ok": True,
                                "error": None,
                                "result": _make_info_result("sess-live-1"),
                            }
                        )
                    )
                else:
                    ws.send(
                        json.dumps(
                            {
                                "id": req_id,
                                "ok": False,
                                "error": "AUTHENTICATION_REQUIRED",
                            }
                        )
                    )
                    ws.close(1008, "Authentication failed")
                    return
            elif not authed:
                ws.send(
                    json.dumps(
                        {
                            "id": req_id,
                            "ok": False,
                            "error": "AUTHENTICATION_REQUIRED",
                        }
                    )
                )
            elif method == "ping":
                ws.send(
                    json.dumps(
                        {
                            "id": req_id,
                            "ok": True,
                            "error": None,
                            "result": _make_info_result("sess-live-1"),
                        }
                    )
                )
            else:
                ws.send(
                    json.dumps(
                        {
                            "id": req_id,
                            "ok": False,
                            "error": "UNKNOWN_METHOD",
                        }
                    )
                )
    except ConnectionClosed:
        pass


def test_unity_client_rejects_invalid_configuration() -> None:
    with pytest.raises(ConfigurationError):
        UnityClient("")
    with pytest.raises(ConfigurationError):
        UnityClient("http://127.0.0.1:8342/gamelifter")
    with pytest.raises(ConfigurationError):
        UnityClient("ws://127.0.0.1:8342/gamelifter", connect_timeout=0)
    with pytest.raises(ConfigurationError):
        UnityClient("ws://127.0.0.1:8342/gamelifter", request_timeout=-1)


def test_connect_authenticate_ping_and_close_with_context_manager(
    caplog: pytest.LogCaptureFixture,
) -> None:
    caplog.set_level(logging.DEBUG, logger="gamelifter")

    with _mock_ws_server(_standard_unity_handler) as url:
        with UnityClient(url) as client:
            assert client.is_connected is True
            assert client.session_id is None

            session = client.authenticate(VALID_TOKEN)
            assert session.protocol_version == "1.0"
            assert session.sdk_version == "0.2.0-preview.3"
            assert session.session_id == "sess-live-1"
            assert client.session_id == "sess-live-1"
            assert "commands.execute" in session.capabilities

            pong = client.ping()
            assert pong.session_id == "sess-live-1"

        assert client.is_connected is False
        assert client.session_id is None

    # Ensure token never appeared in any log record
    for record in caplog.records:
        assert VALID_TOKEN not in record.getMessage()


def test_authenticate_rejects_invalid_token_and_empty_token() -> None:
    with _mock_ws_server(_standard_unity_handler) as url:
        with UnityClient(url) as client:
            with pytest.raises(UnityAuthenticationError):
                client.authenticate("   ")

            with pytest.raises(UnityAuthenticationError, match="AUTHENTICATION_REQUIRED"):
                client.authenticate("wrong-token-value-12345678")

            assert client.session_id is None
            assert client.is_connected is False


def test_connection_failure_raises_unity_connection_error() -> None:
    # 1. Server rejects non-/gamelifter handshake -> UnityConnectionError
    def reject_http(srv: socket.socket) -> None:
        conn, _ = srv.accept()
        with conn:
            conn.recv(4096)
            conn.sendall(b"HTTP/1.1 404 Not Found\r\nConnection: close\r\n\r\n")

    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.bind(("127.0.0.1", 0))
    srv.listen(1)
    port = srv.getsockname()[1]
    t = threading.Thread(target=reject_http, args=(srv,), daemon=True)
    t.start()
    try:
        client = UnityClient(f"ws://127.0.0.1:{port}/gamelifter", connect_timeout=1.0)
        with pytest.raises(UnityConnectionError):
            client.connect()
        assert client.is_connected is False
    finally:
        srv.close()
        t.join(timeout=1.0)

    # 2. Closed port -> UnityConnectionError (or UnityTimeoutError if OS SYN-drops)
    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    sock.bind(("127.0.0.1", 0))
    unused_port = sock.getsockname()[1]
    sock.close()

    client2 = UnityClient(f"ws://127.0.0.1:{unused_port}/gamelifter", connect_timeout=0.3)
    with pytest.raises((UnityConnectionError, UnityTimeoutError)):
        client2.connect()
    assert client2.is_connected is False


def test_authentication_timeout_raises_unity_timeout_error() -> None:
    def slow_auth_handler(ws: ServerConnection) -> None:
        try:
            for _ in ws:
                time.sleep(0.5)
        except ConnectionClosed:
            pass

    with _mock_ws_server(slow_auth_handler) as url:
        with UnityClient(url, connect_timeout=0.15, request_timeout=0.15) as client:
            with pytest.raises(UnityTimeoutError) as exc_info:
                client.authenticate(VALID_TOKEN)
            assert exc_info.value.operation == "authenticate"


def test_ping_requires_connection_and_authentication() -> None:
    client = UnityClient("ws://127.0.0.1:8342/gamelifter")
    with pytest.raises(UnityConnectionError):
        client.ping()

    with _mock_ws_server(_standard_unity_handler) as url:
        with UnityClient(url) as connected:
            with pytest.raises(UnityAuthenticationError):
                connected.ping()


def test_unexpected_and_malformed_responses_raise_protocol_error() -> None:
    def bad_reply_handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                if req["method"] == "authenticate":
                    ws.send(
                        json.dumps(
                            {
                                "id": req["id"],
                                "ok": True,
                                "error": None,
                                "result": _make_info_result(),
                            }
                        )
                    )
                elif req["method"] == "ping":
                    # First send mismatched ID
                    ws.send(
                        json.dumps(
                            {
                                "id": "wrong-id",
                                "ok": True,
                                "error": None,
                                "result": _make_info_result(),
                            }
                        )
                    )
                    break
        except ConnectionClosed:
            pass

    with _mock_ws_server(bad_reply_handler) as url:
        with UnityClient(url) as client:
            client.authenticate(VALID_TOKEN)
            with pytest.raises(UnityProtocolError, match="id mismatch"):
                client.ping()


def test_binary_frame_and_non_json_raise_protocol_error() -> None:
    def non_json_handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                if req["method"] == "authenticate":
                    ws.send(b"\x01\x02\x03")
                    break
        except ConnectionClosed:
            pass

    with _mock_ws_server(non_json_handler) as url:
        with UnityClient(url) as client:
            with pytest.raises(UnityProtocolError, match="JSON text frame"):
                client.authenticate(VALID_TOKEN)


def test_commands_list_describe_execute_and_logs_get_via_mock_server() -> None:
    received_requests: list[dict] = []

    def handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                received_requests.append(req)
                req_id = req["id"]
                method = req["method"]

                if method == "authenticate":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": _make_info_result("sess-c1")}))
                elif method == "commands.list":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": {"commands": ["qa.mutate", "qa.read"]}}))
                elif method == "commands.describe":
                    ws.send(
                        json.dumps(
                            {
                                "id": req_id,
                                "ok": True,
                                "error": None,
                                "result": {
                                    "commands": [
                                        {
                                            "name": "qa.read",
                                            "description": "Read state",
                                            "readOnly": True,
                                            "argumentsSchemaJson": "{}",
                                            "resultSchemaJson": "{}",
                                        },
                                        {
                                            "name": "qa.mutate",
                                            "description": "Mutate state",
                                            "readOnly": False,
                                            "argumentsSchemaJson": '{"type":"object"}',
                                            "resultSchemaJson": "{}",
                                        },
                                    ]
                                },
                            }
                        )
                    )
                elif method == "commands.execute":
                    assert req["sessionId"] == "sess-c1"
                    cmd = req["command"]
                    if cmd == "qa.read":
                        ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": {"value": '{"ok":true}'}}))
                    elif cmd == "qa.mutate":
                        ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": {"value": req["argumentsJson"]}}))
                    else:
                        # Include default result object to verify client ignores it when ok is False
                        ws.send(json.dumps({"id": req_id, "ok": False, "error": "COMMAND_NOT_REGISTERED", "result": {"accepted": True}}))
                elif method == "logs.get":
                    ws.send(
                        json.dumps(
                            {
                                "id": req_id,
                                "ok": True,
                                "error": None,
                                "result": {
                                    "entries": [
                                        {
                                            "sequence": req["afterSequence"] + 1,
                                            "utc": "2026-12-11T05:30:00Z",
                                            "level": "Log",
                                            "type": "Log",
                                            "message": "Ready",
                                            "stackTrace": "",
                                            "threadId": 1,
                                        }
                                    ],
                                    "firstAvailableSequence": 1,
                                    "lastSequence": 2,
                                    "nextSequence": req["afterSequence"] + 1,
                                    "gap": False,
                                    "hasMore": req["afterSequence"] == 0,
                                },
                            }
                        )
                    )
        except ConnectionClosed:
            pass

    with _mock_ws_server(handler) as url:
        with UnityClient(url) as client:
            client.authenticate(VALID_TOKEN)

            assert client.list_commands() == ["qa.mutate", "qa.read"]

            descriptors = client.describe_commands()
            assert [d.name for d in descriptors] == ["qa.read", "qa.mutate"]
            assert descriptors[0].read_only is True

            read_res = client.execute_command("qa.read")
            assert read_res.json() == {"ok": True}

            mut_res = client.execute_command("qa.mutate", {"flag": True})
            assert mut_res.value == '{"flag":true}'

            with pytest.raises(UnityCommandError) as exc_info:
                client.execute_command("qa.missing")
            assert exc_info.value.error_code == "COMMAND_NOT_REGISTERED"

            page1 = client.get_logs(after_sequence=0, limit=10)
            assert len(page1.entries) == 1
            assert page1.next_sequence == 1
            assert page1.has_more is True

            page2 = client.get_logs(after_sequence=page1.next_sequence, limit=10)
            assert page2.next_sequence == 2
            assert page2.has_more is False


def test_mutating_command_timeout_marks_uncertain_closes_and_does_not_retry() -> None:
    execute_calls = 0

    def slow_mutate_handler(ws: ServerConnection) -> None:
        nonlocal execute_calls
        try:
            for msg in ws:
                req = json.loads(msg)
                if req["method"] == "authenticate":
                    ws.send(json.dumps({"id": req["id"], "ok": True, "error": None, "result": _make_info_result("sess-t1")}))
                elif req["method"] == "commands.execute":
                    execute_calls += 1
                    time.sleep(0.5)
        except ConnectionClosed:
            pass

    with _mock_ws_server(slow_mutate_handler) as url:
        with UnityClient(url, connect_timeout=1.0, request_timeout=0.15) as client:
            client.authenticate(VALID_TOKEN)
            # Pre-send validation failure must NOT mark uncertain
            with pytest.raises(UnityProtocolError):
                client.execute_command("qa.mutate", {"big": "x" * 16385})
            assert client.is_uncertain is False
            assert client.is_connected is True

            # Undescribed command defaults to mutating -> timeout marks uncertain & closes
            with pytest.raises(UnityTimeoutError):
                client.execute_command("qa.mutate", {"step": 1})

            assert execute_calls == 1
            assert client.is_uncertain is True
            assert client.is_connected is False

            with pytest.raises(UnityConnectionError, match="uncertain"):
                client.ping()


def test_command_limit_reconnect_closes_connection() -> None:
    def limit_handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                if req["method"] == "authenticate":
                    ws.send(json.dumps({"id": req["id"], "ok": True, "error": None, "result": _make_info_result("sess-lim")}))
                elif req["method"] == "commands.execute":
                    ws.send(json.dumps({"id": req["id"], "ok": False, "error": "COMMAND_LIMIT_RECONNECT"}))
                    ws.close(1000, "Reconnect required")
                    return
        except ConnectionClosed:
            pass

    with _mock_ws_server(limit_handler) as url:
        with UnityClient(url) as client:
            client.authenticate(VALID_TOKEN)
            with pytest.raises(UnityCommandError) as exc_info:
                client.execute_command("qa.mutate")
            assert exc_info.value.error_code == "COMMAND_LIMIT_RECONNECT"
            assert client.is_connected is False


@pytest.mark.parametrize(
    ("after_seq", "limit"),
    [(-1, 32), (True, 32), (0, 0), (0, 65), (0, True)],
)
def test_get_logs_rejects_invalid_parameters(after_seq: int, limit: int) -> None:
    with _mock_ws_server(_standard_unity_handler) as url:
        with UnityClient(url) as client:
            client.authenticate(VALID_TOKEN)
            with pytest.raises(UnityProtocolError):
                client.get_logs(after_sequence=after_seq, limit=limit)


def test_all_public_operations_raise_connection_error_when_uncertain_and_send_nothing() -> None:
    post_auth_requests = 0

    def handler(ws: ServerConnection) -> None:
        nonlocal post_auth_requests
        try:
            for msg in ws:
                req = json.loads(msg)
                if req["method"] == "authenticate":
                    ws.send(json.dumps({"id": req["id"], "ok": True, "error": None, "result": _make_info_result("sess-u1")}))
                else:
                    post_auth_requests += 1
                    time.sleep(0.5)
        except ConnectionClosed:
            pass

    with _mock_ws_server(handler) as url:
        with UnityClient(url, connect_timeout=1.0, request_timeout=0.15) as client:
            client.authenticate(VALID_TOKEN)
            with pytest.raises(UnityTimeoutError):
                client.execute_command("qa.mutate")

            assert client.is_uncertain is True
            assert client.is_connected is False
            assert post_auth_requests == 1

            with pytest.raises(UnityConnectionError, match="uncertain"):
                client.execute_command("qa.mutate")
            with pytest.raises(UnityConnectionError, match="uncertain"):
                client.list_commands()
            with pytest.raises(UnityConnectionError, match="uncertain"):
                client.describe_commands()
            with pytest.raises(UnityConnectionError, match="uncertain"):
                client.get_logs()
            with pytest.raises(UnityConnectionError, match="uncertain"):
                client.ping()

            assert post_auth_requests == 1


def test_readonly_command_timeout_does_not_mark_uncertain() -> None:
    def handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                if req["method"] == "authenticate":
                    ws.send(json.dumps({"id": req["id"], "ok": True, "error": None, "result": _make_info_result("sess-ro")}))
                elif req["method"] == "commands.describe":
                    ws.send(
                        json.dumps(
                            {
                                "id": req["id"],
                                "ok": True,
                                "error": None,
                                "result": {
                                    "commands": [
                                        {
                                            "name": "qa.read",
                                            "description": "Read",
                                            "readOnly": True,
                                            "argumentsSchemaJson": "{}",
                                            "resultSchemaJson": "{}",
                                        }
                                    ]
                                },
                            }
                        )
                    )
                elif req["method"] == "commands.execute":
                    time.sleep(0.5)
        except ConnectionClosed:
            pass

    with _mock_ws_server(handler) as url:
        with UnityClient(url, connect_timeout=1.0, request_timeout=0.15) as client:
            client.authenticate(VALID_TOKEN)
            client.describe_commands()
            with pytest.raises(UnityTimeoutError):
                client.execute_command("qa.read")
            assert client.is_uncertain is False
            assert client.is_connected is True


def test_mutating_command_connection_closed_midflight_marks_uncertain() -> None:
    def handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                if req["method"] == "authenticate":
                    ws.send(json.dumps({"id": req["id"], "ok": True, "error": None, "result": _make_info_result("sess-cc")}))
                elif req["method"] == "commands.execute":
                    ws.close(1011, "Crash mid-dispatch")
                    return
        except ConnectionClosed:
            pass

    with _mock_ws_server(handler) as url:
        with UnityClient(url) as client:
            client.authenticate(VALID_TOKEN)
            with pytest.raises(UnityConnectionError):
                client.execute_command("qa.mutate")
            assert client.is_uncertain is True
            assert client.is_connected is False


def test_cannot_override_described_mutating_command_to_read_only() -> None:
    def handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                if req["method"] == "authenticate":
                    ws.send(json.dumps({"id": req["id"], "ok": True, "error": None, "result": _make_info_result("sess-ovr")}))
                elif req["method"] == "commands.describe":
                    ws.send(
                        json.dumps(
                            {
                                "id": req["id"],
                                "ok": True,
                                "error": None,
                                "result": {
                                    "commands": [
                                        {
                                            "name": "qa.mutate",
                                            "description": "Mutate",
                                            "readOnly": False,
                                            "argumentsSchemaJson": "{}",
                                            "resultSchemaJson": "{}",
                                        }
                                    ]
                                },
                            }
                        )
                    )
        except ConnectionClosed:
            pass

    with _mock_ws_server(handler) as url:
        with UnityClient(url) as client:
            client.authenticate(VALID_TOKEN)
            client.describe_commands()
            with pytest.raises(UnityProtocolError, match="non-read-only"):
                client.execute_command("qa.mutate", read_only=True)


def test_logs_get_handles_gap_true_and_oversized_command_result_rejected() -> None:
    def handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                req_id = req["id"]
                method = req["method"]
                if method == "authenticate":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": _make_info_result("sess-gap")}))
                elif method == "logs.get":
                    ws.send(
                        json.dumps(
                            {
                                "id": req_id,
                                "ok": True,
                                "error": None,
                                "result": {
                                    "entries": [],
                                    "firstAvailableSequence": 50,
                                    "lastSequence": 50,
                                    "nextSequence": 50,
                                    "gap": True,
                                    "hasMore": False,
                                },
                            }
                        )
                    )
                elif method == "commands.execute":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": {"value": "x" * 16385}}))
        except ConnectionClosed:
            pass

    with _mock_ws_server(handler) as url:
        with UnityClient(url) as client:
            client.authenticate(VALID_TOKEN)
            page = client.get_logs(after_sequence=10, limit=32)
            assert page.gap is True
            assert page.first_available_sequence == 50

            with pytest.raises(UnityProtocolError, match="16384"):
                client.execute_command("qa.read", read_only=True)


def test_mutating_request_failed_marks_uncertain_and_closes_while_readonly_does_not() -> None:
    def handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                req_id = req["id"]
                method = req["method"]
                if method == "authenticate":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": _make_info_result("sess-rf")}))
                elif method == "commands.execute":
                    ws.send(json.dumps({"id": req_id, "ok": False, "error": "REQUEST_FAILED: InvalidOperationException"}))
        except ConnectionClosed:
            pass

    with _mock_ws_server(handler) as url:
        with UnityClient(url) as client:
            client.authenticate(VALID_TOKEN)

            # Read-only command failing with REQUEST_FAILED does NOT mark uncertain
            with pytest.raises(UnityCommandError) as ro_exc:
                client.execute_command("qa.read", read_only=True)
            assert "REQUEST_FAILED" in ro_exc.value.error_code
            assert client.is_uncertain is False
            assert client.is_connected is True

            # Mutating command failing with REQUEST_FAILED DOES mark uncertain & closes
            with pytest.raises(UnityCommandError) as mut_exc:
                client.execute_command("qa.mutate", read_only=False)
            assert "REQUEST_FAILED" in mut_exc.value.error_code
            assert client.is_uncertain is True
            assert client.is_connected is False


def test_hierarchy_and_ui_discovery_pagination_via_mock_server() -> None:
    recorded: list[dict] = []

    def handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                recorded.append(req)
                req_id = req["id"]
                method = req["method"]

                if method == "authenticate":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": _make_info_result("sess-ui")}))
                elif method == "hierarchy.children":
                    assert req["parentId"] == 0
                    assert req["offset"] == 0
                    ws.send(
                        json.dumps(
                            {
                                "id": req_id,
                                "ok": True,
                                "error": None,
                                "result": {
                                    "nodes": [
                                        {
                                            "instanceId": 10,
                                            "parentId": 0,
                                            "name": "Canvas",
                                            "scene": "Home",
                                            "active": True,
                                            "childCount": 1,
                                            "components": ["UnityEngine.Canvas"],
                                            "position": {"x": 0.0, "y": 0.0, "z": 0.0},
                                        }
                                    ],
                                    "nextOffset": 1,
                                    "hasMore": False,
                                },
                            }
                        )
                    )
                elif method == "ui.find":
                    assert req["sessionId"] == "sess-ui"
                    if req.get("offset", 0) == 0:
                        ws.send(
                            json.dumps(
                                {
                                    "id": req_id,
                                    "ok": True,
                                    "error": None,
                                    "result": {
                                        "elements": [
                                            {
                                                "instanceId": 101,
                                                "framework": "ugui",
                                                "automationId": "home.play",
                                                "path": "ugui:Home/Canvas[0]/Play[0]/@Button",
                                                "name": "Play",
                                                "type": "Button",
                                                "text": "PLAY",
                                                "value": "",
                                                "active": True,
                                                "interactable": True,
                                                "visible": True,
                                                "actions": ["ui.click"],
                                                "customActions": None,
                                            }
                                        ],
                                        "nextOffset": 1,
                                        "hasMore": True,
                                        "sessionId": "sess-ui",
                                        "snapshotId": "snap-abc",
                                        "capturedAt": "2026-12-11T06:10:00Z",
                                        "applicationId": "com.example.game",
                                        "buildId": "b1",
                                        "coverage": "loaded-scenes",
                                        "complete": False,
                                        "truncated": False,
                                    },
                                }
                            )
                        )
                    else:
                        assert req["snapshotId"] == "snap-abc"
                        ws.send(
                            json.dumps(
                                {
                                    "id": req_id,
                                    "ok": True,
                                    "error": None,
                                    "result": {
                                        "elements": [
                                            {
                                                "instanceId": -1,
                                                "framework": "uitoolkit",
                                                "automationId": "settings.toggle",
                                                "path": "uitoolkit:/Home/UIDoc[0]/Toggle[0]",
                                                "name": "Toggle",
                                                "type": "Toggle",
                                                "text": "SFX",
                                                "value": "true",
                                                "active": True,
                                                "interactable": True,
                                                "visible": True,
                                                "actions": ["ui.setValue"],
                                                "customActions": [],
                                            }
                                        ],
                                        "nextOffset": 2,
                                        "hasMore": False,
                                        "sessionId": "sess-ui",
                                        "snapshotId": "snap-abc",
                                        "capturedAt": "2026-12-11T06:10:00Z",
                                        "applicationId": "com.example.game",
                                        "buildId": "b1",
                                        "coverage": "loaded-scenes",
                                        "complete": True,
                                        "truncated": False,
                                    },
                                }
                            )
                        )
                elif method == "ui.get":
                    assert req["sessionId"] == "sess-ui"
                    ws.send(
                        json.dumps(
                            {
                                "id": req_id,
                                "ok": True,
                                "error": None,
                                "result": {
                                    "instanceId": 101,
                                    "framework": "ugui",
                                    "automationId": "home.play",
                                    "path": "ugui:Home/Canvas[0]/Play[0]/@Button",
                                    "name": "Play",
                                    "type": "Button",
                                    "text": "PLAY",
                                    "value": "",
                                    "active": True,
                                    "interactable": True,
                                    "visible": True,
                                    "actions": ["ui.click"],
                                },
                            }
                        )
                    )
        except ConnectionClosed:
            pass

    with _mock_ws_server(handler) as url:
        with UnityClient(url) as client:
            client.authenticate(VALID_TOKEN)

            h_page = client.get_hierarchy_children(parent_id=0, offset=0)
            assert len(h_page.nodes) == 1
            assert h_page.nodes[0].name == "Canvas"

            page1 = client.find_ui(UnityUILocator(framework="ugui"))
            assert page1.has_more is True
            assert page1.snapshot_id == "snap-abc"
            assert page1.elements[0].custom_actions == ()

            page2 = client.find_ui(
                UnityUILocator(framework="ugui"),
                offset=page1.next_offset,
                snapshot_id=page1.snapshot_id,
            )
            assert page2.complete is True
            assert page2.elements[0].framework == "uitoolkit"
            assert page2.elements[0].instance_id == -1

            el = client.get_ui(UnityUILocator(automation_id="home.play"))
            assert el.instance_id == 101


def test_ui_interactions_and_invoke_via_mock_server() -> None:
    recorded: list[dict] = []

    def handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                recorded.append(req)
                req_id = req["id"]
                method = req["method"]

                if method == "authenticate":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": _make_info_result("sess-act")}))
                elif method in ("ui.click", "ui.setText", "ui.setValue", "ui.invoke"):
                    assert req["sessionId"] == "sess-act"
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": {"accepted": True}}))
        except ConnectionClosed:
            pass

    with _mock_ws_server(handler) as url:
        with UnityClient(url) as client:
            client.authenticate(VALID_TOKEN)

            loc = UnityUILocator(automation_id="home.play")
            assert client.click_ui(loc) == UnityAcknowledgement(accepted=True)
            assert client.set_ui_text(UnityUILocator(name="Input"), "Hero") == UnityAcknowledgement(accepted=True)
            assert client.set_ui_value(UnityUILocator(name="Sfx"), True) == UnityAcknowledgement(accepted=True)
            assert client.invoke_ui(
                UnityUILocator(framework="custom", automation_id="debug.panel"),
                "freezeBots",
                {"duration": 5},
            ) == UnityAcknowledgement(accepted=True)

            assert recorded[2]["value"] == "Hero"
            assert recorded[3]["value"] == "true"
            assert recorded[4]["action"] == "freezeBots"
            assert recorded[4]["argumentsJson"] == '{"duration":5}'


def test_ui_invoke_request_failed_and_timeout_mark_uncertain_without_retry() -> None:
    invoke_calls = 0

    def handler(ws: ServerConnection) -> None:
        nonlocal invoke_calls
        try:
            for msg in ws:
                req = json.loads(msg)
                req_id = req["id"]
                method = req["method"]
                if method == "authenticate":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": _make_info_result("sess-inv")}))
                elif method == "ui.invoke":
                    invoke_calls += 1
                    ws.send(json.dumps({"id": req_id, "ok": False, "error": "REQUEST_FAILED: InvalidOperationException"}))
                elif method == "ui.click":
                    time.sleep(0.5)
        except ConnectionClosed:
            pass

    loc = UnityUILocator(framework="custom", automation_id="debug.panel")
    with _mock_ws_server(handler) as url:
        with UnityClient(url, connect_timeout=1.0, request_timeout=0.15) as client:
            client.authenticate(VALID_TOKEN)
            with pytest.raises(UnityCommandError) as exc_info:
                client.invoke_ui(loc, "doAction")
            assert "REQUEST_FAILED" in exc_info.value.error_code
            assert invoke_calls == 1
            assert client.is_uncertain is True
            assert client.is_connected is False

            with pytest.raises(UnityConnectionError, match="uncertain"):
                client.click_ui(loc)

        with UnityClient(url, connect_timeout=1.0, request_timeout=0.15) as client2:
            client2.authenticate(VALID_TOKEN)
            with pytest.raises(UnityTimeoutError):
                client2.click_ui(UnityUILocator(automation_id="home.play"))
            assert client2.is_uncertain is True
            assert client2.is_connected is False


def test_ui_methods_validation_errors() -> None:
    with _mock_ws_server(_standard_unity_handler) as url:
        with UnityClient(url) as client:
            client.authenticate(VALID_TOKEN)
            with pytest.raises(UnityProtocolError):
                client.get_hierarchy_children(offset=-1)
            with pytest.raises(UnityProtocolError):
                client.find_ui(offset=10001)
            with pytest.raises(UnityProtocolError):
                client.get_ui(UnityUILocator())
            with pytest.raises(UnityProtocolError):
                client.click_ui(UnityUILocator())
            with pytest.raises(UnityProtocolError):
                client.set_ui_text(UnityUILocator(name="Input"), "x" * 4097)
            with pytest.raises(UnityProtocolError):
                client.invoke_ui(UnityUILocator(framework="custom", automation_id="x"), "")


def test_logs_subscribe_receives_split_large_batches_within_frame_limit_via_mock_server() -> None:
    def handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                req_id = req["id"]
                method = req["method"]
                if method == "authenticate":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": _make_info_result("sess-split")}))
                elif method == "logs.subscribe":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": {"accepted": True}}))
                    # Simulate Unity splitting >1.4 MB of logs into multiple <512 KB event frames
                    big_msg = "X" * (300 * 1024)
                    for seq in range(1, 6):
                        ev = _make_log_event_payload(seq, big_msg)
                        ev["data"]["hasMore"] = seq < 5
                        ws.send(json.dumps(ev))
        except ConnectionClosed:
            pass

    with _mock_ws_server(handler) as url:
        with UnityClient(url) as client:
            client.authenticate(VALID_TOKEN)
            client.subscribe_logs(after_sequence=0)
            events = client.read_log_events(timeout=2.0, max_events=5)
            assert [e.data.entries[0].sequence for e in events] == [1, 2, 3, 4, 5]


def _make_log_event_payload(seq: int, message: str = "msg") -> dict:
    return {
        "eventName": "logs",
        "data": {
            "entries": [
                {
                    "sequence": seq,
                    "utc": "2026-12-11T06:20:00Z",
                    "level": "Log",
                    "type": "Log",
                    "message": message,
                    "stackTrace": "",
                    "threadId": 1,
                }
            ],
            "firstAvailableSequence": 1,
            "lastSequence": seq,
            "nextSequence": seq,
            "gap": False,
            "hasMore": False,
        },
    }


def test_subscribe_unsubscribe_and_interleaved_log_events_via_mock_server() -> None:
    recorded: list[dict] = []

    def handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                recorded.append(req)
                req_id = req["id"]
                method = req["method"]

                if method == "authenticate":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": _make_info_result("sess-log")}))
                elif method == "logs.subscribe":
                    assert "sessionId" not in req
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": {"accepted": True}}))
                    # Push an initial async event right after subscribe
                    ws.send(json.dumps(_make_log_event_payload(1, "initial")))
                elif method == "ping":
                    # Push multiple log events BEFORE the matching ping response
                    ws.send(json.dumps(_make_log_event_payload(2, "before-ping-1")))
                    ws.send(json.dumps(_make_log_event_payload(3, "before-ping-2")))
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": _make_info_result("sess-log")}))
                elif method == "logs.unsubscribe":
                    assert "sessionId" not in req
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": {"accepted": True}}))
        except ConnectionClosed:
            pass

    with _mock_ws_server(handler) as url:
        with UnityClient(url) as client:
            client.authenticate(VALID_TOKEN)

            sub_ack = client.subscribe_logs(after_sequence=0)
            assert sub_ack == UnityAcknowledgement(accepted=True)

            # Live wait for event 1
            live_events = client.read_log_events(timeout=1.0, max_events=1)
            assert len(live_events) == 1
            assert isinstance(live_events[0], UnityLogEvent)
            assert live_events[0].data.entries[0].sequence == 1

            # ping() should buffer events 2 & 3 and still return ping's response
            pong = client.ping()
            assert pong.session_id == "sess-log"

            # timeout=0 drains buffered events immediately in order
            buffered = client.read_log_events(timeout=0.0)
            assert [e.data.entries[0].sequence for e in buffered] == [2, 3]
            assert client.read_log_events(timeout=0.0) == []

            # Timeout returns empty list when no events arrive
            assert client.read_log_events(timeout=0.05) == []

            unsub_ack = client.unsubscribe_logs()
            assert unsub_ack == UnityAcknowledgement(accepted=True)

        # Close clears buffered events
        assert client.read_log_events(timeout=0.0) == []


def test_subscribe_auth_and_validation_and_close_clears_buffer() -> None:
    client = UnityClient("ws://127.0.0.1:8342/gamelifter")
    with pytest.raises(UnityConnectionError):
        client.subscribe_logs()

    with _mock_ws_server(_standard_unity_handler) as url:
        with UnityClient(url) as unauthed:
            with pytest.raises(UnityAuthenticationError):
                unauthed.subscribe_logs()
            with pytest.raises(UnityAuthenticationError):
                unauthed.unsubscribe_logs()

        with UnityClient(url) as authed:
            authed.authenticate(VALID_TOKEN)
            with pytest.raises(UnityProtocolError):
                authed.subscribe_logs(after_sequence=-1)
            with pytest.raises(UnityProtocolError):
                authed.read_log_events(timeout=-0.1)
            with pytest.raises(UnityProtocolError):
                authed.read_log_events(max_events=0)


def test_log_event_disconnect_malformed_and_buffer_limit() -> None:
    def disconnect_handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                if req["method"] == "authenticate":
                    ws.send(json.dumps({"id": req["id"], "ok": True, "error": None, "result": _make_info_result("sess-d")}))
                elif req["method"] == "logs.subscribe":
                    ws.send(json.dumps({"id": req["id"], "ok": True, "error": None, "result": {"accepted": True}}))
                    ws.close(1001, "Going away")
                    return
        except ConnectionClosed:
            pass

    with _mock_ws_server(disconnect_handler) as url:
        with UnityClient(url) as client:
            client.authenticate(VALID_TOKEN)
            client.subscribe_logs()
            with pytest.raises(UnityConnectionError):
                client.read_log_events(timeout=1.0)

    def malformed_and_overflow_handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                req_id = req["id"]
                method = req["method"]
                if method == "authenticate":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": _make_info_result("sess-m")}))
                elif method == "ping":
                    # Send 3 events (exceeding max_log_events=2) before ping reply
                    ws.send(json.dumps(_make_log_event_payload(1, "e1")))
                    ws.send(json.dumps(_make_log_event_payload(2, "e2")))
                    ws.send(json.dumps(_make_log_event_payload(3, "e3")))
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": _make_info_result("sess-m")}))
                elif method == "logs.subscribe":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": {"accepted": True}}))
                    ws.send(json.dumps({"eventName": "logs", "data": "corrupt"}))
        except ConnectionClosed:
            pass

    with _mock_ws_server(malformed_and_overflow_handler) as url:
        with UnityClient(url, max_log_events=2) as client:
            client.authenticate(VALID_TOKEN)
            with pytest.raises(UnityProtocolError, match="buffer limit"):
                client.ping()
            assert client.is_connected is False
            assert client.is_uncertain is False
            assert client.clear_log_events() == 0

        with UnityClient(url, max_log_events=2) as client2:
            client2.authenticate(VALID_TOKEN)
            client2.subscribe_logs()
            with pytest.raises(UnityProtocolError):
                client2.read_log_events(timeout=1.0)


def test_concurrent_operation_rejected_before_sending() -> None:
    in_flight = threading.Event()
    release_server = threading.Event()
    execute_calls = 0

    def handler(ws: ServerConnection) -> None:
        nonlocal execute_calls
        try:
            for msg in ws:
                req = json.loads(msg)
                req_id = req["id"]
                method = req["method"]
                if method == "authenticate":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": _make_info_result("sess-conc")}))
                elif method == "ping":
                    in_flight.set()
                    release_server.wait(timeout=2.0)
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": _make_info_result("sess-conc")}))
                elif method == "commands.execute":
                    execute_calls += 1
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": {"value": "{}"}}))
        except ConnectionClosed:
            pass

    with _mock_ws_server(handler) as url:
        with UnityClient(url, connect_timeout=1.0, request_timeout=2.0) as client:
            client.authenticate(VALID_TOKEN)

            thread_a_result: list[object] = []
            thread_b_error: list[BaseException] = []

            def run_a() -> None:
                thread_a_result.append(client.ping())

            def run_b() -> None:
                assert in_flight.wait(timeout=2.0)
                try:
                    client.execute_command("qa.mutate")
                except BaseException as exc:
                    thread_b_error.append(exc)
                finally:
                    release_server.set()

            ta = threading.Thread(target=run_a)
            tb = threading.Thread(target=run_b)
            ta.start()
            tb.start()
            ta.join(timeout=3.0)
            tb.join(timeout=3.0)

            assert len(thread_b_error) == 1
            assert isinstance(thread_b_error[0], UnityConnectionError)
            assert "Concurrent" in str(thread_b_error[0])
            assert execute_calls == 0
            assert len(thread_a_result) == 1


def test_buffer_overflow_during_mutating_request_marks_uncertain_and_closes() -> None:
    def handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                req_id = req["id"]
                method = req["method"]
                if method == "authenticate":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": _make_info_result("sess-ov-m")}))
                elif method == "commands.execute":
                    ws.send(json.dumps(_make_log_event_payload(1, "e1")))
                    ws.send(json.dumps(_make_log_event_payload(2, "e2")))
                    ws.send(json.dumps(_make_log_event_payload(3, "e3")))
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": {"value": "{}"}}))
        except ConnectionClosed:
            pass

    with _mock_ws_server(handler) as url:
        with UnityClient(url, max_log_events=2) as client:
            client.authenticate(VALID_TOKEN)
            with pytest.raises(UnityProtocolError, match="buffer limit"):
                client.execute_command("qa.mutate")

            assert client.is_connected is False
            assert client.is_uncertain is True
            with pytest.raises(UnityConnectionError, match="uncertain"):
                client.ping()


def test_buffer_overflow_during_read_log_events_closes_without_uncertain() -> None:
    def handler(ws: ServerConnection) -> None:
        try:
            for msg in ws:
                req = json.loads(msg)
                req_id = req["id"]
                method = req["method"]
                if method == "authenticate":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": _make_info_result("sess-ov-r")}))
                elif method == "logs.subscribe":
                    ws.send(json.dumps({"id": req_id, "ok": True, "error": None, "result": {"accepted": True}}))
                    ws.send(json.dumps(_make_log_event_payload(1, "e1")))
                    ws.send(json.dumps(_make_log_event_payload(2, "e2")))
                    ws.send(json.dumps(_make_log_event_payload(3, "e3")))
        except ConnectionClosed:
            pass

    with _mock_ws_server(handler) as url:
        with UnityClient(url, max_log_events=2) as client:
            client.authenticate(VALID_TOKEN)
            client.subscribe_logs()
            with pytest.raises(UnityProtocolError, match="buffer limit"):
                client.read_log_events(timeout=1.0)

            assert client.is_connected is False
            assert client.is_uncertain is False
