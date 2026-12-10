# SRACE-v3: next steps (handover)

Last updated: 2026-12-11, end of the phase 4 session. Branch `unity-integration`; every commit is local (nothing pushed; push only when you decide to).
Run every command from the repo root in **PowerShell**:

```powershell
cd C:\Projects\SRACE-v3
```

Batch Unity tools need the **Unity Editor closed** (project lock). The backend and vision service can stay running, except while you install CUDA PyTorch.

---

## DONE

| part | what | where |
|---|---|---|
| Phase 4 | VirtualCCTV (fixed front-right ceiling corner, 1280x720, on-demand render, never sees the `ViewerOnly` layer with the grid, labels and heatmap) | `Assets/SRACE/Scripts/Environment/VirtualCCTV.cs` |
| Phase 4 | Calibration tool + self-check staleness test | menu **SRACE → Vision → Calibrate VirtualCCTV**, `config/camera_calib_unity.json` |
| Phase 4 | Frame loop: capture → POST /frame → ack `{frame_id, posted}` → POST /step; VISION OFFLINE fallback | `Assets/SRACE/Scripts/Core/VisionLink.cs`, `SRACEApiClient.cs` |
| Phase 4 | Vision service (YOLO → foot point → homography → Z1..Z6 → backend `/camera_occupancy` with token) | `vision/service.py`, `vision/zones.py`, `vision/detector.py` |
| Phase 4 | Sidebar: "Detected (camera → backend)" + "Ground truth (evaluation only)"; per-frame GT log | `runs/eval/ground_truth_frames_*.csv` |
| Phase 4 | Tests: `test_vision_service.py`, extended `test_crowd_isolation.py` | all pass (`test_env_quick.py` was already failing before phase 4: `SRACEEnv.coverage_matrix`) |
| Phase 4 | Baseline: both models fail → **phase 5 needed** | `docs/VISION_BASELINE.md` |
| Phase 4 | Service default = best baseline config: **yolov8n.pt at imgsz 1280** (CPU for now) | `vision/service.py` |
| Phase 5 | Synthetic dataset generator (amodal labels, domain randomisation, resumable). **Pilot of 150 frames done**, previews in `datasets/srace_sim/previews/` | `Assets/SRACE/Editor/SimDatasetGenerator.cs`, `scripts/generate_sim_dataset.py` |
| Phase 5 | Training script (checked with a 1-epoch CPU smoke run) | `scripts/train_sim_yolo.py` |
| Demo | `start_demo.ps1`, `DEMO_RUNBOOK.md`, `scripts/evaluate_blind_run.py` | repo root / scripts |

---

## FASTEST PATH: run everything overnight with one command

Close the Unity Editor first (the script stops if it is open). Then, in your own PowerShell window:

```powershell
cd C:\Projects\SRACE-v3
powershell -ExecutionPolicy Bypass -File .\scripts\overnight.ps1
```

It does steps 3–6 below unattended:
1. stops the backend/vision service (ports 8000/8001) and any batch Unity
2. installs CUDA PyTorch, with fallbacks (cu128 → cu130 → cu126 → unpinned). If CUDA still isn't available it continues on CPU and **skips training**, and says why.
3. generates the dataset (about 15–40 min, resumable)
4. trains on the GPU (about 1–2 h; if it fails it retries once with `--batch 4`)
5. evaluates on the 72 baseline frames and **appends the comparison table to `docs\VISION_BASELINE.md`**
6. prints a summary

It does not restart the backend or vision service afterwards.

