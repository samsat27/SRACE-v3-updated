"""
scripts/baseline_check.py - offline baseline detection check (evaluation only).

Not part of the live loop: this script reads ground truth from
runs/eval/baseline_check/, which the vision service never sees.

1. Capture (Unity, Editor closed, with graphics):
       python scripts/baseline_check.py --capture [--frames 24]
   runs SRACE.EditorTools.BaselineCapture once per scenario
   (regular_lecture, sparse_lab, break_and_return), writing VirtualCCTV
   frames + per-frame ground truth to runs/eval/baseline_check/<scenario>/.

2. Evaluate:
       python scripts/baseline_check.py --evaluate
   runs each model through the same detector + zone assignment as the
   live vision service (vision.detector, vision.zones, the same conf and
   config/camera_calib_unity.json) and writes, per model,
   runs/eval/baseline_check/<model>/{metrics.json, per_frame.csv, examples/}
   plus runs/eval/baseline_check/report.md.

Matching: greedy by confidence, IoU >= 0.5 (or containment, see match()) against each student's VISIBLE
box (from the ID mask). Students under 15 % visible (or under 40 visible
pixels) are "don't care": they count neither as misses nor, when a
detection matches them, as false positives.
"""

import argparse
import csv
import json
import os
import subprocess
import sys
import time
from pathlib import Path

import cv2
import numpy as np

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT))

from vision.detector import PersonDetector  # noqa: E402
from vision.zones import LABELS, OUTSIDE, ZoneAssigner, draw_overlay  # noqa: E402

UNITY = r"C:\Program Files\Unity\Hub\Editor\6000.3.14f1\Editor\Unity.exe"
SCENARIOS = ["regular_lecture", "sparse_lab", "break_and_return"]
BASE = ROOT / "runs" / "eval" / "baseline_check"
CALIB = ROOT / "config" / "camera_calib_unity.json"

MODELS = {
    "best_pt": ROOT / "runs/detect/runs/airc/yolov8n_classroom/weights/best.pt",
    "yolov8n_stock": ROOT / "yolov8n.pt",
}

CONF = 0.25          # same default as vision/service.py
IOU_MATCH = 0.5
MIN_VISIBLE = 0.15
MIN_VISIBLE_PX = 40
PARTLY_OCCLUDED = (0.15, 0.85)
N_EXAMPLES = 10


# ----------------------------------------------------------------------
# Capture


def unity_running():
    out = subprocess.run(["tasklist", "/FI", "IMAGENAME eq Unity.exe"], capture_output=True, text=True).stdout
    return "Unity.exe" in out


def capture(frames):
    if unity_running():
        sys.exit("The Unity Editor is open; close it first (batchmode needs the project lock).")

    for scenario in SCENARIOS:
        log = ROOT / "Logs" / f"baseline_capture_{scenario}.log"
        print(f"Capturing {scenario} ({frames} frames) ...", flush=True)
        start = time.time()
        code = subprocess.run([
            UNITY, "-batchmode", "-projectPath", str(ROOT),
            "-executeMethod", "SRACE.EditorTools.BaselineCapture.Run",
            "-baselineScenario", scenario, "-baselineFrames", str(frames),
            "-logFile", str(log),
        ]).returncode
        n = len(list((BASE / scenario / "frames").glob("*.jpg"))) if (BASE / scenario).exists() else 0
        print(f"  exit {code}, {n} frames, {time.time() - start:.0f} s (log {log})")
        if code != 0:
            sys.exit(f"Capture failed for {scenario}; see {log}")


# ----------------------------------------------------------------------
# Evaluation


def iou(a, b):
    x1, y1 = max(a[0], b[0]), max(a[1], b[1])
    x2, y2 = min(a[2], b[2]), min(a[3], b[3])
    inter = max(0.0, x2 - x1) * max(0.0, y2 - y1)
    union = (a[2] - a[0]) * (a[3] - a[1]) + (b[2] - b[0]) * (b[3] - b[1]) - inter
    return inter / union if union > 0 else 0.0


