"""Live-endpoint validation script for `logs.unsubscribe` and `commands.list` using the Python GameLifter SDK.

Run against a running Unity Editor Play Mode or Development APK (after `adb forward tcp:8342 tcp:8342`):
    .\SDk\.venv\Scripts\python.exe unitySDk\Gamelifter_SDK\PythonTests\test_logs_unsubscribe_and_commands_list.py --url ws://127.0.0.1:8342/gamelifter --token <QA_TOKEN>
"""

from __future__ import annotations

import argparse
import sys

from gamelifter import UnityAcknowledgement, UnityClient


def run_batch4_checks(url: str, token: str) -> None:
    with UnityClient(url) as client:
        auth_info = client.authenticate(token)
        assert auth_info.session_id, "Expected non-empty sessionId."
        assert "logs.unsubscribe" in auth_info.capabilities, (
            f"Expected 'logs.unsubscribe' in capabilities, got {auth_info.capabilities}"
        )
        assert "commands.list" in auth_info.capabilities, (
            f"Expected 'commands.list' in capabilities, got {auth_info.capabilities}"
        )

        # 1. Subscribe then unsubscribe; verify socket remains usable
        sub_ack = client.subscribe_logs(after_sequence=0)
        assert sub_ack == UnityAcknowledgement(accepted=True)

        unsub_ack = client.unsubscribe_logs()
        assert unsub_ack == UnityAcknowledgement(accepted=True)
        print("PASS: logs.unsubscribe acknowledged without closing WebSocket.")

        # 2. Verify commands.list works on the same connection after unsubscribe
        commands = client.list_commands()
        assert isinstance(commands, list) and all(isinstance(c, str) for c in commands)
        print(f"PASS: commands.list returned {len(commands)} command(s): {commands}")

    print("logs.unsubscribe and commands.list live-endpoint checks PASSED.")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Validate Unity SDK logs.unsubscribe and commands.list endpoints.")
    parser.add_argument("--url", default="ws://127.0.0.1:8342/gamelifter")
    parser.add_argument("--token", required=True)
    args = parser.parse_args(argv)
    run_batch4_checks(args.url, args.token)
    return 0


if __name__ == "__main__":
    sys.exit(main())
