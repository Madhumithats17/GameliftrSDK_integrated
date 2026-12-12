#!/usr/bin/env python3
"""
External WebSocket Test Client for GameLifter SDK (Milestones 1-8: Communication, Auth, Discovery, UI Interactions, Logging & Custom Commands).

Uses only the Python 3 standard library (socket, hashlib, base64, os, json, struct)
so it can run in any environment without requiring third-party pip packages.
"""

import argparse
import base64
import hashlib
import json
import os
import socket
import struct
import sys
from urllib.parse import urlparse


class SimpleWebSocketClient:
    """Minimal RFC 6455 WebSocket client built on Python's standard socket library."""

    def __init__(self, url: str, timeout: float = 5.0):
        parsed = urlparse(url)
        if parsed.scheme != "ws":
            raise ValueError(f"Only ws:// URLs are supported (got: {url})")
        self.host = parsed.hostname or "127.0.0.1"
        self.port = parsed.port or 8342
        self.path = parsed.path or "/gamelifter"
        self.timeout = timeout
        self.sock: socket.socket | None = None

    def connect(self) -> None:
        self.sock = socket.create_connection((self.host, self.port), timeout=self.timeout)
        key = base64.b64encode(os.urandom(16)).decode("ascii")
        handshake = (
            f"GET {self.path} HTTP/1.1\r\n"
            f"Host: {self.host}:{self.port}\r\n"
            f"Upgrade: websocket\r\n"
            f"Connection: Upgrade\r\n"
            f"Sec-WebSocket-Key: {key}\r\n"
            f"Sec-WebSocket-Version: 13\r\n\r\n"
        )
        self.sock.sendall(handshake.encode("ascii"))

        response = b""
        while b"\r\n\r\n" not in response:
            chunk = self.sock.recv(4096)
            if not chunk:
                raise ConnectionError("Server closed connection during WebSocket handshake.")
            response += chunk

        header_text = response.decode("ascii", errors="replace")
        if "101 Switching Protocols" not in header_text:
            raise ConnectionError(f"WebSocket handshake failed:\n{header_text}")

        expected_accept = base64.b64encode(
            hashlib.sha1((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode("ascii")).digest()
        ).decode("ascii")

        if expected_accept not in header_text:
            raise ConnectionError("Server returned an invalid Sec-WebSocket-Accept header.")

    def send_text(self, message: str) -> None:
        if not self.sock:
            raise ConnectionError("WebSocket is not connected.")

        payload = message.encode("utf-8")
        mask_key = os.urandom(4)

        header = bytearray()
        header.append(0x81)  # FIN=1, Opcode=0x1 (Text)

        length = len(payload)
        if length <= 125:
            header.append(0x80 | length)  # Mask bit set
        elif length <= 65535:
            header.append(0x80 | 126)
            header.extend(struct.pack("!H", length))
        else:
            header.append(0x80 | 127)
            header.extend(struct.pack("!Q", length))

        header.extend(mask_key)
        masked_payload = bytes(b ^ mask_key[i % 4] for i, b in enumerate(payload))
        self.sock.sendall(bytes(header) + masked_payload)

    def receive_frame(self) -> tuple[int, bytes]:
        """Receives the next raw WebSocket frame as (opcode, payload_bytes)."""
        if not self.sock:
            raise ConnectionError("WebSocket is not connected.")

        first_two = self._recv_exact(2)
        opcode = first_two[0] & 0x0F
        is_masked = (first_two[1] & 0x80) != 0
        length = first_two[1] & 0x7F

        if length == 126:
            length = struct.unpack("!H", self._recv_exact(2))[0]
        elif length == 127:
            length = struct.unpack("!Q", self._recv_exact(8))[0]

        mask_key = self._recv_exact(4) if is_masked else None
        payload = self._recv_exact(length)

        if is_masked and mask_key:
            payload = bytes(b ^ mask_key[i % 4] for i, b in enumerate(payload))

        return opcode, payload

    def receive_text(self) -> str:
        opcode, payload = self.receive_frame()
        if opcode == 0x8:
            close_code = struct.unpack("!H", payload[:2])[0] if len(payload) >= 2 else 1000
            reason = payload[2:].decode("utf-8", errors="replace") if len(payload) > 2 else ""
            raise ConnectionError(f"Server sent WebSocket close frame (code={close_code}, reason='{reason}').")
        return payload.decode("utf-8")

    def authenticate(self, token: str, req_id: str = "auth-001") -> dict:
        req = {"id": req_id, "action": "authenticate", "token": token}
        self.send_text(json.dumps(req))
        raw_resp = self.receive_text()
        return json.loads(raw_resp)

    def find_gameobject(self, name: str, req_id: str = "discover-001") -> dict:
        req = {"id": req_id, "action": "gameobject.find", "name": name}
        self.send_text(json.dumps(req))
        raw_resp = self.receive_text()
        return json.loads(raw_resp)

    def find_ui_element(self, name: str, element_type: str = "", req_id: str = "ui-discover-001") -> dict:
        req = {"id": req_id, "action": "ui.find", "name": name}
        if element_type:
            req["elementType"] = element_type
        self.send_text(json.dumps(req))
        raw_resp = self.receive_text()
        return json.loads(raw_resp)

    def interact_ui(
        self,
        operation: str,
        instance_id: int = 0,
        path: str = "",
        value: str | None = None,
        req_id: str = "ui-action-001",
    ) -> dict:
        req: dict = {"id": req_id, "action": "ui.interact", "operation": operation}
        if instance_id != 0:
            req["instanceId"] = instance_id
        if path:
            req["path"] = path
        if value is not None:
            req["value"] = value
        self.send_text(json.dumps(req))
        raw_resp = self.receive_text()
        return json.loads(raw_resp)

    def get_logs(
        self,
        level: str = "",
        limit: int = 50,
        source: str = "",
        req_id: str = "logs-001",
    ) -> dict:
        req: dict = {"id": req_id, "action": "logs.get", "limit": limit}
        if level:
            req["level"] = level
        if source:
            req["source"] = source
        self.send_text(json.dumps(req))
        raw_resp = self.receive_text()
        return json.loads(raw_resp)

    def invoke_custom_command(
        self,
        action: str,
        parameters: dict | str | None = None,
        req_id: str = "custom-001",
    ) -> dict:
        req: dict = {"id": req_id, "action": action}
        if parameters is not None:
            req["parameters"] = parameters
        self.send_text(json.dumps(req))
        raw_resp = self.receive_text()
        return json.loads(raw_resp)

    def close(self) -> None:
        if not self.sock:
            return
        try:
            # Send masked close frame (FIN=1, opcode=0x8, mask=1, len=0)
            self.sock.sendall(b"\x88\x80" + os.urandom(4))
        except OSError:
            pass
        finally:
            try:
                self.sock.close()
            except OSError:
                pass
            self.sock = None

    def _recv_exact(self, count: int) -> bytes:
        assert self.sock is not None
        buf = bytearray()
        while len(buf) < count:
            chunk = self.sock.recv(count - len(buf))
            if not chunk:
                raise ConnectionError("Connection closed while reading WebSocket frame.")
            buf.extend(chunk)
        return bytes(buf)


def run_tests(url: str, token: str = "test-secret-token") -> int:
    print(f"[TestClient] Connecting to GameLifter SDK at {url} ...")
    client = SimpleWebSocketClient(url)
    try:
        client.connect()
        print("[TestClient] Connected successfully!")

        # 0. Authenticate session first
        print("\n[TestClient] -> Sending Authenticate Request ...")
        auth_resp = client.authenticate(token, req_id="auth-001")
        print(f"[TestClient] <- Received Auth Response: {json.dumps(auth_resp)}")
        assert auth_resp.get("id") == "auth-001"
        assert auth_resp.get("status") == "ok"
        assert auth_resp.get("success") is True
        assert auth_resp.get("action") == "authenticate"
        assert auth_resp.get("message") == "Authentication successful"
        print("[TestClient] PASS: Client authentication verified.")

        # 1. Test structured JSON ping request
        ping_req = {"id": "req-001", "action": "ping"}
        raw_req = json.dumps(ping_req)
        print(f"\n[TestClient] -> Sending Ping Request: {raw_req}")
        client.send_text(raw_req)

        raw_resp = client.receive_text()
        print(f"[TestClient] <- Received Response:   {raw_resp}")
        resp = json.loads(raw_resp)

        assert resp.get("id") == "req-001", f"Expected id='req-001', got {resp.get('id')}"
        assert resp.get("status") == "ok", f"Expected status='ok', got {resp.get('status')}"
        assert resp.get("success") is True, f"Expected success=True, got {resp.get('success')}"
        assert resp.get("action") == "ping", f"Expected action='ping', got {resp.get('action')}"
        assert resp.get("message") == "pong", f"Expected message='pong', got {resp.get('message')}"
        print("[TestClient] PASS: Structured JSON ping -> pong verified.")

        # 2. Test GameObject discovery request ("MainCamera")
        print("\n[TestClient] -> Sending gameobject.find Request for 'MainCamera' ...")
        disc_resp = client.find_gameobject("MainCamera", req_id="discover-001")
        print(f"[TestClient] <- Received Discovery Response: {json.dumps(disc_resp)}")
        assert disc_resp.get("id") == "discover-001"
        assert disc_resp.get("status") == "ok"
        assert disc_resp.get("success") is True
        assert disc_resp.get("action") == "gameobject.find"
        assert disc_resp.get("count") == 1
        assert len(disc_resp.get("objects", [])) == 1
        assert disc_resp["objects"][0]["name"] == "MainCamera"
        print("[TestClient] PASS: GameObject discovery ('MainCamera') verified.")

        # 3. Test UI element discovery request ("PlayButton")
        print("\n[TestClient] -> Sending ui.find Request for 'PlayButton' ...")
        ui_resp = client.find_ui_element("PlayButton", req_id="ui-discover-001")
        print(f"[TestClient] <- Received UI Discovery Response: {json.dumps(ui_resp)}")
        assert ui_resp.get("id") == "ui-discover-001"
        assert ui_resp.get("status") == "ok"
        assert ui_resp.get("success") is True
        assert ui_resp.get("action") == "ui.find"
        assert ui_resp.get("count") == 1
        play_btn_info = ui_resp["uiElements"][0]
        assert play_btn_info["name"] == "PlayButton"
        assert play_btn_info["elementType"] == "Button"
        print("[TestClient] PASS: UI Element discovery ('PlayButton') verified.")

        # 4. Test UI interaction request (click 'PlayButton' by instanceId)
        print("\n[TestClient] -> Sending ui.interact ('click') on 'PlayButton' ...")
        click_resp = client.interact_ui(
            operation="click",
            instance_id=play_btn_info["instanceId"],
            req_id="ui-action-001",
        )
        print(f"[TestClient] <- Received UI Interaction Response: {json.dumps(click_resp)}")
        assert click_resp.get("id") == "ui-action-001"
        assert click_resp.get("status") == "ok"
        assert click_resp.get("success") is True
        assert click_resp.get("action") == "ui.interact"
        assert click_resp.get("operation") == "click"
        print("[TestClient] PASS: UI Interaction ('click' on 'PlayButton') verified.")

        # 5. Test Log Retrieval ('logs.get')
        print("\n[TestClient] -> Sending logs.get Request ...")
        logs_resp = client.get_logs(limit=20, req_id="logs-001")
        print(f"[TestClient] <- Received Logs Response (count={logs_resp.get('count')})")
        assert logs_resp.get("id") == "logs-001"
        assert logs_resp.get("status") == "ok"
        assert logs_resp.get("success") is True
        assert logs_resp.get("action") == "logs.get"
        assert logs_resp.get("count", 0) > 0
        print("[TestClient] PASS: Log retrieval ('logs.get') verified.")

        # 6. Test Custom Command ('game.get_score' if registered on test harness)
        print("\n[TestClient] -> Sending Custom Command ('game.get_score') ...")
        custom_resp = client.invoke_custom_command("game.get_score", parameters={}, req_id="custom-001")
        print(f"[TestClient] <- Received Custom Command Response: {json.dumps(custom_resp)}")
        assert custom_resp.get("id") == "custom-001"
        assert custom_resp.get("status") == "ok"
        assert custom_resp.get("success") is True
        assert custom_resp.get("action") == "game.get_score"
        print("[TestClient] PASS: Custom command ('game.get_score') verified.")

        # 7. Test unknown action error handling
        unknown_req = {"id": "req-002", "action": "non_existent_command"}
        raw_unknown = json.dumps(unknown_req)
        print(f"\n[TestClient] -> Sending Unknown Action: {raw_unknown}")
        client.send_text(raw_unknown)

        raw_err_resp = client.receive_text()
        print(f"[TestClient] <- Received Response:      {raw_err_resp}")
        err_resp = json.loads(raw_err_resp)

        assert err_resp.get("id") == "req-002"
        assert err_resp.get("status") == "error"
        assert err_resp.get("success") is False
        print("[TestClient] PASS: Unknown command error handling verified.")

        # 8. Test malformed JSON error handling
        malformed = "{bad json"
        print(f"\n[TestClient] -> Sending Malformed JSON: {malformed}")
        client.send_text(malformed)

        raw_mal_resp = client.receive_text()
        print(f"[TestClient] <- Received Response:      {raw_mal_resp}")
        mal_resp = json.loads(raw_mal_resp)

        assert mal_resp.get("status") == "error"
        assert mal_resp.get("success") is False
        print("[TestClient] PASS: Malformed JSON error handling verified.")

        print("\n[TestClient] ALL COMMUNICATION, AUTH, DISCOVERY, INTERACTION, LOGGING & CUSTOM COMMAND TESTS PASSED!")
        return 0

    except Exception as exc:
        print(f"\n[TestClient] ERROR: {exc}", file=sys.stderr)
        return 1
    finally:
        client.close()


def main() -> int:
    parser = argparse.ArgumentParser(description="Test GameLifter SDK WebSocket authentication, discovery, UI interactions, logging, and custom commands.")
    parser.add_argument("--url", default="ws://127.0.0.1:8342/gamelifter", help="WebSocket URL of the GameLifter SDK endpoint.")
    parser.add_argument("--token", default="test-secret-token", help="Authentication token configured on the SDK.")
    args = parser.parse_args()
    return run_tests(args.url, args.token)


if __name__ == "__main__":
    sys.exit(main())
