# Vision baseline (phase 4)

Generated on 2026-12-11 by `scripts/baseline_check.py` (capture: `SRACE.EditorTools.BaselineCapture`).
Detection was run on the CPU (CUDA PyTorch is not installed yet). The raw outputs are in `runs/eval/baseline_check/`, which git ignores.

How to reproduce (Unity Editor closed):

```powershell
.\venv\Scripts\python.exe scripts\baseline_check.py --capture --frames 24
.\venv\Scripts\python.exe scripts\baseline_check.py --evaluate
```

Setup: VirtualCCTV at 1280x720, front-right ceiling corner, 64 deg vertical FOV, all ceiling lights on. For every frame the ground truth contains the per-zone counts (the same counting rule as the ground-truth logger) and, per student, the visible box from a per-student ID mask (desks and other students occlude), the unoccluded area, and the seated flag. The scenarios are the held-out demo scenarios (regular_lecture, sparse_lab, break_and_return) with their own seeds and the set-B characters, so none of this data may ever be used for training.

Frames evaluated: **72** ({'regular_lecture': 24, 'sparse_lab': 24, 'break_and_return': 24}); persons evaluated per model: 1088. Confidence 0.25, CPU inference, students < 15 % visible are ignored.

## Decision rule (phase 5 synthetic fine-tuning)

Phase 5 is needed for a configuration if ANY of these fails:

- mean zone-count MAE (people per zone per frame) <= 0.5
- worst single-zone count MAE <= 1.0
- total-count MAE (people per frame) <= 1.0
- relaxed recall, seated students >= 0.85
- relaxed recall, partly occluded students (15-85 % visible) >= 0.85

The live service uses the default inference size (640); 1280 rows are a supplementary check.

## Matching

