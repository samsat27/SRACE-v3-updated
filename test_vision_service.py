"""
SRACE-v3 vision service tests.

Run:
    python test_vision_service.py

Checks:
  - importing vision.zones / vision.detector / vision.service loads no model
    (no torch / ultralytics import) and writes no files
  - zone assignment against a synthetic pinhole ceiling camera matches the
    backend zone geometry (ZONE_ORDER), incl. OUTSIDE and a resized frame
  - POST /frame replies with exactly {frame_id, posted}, never counts
  - counts reach the backend's /camera_occupancy with the camera token and
    the backend applies them on /step (occupancy_source == camera)
  - backend down -> 502 {frame_id, posted: false}; no token -> 503
  - bad image -> 400 ack; bad frame_id -> 422
  - GET /health reports model, device, counters and latency
  - config/camera_calib_unity.json (once Unity wrote it) is self-consistent:
    every projected floor point maps back to its room position within 3 cm
"""

import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path

import cv2
import numpy as np

ROOT = Path(__file__).resolve().parent

TOKEN = "test-camera-token-vision-service"

failures = []


def check(condition, message):
    if not condition:
        failures.append(message)
    print(("PASS " if condition else "FAIL ") + message)


# ----------------------------------------------------------------------
# 1. Import has no side effects

frame_dir = ROOT / "Logs" / "vision_frames"
before = sorted(frame_dir.rglob("*")) if frame_dir.exists() else []

probe = subprocess.run(
    [sys.executable, "-c",
     "import sys, vision.zones, vision.detector, vision.service;"
     "print(int('ultralytics' in sys.modules), int('torch' in sys.modules))"],
    cwd=ROOT, capture_output=True, text=True,
)
check(probe.returncode == 0, "vision modules import cleanly" + ("" if probe.returncode == 0 else ": " + probe.stderr[-400:]))
check(probe.stdout.strip() == "0 0", f"importing vision loads neither ultralytics nor torch (got {probe.stdout.strip()!r})")
after = sorted(frame_dir.rglob("*")) if frame_dir.exists() else []
check(before == after, "importing vision writes no frame files")

# ----------------------------------------------------------------------
# 2. Synthetic pinhole camera

from core.occupancy_adapter import ZONE_ORDER
from vision.zones import OUTSIDE, ZoneAssigner

W, D = 10.8, 7.6
IMG_W, IMG_H = 1280, 720


def look_at_camera(position, target, fov_v_deg):
    position = np.asarray(position, float)
    forward = np.asarray(target, float) - position
    forward /= np.linalg.norm(forward)
    up_world = np.array([0.0, 1.0, 0.0])
    right = np.cross(up_world, forward)
    right /= np.linalg.norm(right)
    up = np.cross(forward, right)
    f = (IMG_H / 2) / np.tan(np.radians(fov_v_deg) / 2)

    def project(x, y, z=0.0):
        # Room (x, y) -> Unity world (x, 0, y)
        p = np.array([x, z, y]) - position
        cx, cy, cz = p @ right, p @ up, p @ forward
        assert cz > 0
        return IMG_W / 2 + f * cx / cz, IMG_H / 2 - f * cy / cz

    return project


# Front-right corner, high, looking across the room.
project = look_at_camera((W - 0.15, 2.71, 0.15), (W * 0.35, 0.0, D * 0.6), 80.0)

floor_room = [[x, y] for x in (0, W / 2, W) for y in (0, D / 3, 2 * D / 3, D)]
floor_px = [list(project(x, y)) for x, y in floor_room]
corners = [list(project(x, y)) for x, y in ((0, 0), (W, 0), (W, D), (0, D))]

calibration = {
    "image_width": IMG_W,
    "image_height": IMG_H,
    "room_width": W,
    "room_depth": D,
    "n_zone_cols": 2,
    "n_zone_rows": 3,
    "calibration_points": corners,
    "floor_points_room": floor_room,
    "floor_points_px": floor_px,
}

assigner = ZoneAssigner.from_calibration(calibration)


def expected_label(x, y):
    if x < 0 or x > W or y < 0 or y > D:
        return OUTSIDE
    col = min(1, int(x / (W / 2)))
    row = min(2, int(y / (D / 3)))
    return ZONE_ORDER[row * 2 + col]


rng = np.random.default_rng(7)
wrong = 0
samples = 0
for _ in range(400):
    x, y = rng.uniform(0.05, W - 0.05), rng.uniform(0.05, D - 0.05)
    # stay 3 cm away from zone boundaries
    if min(abs(x - W / 2), abs(y - D / 3), abs(y - 2 * D / 3)) < 0.03:
        continue
    px, py = project(x, y)
    samples += 1
    if assigner.assign(px, py) != expected_label(x, y):
        wrong += 1
