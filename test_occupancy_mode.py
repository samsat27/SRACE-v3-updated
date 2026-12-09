"""
SRACE-v3 occupancy-mode and camera-token tests.

Run:
    python test_occupancy_mode.py

Checks:
  - default mode is blind; /health and /room_state report it
  - blind:  POST /set_occupancy -> 403
  - preset: POST /set_occupancy -> 200 and reaches the state after /step
  - POST /camera_occupancy without / with a wrong token -> 401
  - POST /camera_occupancy with the token, then /step ->
    state updated with occupancy_source == "camera"
  - an invalid SRACE_OCCUPANCY_MODE value refuses to start
"""

import os

TOKEN = "test-camera-token-occupancy-mode"

os.environ["SRACE_CAMERA_TOKEN"] = TOKEN

from fastapi.testclient import TestClient

from backend.api import app

CAMERA_BODY = {
    "counts": {
        "Z1": 1, "Z2": 0, "Z3": 0,
        "Z4": 3, "Z5": 5, "Z6": 0
    },
    "outside": 2
}

# counts_to_occupancy maps Z1..Z6 onto the backend zone order.
CAMERA_ZONE_PEOPLE = [0, 0, 0, 5, 1, 3]


def set_mode_env(mode):

    if mode is None:
        os.environ.pop("SRACE_OCCUPANCY_MODE", None)
    else:
        os.environ["SRACE_OCCUPANCY_MODE"] = mode


def check_camera(client, expected_mode):

    # Missing token
    response = client.post(
        "/camera_occupancy",
        json=CAMERA_BODY
    )
    assert response.status_code == 401, response.text

    # Wrong token
    response = client.post(
        "/camera_occupancy",
        json=CAMERA_BODY,
        headers={"X-SRACE-Camera-Token": "wrong-token"}
    )
    assert response.status_code == 401, response.text

    # Rejected posts must not have changed anything
    state = client.get("/room_state").json()
    assert state["total_people"] == 0
    assert state["occupancy_source"] != "camera"

    print(f"[PASS] {expected_mode}: /camera_occupancy 401 without / with wrong token")

    # Correct token
    response = client.post(
        "/camera_occupancy",
        json=CAMERA_BODY,
        headers={"X-SRACE-Camera-Token": TOKEN}
    )
    assert response.status_code == 200, response.text
    assert response.json()["zone_people"] == CAMERA_ZONE_PEOPLE

    response = client.post("/step")
    assert response.status_code == 200, response.text

    state = client.get("/room_state").json()
    assert state["occupancy_source"] == "camera"
    assert state["total_people"] == 9
    assert state["outside_detections"] == 2
    assert state["occupancy_mode"] == expected_mode
    assert state["metrics"]["steps"] == 1

    by_index = {
        zone["index"]: zone["occupancy"]
        for zone in state["zones"]
    }
    assert [by_index[i] for i in range(6)] == CAMERA_ZONE_PEOPLE

    print(f"[PASS] {expected_mode}: token + /step -> occupancy_source=camera, 9 people")


def test_blind_default():

    set_mode_env(None)

    with TestClient(app) as client:

        health = client.get("/health").json()
        assert health["occupancy_mode"] == "blind", health

        state = client.get("/room_state").json()
        assert state["occupancy_mode"] == "blind"

        print("[PASS] blind is the default; reported by /health and /room_state")

        response = client.post(
            "/set_occupancy",
            json={"zone_people": [1, 1, 1, 1, 1, 1]}
        )
        assert response.status_code == 403, response.text
        assert "blind" in response.json()["detail"].lower()

        state = client.get("/room_state").json()
        assert state["total_people"] == 0
        assert not state["occupancy_pending"]

        print("[PASS] blind: POST /set_occupancy -> 403, state unchanged")

        check_camera(client, "blind")


def test_preset():

    set_mode_env("preset")

    with TestClient(app) as client:

        assert client.get("/health").json()["occupancy_mode"] == "preset"

        response = client.post(
            "/set_occupancy",
            json={"zone_people": [0, 0, 0, 5, 1, 3]}
        )
        assert response.status_code == 200, response.text

        client.post("/step")

        state = client.get("/room_state").json()
        assert state["total_people"] == 9
        assert state["occupancy_source"] == "manual"
        assert state["occupancy_mode"] == "preset"

        print("[PASS] preset: POST /set_occupancy -> 200 and applied after /step")

        client.post("/reset", json={"seed": 42})

        check_camera(client, "preset")


def test_invalid_mode():

    set_mode_env("cheat")

    try:
        with TestClient(app):
            pass
    except RuntimeError as error:
        assert "SRACE_OCCUPANCY_MODE" in str(error)
        print("[PASS] invalid SRACE_OCCUPANCY_MODE refuses to start")
    else:
        raise AssertionError("invalid mode was accepted")
    finally:
        set_mode_env(None)


def main():

    print("=" * 75)
    print("SRACE-v3 OCCUPANCY MODE / CAMERA TOKEN TEST")
    print("=" * 75)

    test_blind_default()
    test_preset()
    test_invalid_mode()

    print("=" * 75)
    print("ALL OCCUPANCY MODE TESTS PASSED")
    print("=" * 75)


if __name__ == "__main__":
    main()
