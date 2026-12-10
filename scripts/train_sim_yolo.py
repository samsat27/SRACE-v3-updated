"""
scripts/train_sim_yolo.py - fine-tune yolov8n.pt on the synthetic classroom set.

    .\\venv\\Scripts\\python.exe scripts\\train_sim_yolo.py
    .\\venv\\Scripts\\python.exe scripts\\train_sim_yolo.py --epochs 80 --batch 8 --imgsz 1280

Starts from the stock COCO yolov8n.pt (repo root), trains on
datasets/srace_sim/data.yaml (amodal person boxes) on the GPU, with early
stopping, and writes to models/yolo_sim/<name>/ (weights/best.pt). It never
reads or writes the team's runs/detect/runs/airc/yolov8n_classroom/weights/best.pt.
After training, the held-out test split (set B characters) is evaluated.
"""

import argparse
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
DATA = ROOT / "datasets" / "srace_sim" / "data.yaml"
PROTECTED = (ROOT / "runs/detect/runs/airc/yolov8n_classroom/weights/best.pt").resolve()


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--data", default=str(DATA))
    parser.add_argument("--weights", default=str(ROOT / "yolov8n.pt"))
    parser.add_argument("--epochs", type=int, default=80)
    parser.add_argument("--patience", type=int, default=15, help="early stopping (epochs without improvement)")
    parser.add_argument("--imgsz", type=int, default=1280)
    parser.add_argument("--batch", type=int, default=8, help="lower it (4) if the GPU runs out of memory")
    parser.add_argument("--workers", type=int, default=4)
    parser.add_argument("--name", default="srace_sim")
    parser.add_argument("--allow-cpu", action="store_true")
    args = parser.parse_args()

    import torch
    from ultralytics import YOLO

    if not torch.cuda.is_available() and not args.allow_cpu:
        sys.exit("CUDA is not available. Install the CUDA build of PyTorch (see docs/NEXT_STEPS.md) "
                 "or pass --allow-cpu (very slow).")
    device = 0 if torch.cuda.is_available() else "cpu"
    print("Device:", torch.cuda.get_device_name(0) if device == 0 else "cpu")

    if Path(args.weights).resolve() == PROTECTED:
        sys.exit("Refusing to start from the team's best.pt; use yolov8n.pt.")
    if not Path(args.data).is_file():
        sys.exit(f"{args.data} not found: generate the dataset first (scripts/generate_sim_dataset.py).")

    project = ROOT / "models" / "yolo_sim"
    model = YOLO(args.weights)
    model.train(
        data=args.data,
        epochs=args.epochs,
        patience=args.patience,
        imgsz=args.imgsz,
        batch=args.batch,
        workers=args.workers,
        device=device,
        project=str(project),
        name=args.name,
        exist_ok=True,
        pretrained=True,
        plots=True,
        # light photometric/geometric augmentation on top of the renderer's randomisation
        hsv_h=0.015, hsv_s=0.5, hsv_v=0.4, degrees=0.0, translate=0.05, scale=0.3, fliplr=0.5, mosaic=0.5,
    )

    best = project / args.name / "weights" / "best.pt"
    print("Best weights:", best)
    print("Held-out test split (set B characters):")
    YOLO(str(best)).val(data=args.data, split="test", imgsz=args.imgsz, device=device,
                        project=str(project), name=args.name + "_test", exist_ok=True)


if __name__ == "__main__":
    main()