check(samples > 300 and wrong == 0, f"synthetic camera: {samples - wrong}/{samples} feet in the right zone")

outside_points = [(-1.0, 3.0), (W + 0.5, 2.0), (5.0, D + 1.0)]
check(all(assigner.assign(*project(x, y)) == OUTSIDE for x, y in outside_points),
      "feet outside the room -> OUTSIDE")

# Same geometry on a frame half the calibration size.
px, py = project(2.0, 6.5)
check(assigner.assign(px / 2, py / 2, IMG_W // 2, IMG_H // 2) == expected_label(2.0, 6.5),
      "resized frame is scaled back to calibration pixels")

check(set(ZONE_ORDER) == {"Z1", "Z2", "Z3", "Z4", "Z5", "Z6"}, "ZONE_ORDER covers Z1..Z6")

# ----------------------------------------------------------------------
# 3. Service over HTTP, with a fake detector and the real backend app

os.environ["SRACE_CAMERA_TOKEN"] = TOKEN
os.environ.pop("SRACE_OCCUPANCY_MODE", None)

from fastapi.testclient import TestClient

import vision.service as service
from backend.api import app as backend_app

tmp = Path(tempfile.mkdtemp(prefix="srace_vision_test_"))
calib_file = tmp / "calib.json"
calib_file.write_text(json.dumps(calibration), encoding="utf-8")
service.FRAME_DIR = tmp / "frames"

# People standing at known room points: 2 in Z1, 1 in Z4, 3 in Z5, 1 in the corridor.
PEOPLE = [(1.0, 6.5), (4.0, 7.0), (8.0, 6.8), (6.5, 3.0), (7.5, 4.5), (9.0, 3.5), (-1.0, 3.0)]
EXPECTED_COUNTS = {"Z1": 2, "Z2": 0, "Z3": 0, "Z4": 1, "Z5": 3, "Z6": 0}
EXPECTED_OUTSIDE = 1


class FakeDetector:
    device = "cpu"
    device_name = "fake"

    def detect(self, image):
        h, w = image.shape[:2]
        out = []
        for x, y in PEOPLE:
            fx, fy = project(x, y)
            fx, fy = fx * w / IMG_W, fy * h / IMG_H
            out.append({"box": [fx - 20, fy - 120, fx + 20, fy], "conf": 0.9, "foot": [fx, fy]})
        return out


class BackendClientPoster:
    """Posts to the real backend app through a TestClient."""

    def __init__(self, client):
        self.client = client
        self.calls = []
        self.down = False

    def post(self, counts, outside, token):
        self.calls.append((dict(counts), outside, token))
        if self.down:
            return False, "backend unreachable: ConnectError"
        r = self.client.post("/camera_occupancy", json={"counts": counts, "outside": outside},
                             headers={service.CAMERA_TOKEN_HEADER: token})
        return r.status_code == 200, f"backend HTTP {r.status_code}"


ok, jpeg = cv2.imencode(".jpg", np.full((IMG_H, IMG_W, 3), 128, np.uint8))
JPEG = jpeg.tobytes()

with TestClient(backend_app) as backend:
    poster = BackendClientPoster(backend)
    settings = service.Settings(model="fake.pt", calib=str(calib_file), save_every=1)
    vision_app = service.create_app(settings, detector_factory=lambda s: FakeDetector(),
                                    poster_factory=lambda s: poster)

    with TestClient(vision_app) as client:
        r = client.post("/frame", params={"frame_id": "test_000001"}, content=JPEG,
                        headers={"Content-Type": "image/jpeg"})
        body = r.json()
        check(r.status_code == 200, f"/frame -> 200 (got {r.status_code})")
        check(set(body) == {"frame_id", "posted"}, f"ack has exactly frame_id and posted: {sorted(body)}")
        check(body == {"frame_id": "test_000001", "posted": True}, "ack echoes frame_id with posted true")

        sent_counts, sent_outside, sent_token = poster.calls[-1]
        check(sent_counts == EXPECTED_COUNTS and sent_outside == EXPECTED_OUTSIDE,
              f"counts sent to backend: {sent_counts}, outside {sent_outside}")
        check(sent_token == TOKEN, "camera token sent in the header")

        state = backend.post("/step").json()
        zone_counts = {z["id"]: z["occupancy"] for z in state["zones"]}
        check(state["occupancy_source"] == "camera" and zone_counts == EXPECTED_COUNTS,
              f"backend applied camera counts on /step: {zone_counts}")

        saved = sorted(p.name for p in service.FRAME_DIR.rglob("*"))
        check(any(n.endswith("test_000001.json") for n in saved)
              and any(n.endswith("test_000001_annotated.jpg") for n in saved),
              "frame, annotated frame and detections saved")

        # Resized frame: same counts.
        ok, small = cv2.imencode(".jpg", np.full((IMG_H // 2, IMG_W // 2, 3), 128, np.uint8))
        client.post("/frame", params={"frame_id": "test_000002"}, content=small.tobytes())
        check(poster.calls[-1][0] == EXPECTED_COUNTS, "half-size frame gives the same counts")

        # Backend down.
        poster.down = True
        r = client.post("/frame", params={"frame_id": "test_000003"}, content=JPEG)
        check(r.status_code == 502 and r.json() == {"frame_id": "test_000003", "posted": False},
              f"backend down -> 502 posted false ({r.status_code} {r.text})")
        poster.down = False

        # Not an image.
        r = client.post("/frame", params={"frame_id": "test_000004"}, content=b"not a jpeg")
        check(r.status_code == 400 and set(r.json()) == {"frame_id", "posted"}, "bad image -> 400 ack")

        # Bad frame id.
        r = client.post("/frame", params={"frame_id": "../etc"}, content=JPEG)
        check(r.status_code == 422, "invalid frame_id -> 422")

        h = client.get("/health").json()
        needed = {"model_path", "device", "device_name", "frames_processed", "last_latency_ms",
                  "mean_latency_ms", "calibration_image_size", "imgsz", "camera_token_present", "backend_url"}
        check(needed <= set(h), f"/health fields present (missing {needed - set(h)})")
        check(h["frames_processed"] == 3 and h["last_latency_ms"] is not None,
              f"/health counts frames ({h['frames_processed']}) and latency")
        check("counts" not in json.dumps(h), "/health carries no counts")

    # No token anywhere -> 503.
    os.environ.pop("SRACE_CAMERA_TOKEN", None)
    real_token_file = service.CAMERA_TOKEN_FILE
    service.CAMERA_TOKEN_FILE = tmp / "missing_token"
    vision_app = service.create_app(settings, detector_factory=lambda s: FakeDetector(),
                                    poster_factory=lambda s: poster)
    with TestClient(vision_app) as client:
        r = client.post("/frame", params={"frame_id": "test_000005"}, content=JPEG)
        check(r.status_code == 503 and r.json() == {"frame_id": "test_000005", "posted": False},
              "no camera token -> 503 posted false")
    service.CAMERA_TOKEN_FILE = real_token_file

    # Missing calibration -> 503.
    os.environ["SRACE_CAMERA_TOKEN"] = TOKEN
    vision_app = service.create_app(service.Settings(model="fake.pt", calib=str(tmp / "none.json")),
                                    detector_factory=lambda s: FakeDetector(),
                                    poster_factory=lambda s: poster)
    with TestClient(vision_app) as client:
        r = client.post("/frame", params={"frame_id": "test_000006"}, content=JPEG)
        check(r.status_code == 503, "missing calibration -> 503")
        check(any("calibration missing" in e for e in client.get("/health").json()["errors"]),
              "/health explains the missing calibration")

# ----------------------------------------------------------------------
# 4. Unity calibration file

unity_calib = ROOT / "config" / "camera_calib_unity.json"
if not unity_calib.exists():
    print("SKIP config/camera_calib_unity.json not generated yet")
else:
    cal = json.loads(unity_calib.read_text(encoding="utf-8-sig"))
    real = ZoneAssigner.from_calibration(cal)
    errors = []
    for (x, y), (px, py) in zip(cal["floor_points_room"], cal["floor_points_px"]):
        xy = real.room_xy(px, py)
        errors.append(np.inf if xy is None else np.hypot(xy[0] - x, xy[1] - y))
    worst = max(errors)
    check(worst < 0.03, f"Unity calibration: {len(errors)} floor points map back within {worst * 100:.2f} cm")
    check(abs(cal["room_width"] - W) < 1e-3 and abs(cal["room_depth"] - D) < 1e-3,
          "Unity calibration room size matches config/classroom_real.json")
    # Zone polygons must cover the frame area the room occupies.
    centre = real.room_to_pixel(W / 2, D / 2)
    check(0 <= centre[0] < cal["image_width"] and 0 <= centre[1] < cal["image_height"],
          "room centre is inside the CCTV image")

print()
if failures:
    print(f"FAILED: {len(failures)} check(s)")
    sys.exit(1)
print("All vision service checks passed.")
