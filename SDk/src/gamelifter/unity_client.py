"""Synchronous WebSocket client for Unity GameLifter SDK Protocol 1.0."""

from __future__ import annotations

from collections import deque
from contextlib import ExitStack
import threading
import time
from typing import Any
from urllib.parse import urlparse

from websockets.exceptions import ConnectionClosed, InvalidHandshake, InvalidURI, WebSocketException
from websockets.sync.client import ClientConnection, connect as ws_connect

from gamelifter.exceptions import (
    ConfigurationError,
    UnityAuthenticationError,
    UnityCommandError,
    UnityConnectionError,
    UnityProtocolError,
    UnityTimeoutError,
)
from gamelifter.logging import get_logger
from gamelifter.unity_protocol import (
    MAX_LOG_LIMIT,
    MAX_UI_OFFSET,
    MAX_UI_VALUE_LENGTH,
    MIN_LOG_LIMIT,
    UnityAcknowledgement,
    UnityCommandDescriptor,
    UnityCommandResult,
    UnityHierarchyPage,
    UnityLogEvent,
    UnityLogPage,
    UnityRequest,
    UnityResponse,
    UnitySessionInfo,
    UnityUIElement,
    UnityUILocator,
    UnityUIPage,
    parse_incoming_frame,
    redact_json_text,
    serialize_command_arguments,
    serialize_ui_value,
    validate_command_name,
)

_logger = get_logger("unity_client")

DEFAULT_UNITY_WS_URL = "ws://127.0.0.1:8342/gamelifter"
DEFAULT_MAX_LOG_EVENTS = 1000


