"""
SRACE-v3 FastAPI simulation backend.

Run (blind mode, the default):
    python -m uvicorn backend.api:app --host 127.0.0.1 --port 8000

Run in preset mode (keyboard / manual occupancy allowed):
    $env:SRACE_OCCUPANCY_MODE = "preset"
    python -m uvicorn backend.api:app --host 127.0.0.1 --port 8000
  or
    python -m backend.api --occupancy-mode preset

Occupancy modes:
    blind   POST /set_occupancy is refused (403). Occupancy reaches the
            controller only through POST /camera_occupancy, which needs
            the shared camera token (header X-SRACE-Camera-Token).
    preset  POST /set_occupancy works as before (manual presets).

Camera token: env var SRACE_CAMERA_TOKEN, else the untracked file
.srace_camera_token in the repo root. If neither exists, a random token
is generated and written to that file at startup.
"""

import json
import os
import secrets

from pathlib import Path

from contextlib import asynccontextmanager
from typing import Literal

from fastapi import (
    FastAPI,
    Header,
    HTTPException
)

from fastapi.middleware.cors import (
    CORSMiddleware
)

from pydantic import (
    BaseModel,
    Field,
    StrictInt
)

from backend.control_service import (
    ControlService,
    CONFIG_PATH,
    MODES
)


OCCUPANCY_MODES = ("blind", "preset")

OCCUPANCY_MODE_ENV = "SRACE_OCCUPANCY_MODE"

CAMERA_TOKEN_ENV = "SRACE_CAMERA_TOKEN"

CAMERA_TOKEN_HEADER = "X-SRACE-Camera-Token"

CAMERA_TOKEN_FILE = (
    Path(__file__).resolve().parent.parent
    / ".srace_camera_token"
)


def resolve_occupancy_mode():

    # Blind unless preset is requested explicitly.
    value = os.environ.get(
        OCCUPANCY_MODE_ENV, ""
    ).strip().lower()

    if value == "":
        return "blind"

    if value not in OCCUPANCY_MODES:

        raise RuntimeError(
            f"{OCCUPANCY_MODE_ENV}={value!r} is invalid; "
            f"use one of {OCCUPANCY_MODES}"
        )

    return value


def load_camera_token():

    token = os.environ.get(
        CAMERA_TOKEN_ENV, ""
    ).strip()

    if token:
        return token, "env " + CAMERA_TOKEN_ENV

    if CAMERA_TOKEN_FILE.is_file():

        token = CAMERA_TOKEN_FILE.read_text(
            encoding="utf-8"
        ).strip()

        if token:
            return token, "file " + CAMERA_TOKEN_FILE.name

    token = secrets.token_urlsafe(32)

    CAMERA_TOKEN_FILE.write_text(
        token + "\n",
        encoding="utf-8"
    )

    return token, "generated file " + CAMERA_TOKEN_FILE.name


@asynccontextmanager
async def lifespan(app):

    app.state.occupancy_mode = (
        resolve_occupancy_mode()
    )

    (
        app.state.camera_token,
        token_source
    ) = load_camera_token()

    app.state.service = ControlService()

    banner = (
        "BLIND MODE - occupancy only from camera "
        "(POST /set_occupancy disabled)"
        if app.state.occupancy_mode == "blind"
        else
        "PRESET MODE - manual occupancy enabled "
        "(POST /set_occupancy allowed)"
    )

    print("=" * 70)
    print(f"[SRACE-v3] Occupancy mode: {banner}")
    print(
        f"[SRACE-v3] Camera token loaded from "
        f"{token_source}"
    )
    print("=" * 70)

    print(
        "[SRACE-v3] Backend initialized"
    )

    try:

        yield

    finally:

        app.state.service.close()


app = FastAPI(
    title="SRACE-v3 API",
    description=(
        "ANN-driven classroom simulation "
        "and adaptive appliance control"
    ),
    version="3.0.0",
    lifespan=lifespan
)

app.add_middleware(
    CORSMiddleware,
    allow_origins=["*"],
    allow_credentials=False,
    allow_methods=["*"],
    allow_headers=["*"]
)


def service():

    return app.state.service


def occupancy_mode():

    return app.state.occupancy_mode


def with_mode(state):

    return {
        **state,
        "occupancy_mode": occupancy_mode()
    }


class OccupancyRequest(BaseModel):

    zone_people: list[StrictInt] = Field(
        min_length=6,
        max_length=6
    )


class CameraOccupancyRequest(BaseModel):

    counts: dict[str, StrictInt]

    outside: StrictInt = Field(
        default=0,
        ge=0
    )


class ModeRequest(BaseModel):

    mode: Literal[
        "exact",
        "constrained_reward",
        "ppo",
        "hybrid_ppo",
        "stable_hybrid_ppo"
    ]


