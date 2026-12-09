"""
Poll the SRACE-v3 backend's /room_state and print per-zone and per-appliance
state. Optionally compare it against the last Unity HUD dump (key H in Play
mode), which Unity writes to Logs/srace_hud/hud_applied_latest.json.

Read-only: uses GET /room_state only, never /step.

Usage (from the repo root):
    .\\venv\\Scripts\\python.exe scripts\\compare_hud_state.py            # poll every 2 s
    .\\venv\\Scripts\\python.exe scripts\\compare_hud_state.py --once     # one snapshot
    .\\venv\\Scripts\\python.exe scripts\\compare_hud_state.py --once --compare
"""

import argparse
import json
import sys
import time
import urllib.error
import urllib.request

from pathlib import Path

REPO = Path(__file__).resolve().parent.parent

DEFAULT_DUMP = REPO / "Logs" / "srace_hud" / "hud_applied_latest.json"


def fetch_state(url):

    with urllib.request.urlopen(
        url.rstrip("/") + "/room_state", timeout=5
    ) as response:

        return json.load(response)


def print_state(state):

    metrics = state.get("metrics", {})

    print("=" * 78)
    print(
        f"step {metrics.get('steps')} | t={metrics.get('simulated_seconds')} s"
        f" | mode={state.get('occupancy_mode', '?')}"
        f" | source={state.get('occupancy_source')}"
        f" | solver={state.get('solver')}"
    )
    print(
        f"people {state.get('total_people')}"
        f" | power {state.get('total_power_watts', 0):.0f}"
        f" / {state.get('max_power_watts', 0):.0f} W"
        f" | saved {state.get('power_saved_pct', 0):.1f}%"
        f" | feasible={state.get('feasible')}"
    )

    print("-" * 78)
    print(f"{'zone':<5}{'idx':>4}{'people':>8}{'covered':>9}"
          f"{'lux':>8}{'air m/s':>9}{'temp C':>9}{'CO2 ppm':>9}")

    for zone in sorted(state["zones"], key=lambda z: z["index"]):

        print(
            f"{zone['id']:<5}{zone['index']:>4}{zone['occupancy']:>8}"
            f"{str(zone['covered']):>9}{zone['lux']:>8.0f}"
            f"{zone['airflow_ms']:>9.2f}{zone['temperature_c']:>9.2f}"
            f"{zone['co2_ppm']:>9.0f}"
        )

    print("-" * 78)
    print(f"{'appliance':<12}{'type':<7}{'active':>8}{'watts':>8}")

    for appliance in sorted(
        state["appliances"], key=lambda a: (a["type"], a["id"])
    ):

        print(
            f"{appliance['id']:<12}{appliance['type']:<7}"
            f"{('ON' if appliance['active'] else 'off'):>8}"
            f"{appliance['power_watts']:>8.0f}"
        )


def compare(state, dump_path):

    print("-" * 78)

    if not dump_path.is_file():

        print(f"HUD dump not found: {dump_path}  (press H in Play mode)")
        return None

    dump = json.loads(dump_path.read_text(encoding="utf-8"))

    applied = dump["applied"]

    backend_step = state["metrics"]["steps"]

    print(
        f"HUD dump: step {dump['backend_step']} at {dump['dumped_at_utc']}"
        f" | backend now at step {backend_step}"
    )

    if dump["backend_step"] != backend_step:

        print(
            "  NOTE: the backend has stepped since the dump; differences "
            "may be expected.\n"
            "  Pause auto-ticks with T in Unity, press H, then rerun --compare."
        )

    diffs = []

    zones = {z["index"]: z for z in state["zones"]}

    for i, zone_id in enumerate(applied["zone_order"]):

        zone = zones[i]

        if zone["id"] != zone_id:
            diffs.append(f"zone index {i}: id {zone['id']} vs HUD {zone_id}")

        if zone["occupancy"] != applied["zone_occupancy"][i]:
            diffs.append(
                f"{zone_id} people: backend {zone['occupancy']}"
                f" vs HUD {applied['zone_occupancy'][i]}"
            )

        if zone["covered"] != applied["zone_covered"][i]:
            diffs.append(
                f"{zone_id} covered: backend {zone['covered']}"
                f" vs HUD {applied['zone_covered'][i]}"
            )

    appliances = {a["id"]: a for a in state["appliances"]}

    for kind in ("fan", "light"):

        ids = applied[f"{kind}_ids"]
        sent = applied[f"{kind}s_applied"]
        scene = applied[f"{kind}_objects_active"]

        for i, appliance_id in enumerate(ids):

            backend = appliances.get(appliance_id)

            if backend is None:
                diffs.append(f"{appliance_id}: missing in backend state")
                continue

            if backend["active"] != sent[i]:
                diffs.append(
                    f"{appliance_id}: backend {backend['active']}"
                    f" vs HUD applied {sent[i]}"
                )

            if sent[i] != scene[i]:
                diffs.append(
                    f"{appliance_id}: HUD applied {sent[i]}"
                    f" but scene object active={scene[i]}"
                )

    if state["total_people"] != applied["total_people"]:
        diffs.append(
            f"total people: backend {state['total_people']}"
            f" vs HUD {applied['total_people']}"
        )

    if abs(state["total_power_watts"] - applied["total_power_watts"]) > 0.01:
        diffs.append(
            f"total power: backend {state['total_power_watts']}"
            f" vs HUD {applied['total_power_watts']}"
        )

    if diffs:

        print(f"MISMATCH ({len(diffs)}):")

        for line in diffs:
            print("  - " + line)

        return False

    print(
        "MATCH: 6 zones, 6 fans, 6 lights, total people and power agree"
        " (backend vs HUD applied vs scene objects)"
    )

    return True


def main():

    parser = argparse.ArgumentParser(description=__doc__.splitlines()[1])
    parser.add_argument("--url", default="http://127.0.0.1:8000")
    parser.add_argument("--interval", type=float, default=2.0)
    parser.add_argument("--once", action="store_true",
                        help="print one snapshot and exit")
    parser.add_argument("--compare", action="store_true",
                        help="also compare with the Unity HUD dump")
    parser.add_argument("--dump", type=Path, default=DEFAULT_DUMP,
                        help=f"HUD dump file (default {DEFAULT_DUMP})")
    args = parser.parse_args()

    while True:

        try:
            state = fetch_state(args.url)

        except (urllib.error.URLError, OSError) as error:
            print(f"backend unreachable at {args.url}: {error}")

            if args.once:
                return 2

            time.sleep(args.interval)
            continue

        print_state(state)

        result = compare(state, args.dump) if args.compare else None

        if args.once:
            return 1 if result is False else 0

        time.sleep(args.interval)


if __name__ == "__main__":

    try:
        sys.exit(main())

    except KeyboardInterrupt:
        pass
