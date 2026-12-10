"""
scripts/evaluate_blind_run.py - offline evaluation of a live blind-mode run.

The backend keeps no per-step history, so record it during the run
(read-only: GET /room_state only, never POST, so Unity stays the only /step client):

    # window 1, BEFORE pressing Play in Unity (Ctrl+C to stop after the run):
    .\\venv\\Scripts\\python.exe scripts\\evaluate_blind_run.py --record
        -> runs/eval/backend_log_<stamp>.jsonl

    # after the run:
    .\\venv\\Scripts\\python.exe scripts\\evaluate_blind_run.py --evaluate
        (uses the newest runs/eval/ground_truth_<scenario>_*.csv (not *_frames_*) and
         the newest backend_log_*.jsonl; or pass --gt FILE --log FILE)

Reports (and writes runs/eval/blind_run_report_<stamp>.md):
  - count error per zone (detected by camera vs ground truth), MAE and bias
  - reaction delay: zone becomes occupied (ground truth) -> zone covered
    (fan + light serving it); zone becomes empty -> its own fan and light off
  - energy vs always-on (690 W)
  - occupied zone-steps left uncovered (no fan/light service)

Join: ground-truth row backend_step k  <->  backend state after step k
(the camera frame for step k is captured just before step k).
"""

import argparse
import csv
import json
import sys
import time
from datetime import datetime
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
EVAL = ROOT / "runs" / "eval"
sys.path.insert(0, str(ROOT))

from core.occupancy_adapter import ZONE_ORDER  # noqa: E402

LABELS = ["Z1", "Z2", "Z3", "Z4", "Z5", "Z6"]
SECONDS_PER_STEP = 5
ALWAYS_ON_W = 690.0


def record(url, interval):
    import httpx

    EVAL.mkdir(parents=True, exist_ok=True)
    path = EVAL / f"backend_log_{datetime.now():%Y%m%d_%H%M%S}.jsonl"
    last = None
    print(f"Recording {url}/room_state -> {path} (Ctrl+C to stop)")
    with open(path, "a", encoding="utf-8") as out:
        try:
            while True:
                try:
                    s = httpx.get(url + "/room_state", timeout=3).json()
                    step = s["metrics"]["steps"]
                    if step != last:
                        last = step
                        out.write(json.dumps({
                            "step": step,
                            "utc": datetime.utcnow().isoformat() + "Z",
                            "occupancy_source": s.get("occupancy_source"),
                            "occupancy_mode": s.get("occupancy_mode"),
                            "zones": {z["id"]: {"occupancy": z["occupancy"], "covered": z["covered"]} for z in s["zones"]},
                            "appliances": [{k: a[k] for k in ("id", "type", "x", "y", "active", "power_watts")} for a in s["appliances"]],
                            "total_power_watts": s["total_power_watts"],
                            "energy_wh": s["metrics"]["energy_wh"],
                            "baseline_energy_wh": s["metrics"]["baseline_energy_wh"],
                            "dimensions": s["dimensions"],
                        }) + "\n")
                        out.flush()
                        print(f"step {step}: {s['total_people']} detected, {s['total_power_watts']:.0f} W", flush=True)
                except Exception as error:
                    print("backend not reachable:", type(error).__name__, flush=True)
                time.sleep(interval)
        except KeyboardInterrupt:
            print("Stopped.")


def newest(pattern, exclude=None):
    files = [p for p in EVAL.glob(pattern) if not (exclude and exclude in p.name)]
    return max(files, key=lambda p: p.stat().st_mtime) if files else None


def zone_of(x, y, width, depth):
    col = min(1, int(x / (width / 2)))
    row = min(2, int(y / (depth / 3)))
    return ZONE_ORDER[row * 2 + col]


