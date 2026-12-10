"""
vision/service.py - SRACE-v3 vision service (camera frames -> zone counts).

Run (from the repo root, venv active):
    python -m vision.service
    python -m vision.service --model runs/detect/runs/airc/yolov8n_classroom/weights/best.pt --port 8001

Flow per frame:
    Unity  --POST /frame?frame_id=ID (image/jpeg)-->  this service
    this service: YOLO (person only) -> foot point -> floor homography
                  (config/camera_calib_unity.json) -> Z1..Z6 counts
    this service --POST /camera_occupancy (X-SRACE-Camera-Token)--> backend
    this service --> Unity: {"frame_id": ID, "posted": true}

Unity gets only the acknowledgement, never counts or detections. The
camera token is read (never created) from SRACE_CAMERA_TOKEN or the
untracked .srace_camera_token file the backend writes.

Settings (environment variables; the CLI flags set them):
    SRACE_VISION_MODEL       model weights (default: yolov8n.pt, best baseline)
    SRACE_VISION_IMGSZ       inference size (default 1280)
    SRACE_VISION_CALIB       calibration JSON (default config/camera_calib_unity.json)
    SRACE_BACKEND_URL        backend base URL (default http://127.0.0.1:8000)
    SRACE_VISION_CONF        detection confidence (default 0.25)
    SRACE_VISION_DEVICE      auto | cpu | cuda:0 (default auto)
    SRACE_VISION_SAVE_EVERY  save every Nth frame to Logs/vision_frames (default 10, 0 = off)
"""

import argparse
import json
import os
import threading
import time
from contextlib import asynccontextmanager
from dataclasses import dataclass, field
from datetime import datetime
from pathlib import Path

from fastapi import FastAPI, Query, Request
from fastapi.concurrency import run_in_threadpool
from fastapi.responses import JSONResponse

ROOT = Path(__file__).resolve().parent.parent

# Best baseline configuration (docs/VISION_BASELINE.md): stock COCO yolov8n at imgsz 1280.
# The team's best.pt stays available via --model.
DEFAULT_MODEL = "yolov8n.pt"
DEFAULT_IMGSZ = 1280
DEFAULT_CALIB = "config/camera_calib_unity.json"
DEFAULT_BACKEND = "http://127.0.0.1:8000"

CAMERA_TOKEN_ENV = "SRACE_CAMERA_TOKEN"
CAMERA_TOKEN_HEADER = "X-SRACE-Camera-Token"
CAMERA_TOKEN_FILE = ROOT / ".srace_camera_token"

FRAME_DIR = ROOT / "Logs" / "vision_frames"

FRAME_ID_PATTERN = r"^[A-Za-z0-9_.:-]{1,64}$"

MAX_FRAME_BYTES = 16 * 1024 * 1024


def _resolve(path):
    path = Path(path)
    return path if path.is_absolute() else ROOT / path


@dataclass
class Settings:
    model: str = DEFAULT_MODEL
    calib: str = DEFAULT_CALIB
    backend_url: str = DEFAULT_BACKEND
    conf: float = 0.25
    device: str = "auto"
    save_every: int = 10
    imgsz: int = DEFAULT_IMGSZ

    @classmethod
    def from_env(cls):
        env = os.environ
        return cls(
            model=env.get("SRACE_VISION_MODEL", "").strip() or DEFAULT_MODEL,
            calib=env.get("SRACE_VISION_CALIB", "").strip() or DEFAULT_CALIB,
            backend_url=(env.get("SRACE_BACKEND_URL", "").strip() or DEFAULT_BACKEND).rstrip("/"),
            conf=float(env.get("SRACE_VISION_CONF", "") or 0.25),
            device=env.get("SRACE_VISION_DEVICE", "").strip() or "auto",
            save_every=int(env.get("SRACE_VISION_SAVE_EVERY", "") or 10),
            imgsz=int(env.get("SRACE_VISION_IMGSZ", "") or DEFAULT_IMGSZ),
        )


def read_camera_token():
    """The shared camera token, or None. Never generates one."""
    token = os.environ.get(CAMERA_TOKEN_ENV, "").strip()
    if token:
        return token
    if CAMERA_TOKEN_FILE.is_file():
        token = CAMERA_TOKEN_FILE.read_text(encoding="utf-8").strip()
        if token:
            return token
    return None


class BackendPoster:
    """Posts zone counts to the backend's /camera_occupancy."""

    def __init__(self, backend_url, timeout=3.0):
        import httpx

        self.url = backend_url.rstrip("/") + "/camera_occupancy"
        self.client = httpx.Client(timeout=timeout)

    def post(self, counts, outside, token):
        """Returns (ok, detail)."""
        try:
            response = self.client.post(
                self.url,
                json={"counts": counts, "outside": int(outside)},
                headers={CAMERA_TOKEN_HEADER: token},
            )
        except Exception as error:  # connection refused, timeout, ...
            return False, f"backend unreachable: {type(error).__name__}"
        if response.status_code != 200:
            return False, f"backend HTTP {response.status_code}"
        return True, "ok"

    def close(self):
        self.client.close()


