"""
scripts/generate_sim_dataset.py - synthetic YOLO dataset for phase 5 (resumable).

Runs Unity (Editor must be closed; graphics required) once per chunk via
SRACE.EditorTools.SimDatasetGenerator. A chunk is ~50 frames from one
procedurally generated "sim_<split>_NNNN" scenario. Finished chunks leave
datasets/srace_sim/chunks/<split>_NNNN.done and are skipped on the next run,
so you can stop (Ctrl+C) and rerun the same command at any time.

Full run:
    .\\venv\\Scripts\\python.exe scripts\\generate_sim_dataset.py --train 2500 --val 400 --test 400
Pilot (about 150 frames):
    .\\venv\\Scripts\\python.exe scripts\\generate_sim_dataset.py --pilot
Previews only (draws amodal + visible boxes on N frames):
    .\\venv\\Scripts\\python.exe scripts\\generate_sim_dataset.py --previews-only 20

Splits: train/val use character set A, test uses held-out set B and held-out
sun directions; seeds per split are disjoint; the demo scenarios
(regular_lecture, sparse_lab, break_and_return) are never used.
"""

import argparse
import json
import math
import random
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "datasets" / "srace_sim"
UNITY = r"C:\Program Files\Unity\Hub\Editor\6000.3.14f1\Editor\Unity.exe"


def unity_running():
    out = subprocess.run(["tasklist", "/FI", "IMAGENAME eq Unity.exe"], capture_output=True, text=True).stdout
    return "Unity.exe" in out


def run_chunk(split, chunk, frames):
    log = OUT / "logs" / f"{split}_{chunk:04d}.log"
    log.parent.mkdir(parents=True, exist_ok=True)
    return subprocess.run([
        UNITY, "-batchmode", "-projectPath", str(ROOT),
        "-executeMethod", "SRACE.EditorTools.SimDatasetGenerator.Run",
        "-simSplit", split, "-simChunk", str(chunk), "-simFrames", str(frames),
        "-simOut", str(OUT), "-logFile", str(log),
    ]).returncode, log


def done_frames(split, chunk):
    """Frames a finished chunk produced (0 if not finished)."""
    marker = OUT / "chunks" / f"{split}_{chunk:04d}.done"
    if not marker.exists():
        return 0
    try:
        return int(marker.read_text().split()[0])
    except (ValueError, IndexError):
        return 0


def write_yaml():
    (OUT / "data.yaml").write_text(
        f"# SRACE-v3 synthetic classroom (phase 5). Amodal person boxes.\n"
        f"path: {OUT.as_posix()}\n"
        "train: images/train\nval: images/val\ntest: images/test\n"
        "names:\n  0: person\n", encoding="utf-8")


def generate(targets, per_chunk):
    if unity_running():
        sys.exit("Close the Unity Editor first (batchmode needs the project lock).")
    OUT.mkdir(parents=True, exist_ok=True)
    write_yaml()
    plan = []
    for split, total in targets.items():
        for chunk in range(math.ceil(total / per_chunk)):
            frames = min(per_chunk, total - chunk * per_chunk)
            plan.append((split, chunk, frames))
    todo = [p for p in plan if done_frames(p[0], p[1]) < p[2]]
    print(f"{len(plan)} chunks planned, {len(plan) - len(todo)} already done, {len(todo)} to run.", flush=True)
    start = time.time()
    for n, (split, chunk, frames) in enumerate(todo, 1):
        t0 = time.time()
        code, log = run_chunk(split, chunk, frames)
        took = time.time() - t0
        eta = (time.time() - start) / n * (len(todo) - n)
        print(f"[{n}/{len(todo)}] {split} chunk {chunk}: exit {code}, {took:.0f} s, ETA {eta / 60:.0f} min", flush=True)
        if code != 0:
            print(f"  FAILED, see {log}. Rerun the same command to retry.", flush=True)
            sys.exit(1)
    summary()


def summary():
    for split in ("train", "val", "test"):
        imgs = list((OUT / "images" / split).glob("*.jpg"))
        boxes = sum(len(p.read_text().splitlines()) for p in (OUT / "labels" / split).glob("*.txt"))
        print(f"{split}: {len(imgs)} images, {boxes} person boxes")


def previews(n):
    import cv2
    metas = sorted((OUT / "meta").rglob("*.json"))
    if not metas:
        sys.exit("No frames yet.")
    random.Random(0).shuffle(metas)
    pick = sorted(metas[:n])
    out = OUT / "previews"
    out.mkdir(exist_ok=True)
    for m in pick:
        meta = json.loads(m.read_text(encoding="utf-8"))
        img = cv2.imread(str(OUT / "images" / meta["split"] / (meta["name"] + ".jpg")))
        for p in meta["people"]:
            if len(p["bbox_visible"]) == 4:
                x1, y1, x2, y2 = map(int, p["bbox_visible"])
                cv2.rectangle(img, (x1, y1), (x2, y2), (0, 255, 255), 1)
            if len(p["bbox_amodal"]) == 4:
                x1, y1, x2, y2 = map(int, p["bbox_amodal"])
                colour = (0, 220, 0) if p["labelled"] else (0, 0, 255)
                cv2.rectangle(img, (x1, y1), (x2, y2), colour, 2)
                cv2.putText(img, f"{p['visible_fraction']:.2f}", (x1, max(12, y1 - 3)),
                            cv2.FONT_HERSHEY_SIMPLEX, 0.4, colour, 1)
        cv2.putText(img, f"{meta['name']} set {meta['character_set']} | green amodal label | red skipped (<15% vis) | yellow visible",
                    (10, img.shape[0] - 10), cv2.FONT_HERSHEY_SIMPLEX, 0.5, (255, 255, 255), 1)
        cv2.imwrite(str(out / (meta["name"] + ".jpg")), img)
    print(f"{len(pick)} previews -> {out}")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--train", type=int, default=2500)
    parser.add_argument("--val", type=int, default=400)
    parser.add_argument("--test", type=int, default=400)
    parser.add_argument("--frames-per-chunk", type=int, default=50)
    parser.add_argument("--pilot", action="store_true", help="100 train + 25 val + 25 test")
    parser.add_argument("--previews", type=int, default=20, help="preview frames to draw after generating")
    parser.add_argument("--previews-only", type=int, default=None)
    args = parser.parse_args()

    if args.previews_only:
        previews(args.previews_only)
        return
    targets = {"train": 100, "val": 25, "test": 25} if args.pilot else \
        {"train": args.train, "val": args.val, "test": args.test}
    per_chunk = args.frames_per_chunk   # pilot chunks are reused (and topped up) by the full run
    generate(targets, per_chunk)
    if args.previews:
        previews(args.previews)


if __name__ == "__main__":
    main()