def load_frames():
    frames = []
    for scenario in SCENARIOS:
        gt_dir = BASE / scenario / "gt"
        if not gt_dir.exists():
            sys.exit(f"No capture for {scenario}: run with --capture first.")
        for gt_file in sorted(gt_dir.glob("*.json")):
            gt = json.loads(gt_file.read_text(encoding="utf-8"))
            gt["image_path"] = str(BASE / scenario / "frames" / (gt["frame_id"] + ".jpg"))
            for s in gt["students"]:
                s["care"] = (len(s["bbox_visible"]) == 4 and s["visible_fraction"] >= MIN_VISIBLE
                             and s["visible_px"] >= MIN_VISIBLE_PX)
                s["partly_occluded"] = PARTLY_OCCLUDED[0] <= s["visible_fraction"] < PARTLY_OCCLUDED[1]
            frames.append(gt)
    return frames


def ioa(inner, outer):
    """Fraction of box inner that lies inside box outer."""
    x1, y1 = max(inner[0], outer[0]), max(inner[1], outer[1])
    x2, y2 = min(inner[2], outer[2]), min(inner[3], outer[3])
    inter = max(0.0, x2 - x1) * max(0.0, y2 - y1)
    area = (inner[2] - inner[0]) * (inner[3] - inner[1])
    return inter / area if area > 0 else 0.0


def area(b):
    return max(0.0, b[2] - b[0]) * max(0.0, b[3] - b[1])


def match(detections, students, strict=False, box="bbox_visible"):
    """
    Returns (tp [(det, student, "iou" | "containment")], fp dets, fn students, ignored dets).

    Stage 1: greedy by confidence, IoU >= 0.5 with the visible box.
    Stage 2 (unless strict): a seated student's visible pixels are often split
    by the desk (head/torso above, feet below), so the visible box spans both
    while a detector boxes the upper body. A remaining detection also matches
    if >= 80 % of it lies inside the student's visible box and it covers
    >= 35 % of that box.
    """
    order = sorted(range(len(detections)), key=lambda i: -detections[i]["conf"])
    used, matched = set(), {}
    for i in order:
        det = detections[i]
        best, best_iou = None, IOU_MATCH
        for j, s in enumerate(students):
            if j in used or not s["care"]:
                continue
            v = iou(det["box"], s[box])
            if v >= best_iou:
                best, best_iou = j, v
        if best is not None:
            used.add(best)
            matched[i] = (best, "iou")
    if not strict:
        for i in order:
            if i in matched:
                continue
            det = detections[i]
            best, best_iou = None, -1.0
            for j, s in enumerate(students):
                if j in used or not s["care"]:
                    continue
                vis = s[box]
                if ioa(det["box"], vis) >= 0.8 and area(det["box"]) >= 0.35 * area(vis):
                    v = iou(det["box"], vis)
                    if v > best_iou:
                        best, best_iou = j, v
            if best is not None:
                used.add(best)
                matched[i] = (best, "containment")
    tp, fp, ignored = [], [], []
    for i in order:
        det = detections[i]
        if i in matched:
            j, method = matched[i]
            tp.append((det, students[j], method))
        elif any(len(s["bbox_visible"]) == 4 and not s["care"] and ioa(det["box"], s["bbox_visible"]) >= 0.5
                 for s in students):
            ignored.append(det)
        else:
            fp.append(det)
    fn = [s for j, s in enumerate(students) if s["care"] and j not in used]
    return tp, fp, fn, ignored


def ratio(a, b):
    return round(a / b, 4) if b else None


