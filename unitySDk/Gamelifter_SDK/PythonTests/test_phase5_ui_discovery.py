import json
import os
import subprocess
import sys
import tempfile
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from test_ping_client import SimpleWebSocketClient, run_tests

EXE_PATH = os.environ.get("GAMELIFTER_VERIFY_EXE", "VerifySDK.exe")
SECRET_TOKEN = "phase5-ui-discovery-token"


def stop_server_deterministically(server: subprocess.Popen, timeout: float = 2.0) -> None:
    """Stops the standalone C# harness deterministically without waiting for all 220 update loops."""
    if server.poll() is not None:
        return
    try:
        server.terminate()
        server.wait(timeout=timeout)
    except subprocess.TimeoutExpired:
        try:
            server.kill()
            server.wait(timeout=1.0)
        except Exception:
            pass
    except Exception:
        pass


def test_ui_discovery_and_regressions():
    print("=== TEST 1: Phase 5 UI Element Discovery & Regressions ===")
    log_path = os.path.join(tempfile.gettempdir(), "server_phase5.log")
    err_path = os.path.join(tempfile.gettempdir(), "server_phase5.err")
    log_file = open(log_path, "w", encoding="utf-8")
    err_file = open(err_path, "w", encoding="utf-8")

    server = subprocess.Popen(
        [EXE_PATH, "8897", "/", "220", SECRET_TOKEN, "10.0", "default"],
        stdout=log_file,
        stderr=err_file,
        text=True,
    )
    time.sleep(0.4)

    try:
        url = "ws://127.0.0.1:8897/"
        client = SimpleWebSocketClient(url)
        client.connect()

        # 1. Authentication Enforcement: ui.find BEFORE authentication must be rejected
        unauth_ui = client.find_ui_element("PlayButton", req_id="ui-unauth")
        assert unauth_ui["id"] == "ui-unauth"
        assert unauth_ui["success"] is False
        assert unauth_ui["status"] == "error"
        assert "Unauthorized" in unauth_ui["error"]
        print("PASS: Unauthenticated 'ui.find' rejected with Unauthorized error.")

        # 2. Authenticate client
        auth_resp = client.authenticate(SECRET_TOKEN, req_id="auth-p5")
        assert auth_resp["success"] is True and auth_resp["status"] == "ok"
        print("PASS: Client authenticated successfully.")

        # 3. Regressions: Ping & Phase 4 GameObject Discovery
        client.send_text(json.dumps({"id": "ping-p5", "action": "ping"}))
        assert json.loads(client.receive_text())["message"] == "pong"
        go_resp = client.find_gameobject("MainCamera", req_id="go-p5")
        assert go_resp["success"] is True and go_resp["count"] == 1 and go_resp["objects"][0]["name"] == "MainCamera"
        print("PASS: [Regression] Ping and Phase 4 GameObject discovery still work.")

        # 4. Discover Button ("PlayButton") with child Text ("START GAME") and RectTransform coordinates
        btn_resp = client.find_ui_element("PlayButton", req_id="ui-btn")
        print("PlayButton response:", json.dumps(btn_resp))
        assert btn_resp["id"] == "ui-btn"
        assert btn_resp["status"] == "ok"
        assert btn_resp["success"] is True
        assert btn_resp["action"] == "ui.find"
        assert btn_resp["count"] == 1
        btn_el = btn_resp["uiElements"][0]
        assert btn_el["name"] == "PlayButton"
        assert btn_el["elementType"] == "Button"
        assert btn_el["path"] == "/Canvas/PlayButton"
        assert btn_el["parentName"] == "Canvas"
        assert btn_el["activeInHierarchy"] is True
        assert btn_el["interactable"] is True
        assert btn_el["text"] == "START GAME"
        assert btn_el["x"] == 120.0 and btn_el["y"] == -45.0
        assert btn_el["width"] == 200.0 and btn_el["height"] == 60.0
        print("PASS: Button ('PlayButton') discovered with child label text and RectTransform position/size.")

        # 5. Discover Text ("TitleText")
        txt_resp = client.find_ui_element("TitleText", req_id="ui-txt")
        assert txt_resp["success"] is True and txt_resp["count"] == 1
        txt_el = txt_resp["uiElements"][0]
        assert txt_el["elementType"] == "Text" and txt_el["text"] == "GameLifter Arena" and txt_el["path"] == "/Canvas/TitleText"
        print("PASS: Text ('TitleText') discovered with text='GameLifter Arena'.")

        # 6. Discover InputField ("UsernameInput")
        inp_resp = client.find_ui_element("UsernameInput", req_id="ui-inp")
        assert inp_resp["success"] is True and inp_resp["count"] == 1
        inp_el = inp_resp["uiElements"][0]
        assert inp_el["elementType"] == "InputField" and inp_el["text"] == "PlayerOne" and inp_el["interactable"] is True
        print("PASS: InputField ('UsernameInput') discovered with text='PlayerOne'.")

        # 7. Discover Toggle ("MuteToggle" - interactable=False, isOn=True -> text="true")
        tog_resp = client.find_ui_element("MuteToggle", req_id="ui-tog")
        assert tog_resp["success"] is True and tog_resp["count"] == 1
        tog_el = tog_resp["uiElements"][0]
        assert tog_el["elementType"] == "Toggle" and tog_el["text"] == "true" and tog_el["interactable"] is False
        print("PASS: Toggle ('MuteToggle') discovered with interactable=False and text='true'.")

        # 8. Discover Slider ("VolumeSlider" - value=0.75)
        sld_resp = client.find_ui_element("VolumeSlider", req_id="ui-sld")
        assert sld_resp["success"] is True and sld_resp["count"] == 1
        sld_el = sld_resp["uiElements"][0]
        assert sld_el["elementType"] == "Slider" and sld_el["text"] == "0.75" and sld_el["interactable"] is True
        print("PASS: Slider ('VolumeSlider') discovered with text='0.75'.")

        # 9. Discover Dropdown ("QualityDropdown" - selected option "High")
        drp_resp = client.find_ui_element("QualityDropdown", req_id="ui-drp")
        assert drp_resp["success"] is True and drp_resp["count"] == 1
        drp_el = drp_resp["uiElements"][0]
        assert drp_el["elementType"] == "Dropdown" and drp_el["text"] == "High" and drp_el["interactable"] is True
        print("PASS: Dropdown ('QualityDropdown') discovered with selected option text='High'.")

        # 10. Multiple matching UI elements ("ActionControl") & Type Filtering
        multi_resp = client.find_ui_element("ActionControl", req_id="ui-multi-all")
        print("Multiple ActionControl (unfiltered):", json.dumps(multi_resp))
        assert multi_resp["success"] is True
        assert multi_resp["count"] == 3  # PanelA/ActionControl has both Button and Text; PanelB/ActionControl has Text
        # Now filter by elementType="Button" -> only 1 match!
        filtered_btn = client.find_ui_element("ActionControl", element_type="Button", req_id="ui-multi-btn")
        print("Filtered ActionControl (Button only):", json.dumps(filtered_btn))
        assert filtered_btn["success"] is True
        assert filtered_btn["count"] == 1
        assert filtered_btn["uiElements"][0]["elementType"] == "Button"
        assert filtered_btn["uiElements"][0]["path"] == "/Canvas/PanelA/ActionControl"

        # Filter by full type name "UnityEngine.UI.Text" -> 2 matches
        filtered_txt = client.find_ui_element("ActionControl", element_type="UnityEngine.UI.Text", req_id="ui-multi-txt")
        assert filtered_txt["success"] is True and filtered_txt["count"] == 2
        print("PASS: Multiple matching UI elements and elementType filtering ('Button', 'UnityEngine.UI.Text') verified.")

        # 11. Unsupported UI Element Type Filter
        unsup_resp = client.find_ui_element("PlayButton", element_type="ScrollRect", req_id="ui-unsup")
        print("Unsupported type response:", json.dumps(unsup_resp))
        assert unsup_resp["id"] == "ui-unsup"
        assert unsup_resp["success"] is False
        assert unsup_resp["status"] == "error"
        assert "Unsupported UI element type 'ScrollRect'" in unsup_resp["error"]
        print("PASS: Unsupported UI element type ('ScrollRect') rejected with structured error.")

        # 12. Element Not Found
        not_found_ui = client.find_ui_element("NonExistentButton", req_id="ui-none")
        assert not_found_ui["id"] == "ui-none"
        assert not_found_ui["success"] is False
        assert "No UI element found matching name 'NonExistentButton'" in not_found_ui["error"]
        print("PASS: Non-existent UI element handled cleanly with error response.")

        # 13. Missing and Empty Name
        client.send_text(json.dumps({"id": "ui-missing-name", "action": "ui.find"}))
        missing_resp = json.loads(client.receive_text())
        assert missing_resp["success"] is False and "'name' field is required" in missing_resp["error"]

        empty_resp = client.find_ui_element("   ", req_id="ui-empty-name")
        assert empty_resp["success"] is False and "'name' field is required" in empty_resp["error"]
        print("PASS: Missing and empty 'name' fields rejected with clear error.")

        # 14. Invalid JSON
        client.send_text("{broken json")
        broken_resp = json.loads(client.receive_text())
        assert broken_resp["success"] is False and broken_resp["status"] == "error"
        print("PASS: Invalid JSON handled safely.")

        client.close()

        # Run test_ping_client.py CLI script against running server
        assert run_tests(url, SECRET_TOKEN) == 0, "test_ping_client.py failed!"

        # Deterministically stop the server process rather than waiting for all 220 update loops to expire
        stop_server_deterministically(server, timeout=2.0)
        log_file.close()
        err_file.close()

        with open(log_path, "r", encoding="utf-8") as f:
            out = f.read()
        with open(err_path, "r", encoding="utf-8") as f:
            err = f.read()

        assert SECRET_TOKEN not in out and SECRET_TOKEN not in err, "Token leaked in server logs!"
        assert "THREAD VIOLATION" not in err and "FAILED: Detected" not in err, f"Thread check failed:\n{out}\n{err}"
        print("PASS: Main-thread execution verified for all UI component lookups and logs (OffMainThreadLogCalls=0).")

    finally:
        stop_server_deterministically(server, timeout=2.0)
        try:
            log_file.close()
            err_file.close()
        except Exception:
            pass


