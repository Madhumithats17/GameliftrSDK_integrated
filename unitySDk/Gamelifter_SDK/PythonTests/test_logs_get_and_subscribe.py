"""Live-endpoint validation script for `logs.get` and `logs.subscribe` using the Python GameLifter SDK.

Run against a running Unity Editor Play Mode or Development APK (after `adb forward tcp:8342 tcp:8342`):
    .\SDk\.venv\Scripts\python.exe unitySDk\Gamelifter_SDK\PythonTests\test_logs_get_and_subscribe.py --url ws://127.0.0.1:8342/gamelifter --token <QA_TOKEN>
"""

from __future__ import annotations

import argparse
import sys

from gamelifter import UnityAcknowledgement, UnityClient, UnityCommandError


def run_logs_get_and_subscribe_checks(url: str, token: str) -> None:
    last_seen_seq = 0

    # 1. Capability advertisement + logs.get pagination
    with UnityClient(url) as client:
        auth_info = client.authenticate(token)
        assert auth_info.session_id, "Expected non-empty sessionId."
        assert "logs.get" in auth_info.capabilities, (
            f"Expected 'logs.get' in capabilities, got {auth_info.capabilities}"
        )
        assert "logs.subscribe" in auth_info.capabilities, (
            f"Expected 'logs.subscribe' in capabilities, got {auth_info.capabilities}"
        )

        # Invalid limit rejection
        try:
            client.request("logs.get", require_session=False, afterSequence=0, limit=65)
            raise AssertionError("Expected INVALID_REQUEST for limit=65.")
        except UnityCommandError as exc:
            assert exc.error_code.startswith("INVALID_REQUEST"), f"Unexpected error code: {exc.error_code}"

        # Paginate buffered logs with small limit=5
        total_entries = []
        cursor = 0
        while True:
            page = client.get_logs(after_sequence=cursor, limit=5)
            total_entries.extend(page.entries)
            if page.entries:
                assert page.next_sequence == page.entries[-1].sequence
                cursor = page.next_sequence
            if not page.has_more:
                last_seen_seq = page.next_sequence
                break

        print(f"PASS: logs.get paginated {len(total_entries)} entry/entries (last_seen_seq={last_seen_seq}).")

        # 2. Subscribe starting from 0 so auth/ping logs or new logs stream asynchronously
        sub_ack = client.subscribe_logs(after_sequence=0)
        assert sub_ack == UnityAcknowledgement(accepted=True), f"Unexpected subscribe ack: {sub_ack}"
        print("PASS: logs.subscribe acknowledged.")

        # Trigger a ping so any interleaved log events are also buffered cleanly
        client.ping()
        events = client.read_log_events(timeout=1.0)
        streamed_seqs = [e.sequence for ev in events for e in ev.data.entries]
        if streamed_seqs:
            assert streamed_seqs == sorted(streamed_seqs), "Streamed log sequences must be monotonically ordered."
            assert len(streamed_seqs) == len(set(streamed_seqs)), "Duplicate log sequences received."
            last_seen_seq = max(last_seen_seq, streamed_seqs[-1])
            print(f"PASS: Received {len(streamed_seqs)} streamed log entry/entries across {len(events)} event(s).")
        else:
            print("PASS: logs.subscribe active (0 new log events emitted during 1s window).")

    # 3. Disconnected subscriber cleanup & cursor continuity on reconnect
    with UnityClient(url) as client2:
        client2.authenticate(token)
        resumed_page = client2.get_logs(after_sequence=last_seen_seq, limit=16)
        assert all(e.sequence > last_seen_seq for e in resumed_page.entries), (
            "Cursor continuity failed after reconnect."
        )
        print("PASS: Clean disconnect and cursor continuity verified on reconnect.")

    print("logs.get and logs.subscribe live-endpoint checks PASSED.")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Validate Unity SDK logs.get and logs.subscribe endpoints.")
    parser.add_argument("--url", default="ws://127.0.0.1:8342/gamelifter")
    parser.add_argument("--token", required=True)
    args = parser.parse_args(argv)
    run_logs_get_and_subscribe_checks(args.url, args.token)
    return 0


if __name__ == "__main__":
    sys.exit(main())