def evaluate_model(tag, model_path, frames, assigner, example_ids, imgsz=None, gt_box="bbox_visible"):
    detector = PersonDetector(model_path, device="cpu", conf=CONF, imgsz=imgsz)
    out_dir = BASE / tag
    (out_dir / "examples").mkdir(parents=True, exist_ok=True)

    agg = {k: 0 for k in ("tp", "fp", "fn", "ignored", "strict_tp", "strict_fp", "strict_fn")}
    cat = {name: {"gt": 0, "tp": 0, "strict_tp": 0} for name in ("seated", "walking", "partly_occluded", "fully_visible", "outside_room")}
    zone_ok = {"all": [0, 0], "seated": [0, 0], "partly_occluded": [0, 0]}
    zone_abs = {label: [] for label in LABELS}
    total_abs, total_signed = [], []
    exact = 0
    latencies = []
    rows = []
    containment_frames = []

    for f in frames:
        image = cv2.imread(f["image_path"])
        h, w = image.shape[:2]
        start = time.perf_counter()
        dets = detector.detect(image)
        latencies.append((time.perf_counter() - start) * 1000)

        counts, outside, labels = assigner.count([d["foot"] for d in dets], w, h)
        for d, label in zip(dets, labels):
            d["zone"] = label

        students = f["students"]
        tp, fp, fn, ignored = match(dets, students, box=gt_box)
        s_tp, s_fp, s_fn, _ = match(dets, students, strict=True, box=gt_box)
        agg["tp"] += len(tp)
        agg["fp"] += len(fp)
        agg["fn"] += len(fn)
        agg["ignored"] += len(ignored)
        agg["strict_tp"] += len(s_tp)
        agg["strict_fp"] += len(s_fp)
        agg["strict_fn"] += len(s_fn)

        matched_ids = {id(s) for _, s, _m in tp}
        strict_ids = {id(s) for _, s, _m in s_tp}
        containment_frames.append((sum(1 for *_, m in tp if m == "containment"), f["frame_id"]))
        for s in students:
            if not s["care"]:
                continue
            hit = id(s) in matched_ids
            keys = []
            if s["zone"] == OUTSIDE:
                keys.append("outside_room")
            else:
                keys.append("seated" if s["seated"] else "walking")
            keys.append("partly_occluded" if s["partly_occluded"] else "fully_visible")
            for k in keys:
                cat[k]["gt"] += 1
                cat[k]["tp"] += int(hit)
                cat[k]["strict_tp"] += int(id(s) in strict_ids)

        for d, s, _m in tp:
            if s["zone"] == OUTSIDE:
                continue
            ok = int(d["zone"] == s["zone"])
            zone_ok["all"][0] += ok
            zone_ok["all"][1] += 1
            if s["seated"]:
                zone_ok["seated"][0] += ok
                zone_ok["seated"][1] += 1
            if s["partly_occluded"]:
                zone_ok["partly_occluded"][0] += ok
                zone_ok["partly_occluded"][1] += 1

        true_counts = dict(zip(f["zone_labels"], f["counts"]))
        for label in LABELS:
            zone_abs[label].append(abs(counts[label] - true_counts[label]))
        det_total, true_total = sum(counts.values()), sum(true_counts.values())
        total_abs.append(abs(det_total - true_total))
        total_signed.append(det_total - true_total)
        exact += int(all(counts[l] == true_counts[l] for l in LABELS))

        rows.append({
            "frame_id": f["frame_id"], "scenario": f["scenario"],
            **{f"true_{l}": true_counts[l] for l in LABELS},
            **{f"det_{l}": counts[l] for l in LABELS},
            "true_total": true_total, "det_total": det_total, "det_outside": outside,
            "tp": len(tp), "fp": len(fp), "fn": len(fn), "ignored": len(ignored),
        })

        if f["frame_id"] in example_ids:
            draw_example(out_dir / "examples" / (f["frame_id"] + ".jpg"),
                         image, assigner, dets, counts, outside, true_counts, tp, fp, fn, students, tag)

    precision = ratio(agg["tp"], agg["tp"] + agg["fp"])
    recall = ratio(agg["tp"], agg["tp"] + agg["fn"])
    metrics = {
        "model": tag,
        "model_path": str(Path(model_path).relative_to(ROOT)),
        "device": detector.device,
        "imgsz": imgsz or "default (640)",
        "matched_against": "amodal (full-body) GT boxes" if gt_box == "bbox_full" else "visible GT boxes",
        "conf_threshold": CONF,
        "frames": len(frames),
        "frames_by_scenario": {s: sum(1 for f in frames if f["scenario"] == s) for s in SCENARIOS},
        "persons_evaluated": agg["tp"] + agg["fn"],
        "tp": agg["tp"], "fp": agg["fp"], "fn": agg["fn"], "ignored_detections": agg["ignored"],
        "precision": precision,
        "recall": recall,
        "f1": ratio(2 * precision * recall, precision + recall) if precision and recall else None,
        "precision_strict_iou50": ratio(agg["strict_tp"], agg["strict_tp"] + agg["strict_fp"]),
        "recall_strict_iou50": ratio(agg["strict_tp"], agg["strict_tp"] + agg["strict_fn"]),
        "detections_outside_room_per_frame": round(float(np.mean([r["det_outside"] for r in rows])), 3),
        "recall_by_category": {k: {"gt": v["gt"], "recall": ratio(v["tp"], v["gt"]),
                                   "recall_strict_iou50": ratio(v["strict_tp"], v["gt"])} for k, v in cat.items()},
        "count_mae_max_zone": round(float(max(np.mean(v) for v in zone_abs.values())), 4),
        "zone_accuracy_on_tp": {k: {"n": v[1], "accuracy": ratio(v[0], v[1])} for k, v in zone_ok.items()},
        "count_mae_per_zone": {l: round(float(np.mean(v)), 4) for l, v in zone_abs.items()},
        "count_mae_mean_over_zones": round(float(np.mean([np.mean(v) for v in zone_abs.values()])), 4),
        "count_mae_total": round(float(np.mean(total_abs)), 4),
        "count_bias_total": round(float(np.mean(total_signed)), 4),
        "frames_all_zones_exact": ratio(exact, len(frames)),
        "mean_latency_ms_cpu": round(float(np.mean(latencies)), 1),
    }

    # Frames where containment matching changed the outcome, for transparency.
    cont_dir = out_dir / "containment_examples"
    cont_dir.mkdir(exist_ok=True)
    by_id = {f["frame_id"]: f for f in frames}
    chosen = [fid for n, fid in sorted(containment_frames, key=lambda x: (-x[0], x[1])) if n > 0][:3]
    for fid in chosen:
        f = by_id[fid]
        image = cv2.imread(f["image_path"])
        h, w = image.shape[:2]
        dets = detector.detect(image)
        counts, outside, labels = assigner.count([d["foot"] for d in dets], w, h)
        for d, label in zip(dets, labels):
            d["zone"] = label
        tp, fp, fn, _ = match(dets, f["students"], box=gt_box)
        draw_example(cont_dir / (fid + ".jpg"), image, assigner, dets, counts, outside,
                     dict(zip(f["zone_labels"], f["counts"])), tp, fp, fn, f["students"], tag + " (containment cases)")
    metrics["containment_example_frames"] = chosen
    metrics["containment_matches"] = agg["tp"] - agg["strict_tp"]

    (out_dir / "metrics.json").write_text(json.dumps(metrics, indent=2), encoding="utf-8")
    with open(out_dir / "per_frame.csv", "w", newline="", encoding="utf-8") as file:
        writer = csv.DictWriter(file, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)

    return metrics