def test_ui_discovery_provider_unavailable():
    print("\n=== TEST 2: UI Discovery Provider Unavailable Handling ===")
    log_path = os.path.join(tempfile.gettempdir(), "server_phase5_null.log")
    err_path = os.path.join(tempfile.gettempdir(), "server_phase5_null.err")
    log_file = open(log_path, "w", encoding="utf-8")
    err_file = open(err_path, "w", encoding="utf-8")

    server = subprocess.Popen(
        [EXE_PATH, "8898", "/", "100", SECRET_TOKEN, "10.0", "null_ui_provider"],
        stdout=log_file,
        stderr=err_file,
        text=True,
    )
    time.sleep(0.4)

    try:
        client = SimpleWebSocketClient("ws://127.0.0.1:8898/")
        client.connect()
        assert client.authenticate(SECRET_TOKEN)["success"] is True

        resp = client.find_ui_element("PlayButton", req_id="ui-null-provider")
        print("Unavailable UI provider response:", json.dumps(resp))
        assert resp["id"] == "ui-null-provider"
        assert resp["status"] == "error"
        assert resp["success"] is False
        assert "unavailable" in resp["error"].lower()
        client.close()
        print("PASS: Unavailable UI discovery provider handled safely with structured error response.")
    finally:
        stop_server_deterministically(server, timeout=2.0)
        try:
            log_file.close()
            err_file.close()
        except Exception:
            pass


if __name__ == "__main__":
    test_ui_discovery_and_regressions()
    test_ui_discovery_provider_unavailable()
    print("\nALL PHASE 5 UI ELEMENT DISCOVERY & REGRESSION TESTS PASSED!")

