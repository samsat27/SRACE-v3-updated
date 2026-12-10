"""
vision/zones.py - pixel -> room -> Z1..Z6 zone assignment.

The logic that used to live inside zone_mapping.py, as an importable module
with no import-time side effects (no model, no file reads, no prints).

Zone geometry is the backend's: room coordinates (x, y) in metres with
x in [0, width] and y in [0, depth]; 2 columns x 3 rows; physics index
row * 2 + col with row 0 at y = 0; physics index i carries the label
core.occupancy_adapter.ZONE_ORDER[i]:

    row 0 (y = 0):        Z3 | Z6
    row 1:                Z2 | Z5
    row 2 (y = depth):    Z1 | Z4

A calibration maps image pixels to room metres with a floor-plane
homography. Feet (bottom-centre of a person box) are on the floor, so the
homography is exact for them.
"""

import json
from pathlib import Path

import cv2
import numpy as np

from core.occupancy_adapter import ZONE_ORDER
from vision.zone_mapper import HomographyZoneMapper

LABELS = ("Z1", "Z2", "Z3", "Z4", "Z5", "Z6")

OUTSIDE = "OUTSIDE"

N_ZONE_COLS = 2
N_ZONE_ROWS = 3

# BGR colours for drawing.
COLORS = {
    "Z1": (30, 120, 255),
    "Z2": (50, 200, 50),
    "Z3": (200, 50, 200),
    "Z4": (255, 120, 30),
    "Z5": (0, 200, 255),
    "Z6": (255, 200, 0),
}


def load_calibration(path):
    """Read a calibration JSON file (geometry only)."""
    with open(path, "r", encoding="utf-8-sig") as file:
        return json.load(file)


def empty_counts():
    return {label: 0 for label in LABELS}


class ZoneAssigner:
    """Assigns image points to backend zones through a floor homography."""

    def __init__(
        self,
        room_width,
        room_depth,
        image_width,
        image_height,
        corner_pixels,
        floor_pixels=None,
        floor_room=None,
    ):
        self.room_width = float(room_width)
        self.room_depth = float(room_depth)
        self.image_width = int(image_width)
        self.image_height = int(image_height)

        self.mapper = HomographyZoneMapper(
            room_width=self.room_width,
            room_depth=self.room_depth,
            n_zone_cols=N_ZONE_COLS,
            n_zone_rows=N_ZONE_ROWS,
        )

        if floor_pixels is not None and floor_room is not None and len(floor_pixels) >= 4:
            # Every floor correspondence (corners + zone grid points).
            src = np.asarray(floor_pixels, dtype=np.float64)
            dst = np.asarray(floor_room, dtype=np.float64)
            H, _ = cv2.findHomography(src, dst, 0)
            if H is None:
                raise RuntimeError("Homography computation failed")
            self.mapper.H = H
            self.mapper.calib_points = np.asarray(corner_pixels, dtype=np.float32)
        else:
            self.mapper.calibrate_from_points(corner_pixels, verbose=False)

        self.H = np.asarray(self.mapper.H, dtype=np.float64)
        self.H_inv = np.linalg.inv(self.H)

        # Sign of the homogeneous w for points on the visible floor. A point
        # whose w has the other sign lies beyond the horizon (not on the floor).
        centre = self.H_inv @ np.array([self.room_width / 2, self.room_depth / 2, 1.0])
        centre_px = centre[:2] / centre[2]
        self._w_sign = np.sign((self.H @ np.array([centre_px[0], centre_px[1], 1.0]))[2]) or 1.0

    # ------------------------------------------------------------------
    # Construction

    @classmethod
    def from_calibration(cls, calibration, reference_size=(1920, 1080)):
        """
        Build from a calibration dict.

        Unity calibrations (config/camera_calib_unity.json) carry image_width /
        image_height and every projected floor point. Legacy calibrations
        (camera_calib_airc.json) only carry 4 corners in reference_size pixels.
        """
        width = calibration.get("image_width", reference_size[0])
        height = calibration.get("image_height", reference_size[1])

        return cls(
            room_width=calibration["room_width"],
            room_depth=calibration["room_depth"],
            image_width=width,
            image_height=height,
            corner_pixels=calibration["calibration_points"],
            floor_pixels=calibration.get("floor_points_px"),
            floor_room=calibration.get("floor_points_room"),
        )

    @classmethod
    def from_file(cls, path, reference_size=(1920, 1080)):
        return cls.from_calibration(load_calibration(path), reference_size)

    # ------------------------------------------------------------------
    # Mapping

    def _to_reference(self, px, py, width, height):
        width = width or self.image_width
        height = height or self.image_height
        return (
            px * self.image_width / width,
            py * self.image_height / height,
        )

    def room_xy(self, px, py, width=None, height=None):
        """Room (x, y) in metres for an image point, or None beyond the horizon."""
        rx, ry = self._to_reference(px, py, width, height)
        v = self.H @ np.array([rx, ry, 1.0])
        if v[2] * self._w_sign <= 1e-12:
            return None
        return float(v[0] / v[2]), float(v[1] / v[2])

    def zone_index(self, px, py, width=None, height=None):
        """Backend physics index 0..5, or -1 outside the room."""
        xy = self.room_xy(px, py, width, height)
        if xy is None:
            return -1
        x, y = xy
        if x < 0 or x > self.room_width or y < 0 or y > self.room_depth:
            return -1
        col = min(N_ZONE_COLS - 1, int(x / (self.room_width / N_ZONE_COLS)))
        row = min(N_ZONE_ROWS - 1, int(y / (self.room_depth / N_ZONE_ROWS)))
        return row * N_ZONE_COLS + col

    def assign(self, px, py, width=None, height=None):
        """Zone label Z1..Z6 for an image point, or OUTSIDE."""
        index = self.zone_index(px, py, width, height)
        return ZONE_ORDER[index] if index >= 0 else OUTSIDE

    def count(self, foot_points, width=None, height=None):
        """(counts {Z1..Z6}, outside, per-point labels)."""
        counts = empty_counts()
        outside = 0
        labels = []
        for px, py in foot_points:
            label = self.assign(px, py, width, height)
            labels.append(label)
            if label == OUTSIDE:
                outside += 1
            else:
                counts[label] += 1
        return counts, outside, labels

    def room_to_pixel(self, x, y, width=None, height=None):
        width = width or self.image_width
        height = height or self.image_height
        v = self.H_inv @ np.array([x, y, 1.0])
        return (
            float(v[0] / v[2]) * width / self.image_width,
            float(v[1] / v[2]) * height / self.image_height,
        )

    def zone_polygons(self, width=None, height=None):
        """Pixel polygons (int32, 4x2) of each zone, keyed by label."""
        zone_w = self.room_width / N_ZONE_COLS
        zone_h = self.room_depth / N_ZONE_ROWS
        polygons = {}
        for index, label in enumerate(ZONE_ORDER):
            row, col = divmod(index, N_ZONE_COLS)
            x1, x2 = col * zone_w, (col + 1) * zone_w
            y1, y2 = row * zone_h, (row + 1) * zone_h
            points = [
                self.room_to_pixel(x, y, width, height)
                for x, y in ((x1, y1), (x2, y1), (x2, y2), (x1, y2))
            ]
            polygons[label] = np.round(np.array(points)).astype(np.int32)
        return polygons