def draw_example(path, image, assigner, dets, counts, outside, true_counts, tp, fp, fn, students, tag):
    out = draw_overlay(image, assigner, [], counts, outside, extra_lines=[
        "TRUE " + " ".join(f"{l}:{true_counts[l]}" for l in LABELS[:3]),
        "     " + " ".join(f"{l}:{true_counts[l]}" for l in LABELS[3:]),
        tag,
    ])
    for s in students:
        if len(s["bbox_visible"]) == 4 and not s["care"]:
            x1, y1, x2, y2 = map(int, s["bbox_visible"])
            cv2.rectangle(out, (x1, y1), (x2, y2), (160, 160, 160), 1)
    for d, s, method in tp:
        x1, y1, x2, y2 = map(int, d["box"])
        colour = (0, 220, 0) if method == "iou" else (255, 255, 0)
        if method == "containment":
            gx1, gy1, gx2, gy2 = map(int, s["bbox_visible"])
            cv2.rectangle(out, (gx1, gy1), (gx2, gy2), (0, 255, 255), 1)
        cv2.rectangle(out, (x1, y1), (x2, y2), colour, 2)
        cv2.putText(out, d["zone"], (x1, max(12, y1 - 4)), cv2.FONT_HERSHEY_SIMPLEX, 0.45, (0, 220, 0), 1)
    for d in fp:
        x1, y1, x2, y2 = map(int, d["box"])
        cv2.rectangle(out, (x1, y1), (x2, y2), (0, 0, 255), 2)
        cv2.putText(out, "FP", (x1, max(12, y1 - 4)), cv2.FONT_HERSHEY_SIMPLEX, 0.45, (0, 0, 255), 1)
    for s in fn:
        x1, y1, x2, y2 = map(int, s["bbox_visible"])
        cv2.rectangle(out, (x1, y1), (x2, y2), (255, 0, 255), 2)
        cv2.putText(out, "MISS", (x1, max(12, y1 - 4)), cv2.FONT_HERSHEY_SIMPLEX, 0.45, (255, 0, 255), 1)
    for d in dets:
        cv2.circle(out, (int(d["foot"][0]), int(d["foot"][1])), 3, (0, 0, 255), -1)
    cv2.putText(out, "green TP (IoU) | cyan TP (containment; yellow = its visible box) | red FP | magenta missed | grey ignored",
                (10, out.shape[0] - 12), cv2.FONT_HERSHEY_SIMPLEX, 0.5, (255, 255, 255), 1)
    cv2.imwrite(str(path), out)