@dataclass
class State:
    settings: Settings
    session: str
    detector: object = None
    assigner: object = None
    poster: object = None
    token: str = None
    calib_image_size: tuple = None
    load_errors: list = field(default_factory=list)
    frames_received: int = 0
    frames_processed: int = 0
    frames_posted: int = 0
    frames_saved: int = 0
    last_frame_id: str = None
    last_latency_ms: float = None
    total_latency_ms: float = 0.0
    last_error: str = None
    lock: threading.Lock = field(default_factory=threading.Lock)


def load_state(settings, detector_factory=None, poster_factory=None):
    state = State(
        settings=settings,
        session=datetime.now().strftime("%Y%m%d_%H%M%S"),
    )

    from vision.zones import ZoneAssigner, load_calibration

    calib_path = _resolve(settings.calib)
    try:
        calibration = load_calibration(calib_path)
        state.assigner = ZoneAssigner.from_calibration(calibration)
        state.calib_image_size = (state.assigner.image_width, state.assigner.image_height)
    except FileNotFoundError:
        state.load_errors.append(
            f"calibration missing: {calib_path} (run SRACE > Vision > Calibrate VirtualCCTV in Unity)"
        )
    except Exception as error:
        state.load_errors.append(f"calibration invalid: {error}")

    try:
        if detector_factory is not None:
            state.detector = detector_factory(settings)
        else:
            from vision.detector import PersonDetector

            state.detector = PersonDetector(
                _resolve(settings.model), device=settings.device, conf=settings.conf,
                imgsz=settings.imgsz,
            )
    except Exception as error:
        state.load_errors.append(f"model not loaded: {error}")

    state.poster = (poster_factory or (lambda s: BackendPoster(s.backend_url)))(settings)
    state.token = read_camera_token()

    return state


def _ack(frame_id, posted, status=200):
    # The only thing Unity ever receives from /frame.
    return JSONResponse({"frame_id": frame_id, "posted": bool(posted)}, status_code=status)


def _save_frame(state, frame_id, image, detections, counts, outside, posted):
    import cv2

    from vision.zones import draw_overlay

    out_dir = FRAME_DIR / state.session
    out_dir.mkdir(parents=True, exist_ok=True)

    cv2.imwrite(str(out_dir / f"{frame_id}.jpg"), image)
    cv2.imwrite(
        str(out_dir / f"{frame_id}_annotated.jpg"),
        draw_overlay(image, state.assigner, detections, counts, outside,
                     extra_lines=[f"frame {frame_id}"]),
    )

    record = {
        "frame_id": frame_id,
        "saved_utc": datetime.utcnow().isoformat() + "Z",
        "model": state.settings.model,
        "device": getattr(state.detector, "device", None),
        "conf_threshold": state.settings.conf,
        "imgsz": state.settings.imgsz,
        "image_size": [int(image.shape[1]), int(image.shape[0])],
        "counts": counts,
        "outside": outside,
        "posted": posted,
        "detections": detections,
    }
    (out_dir / f"{frame_id}.json").write_text(json.dumps(record, indent=2), encoding="utf-8")
    state.frames_saved += 1


def process_frame(state, frame_id, body):
    """Detect, assign zones, post to the backend. Returns (posted, status)."""
    import cv2
    import numpy as np

    start = time.perf_counter()

    with state.lock:
        state.frames_received += 1
        state.last_frame_id = frame_id

        if state.load_errors:
            state.last_error = "; ".join(state.load_errors)
            return False, 503

        if state.token is None:
            state.token = read_camera_token()
        if state.token is None:
            state.last_error = (
                "no camera token (set SRACE_CAMERA_TOKEN or start the backend, "
                "which writes .srace_camera_token)"
            )
            return False, 503

        image = cv2.imdecode(np.frombuffer(body, dtype=np.uint8), cv2.IMREAD_COLOR)
        if image is None:
            state.last_error = f"frame {frame_id}: not a decodable image"
            return False, 400

        height, width = image.shape[:2]

        detections = state.detector.detect(image)

        for det in detections:
            xy = state.assigner.room_xy(det["foot"][0], det["foot"][1], width, height)
            det["room_xy"] = None if xy is None else [round(xy[0], 3), round(xy[1], 3)]

        counts, outside, labels = state.assigner.count(
            [d["foot"] for d in detections], width, height
        )
        for det, label in zip(detections, labels):
            det["zone"] = label

        posted, detail = state.poster.post(counts, outside, state.token)

        if not posted and "401" in detail:
            # The backend may have generated a new token; re-read once.
            fresh = read_camera_token()
            if fresh and fresh != state.token:
                state.token = fresh
                posted, detail = state.poster.post(counts, outside, state.token)

        state.frames_processed += 1
        if posted:
            state.frames_posted += 1
            state.last_error = None
        else:
            state.last_error = f"frame {frame_id}: {detail}"

        every = state.settings.save_every
        if every > 0 and (state.frames_processed - 1) % every == 0:
            try:
                _save_frame(state, frame_id, image, detections, counts, outside, posted)
            except Exception as error:
                state.last_error = f"frame save failed: {error}"

        state.last_latency_ms = (time.perf_counter() - start) * 1000.0
        state.total_latency_ms += state.last_latency_ms

        return posted, (200 if posted else 502)


