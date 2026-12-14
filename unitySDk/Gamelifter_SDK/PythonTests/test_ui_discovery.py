"""Live-endpoint validation script for `ui.find` and `ui.get` using the Python GameLifter SDK.

Run against a running Unity Editor Play Mode or Development APK (after `adb forward tcp:8342 tcp:8342`):
    .\SDk\.venv\Scripts\python.exe unitySDk\Gamelifter_SDK\PythonTests\test_ui_discovery.py --url ws://127.0.0.1:8342/gamelifter --token <QA_TOKEN>
"""

from __future__ import annotations

import argparse
import sys

from gamelifter import UnityClient, UnityCommandError, UnityUILocator


def run_ui_discovery_checks(url: str, token: str) -> None:
    with UnityClient(url) as client:
        auth_info = client.authenticate(token)
        assert auth_info.session_id, "Expected non-empty sessionId."
        assert "ui.find" in auth_info.capabilities, (
            f"Expected 'ui.find' in capabilities, got {auth_info.capabilities}"
        )
        assert "ui.get" in auth_info.capabilities, (
            f"Expected 'ui.get' in capabilities, got {auth_info.capabilities}"
        )

        # 1. Paginate all discovered uGUI elements via ui.find
        elements = []
        offset = 0
        snapshot_id = None
        while True:
            page = client.find_ui(UnityUILocator(framework="ugui"), offset=offset, snapshot_id=snapshot_id)
            if snapshot_id is None:
                snapshot_id = page.snapshot_id
            elements.extend(page.elements)
            if not page.has_more:
                assert page.complete is True, "Expected complete=True on final page."
                break
            assert page.next_offset > offset, "nextOffset must advance when hasMore is True."
            offset = page.next_offset

        print(f"ui.find discovered {len(elements)} uGUI element(s).")
        if elements:
            first = elements[0]
            print(f"First UI element: name={first.name!r}, type={first.type!r}, instanceId={first.instance_id}, path={first.path!r}")

            # 2. Fetch the exact same element via ui.get using instanceId
            fetched = client.get_ui(UnityUILocator(instance_id=first.instance_id))
            assert fetched.instance_id == first.instance_id
            assert fetched.path == first.path
            assert fetched.type == first.type
            print(f"ui.get verified unique lookup for instanceId={fetched.instance_id}.")

        # 3. Verify missing element returns structured NOT_FOUND error
        try:
            client.get_ui(UnityUILocator(name="__GameLifter_NonExistent_UI_Element__"))
            raise AssertionError("Expected NOT_FOUND error for nonexistent UI element.")
        except UnityCommandError as exc:
            assert exc.error_code.startswith("NOT_FOUND"), f"Unexpected error code: {exc.error_code}"

    print("ui.find and ui.get live-endpoint checks PASSED.")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Validate Unity SDK ui.find and ui.get endpoints.")
    parser.add_argument("--url", default="ws://127.0.0.1:8342/gamelifter")
    parser.add_argument("--token", required=True)
    args = parser.parse_args(argv)
    run_ui_discovery_checks(args.url, args.token)
    return 0


if __name__ == "__main__":
    sys.exit(main())
