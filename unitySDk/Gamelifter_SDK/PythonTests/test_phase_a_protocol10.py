"""Phase A Protocol 1.0 live-endpoint validation script using the Python GameLifter SDK.

Run against a running Unity Editor Play Mode or Development APK (after `adb forward tcp:8342 tcp:8342`):
    python PythonTests/test_phase_a_protocol10.py --url ws://127.0.0.1:8342/gamelifter --token <QA_TOKEN>
"""

from __future__ import annotations

import argparse
import sys

from gamelifter import UnityAuthenticationError, UnityClient, UnityCommandError


def run_phase_a_checks(url: str, token: str) -> None:
    # 1. Valid connection + invalid token rejection
    with UnityClient(url) as client:
        try:
            client.authenticate(token + "-invalid")
            raise AssertionError("Expected invalid token to be rejected.")
        except UnityAuthenticationError:
            pass

    # 2. Valid connection + auth + sessionId generation + ping retention
    with UnityClient(url) as client:
        auth_info = client.authenticate(token)
        assert auth_info.protocol_version == "1.0", f"Unexpected protocolVersion: {auth_info.protocol_version}"
        assert auth_info.session_id, "Expected non-empty sessionId from authenticate."

        ping_info = client.ping()
        assert ping_info.protocol_version == "1.0"
        assert ping_info.session_id == auth_info.session_id, "Ping must retain the authenticated sessionId."

        # 3. Unknown method returns structured ok=false error envelope
        try:
            client.request("phase_a.nonexistent")
            raise AssertionError("Expected unknown method to raise UnityCommandError.")
        except UnityCommandError as exc:
            assert exc.error_code, "Expected non-empty error code."

    print("Phase A Protocol 1.0 live-endpoint checks PASSED.")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Validate Unity SDK Phase A Protocol 1.0 endpoint.")
    parser.add_argument("--url", default="ws://127.0.0.1:8342/gamelifter")
    parser.add_argument("--token", required=True)
    args = parser.parse_args(argv)
    run_phase_a_checks(args.url, args.token)
    return 0


if __name__ == "__main__":
    sys.exit(main())
