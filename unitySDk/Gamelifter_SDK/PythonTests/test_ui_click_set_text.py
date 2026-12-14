"""Live-endpoint validation script for `ui.click` and `ui.setText` using the Python GameLifter SDK.

Run against a running Unity Editor Play Mode or Development APK (after `adb forward tcp:8342 tcp:8342`):
    .\SDk\.venv\Scripts\python.exe unitySDk\Gamelifter_SDK\PythonTests\test_ui_click_set_text.py --url ws://127.0.0.1:8342/gamelifter --token <QA_TOKEN>
"""

from __future__ import annotations

import argparse
import sys

from gamelifter import UnityAcknowledgement, UnityClient, UnityCommandError, UnityUILocator

SAFE_BUTTON_KEYWORDS = ("settings", "option", "info", "help", "about", "mute", "sound", "audio", "back", "close")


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


def run_ui_click_set_text_checks(url: str, token: str, button_name: str | None = None) -> None:
    with UnityClient(url) as client:
        auth_info = client.authenticate(token)
        assert auth_info.session_id, "Expected non-empty sessionId."
        assert "ui.click" in auth_info.capabilities, (
            f"Expected 'ui.click' in capabilities, got {auth_info.capabilities}"
        )
        assert "ui.setText" in auth_info.capabilities, (
            f"Expected 'ui.setText' in capabilities, got {auth_info.capabilities}"
        )

        # 1. Discover interactable Buttons and pick only a safe non-gameplay button (or explicit --button-name)
        all_buttons = _find_all_ugui(client, "Button")
        buttons = [b for b in all_buttons if b.active and b.interactable]
        print(f"Active/interactable uGUI Buttons ({len(buttons)} of {len(all_buttons)} total):")
        for b in buttons:
            print(f"  - name={b.name!r}, instanceId={b.instance_id}, path={b.path!r}")

        if button_name:
            target_btn = next((b for b in buttons if b.name == button_name), None)
        else:
            target_btn = next(
                (b for b in buttons if any(k in b.name.lower() for k in SAFE_BUTTON_KEYWORDS)),
                None,
            )

        if target_btn is not None:
            ack = client.click_ui(UnityUILocator(instance_id=target_btn.instance_id))
            assert ack == UnityAcknowledgement(accepted=True), f"Unexpected click ack: {ack}"
            print(f"PASS: ui.click succeeded on safe button {target_btn.name!r} (instanceId={target_btn.instance_id}).")
        elif button_name:
            inactive_match = next((b for b in all_buttons if b.name == button_name), None)
            if inactive_match is not None:
                print(
                    f"SKIPPED: ui.click live execution (button {button_name!r} was discovered at {inactive_match.path!r} "
                    f"with active={inactive_match.active}, interactable={inactive_match.interactable}, so it is not clickable)."
                )
            else:
                print(
                    f"SKIPPED: ui.click live execution (button {button_name!r} was not found among {len(all_buttons)} discovered uGUI Buttons)."
                )
        else:
            print(
                f"SKIPPED: ui.click live execution (found {len(buttons)} active/interactable Button(s), "
                "none matched safe non-gameplay heuristics; pass --button-name to target a specific safe button)."
            )

        # 2. Discover interactable InputFields (legacy uGUI InputField + TMP_InputField), set text, and restore original text
        all_inputs = _find_all_ugui(client, "InputField") + _find_all_ugui(client, "TMP_InputField")
        inputs = [i for i in all_inputs if i.active and i.interactable]
        print(f"Active/interactable InputFields ({len(inputs)} of {len(all_inputs)} total):")
        for inp in inputs:
            print(f"  - name={inp.name!r}, type={inp.type!r}, instanceId={inp.instance_id}, path={inp.path!r}")

        if inputs:
            target_input = inputs[0]
            original_text = target_input.text
            loc = UnityUILocator(instance_id=target_input.instance_id)
            try:
                ack = client.set_ui_text(loc, "GameLifterTest")
                assert ack == UnityAcknowledgement(accepted=True), f"Unexpected setText ack: {ack}"
                updated = client.get_ui(loc)
                assert updated.text == "GameLifterTest", f"Expected updated text 'GameLifterTest', got {updated.text!r}"
                print(
                    f"PASS: ui.setText succeeded on {target_input.type} {target_input.name!r} "
                    f"(instanceId={target_input.instance_id})."
                )
            finally:
                client.set_ui_text(loc, original_text)
        else:
            inactive_summary = ", ".join(f"{i.name!r} (active={i.active}, interactable={i.interactable})" for i in all_inputs)
            detail = f" Discovered inactive/non-interactable: [{inactive_summary}]" if inactive_summary else ""
            print(
                "SKIPPED: ui.setText live execution (no active, interactable InputField or TMP_InputField "
                f"found in active scene.{detail})"
            )

        # 3. Verify NOT_FOUND on nonexistent locator for both methods
        missing_loc = UnityUILocator(name="__GameLifter_NonExistent_UI_Control__")
        for label, fn in (("ui.click", lambda: client.click_ui(missing_loc)), ("ui.setText", lambda: client.set_ui_text(missing_loc, "x"))):
            try:
                fn()
                raise AssertionError(f"Expected NOT_FOUND error for {label}.")
            except UnityCommandError as exc:
                assert exc.error_code.startswith("NOT_FOUND"), f"Unexpected {label} error code: {exc.error_code}"
        print("PASS: NOT_FOUND verified for both ui.click and ui.setText.")

    print("ui.click and ui.setText live-endpoint checks PASSED.")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Validate Unity SDK ui.click and ui.setText endpoints.")
    parser.add_argument("--url", default="ws://127.0.0.1:8342/gamelifter")
    parser.add_argument("--token", required=True)
    parser.add_argument("--button-name", default=None, help="Optional safe Button GameObject name to click.")
    args = parser.parse_args(argv)
    run_ui_click_set_text_checks(args.url, args.token, button_name=args.button_name)
    return 0


if __name__ == "__main__":
    sys.exit(main())
