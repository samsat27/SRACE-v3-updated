"""
zone_mapping.py - run YOLO on one image / video and show the 6-zone counts.

Thin command-line wrapper. The zone logic lives in vision/zones.py and the
detector in vision/detector.py, both importable without side effects.

    python zone_mapping.py [--source IMAGE_OR_VIDEO] [--calib JSON] [--model PT]
"""

import argparse

import cv2

from vision.detector import PersonDetector
from vision.zones import LABELS, OUTSIDE, ZoneAssigner, draw_overlay

MODEL_PATH = r"runs/detect/runs/airc/yolov8n_classroom/weights/best.pt"

SOURCE = r"datasets/airc_person/images/test/015_0001.jpg"

CALIBRATION_PATH = "config/camera_calib_airc.json"

CONFIDENCE = 0.25

# Pixel size the legacy (airc) calibration points refer to.
REFERENCE_WIDTH = 1920
REFERENCE_HEIGHT = 1080

WINDOW_NAME = "SRACE - 6 Zone Occupancy"


def process_frame(frame, detector, assigner):

    height, width = frame.shape[:2]

    detections = detector.detect(frame)

    counts, outside, labels = assigner.count(
        [d["foot"] for d in detections], width, height
    )

    for det, label in zip(detections, labels):
        det["zone"] = label

    return draw_overlay(frame, assigner, detections, counts, outside), counts, outside


def print_counts(counts, outside):

    print("\nZone occupancy:")

    for zone in LABELS:
        print(f"{zone}: {counts[zone]}")

    total_inside = sum(counts.values())

    print("---------------------------")
    print("Room occupancy:", total_inside)
    print("Total detected:", total_inside + outside)
    print(f"{OUTSIDE.title()}:", outside)


def create_window():

    cv2.namedWindow(WINDOW_NAME, cv2.WINDOW_NORMAL)
    cv2.resizeWindow(WINDOW_NAME, 1280, 720)


def window_closed():

    key = cv2.waitKey(30) & 0xFF

    if key in (ord("q"), ord("Q"), 27):
        return True

    return cv2.getWindowProperty(WINDOW_NAME, cv2.WND_PROP_VISIBLE) < 1


def main():

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", default=SOURCE)
    parser.add_argument("--calib", default=CALIBRATION_PATH)
    parser.add_argument("--model", default=MODEL_PATH)
    parser.add_argument("--conf", type=float, default=CONFIDENCE)
    args = parser.parse_args()

    assigner = ZoneAssigner.from_file(
        args.calib, reference_size=(REFERENCE_WIDTH, REFERENCE_HEIGHT)
    )
    print("Camera calibration loaded successfully!")

    detector = PersonDetector(args.model, conf=args.conf)
    print("Model loaded successfully!")
    print("Model classes:", detector.names)

    image = cv2.imread(args.source)

    if image is not None:

        output, counts, outside = process_frame(image, detector, assigner)

        print_counts(counts, outside)

        cv2.imwrite("zone_mapping_result.jpg", output)

        print("\nOutput saved: zone_mapping_result.jpg")
        print("Press Q or ESC to exit.")

        create_window()
        cv2.imshow(WINDOW_NAME, output)

        while not window_closed():
            pass

        cv2.destroyAllWindows()
        return

    cap = cv2.VideoCapture(args.source)

    if not cap.isOpened():
        print("Error: Could not open input source.")
        return

    create_window()

    try:
        while True:
            ret, frame = cap.read()
            if not ret:
                break
            output, _, _ = process_frame(frame, detector, assigner)
            cv2.imshow(WINDOW_NAME, output)
            if window_closed():
                break
    finally:
        cap.release()
        cv2.destroyAllWindows()


if __name__ == "__main__":
    main()