def pick_examples(frames):
    """10 frames with people, spread evenly over all scenarios (same for every model)."""
    candidates = [f["frame_id"] for f in frames if sum(f["counts"]) > 0]
    if len(candidates) <= N_EXAMPLES:
        return set(candidates)
    idx = np.linspace(0, len(candidates) - 1, N_EXAMPLES).round().astype(int)
    return {candidates[i] for i in idx}


# Phase-5 decision rule. The controller sees only zone counts, so counts
# decide; relaxed recall on seated / occluded students says whether the
# detector itself is the bottleneck. Precision/recall overall are reported
# for context but are not part of the rule.
DECISION_RULE = [
    ("count_mae_mean_over_zones", "<=", 0.5, "mean zone-count MAE (people per zone per frame)"),
    ("count_mae_max_zone", "<=", 1.0, "worst single-zone count MAE"),
    ("count_mae_total", "<=", 1.0, "total-count MAE (people per frame)"),
    ("recall_seated_relaxed", ">=", 0.85, "relaxed recall, seated students"),
    ("recall_partly_occluded_relaxed", ">=", 0.85, "relaxed recall, partly occluded students (15-85 % visible)"),
]


def rule_value(m, key):
    if key == "recall_seated_relaxed":
        return m["recall_by_category"]["seated"]["recall"]
    if key == "recall_partly_occluded_relaxed":
        return m["recall_by_category"]["partly_occluded"]["recall"]
    return m[key]


def needs_phase5(m):
    failed = []
    for key, op, limit, text in DECISION_RULE:
        v = rule_value(m, key)
        ok = v is not None and (v <= limit if op == "<=" else v >= limit)
        if not ok:
            failed.append(f"{text} = {fmt(v)} (needs {op} {limit})")
    return failed


def fmt(v):
    return "n/a" if v is None else (f"{v:.3f}" if isinstance(v, float) else str(v))


CONTAINMENT_NOTE = (
    "Why two matching rules: the CCTV hangs at the front of the room and students face it, so a seated "
    "student's visible pixels are often split in two by the desk in front of them: head and torso above "
    "the desk top, shoes below it. The ground-truth visible box (from the per-student ID mask) spans both "
    "parts, while a detector boxes the upper body, so a correct detection can fall just below IoU 0.5 "
    "(e.g. 0.48) and would be scored as one false positive plus one miss. The relaxed rule therefore also "
    "accepts a detection when at least 80 % of it lies inside an unmatched student's visible box and it "
    "covers at least 35 % of that box (after all IoU >= 0.5 matches are made, one detection per student). "
    "Strict (IoU >= 0.5 only) numbers are shown next to the relaxed ones; the containment example frames "
    "show these cases (cyan = containment match, yellow = the student's visible box)."
)