class ResetRequest(BaseModel):

    seed: StrictInt = Field(
        default=42,
        ge=0
    )


@app.get("/")
def root():

    return {
        "name": "SRACE-v3",
        "version": "3.0.0",
        "documentation": "/docs",
        "simulation_only": True
    }


@app.get("/health")
def health():

    return {
        "status": "ready",
        "model_loaded": True,
        "mode": service().mode,
        "available_modes": list(MODES),
        "occupancy_mode": occupancy_mode(),
        "zones": service().env.n_zones,
        "appliances":
            service().env.n_appliances,
        "simulation_only": True
    }


@app.get("/room_state")
def room_state():

    return with_mode(service().state())


@app.get("/config")
def config():

    with open(
        CONFIG_PATH,
        encoding="utf-8-sig"
    ) as file:

        return json.load(file)


@app.post("/set_occupancy")
def set_occupancy(
    request: OccupancyRequest
):

    if occupancy_mode() != "preset":

        raise HTTPException(
            status_code=403,
            detail=(
                "Blind mode: manual occupancy is "
                "disabled. Occupancy comes only from "
                "the camera via /camera_occupancy. "
                "Restart the backend with "
                f"{OCCUPANCY_MODE_ENV}=preset to use "
                "presets."
            )
        )

    try:

        return service().set_occupancy(
            request.zone_people
        )

    except ValueError as error:

        raise HTTPException(
            status_code=422,
            detail=str(error)
        )


@app.post("/camera_occupancy")
def camera_occupancy(
    request: CameraOccupancyRequest,
    x_srace_camera_token: str | None = Header(
        default=None
    )
):

    if (
        not x_srace_camera_token
        or not secrets.compare_digest(
            x_srace_camera_token.encode(),
            app.state.camera_token.encode()
        )
    ):

        raise HTTPException(
            status_code=401,
            detail=(
                "Missing or invalid camera token "
                f"(header {CAMERA_TOKEN_HEADER})"
            )
        )

    try:

        if any(
            value < 0 or value > 1000
            for value in request.counts.values()
        ):

            raise ValueError(
                "Invalid camera occupancy"
            )

        return service().set_camera_occupancy(
            request.counts,
            request.outside
        )

    except (ValueError, KeyError) as error:

        raise HTTPException(
            status_code=422,
            detail=str(error)
        )


@app.post("/set_mode")
def set_mode(request: ModeRequest):

    return service().set_mode(
        request.mode
    )


@app.post("/step")
def step():

    return with_mode(service().step())


@app.post("/reset")
def reset(
    request: ResetRequest = ResetRequest()
):

    return service().reset(
        seed=request.seed
    )


@app.get("/metrics")
def metrics():

    return service().metrics()


@app.get("/compare")
def compare():

    return service().compare()


@app.get("/ppo_action")
def ppo_action():

    # Read-only ANN preview.
    # Does not advance simulation.

    return service().compare()[
        "controllers"
    ]["ppo"]


@app.post("/ppo_reset")
def ppo_reset():

    return service().reset()


@app.get("/mqtt_status")
def mqtt_status():

    return {
        "enabled": False,
        "connected": False,
        "reason": "Simulation-only backend"
    }


@app.get("/hardware_status")
def hardware_status():

    return {
        "enabled": False,
        "connected": False,
        "simulation_only": True
    }


@app.post("/hardware_test")
def hardware_test():

    raise HTTPException(
        status_code=501,
        detail=(
            "Physical hardware control "
            "is disabled in SRACE-v3"
        )
    )


@app.get("/anomalies")
def anomalies():

    return {
        "enabled": False,
        "alerts": []
    }


@app.get("/anomaly_stats")
def anomaly_stats():

    return {
        "enabled": False,
        "reason": (
            "Legacy anomaly detector "
            "not integrated"
        )
    }


@app.get("/camera_status")
def camera_status():

    state = service().state()

    return {
        "source":
            state["occupancy_source"],

        "outside_detections":
            state["outside_detections"],

        "pending_zone_people":
            state["pending_zone_people"],

        "input_endpoint":
            "/camera_occupancy"
    }


if __name__ == "__main__":

    import argparse

    import uvicorn

    parser = argparse.ArgumentParser(
        description="SRACE-v3 backend"
    )

    parser.add_argument(
        "--occupancy-mode",
        choices=OCCUPANCY_MODES,
        default="blind"
    )

    parser.add_argument(
        "--host",
        default="127.0.0.1"
    )

    parser.add_argument(
        "--port",
        type=int,
        default=8000
    )

    args = parser.parse_args()

    os.environ[OCCUPANCY_MODE_ENV] = (
        args.occupancy_mode
    )

    uvicorn.run(
        "backend.api:app",
        host=args.host,
        port=args.port
    )