**Reading the results in the morning**
- The last lines of the window, or the newest `Logs\overnight_<timestamp>.log`, show the `SUMMARY` block: each step's status (OK / FAILED / SKIPPED), the path to the new weights, and the key numbers per model (zone-count MAE mean and worst, total MAE, seated and occluded recall).
- `FAILED at <step>: <reason>` is the first thing that went wrong. Fix it and rerun the same command: the dataset step skips finished chunks. To run only some steps, use for example `-Steps 4,5,6`.
- The full comparison table is at the end of `docs\VISION_BASELINE.md` (section "Phase 5 fine-tuned model"); details are in `runs\eval\baseline_check\`. The `custom_srace_sim*` columns are the new model. Phase 5 succeeded if it passes the decision rule stated at the top of that report.
- Training curves are in `models\yolo_sim\srace_sim\results.png`; held-out test-split metrics (set-B characters) are in `models\yolo_sim\srace_sim_test\`.
- Then: step 7 (switch the vision service to the new model) and commit the updated doc: `git add docs\VISION_BASELINE.md; git commit -m "Phase 5 results"`.

---

## LEFT, in this order

### 1. Phase 4 Editor checks (15 min)
Follow **DEMO_RUNBOOK.md §4** (CCTV view, clean frames in `Logs\vision_frames`, VISION OFFLINE, detected vs truth, calibration staleness).

### 2. Look at the pilot label previews (5 min)
Open `datasets\srace_sim\previews\*.jpg`. Green = amodal training box (full body, including legs hidden behind the desk), yellow = visible part, red = skipped (<15 % visible). If the boxes look wrong, stop here and don't train.

### 3. Generate the full synthetic dataset (~20–40 min, Editor closed)
```powershell
.\venv\Scripts\python.exe scripts\generate_sim_dataset.py --train 2500 --val 400 --test 400
```
- 66 chunks of 50 frames. The pilot took about 13 s per chunk, so expect roughly 20–40 min.
- Safe to stop with Ctrl+C and rerun the same command: finished chunks are skipped and the pilot chunks are topped up.
- It prints per-split image and box counts at the end and refreshes `datasets\srace_sim\previews\`.
- If a chunk fails, the log is in `datasets\srace_sim\logs\<split>_<chunk>.log`.

### 4. Install CUDA PyTorch (once, ~10 min download)
Stop the backend and vision windows first (they hold torch DLLs). Then:
```powershell
.\venv\Scripts\python.exe -m pip install --upgrade torch==2.15.0 torchvision==0.29.2 --index-url https://download.pytorch.org/whl/cu128
.\venv\Scripts\python.exe -c "import torch; print(torch.__version__, torch.cuda.is_available(), torch.cuda.get_device_name(0))"
```
Expected: `2.15.0+cu128 True NVIDIA GeForce RTX 4070 Laptop GPU`.
If pip says "No matching distribution", replace `cu128` with `cu130` (or `cu126`). If no CUDA index has 2.15.0, drop the `==` pins (`torch torchvision`).

### 5. Train (~1–2 h on the RTX 4070)
```powershell
.\venv\Scripts\python.exe scripts\train_sim_yolo.py
```
- Defaults: from `yolov8n.pt`, imgsz 1280, batch 8, up to 80 epochs, early stopping after 15 epochs without improvement.
- Output: `models\yolo_sim\srace_sim\weights\best.pt` (plus a held-out test-split validation in `models\yolo_sim\srace_sim_test\`).
- If CUDA runs out of memory, add `--batch 4`.
- It never touches `runs\detect\runs\airc\yolov8n_classroom\weights\best.pt`.
- `models\yolo_sim\pilot_smoke\` is the 1-epoch CPU smoke test; you can delete it.

### 6. Evaluate against the same 72 baseline frames (~5 min)
```powershell
.\venv\Scripts\python.exe scripts\baseline_check.py --evaluate --model models\yolo_sim\srace_sim\weights\best.pt
```
The report is in `runs\eval\baseline_check\report.md`, with the new model as a `custom_srace_sim` column (matched against amodal boxes). Decide using the rule at the top of the report: mean zone-count MAE ≤ 0.5, worst zone ≤ 1.0, total MAE ≤ 1.0, relaxed seated and occluded recall ≥ 0.85. Copy the new numbers into `docs\VISION_BASELINE.md` if you want them kept in git.

### 7. Switch the live vision service to the new model
```powershell
.\venv\Scripts\python.exe -m vision.service --model models\yolo_sim\srace_sim\weights\best.pt --imgsz 1280
# or
powershell -ExecutionPolicy Bypass -File .\start_demo.ps1 -VisionModel models\yolo_sim\srace_sim\weights\best.pt
```
Check `http://127.0.0.1:8001/health`: `model_path` should be the new file and `device` should be `cuda:0`.
To make it the permanent default, change `DEFAULT_MODEL` in `vision\service.py`.

### 8. Demo
See **DEMO_RUNBOOK.md**. Start everything with `start_demo.ps1`, press Play, and afterwards run `scripts\evaluate_blind_run.py --evaluate` (start `--record` before Play).

---

## Useful commands

| what | command |
|---|---|
| backend only | `.\venv\Scripts\python.exe -m uvicorn backend.api:app --host 127.0.0.1 --port 8000` |
| vision only | `.\venv\Scripts\python.exe -m vision.service` (flags: `--model --imgsz --conf --device --save-every`) |
| all Python tests | `Get-ChildItem test_*.py \| ForEach-Object { .\venv\Scripts\python.exe $_.Name; "$($_.Name) exit $LASTEXITCODE" }` |
| Unity compile + self-check (Editor closed) | `& "C:\Program Files\Unity\Hub\Editor\6000.3.14f1\Editor\Unity.exe" -batchmode -nographics -quit -projectPath . -executeMethod SRACE.EditorTools.SelfCheckBatch.Run -logFile Logs\selfcheck.log` then `Select-String Logs\selfcheck.log -Pattern "self-check"` |
| recalibrate after moving the CCTV | Editor: **SRACE → Vision → Calibrate VirtualCCTV**, then commit `config\camera_calib_unity.json` |
| re-run the baseline capture | `.\venv\Scripts\python.exe scripts\baseline_check.py --capture --frames 24` (Editor closed) |
| commit | `git add -A; git commit -m "message"` (check `git status` first; never commit `.srace_camera_token`) |

## Known issues / notes
- Seated students: the stock detectors box only the part above the desk, so the foot point lands too far back (wrong zone or OUTSIDE). The amodal labels in phase 5 are meant to fix this. If the zone accuracy is still poor after training, consider a seated-height correction in `vision\zones.py`.
- The CCTV walls: the room walls were already opaque, so the planned camera-only wall layer wasn't needed. Only `ViewerOnly` (layer 8) exists.
- `test_env_quick.py` fails (`SRACEEnv.coverage_matrix`). This predates phase 4 and comes from the ml/ code, which phase 4 didn't touch.
