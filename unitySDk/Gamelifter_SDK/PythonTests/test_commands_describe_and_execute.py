"""Live-endpoint validation script for `commands.describe` and `commands.execute` using the Python GameLifter SDK.

Run against a running Unity Editor Play Mode or Development APK (after `adb forward tcp:8342 tcp:8342`):
    .\SDk\.venv\Scripts\python.exe unitySDk\Gamelifter_SDK\PythonTests\test_commands_describe_and_execute.py --url ws://127.0.0.1:8342/gamelifter --token <QA_TOKEN>
"""

from __future__ import annotations

import argparse
import sys

from gamelifter import UnityClient, UnityCommandError


def run_batch5_checks(url: str, token: str) -> None:
    with UnityClient(url) as client:
        auth_info = client.authenticate(token)
        assert auth_info.session_id, "Expected non-empty sessionId."
        for cap in ("commands.list", "commands.describe", "commands.execute"):
            assert cap in auth_info.capabilities, (
                f"Expected '{cap}' in capabilities, got {auth_info.capabilities}"
            )

        # 1. Describe all registered commands
        descriptors = client.describe_commands()
        print(f"PASS: commands.describe returned {len(descriptors)} descriptor(s).")

        # 2. Execute first read-only command if one is registered (safe, non-mutating)
        read_only_cmd = next((d for d in descriptors if d.read_only), None)
        if read_only_cmd is not None:
            result = client.execute_command(read_only_cmd.name)
            print(f"PASS: commands.execute succeeded on read-only command {read_only_cmd.name!r} (value={result.value!r}).")
        else:
            print("SKIPPED: commands.execute live execution (no read-only custom commands registered in active game).")

        # 3. Verify NOT_FOUND on unknown command
        try:
            client.execute_command("__gamelifter_nonexistent_command__")
            raise AssertionError("Expected NOT_FOUND error for unknown command.")
        except UnityCommandError as exc:
            assert exc.error_code.startswith("NOT_FOUND"), f"Unexpected error code: {exc.error_code}"
        print("PASS: commands.execute returned NOT_FOUND for unknown command.")

    print("commands.describe and commands.execute live-endpoint checks PASSED.")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Validate Unity SDK commands.describe and commands.execute endpoints.")
    parser.add_argument("--url", default="ws://127.0.0.1:8342/gamelifter")
    parser.add_argument("--token", required=True)
    args = parser.parse_args(argv)
    run_batch5_checks(args.url, args.token)
    return 0


if __name__ == "__main__":
    sys.exit(main())