Why two matching rules: the CCTV hangs at the front of the room and students face it, so a seated student's visible pixels are often split in two by the desk in front of them: head and torso above the desk top, shoes below it. The ground-truth visible box (from the per-student ID mask) spans both parts, while a detector boxes the upper body, so a correct detection can fall just below IoU 0.5 (e.g. 0.48) and would be scored as one false positive plus one miss. The relaxed rule therefore also accepts a detection when at least 80 % of it lies inside an unmatched student's visible box and it covers at least 35 % of that box (after all IoU >= 0.5 matches are made, one detection per student). Strict (IoU >= 0.5 only) numbers are shown next to the relaxed ones; the containment example frames show these cases (cyan = containment match, yellow = the student's visible box).

## Results

| metric | best_pt | yolov8n_stock | best_pt_imgsz1280 | yolov8n_stock_imgsz1280 |
|---|---|---|---|---|
| **Counts (what the controller sees)** | | | | |
| count MAE Z1 | 3.639 | 3.917 | 4.097 | 2.722 |
| count MAE Z2 | 2.375 | 1.750 | 2.542 | 1.639 |
| count MAE Z3 | 2.444 | 1.667 | 2.444 | 0.458 |
| count MAE Z4 | 3.014 | 2.792 | 2.792 | 2.250 |
| count MAE Z5 | 1.375 | 0.431 | 1.375 | 0.389 |
| count MAE Z6 | 1.694 | 0.083 | 1.694 | 0.000 |
| **count MAE mean over zones** | 2.424 | 1.773 | 2.491 | 1.243 |
| **count MAE worst zone** | 3.639 | 3.917 | 4.097 | 2.722 |
| **count MAE total** | 14.542 | 10.417 | 14.750 | 7.042 |
| count bias total (det - true) | -14.542 | -10.417 | -14.750 | -7.042 |
| frames with all 6 zones exact | 0.139 | 0.153 | 0.153 | 0.167 |
| detections mapped OUTSIDE per frame | 1.139 | 3.431 | 2.028 | 6.639 |
| **Detection: strict (IoU >= 0.5) / relaxed (+ containment)** | | | | |
| precision strict / relaxed | 0.246 / 0.308 | 0.319 / 0.638 | 0.324 / 0.536 | 0.289 / 0.653 |
| recall strict / relaxed | 0.029 / 0.037 | 0.171 / 0.345 | 0.053 / 0.088 | 0.283 / 0.640 |
| recall seated strict / relaxed (n) | 0.030 / 0.038 (1052) | 0.158 / 0.333 (1052) | 0.052 / 0.086 (1052) | 0.266 / 0.632 (1052) |
| recall partly_occluded strict / relaxed (n) | 0.030 / 0.037 (1080) | 0.165 / 0.340 (1080) | 0.052 / 0.086 (1080) | 0.278 / 0.637 (1080) |
| recall walking strict / relaxed (n) | 0.000 / 0.000 (23) | 0.696 / 0.870 (23) | 0.130 / 0.217 (23) | 0.913 / 1.000 (23) |
| recall fully_visible strict / relaxed (n) | 0.000 / 0.000 (8) | 1.000 / 1.000 (8) | 0.250 / 0.375 (8) | 1.000 / 1.000 (8) |
| recall outside_room strict / relaxed (n) | 0.000 / 0.000 (13) | 0.308 / 0.385 (13) | 0.000 / 0.000 (13) | 0.538 / 0.615 (13) |
| containment matches | 8 | 189 | 38 | 388 |
| **Zone assignment** | | | | |
| correct zone on relaxed TP: all | 0.800 | 0.430 | 0.010 | 0.464 |
| correct zone on relaxed TP: seated | 0.800 | 0.440 | 0.000 | 0.471 |
| correct zone on relaxed TP: partly_occluded | 0.800 | 0.425 | 0.000 | 0.465 |
| mean latency ms (CPU) | 32.600 | 16.700 | 40.900 | 41.900 |

## Decision

- **best_pt**: phase 5 NEEDED - fails mean zone-count MAE (people per zone per frame) = 2.424 (needs <= 0.5); worst single-zone count MAE = 3.639 (needs <= 1.0); total-count MAE (people per frame) = 14.542 (needs <= 1.0); relaxed recall, seated students = 0.038 (needs >= 0.85); relaxed recall, partly occluded students (15-85 % visible) = 0.037 (needs >= 0.85)
- **yolov8n_stock**: phase 5 NEEDED - fails mean zone-count MAE (people per zone per frame) = 1.773 (needs <= 0.5); worst single-zone count MAE = 3.917 (needs <= 1.0); total-count MAE (people per frame) = 10.417 (needs <= 1.0); relaxed recall, seated students = 0.333 (needs >= 0.85); relaxed recall, partly occluded students (15-85 % visible) = 0.340 (needs >= 0.85)
- **best_pt_imgsz1280**: phase 5 NEEDED - fails mean zone-count MAE (people per zone per frame) = 2.491 (needs <= 0.5); worst single-zone count MAE = 4.097 (needs <= 1.0); total-count MAE (people per frame) = 14.750 (needs <= 1.0); relaxed recall, seated students = 0.086 (needs >= 0.85); relaxed recall, partly occluded students (15-85 % visible) = 0.086 (needs >= 0.85)
- **yolov8n_stock_imgsz1280**: phase 5 NEEDED - fails mean zone-count MAE (people per zone per frame) = 1.243 (needs <= 0.5); worst single-zone count MAE = 2.722 (needs <= 1.0); total-count MAE (people per frame) = 7.042 (needs <= 1.0); relaxed recall, seated students = 0.632 (needs >= 0.85); relaxed recall, partly occluded students (15-85 % visible) = 0.637 (needs >= 0.85)

Annotated examples: runs/eval/baseline_check/<model>/examples/ (10 frames) and <model>/containment_examples/ (3 frames).

## What the numbers say

1. **Phase 5 is needed.** Every configuration fails every count criterion by a wide margin. The best one (stock yolov8n at imgsz 1280, which is not what the service runs) still misses about 7 people per frame. At the service's 640 size the stock model misses about 10 people per frame and the team's best.pt about 14.5.
2. **best.pt barely fires on this domain** (relaxed recall 0.04). It was fine-tuned on real AIRC classroom footage from a different viewpoint and doesn't transfer to the synthetic Mixamo room. Stock yolov8n does better but finds only about one seated student in three at 640.
3. **Seated and partly occluded students are the failure mode.** About 97 % of the evaluated people are seated, and seen from the front almost all of them are 15-85 % visible behind desks. Walking and fully visible students are detected well by the stock model (recall 0.87-1.0).
4. **Zone assignment is a second, separate problem.** Even when a seated student is detected, only 43-47 % land in the right zone (stock model). A seated student's box ends at the desk top, roughly 0.75 m above the floor, so the "foot point" back-projects too far from the camera, often past the back wall (3-7 detections per frame are mapped OUTSIDE). Better recall from fine-tuning alone won't fix this.

## Recommendation for phase 5

- Fine-tune on synthetic frames following the CLAUDE.md rules (set-A characters and separate training scenarios, domain randomisation, occlusion-aware labels from the ID mask, skipping students under 15 % visible). The capture and ID-mask code in `BaselineCapture.cs` is the starting point.
- Decide how a seated person's floor position is recovered. Options: label and train **amodal (full-extent) boxes** so the box bottom is the real foot point, add a seated-height correction in `vision/zones.py`, or move the camera higher or further back. This choice affects the labels, so it should be made before generating training data.
- Consider imgsz 1280 for the service. It nearly doubles recall for the stock model, at about 42 ms per frame on CPU.
- Install the CUDA build of PyTorch before training (deferred until now, as agreed).
- Re-run this same baseline on the fine-tuned model with the same 72 frames. These frames are test data and must stay out of training.

## Containment examples (stock yolov8n, 640)

Cyan boxes are detections accepted only by the containment rule. The thin yellow box is that student's visible box, which reaches down to the shoes under the desk. Green boxes are strict IoU matches, red are false positives, magenta are misses.

![containment 1](vision_baseline/containment_break_and_return_013.jpg)
![containment 2](vision_baseline/containment_break_and_return_014.jpg)
![containment 3](vision_baseline/containment_break_and_return_019.jpg)

Same frame, both models:

![stock](vision_baseline/example_regular_lecture_014_stock.jpg)
![best.pt](vision_baseline/example_regular_lecture_014_best.jpg)


## Phase 5 fine-tuned model (2026-12-11 04:31, overnight.ps1)

Weights: `models/yolo_sim/srace_sim/weights/best.pt` (matched against amodal GT boxes; the other columns repeat the baseline).


Frames evaluated: **72** ({'regular_lecture': 24, 'sparse_lab': 24, 'break_and_return': 24}); persons evaluated per model: 1088. Confidence 0.25, CPU inference, students < 15 % visible are ignored.

#### Decision rule (phase 5 synthetic fine-tuning)

Phase 5 is needed for a configuration if ANY of these fails:

- mean zone-count MAE (people per zone per frame) <= 0.5
- worst single-zone count MAE <= 1.0
- total-count MAE (people per frame) <= 1.0
- relaxed recall, seated students >= 0.85
- relaxed recall, partly occluded students (15-85 % visible) >= 0.85

The live service uses the default inference size (640); 1280 rows are a supplementary check.

#### Matching

Why two matching rules: the CCTV hangs at the front of the room and students face it, so a seated student's visible pixels are often split in two by the desk in front of them: head and torso above the desk top, shoes below it. The ground-truth visible box (from the per-student ID mask) spans both parts, while a detector boxes the upper body, so a correct detection can fall just below IoU 0.5 (e.g. 0.48) and would be scored as one false positive plus one miss. The relaxed rule therefore also accepts a detection when at least 80 % of it lies inside an unmatched student's visible box and it covers at least 35 % of that box (after all IoU >= 0.5 matches are made, one detection per student). Strict (IoU >= 0.5 only) numbers are shown next to the relaxed ones; the containment example frames show these cases (cyan = containment match, yellow = the student's visible box).

#### Results

| metric | best_pt | yolov8n_stock | custom_srace_sim | best_pt_imgsz1280 | yolov8n_stock_imgsz1280 | custom_srace_sim_imgsz1280 |
|---|---|---|---|---|---|---|
| **Counts (what the controller sees)** | | | | | | |
| count MAE Z1 | 3.639 | 3.917 | 0.069 | 4.097 | 2.722 | 0.069 |
| count MAE Z2 | 2.375 | 1.750 | 0.389 | 2.542 | 1.639 | 0.389 |
| count MAE Z3 | 2.444 | 1.667 | 0.514 | 2.444 | 0.458 | 0.514 |
| count MAE Z4 | 3.014 | 2.792 | 0.514 | 2.792 | 2.250 | 0.514 |
| count MAE Z5 | 1.375 | 0.431 | 0.000 | 1.375 | 0.389 | 0.000 |
| count MAE Z6 | 1.694 | 0.083 | 0.000 | 1.694 | 0.000 | 0.000 |
| **count MAE mean over zones** | 2.424 | 1.773 | 0.248 | 2.491 | 1.243 | 0.248 |
| **count MAE worst zone** | 3.639 | 3.917 | 0.514 | 4.097 | 2.722 | 0.514 |
| **count MAE total** | 14.542 | 10.417 | 1.292 | 14.750 | 7.042 | 1.292 |
| count bias total (det - true) | -14.542 | -10.417 | -1.125 | -14.750 | -7.042 | -1.125 |
| frames with all 6 zones exact | 0.139 | 0.153 | 0.333 | 0.153 | 0.167 | 0.333 |
| detections mapped OUTSIDE per frame | 1.139 | 3.431 | 0.111 | 2.028 | 6.639 | 0.111 |
| **Detection: strict (IoU >= 0.5) / relaxed (+ containment)** | | | | | | |
| precision strict / relaxed | 0.246 / 0.308 | 0.319 / 0.638 | 0.991 / 0.991 | 0.324 / 0.536 | 0.289 / 0.653 | 0.991 / 0.991 |
| recall strict / relaxed | 0.029 / 0.037 | 0.171 / 0.345 | 0.931 / 0.931 | 0.053 / 0.088 | 0.283 / 0.640 | 0.931 / 0.931 |
| recall seated strict / relaxed (n) | 0.030 / 0.038 (1052) | 0.158 / 0.333 (1052) | 0.932 / 0.932 (1052) | 0.052 / 0.086 (1052) | 0.266 / 0.632 (1052) | 0.932 / 0.932 (1052) |
| recall partly_occluded strict / relaxed (n) | 0.030 / 0.037 (1080) | 0.165 / 0.340 (1080) | 0.931 / 0.931 (1080) | 0.052 / 0.086 (1080) | 0.278 / 0.637 (1080) | 0.931 / 0.931 (1080) |
| recall walking strict / relaxed (n) | 0.000 / 0.000 (23) | 0.696 / 0.870 (23) | 1.000 / 1.000 (23) | 0.130 / 0.217 (23) | 0.913 / 1.000 (23) | 1.000 / 1.000 (23) |
| recall fully_visible strict / relaxed (n) | 0.000 / 0.000 (8) | 1.000 / 1.000 (8) | 1.000 / 1.000 (8) | 0.250 / 0.375 (8) | 1.000 / 1.000 (8) | 1.000 / 1.000 (8) |
| recall outside_room strict / relaxed (n) | 0.000 / 0.000 (13) | 0.308 / 0.385 (13) | 0.692 / 0.692 (13) | 0.000 / 0.000 (13) | 0.538 / 0.615 (13) | 0.692 / 0.692 (13) |
| containment matches | 8 | 189 | 0 | 38 | 388 | 0 |
| **Zone assignment** | | | | | | |
| correct zone on relaxed TP: all | 0.800 | 0.430 | 0.996 | 0.010 | 0.464 | 0.996 |
| correct zone on relaxed TP: seated | 0.800 | 0.440 | 1.000 | 0.000 | 0.471 | 1.000 |
| correct zone on relaxed TP: partly_occluded | 0.800 | 0.425 | 0.999 | 0.000 | 0.465 | 0.999 |
| mean latency ms (CPU) | 81.100 | 57.500 | 152.900 | 143.800 | 140.900 | 138.400 |
| detection matched against | visible GT boxes | visible GT boxes | amodal (full-body) GT boxes | visible GT boxes | visible GT boxes | amodal (full-body) GT boxes |

#### Decision

- **best_pt**: phase 5 NEEDED - fails mean zone-count MAE (people per zone per frame) = 2.424 (needs <= 0.5); worst single-zone count MAE = 3.639 (needs <= 1.0); total-count MAE (people per frame) = 14.542 (needs <= 1.0); relaxed recall, seated students = 0.038 (needs >= 0.85); relaxed recall, partly occluded students (15-85 % visible) = 0.037 (needs >= 0.85)
- **yolov8n_stock**: phase 5 NEEDED - fails mean zone-count MAE (people per zone per frame) = 1.773 (needs <= 0.5); worst single-zone count MAE = 3.917 (needs <= 1.0); total-count MAE (people per frame) = 10.417 (needs <= 1.0); relaxed recall, seated students = 0.333 (needs >= 0.85); relaxed recall, partly occluded students (15-85 % visible) = 0.340 (needs >= 0.85)
- **custom_srace_sim**: phase 5 NEEDED - fails total-count MAE (people per frame) = 1.292 (needs <= 1.0)
- **best_pt_imgsz1280**: phase 5 NEEDED - fails mean zone-count MAE (people per zone per frame) = 2.491 (needs <= 0.5); worst single-zone count MAE = 4.097 (needs <= 1.0); total-count MAE (people per frame) = 14.750 (needs <= 1.0); relaxed recall, seated students = 0.086 (needs >= 0.85); relaxed recall, partly occluded students (15-85 % visible) = 0.086 (needs >= 0.85)
- **yolov8n_stock_imgsz1280**: phase 5 NEEDED - fails mean zone-count MAE (people per zone per frame) = 1.243 (needs <= 0.5); worst single-zone count MAE = 2.722 (needs <= 1.0); total-count MAE (people per frame) = 7.042 (needs <= 1.0); relaxed recall, seated students = 0.632 (needs >= 0.85); relaxed recall, partly occluded students (15-85 % visible) = 0.637 (needs >= 0.85)
- **custom_srace_sim_imgsz1280**: phase 5 NEEDED - fails total-count MAE (people per frame) = 1.292 (needs <= 1.0)

Annotated examples: runs/eval/baseline_check/<model>/examples/ (10 frames) and <model>/containment_examples/ (3 frames).