def create_app(settings=None, detector_factory=None, poster_factory=None):
    """Build the app. Nothing is loaded until the app starts (lifespan)."""

    @asynccontextmanager
    async def lifespan(app):
        active = settings or Settings.from_env()
        state = await run_in_threadpool(load_state, active, detector_factory, poster_factory)
        app.state.vision = state

        print("=" * 70)
        print(f"[SRACE-v3 vision] model:   {active.model} (imgsz {active.imgsz}, conf {active.conf})")
        print(f"[SRACE-v3 vision] device:  {getattr(state.detector, 'device', None)} "
              f"({getattr(state.detector, 'device_name', None)})")
        print(f"[SRACE-v3 vision] calib:   {active.calib} {state.calib_image_size}")
        print(f"[SRACE-v3 vision] backend: {active.backend_url} | token "
              f"{'found' if state.token else 'NOT FOUND (start the backend first)'}")
        for error in state.load_errors:
            print(f"[SRACE-v3 vision] ERROR: {error}")
        print("=" * 70)

        try:
            yield
        finally:
            close = getattr(state.poster, "close", None)
            if close:
                close()

    app = FastAPI(
        title="SRACE-v3 vision service",
        description="Camera frames in, zone counts to the backend; Unity only gets an ack.",
        version="1.0.0",
        lifespan=lifespan,
    )

    @app.post("/frame")
    async def frame(request: Request, frame_id: str = Query(..., pattern=FRAME_ID_PATTERN)):
        body = await request.body()
        if not body or len(body) > MAX_FRAME_BYTES:
            return _ack(frame_id, False, 400)
        posted, status = await run_in_threadpool(process_frame, app.state.vision, frame_id, body)
        return _ack(frame_id, posted, status)

    @app.get("/health")
    def health():
        s = app.state.vision
        processed = s.frames_processed
        return {
            "status": "ready" if not s.load_errors and s.token else "degraded",
            "model_path": s.settings.model,
            "model_loaded": s.detector is not None,
            "device": getattr(s.detector, "device", None),
            "device_name": getattr(s.detector, "device_name", None),
            "conf_threshold": s.settings.conf,
            "imgsz": s.settings.imgsz,
            "calibration_path": s.settings.calib,
            "calibration_image_size": list(s.calib_image_size) if s.calib_image_size else None,
            "backend_url": s.settings.backend_url,
            "camera_token_present": s.token is not None or read_camera_token() is not None,
            "frames_received": s.frames_received,
            "frames_processed": processed,
            "frames_posted": s.frames_posted,
            "frames_saved": s.frames_saved,
            "last_frame_id": s.last_frame_id,
            "last_latency_ms": None if s.last_latency_ms is None else round(s.last_latency_ms, 2),
            "mean_latency_ms": round(s.total_latency_ms / processed, 2) if processed else None,
            "save_every": s.settings.save_every,
            "save_dir": str(FRAME_DIR / s.session),
            "errors": list(s.load_errors),
            "last_error": s.last_error,
        }

    return app


app = create_app()


def main():
    parser = argparse.ArgumentParser(description="SRACE-v3 vision service")
    parser.add_argument("--model", help="model weights (env SRACE_VISION_MODEL)")
    parser.add_argument("--calib", help="calibration JSON (env SRACE_VISION_CALIB)")
    parser.add_argument("--backend", help="backend URL (env SRACE_BACKEND_URL)")
    parser.add_argument("--conf", type=float, help="confidence threshold (env SRACE_VISION_CONF)")
    parser.add_argument("--device", help="auto | cpu | cuda:0 (env SRACE_VISION_DEVICE)")
    parser.add_argument("--imgsz", type=int, help="inference size (env SRACE_VISION_IMGSZ, default 1280)")
    parser.add_argument("--save-every", type=int, help="save every Nth frame, 0 = off")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=8001)
    args = parser.parse_args()

    for value, name in (
        (args.model, "SRACE_VISION_MODEL"),
        (args.calib, "SRACE_VISION_CALIB"),
        (args.backend, "SRACE_BACKEND_URL"),
        (args.conf, "SRACE_VISION_CONF"),
        (args.device, "SRACE_VISION_DEVICE"),
        (args.save_every, "SRACE_VISION_SAVE_EVERY"),
        (args.imgsz, "SRACE_VISION_IMGSZ"),
    ):
        if value is not None:
            os.environ[name] = str(value)

    import uvicorn

    uvicorn.run(app, host=args.host, port=args.port)


if __name__ == "__main__":
    main()
