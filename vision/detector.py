"""
vision/detector.py - YOLO person detector (person class only).

Importing this module loads nothing: torch and ultralytics are imported
when a PersonDetector is created.
"""

from pathlib import Path


def resolve_device(requested=None):
    """'cuda:0' when a CUDA GPU is usable, else 'cpu' (or the requested device)."""
    import torch

    if requested and requested != "auto":
        return requested

    return "cuda:0" if torch.cuda.is_available() else "cpu"


def device_name(device):
    import torch

    if str(device).startswith("cuda") and torch.cuda.is_available():
        index = int(str(device).split(":")[1]) if ":" in str(device) else 0
        return torch.cuda.get_device_name(index)

    return "cpu"


class PersonDetector:
    """Runs a YOLO model and returns person boxes with their foot points."""

    def __init__(self, model_path, device=None, conf=0.25, imgsz=None):
        from ultralytics import YOLO

        self.model_path = str(model_path)

        if not Path(self.model_path).is_file():
            raise FileNotFoundError(f"Model not found: {self.model_path}")

        self.device = resolve_device(device)
        self.device_name = device_name(self.device)
        self.conf = float(conf)
        self.imgsz = imgsz

        self.model = YOLO(self.model_path)
        self.names = dict(self.model.names)

        persons = [i for i, n in self.names.items() if str(n).lower() == "person"]

        if not persons and len(self.names) == 1:
            # Single-class detector (e.g. trained with single_cls): its one class is a person.
            persons = list(self.names)

        if not persons:
            raise ValueError(f"Model {self.model_path} has no 'person' class: {self.names}")

        self.person_class = int(persons[0])

    def detect(self, frame):
        """
        Person detections in a BGR image.

        Returns a list of dicts: box [x1, y1, x2, y2] (pixels), conf, and
        foot [x, y], the bottom-centre of the box.
        """
        kwargs = dict(
            source=frame,
            conf=self.conf,
            classes=[self.person_class],
            device=self.device,
            verbose=False,
        )

        if self.imgsz:
            kwargs["imgsz"] = self.imgsz

        result = self.model.predict(**kwargs)[0]

        detections = []

        if result.boxes is None:
            return detections

        for box in result.boxes:

            if int(box.cls[0]) != self.person_class:
                continue

            x1, y1, x2, y2 = (float(v) for v in box.xyxy[0].tolist())

            detections.append({
                "box": [x1, y1, x2, y2],
                "conf": float(box.conf[0]),
                "foot": [(x1 + x2) / 2.0, y2],
            })

        return detections