class UnityClient:
    """Reusable synchronous WebSocket client for Unity GameLifter SDK (Protocol 1.0)."""

    def __init__(
        self,
        url: str = DEFAULT_UNITY_WS_URL,
        *,
        connect_timeout: float = 10.0,
        request_timeout: float = 15.0,
        max_log_events: int = DEFAULT_MAX_LOG_EVENTS,
    ) -> None:
        if not isinstance(url, str) or not url.strip():
            raise ConfigurationError("WebSocket url must be a non-empty string.")
        parsed = urlparse(url.strip())
        if parsed.scheme not in ("ws", "wss") or not parsed.hostname:
            raise ConfigurationError(
                f"Invalid WebSocket url '{url}'. Expected ws:// or wss:// with a valid host."
            )
        if (
            isinstance(connect_timeout, bool)
            or not isinstance(connect_timeout, (int, float))
            or connect_timeout <= 0
        ):
            raise ConfigurationError("connect_timeout must be a positive number.")
        if (
            isinstance(request_timeout, bool)
            or not isinstance(request_timeout, (int, float))
            or request_timeout <= 0
        ):
            raise ConfigurationError("request_timeout must be a positive number.")
        if (
            isinstance(max_log_events, bool)
            or not isinstance(max_log_events, int)
            or max_log_events <= 0
        ):
            raise ConfigurationError("max_log_events must be a positive integer.")

        self._url = url.strip()
        self._connect_timeout = float(connect_timeout)
        self._request_timeout = float(request_timeout)
        self._max_log_events = max_log_events
        self._ws: ClientConnection | None = None
        self._exit_stack: ExitStack | None = None
        self._session_info: UnitySessionInfo | None = None
        self._uncertain: bool = False
        self._described_read_only: dict[str, bool] = {}
        self._log_events: deque[UnityLogEvent] = deque()
        self._io_lock = threading.Lock()

    @property
    def url(self) -> str:
        """Return the configured Unity WebSocket URL."""
        return self._url

    @property
    def is_connected(self) -> bool:
        """Return True when the WebSocket connection is currently open."""
        if self._ws is None:
            return False
        return self._ws.close_code is None

    @property
    def session_id(self) -> str | None:
        """Return the active authenticated session ID, or None if not authenticated."""
        return self._session_info.session_id if self._session_info is not None else None

    @property
    def session_info(self) -> UnitySessionInfo | None:
        """Return the latest authenticated session metadata, if available."""
        return self._session_info

    @property
    def is_uncertain(self) -> bool:
        """Return True if a mutating request failed mid-flight with an unknown outcome."""
        return self._uncertain

    def __enter__(self) -> UnityClient:
        self.connect()
        return self

    def __exit__(self, *args: object) -> None:
        self.close()

    def connect(self) -> None:
        """Open a WebSocket connection to the Unity GameLifter SDK endpoint."""
        if self.is_connected:
            return

        _logger.info("Connecting to Unity SDK at %s", self._url)
        stack = ExitStack()
        try:
            self._ws = stack.enter_context(
                ws_connect(
                    self._url,
                    open_timeout=self._connect_timeout,
                    close_timeout=2.0,
                    proxy=None,
                )
            )
            self._exit_stack = stack
            self._session_info = None
            self._uncertain = False
            self._described_read_only.clear()
            self._log_events.clear()
            _logger.info("Connected to Unity SDK at %s", self._url)
        except TimeoutError as exc:
            stack.close()
            raise UnityTimeoutError("connect", self._connect_timeout) from exc
        except (InvalidURI, InvalidHandshake, WebSocketException, OSError) as exc:
            stack.close()
            raise UnityConnectionError(
                f"Failed to connect to Unity SDK at '{self._url}': {exc}"
            ) from exc

    def authenticate(self, token: str) -> UnitySessionInfo:
        """Authenticate the current WebSocket connection using the configured QA token."""
        if not self.is_connected:
            raise UnityConnectionError("Cannot authenticate: WebSocket is not connected.")
        if not isinstance(token, str) or not token.strip():
            raise UnityAuthenticationError("Authentication token must be a non-empty string.")

        req = UnityRequest(method="authenticate", params={"token": token})
        try:
            resp = self._send_and_receive(req, timeout=self._connect_timeout)
        except UnityConnectionError as exc:
            self.close()
            raise UnityAuthenticationError(f"Authentication failed: {exc}") from exc

        if not resp.ok:
            self.close()
            raise UnityAuthenticationError(
                f"Authentication rejected by Unity SDK: {resp.error}"
            )

        info = UnitySessionInfo.from_dict(resp.result)
        self._session_info = info
        _logger.info(
            "Authenticated with Unity SDK (protocol=%s, sessionId=%s)",
            info.protocol_version,
            info.session_id,
        )
        return info

    def ping(self) -> UnitySessionInfo:
        """Send a Protocol 1.0 `ping` request and return updated session/capability info."""
        self._ensure_ready_for_session_command()
        resp = self.request("ping", require_session=False, mutating=False)
        info = UnitySessionInfo.from_dict(resp.result)
        self._session_info = info
        return info

    def request(
        self,
        method: str,
        *,
        require_session: bool = False,
        mutating: bool = False,
        **params: Any,
    ) -> UnityResponse:
        """Send a Protocol 1.0 request, validate the reply envelope, and raise on `ok: false`."""
        if self._uncertain:
            raise UnityConnectionError(
                "Unity client connection is in an uncertain state after a failed mutating request; reconnect before continuing."
            )
        if not self.is_connected:
            raise UnityConnectionError("Cannot send request: WebSocket is not connected.")

        payload_params = dict(params)
        if require_session:
            if self._session_info is None:
                raise UnityAuthenticationError(
                    "Client must authenticate before sending session-scoped commands."
                )
            payload_params["sessionId"] = self._session_info.session_id

        req = UnityRequest(method=method, params=payload_params)
        resp = self._send_and_receive(req, timeout=self._request_timeout, mutating=mutating)
        if not resp.ok:
            error_code = resp.error or "UNKNOWN_ERROR"
            if mutating and error_code.startswith("REQUEST_FAILED:"):
                self._uncertain = True
                self.close()
            elif error_code == "COMMAND_LIMIT_RECONNECT":
                self.close()
            raise UnityCommandError(
                error_code,
                method=req.method,
                request_id=req.id,
            )
        return resp

    def list_commands(self) -> list[str]:
        """Retrieve all registered Unity command names via `commands.list`."""
        self._ensure_ready_for_session_command()
        resp = self.request("commands.list", require_session=False, mutating=False)
        if not isinstance(resp.result, dict) or not isinstance(resp.result.get("commands"), list):
            raise UnityProtocolError("Invalid 'commands.list' response: expected 'result.commands' list.")
        raw_commands = resp.result["commands"]
        if not all(isinstance(name, str) for name in raw_commands):
            raise UnityProtocolError("Invalid 'commands.list' response: command names must be strings.")
        return list(raw_commands)

    def describe_commands(self) -> list[UnityCommandDescriptor]:
        """Retrieve metadata descriptors for described Unity commands via `commands.describe`."""
        self._ensure_ready_for_session_command()
        resp = self.request("commands.describe", require_session=False, mutating=False)
        if not isinstance(resp.result, dict) or not isinstance(resp.result.get("commands"), list):
            raise UnityProtocolError("Invalid 'commands.describe' response: expected 'result.commands' list.")
        descriptors = [UnityCommandDescriptor.from_dict(item) for item in resp.result["commands"]]
        self._described_read_only = {desc.name: desc.read_only for desc in descriptors}
        return descriptors

    def execute_command(
        self,
        command: str,
        arguments: dict[str, Any] | str | None = None,
        *,
        read_only: bool | None = None,
    ) -> UnityCommandResult:
        """Execute a registered Unity command via `commands.execute` (always sends `sessionId`)."""
        self._ensure_ready_for_session_command()
        command_name = validate_command_name(command)
        args_json = serialize_command_arguments(arguments)

        if command_name in self._described_read_only:
            verified_read_only = self._described_read_only[command_name]
            if read_only is True and not verified_read_only:
                raise UnityProtocolError(
                    f"Command '{command_name}' is declared non-read-only by the Unity server "
                    "and cannot be overridden with read_only=True."
                )
            is_read_only = verified_read_only
        elif read_only is not None:
            is_read_only = bool(read_only)
        else:
            is_read_only = False

        resp = self.request(
            "commands.execute",
            require_session=True,
            mutating=not is_read_only,
            command=command_name,
            argumentsJson=args_json,
        )
        return UnityCommandResult.from_dict(resp.result)

    def get_logs(self, *, after_sequence: int = 0, limit: int = 32) -> UnityLogPage:
        """Retrieve buffered Unity/SDK logs via `logs.get`."""
        self._ensure_ready_for_session_command()
        if isinstance(after_sequence, bool) or not isinstance(after_sequence, int) or after_sequence < 0:
            raise UnityProtocolError("after_sequence must be a non-negative integer.")
        if (
            isinstance(limit, bool)
            or not isinstance(limit, int)
            or limit < MIN_LOG_LIMIT
            or limit > MAX_LOG_LIMIT
        ):
            raise UnityProtocolError(
                f"limit must be an integer between {MIN_LOG_LIMIT} and {MAX_LOG_LIMIT}."
            )

        resp = self.request(
            "logs.get",
            require_session=False,
            mutating=False,
            afterSequence=after_sequence,
            limit=limit,
        )
        return UnityLogPage.from_dict(resp.result)

    def subscribe_logs(self, *, after_sequence: int = 0) -> UnityAcknowledgement:
        """Subscribe to real-time `logs` push events via `logs.subscribe` (auth required, no sessionId)."""
        self._ensure_ready_for_session_command()
        if isinstance(after_sequence, bool) or not isinstance(after_sequence, int) or after_sequence < 0:
            raise UnityProtocolError("after_sequence must be a non-negative integer.")

        resp = self.request(
            "logs.subscribe",
            require_session=False,
            mutating=False,
            afterSequence=after_sequence,
        )
        return UnityAcknowledgement.from_dict(resp.result)

    def unsubscribe_logs(self) -> UnityAcknowledgement:
        """Unsubscribe from real-time `logs` push events via `logs.unsubscribe` (auth required, no sessionId)."""
        self._ensure_ready_for_session_command()
        resp = self.request(
            "logs.unsubscribe",
            require_session=False,
            mutating=False,
        )
        return UnityAcknowledgement.from_dict(resp.result)

    def read_log_events(
        self,
        *,
        timeout: float = 0.0,
        max_events: int | None = None,
    ) -> list[UnityLogEvent]:
        """Drain buffered log events first, then optionally wait up to `timeout` seconds for new ones."""
        if isinstance(timeout, bool) or not isinstance(timeout, (int, float)) or timeout < 0:
            raise UnityProtocolError("timeout must be a non-negative number.")
        if max_events is not None and (
            isinstance(max_events, bool) or not isinstance(max_events, int) or max_events <= 0
        ):
            raise UnityProtocolError("max_events must be a positive integer or None.")

        events: list[UnityLogEvent] = []
        while self._log_events and (max_events is None or len(events) < max_events):
            events.append(self._log_events.popleft())

        if timeout <= 0 or (max_events is not None and len(events) >= max_events):
            return events

        if not self._io_lock.acquire(blocking=False):
            raise UnityConnectionError(
                "Concurrent WebSocket operations are not supported on UnityClient."
            )
        try:
            if self._uncertain:
                raise UnityConnectionError(
                    "Unity client connection is in an uncertain state after a failed mutating request; reconnect before continuing."
                )
            if not self.is_connected:
                raise UnityConnectionError("Cannot read log events: WebSocket is not connected.")

            deadline = time.monotonic() + float(timeout)
            while max_events is None or len(events) < max_events:
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                try:
                    frame = self._recv_next_frame(timeout=remaining, context="logs.event")
                except TimeoutError:
                    break
                except ConnectionClosed as exc:
                    close_code = exc.rcvd.code if exc.rcvd is not None else None
                    close_reason = exc.rcvd.reason if exc.rcvd is not None else None
                    raise UnityConnectionError(
                        f"Unity WebSocket closed while reading log events (code={close_code}, reason={close_reason!r})."
                    ) from exc
                except (WebSocketException, OSError) as exc:
                    raise UnityConnectionError(
                        f"Unity WebSocket transport error while reading log events: {exc}"
                    ) from exc

                if isinstance(frame, UnityLogEvent):
                    if len(events) >= self._max_log_events:
                        self.close()
                        raise UnityProtocolError(
                            f"Log event buffer limit ({self._max_log_events}) exceeded while reading log events."
                        )
                    events.append(frame)
                else:
                    raise UnityProtocolError(
                        f"Unexpected response frame (id={frame.id!r}) received while reading log events."
                    )
        finally:
            self._io_lock.release()

        return events

    def clear_log_events(self) -> int:
        """Clear and return the count of buffered asynchronous log events."""
        count = len(self._log_events)
        self._log_events.clear()
        return count

    def get_hierarchy_children(
        self,
        parent_id: int = 0,
        offset: int = 0,
    ) -> UnityHierarchyPage:
        """Retrieve scene/DontDestroyOnLoad GameObject roots or direct children via `hierarchy.children`."""
        self._ensure_ready_for_session_command()
        if isinstance(parent_id, bool) or not isinstance(parent_id, int):
            raise UnityProtocolError("parent_id must be an integer.")
        if isinstance(offset, bool) or not isinstance(offset, int) or offset < 0:
            raise UnityProtocolError("offset must be a non-negative integer.")

        resp = self.request(
            "hierarchy.children",
            require_session=False,
            mutating=False,
            parentId=parent_id,
            offset=offset,
        )
        return UnityHierarchyPage.from_dict(resp.result)

    def find_ui(
        self,
        locator: UnityUILocator | None = None,
        offset: int = 0,
        snapshot_id: str | None = None,
    ) -> UnityUIPage:
        """Discover UI elements (snapshot-paginated) via `ui.find` (always sends `sessionId`)."""
        self._ensure_ready_for_session_command()
        if locator is not None and not isinstance(locator, UnityUILocator):
            raise UnityProtocolError("locator must be a UnityUILocator or None.")
        if (
            isinstance(offset, bool)
            or not isinstance(offset, int)
            or offset < 0
            or offset > MAX_UI_OFFSET
        ):
            raise UnityProtocolError(
                f"offset must be an integer between 0 and {MAX_UI_OFFSET}."
            )
        if snapshot_id is not None and not isinstance(snapshot_id, str):
            raise UnityProtocolError("snapshot_id must be a string or None.")

        params: dict[str, Any] = {"offset": offset}
        if locator is not None and not locator.is_empty():
            params["locator"] = locator.to_dict()
        if snapshot_id:
            params["snapshotId"] = snapshot_id

        resp = self.request(
            "ui.find",
            require_session=True,
            mutating=False,
            **params,
        )
        return UnityUIPage.from_dict(resp.result)

    def get_ui(self, locator: UnityUILocator) -> UnityUIElement:
        """Retrieve a single unique UI element via `ui.get` (always sends `sessionId`)."""
        self._ensure_ready_for_session_command()
        validated_locator = self._require_non_empty_locator(locator)
        resp = self.request(
            "ui.get",
            require_session=True,
            mutating=False,
            locator=validated_locator.to_dict(),
        )
        return UnityUIElement.from_dict(resp.result)

    def click_ui(self, locator: UnityUILocator) -> UnityAcknowledgement:
        """Click a UI control via `ui.click` (returns delivery acknowledgement only)."""
        self._ensure_ready_for_session_command()
        validated_locator = self._require_non_empty_locator(locator)
        resp = self.request(
            "ui.click",
            require_session=True,
            mutating=True,
            locator=validated_locator.to_dict(),
        )
        return UnityAcknowledgement.from_dict(resp.result)

    def set_ui_text(self, locator: UnityUILocator, value: str) -> UnityAcknowledgement:
        """Set text on an InputField/TextField via `ui.setText` (returns delivery acknowledgement only)."""
        self._ensure_ready_for_session_command()
        validated_locator = self._require_non_empty_locator(locator)
        if not isinstance(value, str):
            raise UnityProtocolError("value must be a string.")
        if len(value) > MAX_UI_VALUE_LENGTH:
            raise UnityProtocolError(
                f"value exceeds {MAX_UI_VALUE_LENGTH} characters."
            )
        resp = self.request(
            "ui.setText",
            require_session=True,
            mutating=True,
            locator=validated_locator.to_dict(),
            value=value,
        )
        return UnityAcknowledgement.from_dict(resp.result)

    def set_ui_value(
        self,
        locator: UnityUILocator,
        value: str | bool | int | float,
    ) -> UnityAcknowledgement:
        """Set value on a Toggle/Slider/Scrollbar/Dropdown via `ui.setValue` (returns delivery acknowledgement only)."""
        self._ensure_ready_for_session_command()
        validated_locator = self._require_non_empty_locator(locator)
        serialized_value = serialize_ui_value(value)
        resp = self.request(
            "ui.setValue",
            require_session=True,
            mutating=True,
            locator=validated_locator.to_dict(),
            value=serialized_value,
        )
        return UnityAcknowledgement.from_dict(resp.result)

    def invoke_ui(
        self,
        locator: UnityUILocator,
        action: str,
        arguments: dict[str, Any] | str | None = None,
    ) -> UnityAcknowledgement:
        """Invoke a custom interaction action via `ui.invoke` (returns delivery acknowledgement only)."""
        self._ensure_ready_for_session_command()
        validated_locator = self._require_non_empty_locator(locator)
        action_name = validate_command_name(action)
        args_json = serialize_command_arguments(arguments)
        resp = self.request(
            "ui.invoke",
            require_session=True,
            mutating=True,
            locator=validated_locator.to_dict(),
            action=action_name,
            argumentsJson=args_json,
        )
        return UnityAcknowledgement.from_dict(resp.result)

    @staticmethod
    def _require_non_empty_locator(locator: UnityUILocator) -> UnityUILocator:
        if not isinstance(locator, UnityUILocator):
            raise UnityProtocolError("locator must be a UnityUILocator.")
        if locator.is_empty():
            raise UnityProtocolError("locator must specify at least one matching field or instance_id.")
        return locator

    def _ensure_ready_for_session_command(self) -> None:
        if self._uncertain:
            raise UnityConnectionError(
                "Unity client connection is in an uncertain state after a failed mutating request; reconnect before continuing."
            )
        if not self.is_connected:
            raise UnityConnectionError("Cannot send request: WebSocket is not connected.")
        if self._session_info is None:
            raise UnityAuthenticationError(
                "Client must authenticate before sending commands."
            )

    def close(self) -> None:
        """Close the WebSocket connection cleanly and clear session and buffered event state."""
        stack = self._exit_stack
        self._exit_stack = None
        self._ws = None
        self._session_info = None
        self._log_events.clear()
        if stack is not None:
            try:
                stack.close()
            except WebSocketException as exc:
                _logger.debug("Ignoring WebSocket close error: %s", exc)
            _logger.info("Closed Unity SDK WebSocket connection")

    def _buffer_log_event(self, event: UnityLogEvent, *, mutating: bool = False) -> None:
        if len(self._log_events) >= self._max_log_events:
            if mutating:
                self._uncertain = True
            self.close()
            raise UnityProtocolError(
                f"Log event buffer limit ({self._max_log_events}) exceeded; "
                "connection closed because incoming log events could not be buffered."
            )
        self._log_events.append(event)

    def _recv_next_frame(self, *, timeout: float, context: str) -> UnityResponse | UnityLogEvent:
        """Single controlled WebSocket receive path classifying responses and async events (caller holds _io_lock)."""
        if self._ws is None or not self.is_connected:
            raise UnityConnectionError("WebSocket is not connected.")

        raw_reply = self._ws.recv(timeout=timeout)

        if not isinstance(raw_reply, str):
            raise UnityProtocolError(
                f"Expected JSON text frame from Unity SDK during '{context}', got {type(raw_reply).__name__}."
            )

        _logger.debug("Received Unity frame: %s", redact_json_text(raw_reply))
        return parse_incoming_frame(raw_reply)

    def _send_and_receive(
        self,
        req: UnityRequest,
        *,
        timeout: float,
        mutating: bool = False,
    ) -> UnityResponse:
        if not self._io_lock.acquire(blocking=False):
            raise UnityConnectionError(
                "Concurrent WebSocket operations are not supported on UnityClient."
            )
        sent = False
        try:
            if self._ws is None or not self.is_connected:
                raise UnityConnectionError("WebSocket is not connected.")

            _logger.debug("Sending Unity request: %s", req.to_log_json())
            deadline = time.monotonic() + timeout
            self._ws.send(req.to_json())
            sent = True
            while True:
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise TimeoutError("Request deadline exceeded.")
                frame = self._recv_next_frame(timeout=remaining, context=req.method)
                if isinstance(frame, UnityLogEvent):
                    self._buffer_log_event(frame, mutating=mutating)
                    continue
                if frame.id != req.id:
                    raise UnityProtocolError(
                        f"Response id mismatch for '{req.method}': expected '{req.id}', got '{frame.id}'."
                    )
                return frame
        except TimeoutError as exc:
            if sent and mutating:
                self._uncertain = True
                self.close()
            raise UnityTimeoutError(req.method, timeout) from exc
        except ConnectionClosed as exc:
            if sent and mutating:
                self._uncertain = True
                self.close()
            close_code = exc.rcvd.code if exc.rcvd is not None else None
            close_reason = exc.rcvd.reason if exc.rcvd is not None else None
            raise UnityConnectionError(
                f"Unity WebSocket closed during '{req.method}' (code={close_code}, reason={close_reason!r})."
            ) from exc
        except (WebSocketException, OSError) as exc:
            if sent and mutating:
                self._uncertain = True
                self.close()
            raise UnityConnectionError(
                f"Unity WebSocket transport error during '{req.method}': {exc}"
            ) from exc
        finally:
            self._io_lock.release()