def evaluate(gt_path, log_path):
    gt_rows = {int(r["backend_step"]): r for r in csv.DictReader(open(gt_path, encoding="utf-8"))}
    log = {}
    for line in open(log_path, encoding="utf-8"):
        rec = json.loads(line)
        log[rec["step"]] = rec
    steps = sorted(set(gt_rows) & set(log))
    if not steps:
        sys.exit(f"No overlapping steps between {gt_path.name} and {log_path.name}.")

    dims = log[steps[0]]["dimensions"]
    own = {label: [] for label in LABELS}   # appliances located in each zone
    for a in log[steps[0]]["appliances"]:
        own[zone_of(a["x"], a["y"], dims["width"], dims["depth"])].append(a["id"])

    true = {s: {l: int(gt_rows[s][l]) for l in LABELS} for s in steps}
    det = {s: {l: log[s]["zones"][l]["occupancy"] for l in LABELS} for s in steps}
    covered = {s: {l: log[s]["zones"][l]["covered"] for l in LABELS} for s in steps}
    active = {s: {a["id"]: a["active"] for a in log[s]["appliances"]} for s in steps}

    # 1. Count error.
    mae = {l: sum(abs(det[s][l] - true[s][l]) for s in steps) / len(steps) for l in LABELS}
    bias = {l: sum(det[s][l] - true[s][l] for s in steps) / len(steps) for l in LABELS}
    total_mae = sum(abs(sum(det[s].values()) - sum(true[s].values())) for s in steps) / len(steps)

    # 2. Reaction delays (seconds).
    on_delays, off_delays, never_on, never_off = [], [], 0, 0
    for l in LABELS:
        for i in range(1, len(steps)):
            s0, s1 = steps[i - 1], steps[i]
            if true[s0][l] == 0 and true[s1][l] > 0:
                hit = next((s for s in steps[i:] if covered[s][l]), None)
                if hit is None:
                    never_on += 1
                else:
                    on_delays.append((hit - s1) * SECONDS_PER_STEP)
            if true[s0][l] > 0 and true[s1][l] == 0 and own[l]:
                hit = next((s for s in steps[i:] if not any(active[s][a] for a in own[l])), None)
                if hit is None:
                    never_off += 1
                else:
                    off_delays.append((hit - s1) * SECONDS_PER_STEP)

    # 3. Energy.
    energy = sum(log[s]["total_power_watts"] for s in steps) * SECONDS_PER_STEP / 3600
    always_on = ALWAYS_ON_W * len(steps) * SECONDS_PER_STEP / 3600

    # 4. Occupied but unserved.
    occupied = [(s, l) for s in steps for l in LABELS if true[s][l] > 0]
    unserved = [(s, l) for s, l in occupied if not covered[s][l]]
    people_unserved = sum(true[s][l] for s, l in unserved)
    people_total = sum(true[s][l] for s, l in occupied)

    def avg(v):
        return f"{sum(v) / len(v):.1f}" if v else "n/a"

    lines = [
        "# Blind run evaluation", "",
        f"Ground truth: `{gt_path.name}`  |  backend log: `{log_path.name}`  |  steps joined: {len(steps)} "
        f"({len(steps) * SECONDS_PER_STEP} simulated s)", "",
        "## Count error (camera-detected vs ground truth)", "",
        "| zone | MAE | bias (det - true) |", "|---|---|---|",
        *[f"| {l} | {mae[l]:.2f} | {bias[l]:+.2f} |" for l in LABELS],
        f"| total people | {total_mae:.2f} | |", "",
        "## Reaction delay", "",
        f"- zone becomes occupied -> covered: mean {avg(on_delays)} s over {len(on_delays)} events"
        f" (max {max(on_delays) if on_delays else 'n/a'} s; {never_on} never covered)",
        f"- zone becomes empty -> own fan and light off: mean {avg(off_delays)} s over {len(off_delays)} events"
        f" (max {max(off_delays) if off_delays else 'n/a'} s; {never_off} never switched off)", "",
        "## Energy", "",
        f"- controller: {energy:.1f} Wh  |  always-on (690 W): {always_on:.1f} Wh  |  saving: "
        f"{100 * (1 - energy / always_on):.1f} %" if always_on else "- n/a",
        f"- backend's own cumulative counters at the last step: energy {log[steps[-1]]['energy_wh']:.1f} Wh, "
        f"baseline {log[steps[-1]]['baseline_energy_wh']:.1f} Wh", "",
        "## Occupied zones left without fan/light", "",
        f"- {len(unserved)} of {len(occupied)} occupied zone-steps uncovered "
        f"({100 * len(unserved) / max(1, len(occupied)):.1f} %), affecting {people_unserved} of {people_total} "
        "person-steps",
    ]
    text = "\n".join(lines) + "\n"
    out = EVAL / f"blind_run_report_{datetime.now():%Y%m%d_%H%M%S}.md"
    out.write_text(text, encoding="utf-8")
    print(text)
    print("Saved:", out)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--record", action="store_true")
    parser.add_argument("--evaluate", action="store_true")
    parser.add_argument("--url", default="http://127.0.0.1:8000")
    parser.add_argument("--interval", type=float, default=1.0)
    parser.add_argument("--gt", type=Path)
    parser.add_argument("--log", type=Path)
    args = parser.parse_args()
    if args.record:
        record(args.url.rstrip("/"), args.interval)
    elif args.evaluate:
        gt = args.gt or newest("ground_truth_*.csv", exclude="_frames_")
        log = args.log or newest("backend_log_*.jsonl")
        if not gt or not log:
            sys.exit("Need a ground_truth_*.csv and a backend_log_*.jsonl in runs/eval (see --help).")
        evaluate(gt, log)
    else:
        parser.error("use --record or --evaluate")


if __name__ == "__main__":
    main()