def write_report(results, frames, name="report.md"):
    per_scenario = {s: sum(1 for f in frames if f["scenario"] == s) for s in SCENARIOS}
    lines = ["# Vision baseline check", "",
             f"Frames evaluated: **{len(frames)}** ({per_scenario}); persons evaluated per model: "
             f"{results[0]['persons_evaluated']}. Confidence {CONF}, CPU inference, "
             f"students < {int(MIN_VISIBLE * 100)} % visible are ignored.", "",
             "## Decision rule (phase 5 synthetic fine-tuning)", "",
             "Phase 5 is needed for a configuration if ANY of these fails:", ""]
    for _, op, limit, text in DECISION_RULE:
        lines.append(f"- {text} {op} {limit}")
    lines += ["", "The live service uses the default inference size (640); 1280 rows are a supplementary check.",
              "", "## Matching", "", CONTAINMENT_NOTE, "", "## Results", "",
              "| metric | " + " | ".join(m["model"] for m in results) + " |",
              "|---|" + "---|" * len(results)]

    def row(name, getter):
        lines.append(f"| {name} | " + " | ".join(fmt(getter(m)) for m in results) + " |")

    lines.append("| **Counts (what the controller sees)** |" + " |" * len(results))
    for l in LABELS:
        row(f"count MAE {l}", lambda m, l=l: m["count_mae_per_zone"][l])
    row("**count MAE mean over zones**", lambda m: m["count_mae_mean_over_zones"])
    row("**count MAE worst zone**", lambda m: m["count_mae_max_zone"])
    row("**count MAE total**", lambda m: m["count_mae_total"])
    row("count bias total (det - true)", lambda m: m["count_bias_total"])
    row("frames with all 6 zones exact", lambda m: m["frames_all_zones_exact"])
    row("detections mapped OUTSIDE per frame", lambda m: m["detections_outside_room_per_frame"])
    lines.append("| **Detection: strict (IoU >= 0.5) / relaxed (+ containment)** |" + " |" * len(results))
    row("precision strict / relaxed", lambda m: f"{fmt(m['precision_strict_iou50'])} / {fmt(m['precision'])}")
    row("recall strict / relaxed", lambda m: f"{fmt(m['recall_strict_iou50'])} / {fmt(m['recall'])}")
    for k in ("seated", "partly_occluded", "walking", "fully_visible", "outside_room"):
        row(f"recall {k} strict / relaxed (n)", lambda m, k=k: (
            f"{fmt(m['recall_by_category'][k]['recall_strict_iou50'])} / "
            f"{fmt(m['recall_by_category'][k]['recall'])} ({m['recall_by_category'][k]['gt']})"))
    row("containment matches", lambda m: m["containment_matches"])
    lines.append("| **Zone assignment** |" + " |" * len(results))
    for k in ("all", "seated", "partly_occluded"):
        row(f"correct zone on relaxed TP: {k}", lambda m, k=k: m["zone_accuracy_on_tp"][k]["accuracy"])
    row("mean latency ms (CPU)", lambda m: m["mean_latency_ms_cpu"])
    row("detection matched against", lambda m: m["matched_against"])

    lines += ["", "## Decision", ""]
    for m in results:
        failed = needs_phase5(m)
        lines.append(f"- **{m['model']}**: " + ("phase 5 NEEDED - fails " + "; ".join(failed) if failed
                                               else "passes every criterion"))
    lines += ["", "Annotated examples: runs/eval/baseline_check/<model>/examples/ (10 frames) and "
              "<model>/containment_examples/ (3 frames)."]
    text = "\n".join(lines) + "\n"
    (BASE / name).write_text(text, encoding="utf-8")
    return text


def evaluate(imgsz_list=(None, 1280), min_frames=72, extra_models=()):
    frames = load_frames()
    per_scenario = {s: sum(1 for f in frames if f["scenario"] == s) for s in SCENARIOS}
    print(f"Loaded {len(frames)} frames: {per_scenario}", flush=True)
    if len(frames) < min_frames or min(per_scenario.values()) == 0:
        sys.exit(f"Only {len(frames)} frames ({per_scenario}); need >= {min_frames} across all 3 scenarios. "
                 "Run --capture first.")
    assigner = ZoneAssigner.from_file(CALIB)
    examples = pick_examples(frames)
    results = []
    for imgsz in imgsz_list:
        for tag, path in MODELS.items():
            name = tag if not imgsz else f"{tag}_imgsz{imgsz}"
            print(f"Evaluating {name} on {len(frames)} frames ...", flush=True)
            results.append(evaluate_model(name, path, frames, assigner, examples, imgsz))
        for path in extra_models:
            tag = "custom_" + Path(path).parent.parent.name if Path(path).parent.name == "weights" else "custom_" + Path(path).stem
            name = tag if not imgsz else f"{tag}_imgsz{imgsz}"
            print(f"Evaluating {name} ({path}, amodal matching) on {len(frames)} frames ...", flush=True)
            results.append(evaluate_model(name, Path(path), frames, assigner, examples, imgsz, gt_box="bbox_full"))
    print(write_report(results, frames))
    print(f"Outputs: {BASE}")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--capture", action="store_true")
    parser.add_argument("--evaluate", action="store_true")
    parser.add_argument("--frames", type=int, default=24, help="frames per scenario")
    parser.add_argument("--imgsz", type=int, nargs="*", default=None,
                        help="inference sizes to evaluate (default: 640, the service's size, and 1280)")
    parser.add_argument("--min-frames", type=int, default=72)
    parser.add_argument("--model", action="append", default=[],
                        help="extra model to compare (e.g. models/yolo_sim/srace_sim/weights/best.pt); "
                             "matched against amodal GT boxes since it is trained on amodal labels")
    args = parser.parse_args()
    if not args.capture and not args.evaluate:
        parser.error("use --capture and/or --evaluate")
    if args.capture:
        capture(args.frames)
    if args.evaluate:
        sizes = tuple(None if s == 640 else s for s in args.imgsz) if args.imgsz else (None, 1280)
        evaluate(sizes, args.min_frames, args.model)


if __name__ == "__main__":
    os.chdir(ROOT)
    main()
