"""Live-endpoint validation script for `ui.setValue` and `ui.invoke` using the Python GameLifter SDK.

Run against a running Unity Editor Play Mode or Development APK (after `adb forward tcp:8342 tcp:8342`):
    .\SDk\.venv\Scripts\python.exe unitySDk\Gamelifter_SDK\PythonTests\test_ui_set_value_and_invoke.py --url ws://127.0.0.1:8342/gamelifter --token <QA_TOKEN>
"""

from __future__ import annotations

import argparse
import sys

from gamelifter import UnityAcknowledgement, UnityClient, UnityCommandError, UnityUILocator


def _find_all_ugui(client: UnityClient, element_type: str | None = None):
    elements = []
    offset = 0
    snapshot_id = None
    locator = UnityUILocator(framework="ugui", type=element_type)
    while True:
        page = client.find_ui(locator, offset=offset, snapshot_id=snapshot_id)
        if snapshot_id is None:
            snapshot_id = page.snapshot_id
        elements.extend(page.elements)
        if not page.has_more:
            break
        offset = page.next_offset
    return elements


def run_ui_set_value_and_invoke_checks(url: str, token: str) -> None:
    with UnityClient(url) as client:
        auth_info = client.authenticate(token)
        assert auth_info.session_id, "Expected non-empty sessionId."
        assert "ui.setValue" in auth_info.capabilities, (
            f"Expected 'ui.setValue' in capabilities, got {auth_info.capabilities}"
        )
        assert "ui.invoke" in auth_info.capabilities, (
            f"Expected 'ui.invoke' in capabilities, got {auth_info.capabilities}"
        )

        # 1. Check for supported value controls (Toggle, Slider, Dropdown)
        value_controls = (
            _find_all_ugui(client, "Toggle")
            + _find_all_ugui(client, "Slider")
            + _find_all_ugui(client, "Dropdown")
        )
        active_controls = [c for c in value_controls if c.active and c.interactable]
        if active_controls:
            target = active_controls[0]
            loc = UnityUILocator(instance_id=target.instance_id)
            original_value = target.value
            if target.type == "Toggle":
                new_value: str | bool = original_value.lower() != "true"
            elif target.type == "Slider":
                new_value = original_value
            else:
                new_value = original_value
            try:
                ack = client.set_ui_value(loc, new_value)
                assert ack == UnityAcknowledgement(accepted=True), f"Unexpected setValue ack: {ack}"
                print(
                    f"PASS: ui.setValue succeeded on {target.type} {target.name!r} "
                    f"(instanceId={target.instance_id})."
                )
            finally:
                if original_value:
                    restore_val: str | bool = (
                        original_value.lower() == "true" if target.type == "Toggle" else original_value
                    )
                    client.set_ui_value(loc, restore_val)
        else:
            print(
                f"SKIPPED: ui.setValue live execution (found {len(value_controls)} Toggle/Slider/Dropdown "
                "control(s) in active scene; 0 active and interactable)."
            )

        # 2. Verify NOT_FOUND on nonexistent locator for both ui.setValue and ui.invoke
        missing_loc = UnityUILocator(name="__GameLifter_NonExistent_UI_Control__")
        for label, fn in (
            ("ui.setValue", lambda: client.set_ui_value(missing_loc, "true")),
            ("ui.invoke", lambda: client.invoke_ui(missing_loc, "testAction", {"k": 1})),
        ):
            try:
                fn()
                raise AssertionError(f"Expected NOT_FOUND error for {label}.")
            except UnityCommandError as exc:
                assert exc.error_code.startswith("NOT_FOUND"), f"Unexpected {label} error code: {exc.error_code}"
        print("PASS: NOT_FOUND verified for both ui.setValue and ui.invoke.")

    # 3. Verify ui.invoke rejects unregistered action with REQUEST_FAILED (without mutating game state)
    with UnityClient(url) as client:
        client.authenticate(token)
        all_ugui = _find_all_ugui(client)
        active_el = next((e for e in all_ugui if e.active and e.interactable), None)
        if active_el is not None:
            try:
                client.invoke_ui(
                    UnityUILocator(instance_id=active_el.instance_id),
                    "__gamelifter_unregistered_action__",
                    {"probe": True},
                )
                raise AssertionError("Expected REQUEST_FAILED for unregistered ui.invoke action.")
            except UnityCommandError as exc:
                assert exc.error_code.startswith("REQUEST_FAILED:"), (
                    f"Expected REQUEST_FAILED for unregistered action, got: {exc.error_code}"
                )
            print(
                f"PASS: ui.invoke rejected unregistered action on {active_el.name!r} with REQUEST_FAILED."
            )
        else:
            print("SKIPPED: ui.invoke unregistered-action check (no active/interactable uGUI element found).")

    print("ui.setValue and ui.invoke live-endpoint checks PASSED.")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Validate Unity SDK ui.setValue and ui.invoke endpoints.")
    parser.add_argument("--url", default="ws://127.0.0.1:8342/gamelifter")
    parser.add_argument("--token", required=True)
    args = parser.parse_args(argv)
    run_ui_set_value_and_invoke_checks(args.url, args.token)
    return 0


if __name__ == "__main__":
    sys.exit(main())