# ----------------------------------------------------------------------
# Drawing (inspection images only)


def _text(frame, text, origin, scale, thickness):
    cv2.putText(frame, text, origin, cv2.FONT_HERSHEY_SIMPLEX, scale, (0, 0, 0), thickness + 2)
    cv2.putText(frame, text, origin, cv2.FONT_HERSHEY_SIMPLEX, scale, (255, 255, 255), thickness)


def draw_overlay(frame, assigner, detections, counts, outside=0, extra_lines=None):
    """
    Draw zone polygons, detections and a count panel on a copy of frame.

    detections: iterable of dicts with box (x1, y1, x2, y2), foot (x, y),
    zone (label or OUTSIDE) and conf.
    """
    height, width = frame.shape[:2]
    polygons = assigner.zone_polygons(width, height)

    overlay = frame.copy()
    for label, polygon in polygons.items():
        cv2.fillPoly(overlay, [polygon], COLORS[label])
    out = cv2.addWeighted(overlay, 0.20, frame, 0.80, 0)

    for label, polygon in polygons.items():
        cv2.polylines(out, [polygon], True, COLORS[label], 2)
        centre = tuple(np.mean(polygon, axis=0).astype(int))
        _text(out, f"{label}: {counts.get(label, 0)}", centre, 0.7, 2)

    for det in detections:
        x1, y1, x2, y2 = (int(v) for v in det["box"])
        fx, fy = (int(v) for v in det["foot"])
        colour = (0, 0, 255) if det["zone"] == OUTSIDE else (0, 255, 0)
        cv2.rectangle(out, (x1, y1), (x2, y2), colour, 2)
        cv2.circle(out, (fx, fy), 4, (0, 0, 255), -1)
        _text(out, f"{det['zone']} {det.get('conf', 0):.2f}", (x1, max(y1 - 6, 16)), 0.5, 1)

    lines = [f"Detected: {len(detections)}", f"In room: {sum(counts.values())}"]
    lines += [f"{label}: {counts.get(label, 0)}" for label in LABELS]
    lines.append(f"Outside: {outside}")
    lines += list(extra_lines or [])

    cv2.rectangle(out, (8, 8), (250, 16 + 22 * len(lines)), (25, 25, 25), -1)
    for i, line in enumerate(lines):
        cv2.putText(out, line, (16, 30 + 22 * i), cv2.FONT_HERSHEY_SIMPLEX, 0.55, (255, 255, 255), 1)

    return out


def calibration_path_default():
    return Path(__file__).resolve().parent.parent / "config" / "camera_calib_unity.json"
