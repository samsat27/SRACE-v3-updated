# SRACE-v3 demo runbook

## 1. Start the Python side (about 1 min)

```powershell
cd C:\Projects\SRACE-v3
powershell -ExecutionPolicy Bypass -File .\start_demo.ps1
```

This opens two windows: the **backend :8000** (blind mode) and the **vision :8001** service (yolov8n.pt, imgsz 1280). Both health checks must print `OK`.
After phase 5 training, add `-VisionModel models\yolo_sim\srace_sim\weights\best.pt` to use the fine-tuned model.

Optional, to get numbers afterwards: in a third window, before pressing Play, run

```powershell
.\venv\Scripts\python.exe scripts\evaluate_blind_run.py --record
```

## 2. Unity

1. Open the project in Unity Hub (6000.3.14f1) and open `Assets/room1.unity`.
2. Pick a scenario: type `t:CrowdScheduler` in the Hierarchy search box, select that object, and set *Scenario Index* (0 regular_lecture, 1 sparse_lab, 2 break_and_return; check the names in the list).
3. Press **Play**. The console should say `Self-check PASS ... 1 VirtualCCTV (calibration current)`.
4. Keys: `Space` step now, `T` pause/resume auto steps, `M` change controller, `R` reset, `N` restart scenario, `C` next scenario, `H` dump the HUD state.

## 3. Three-minute demo script

| time | show | say |
|---|---|---|
| 0:00 | Game view + sidebar banner "BLIND MODE" | "The controller never sees the simulation. Its only input is a ceiling camera." |
| 0:30 | Scene view: select **VirtualCCTV** to show its camera preview | "A fixed CCTV in the front corner. Every 5 s step, Unity sends one JPEG to the vision service and only gets back an acknowledgement." |
| 1:00 | Sidebar: "Vision: ONLINE", **Detected (camera → backend)** next to **Ground truth (evaluation only)** | "YOLO plus a floor homography turns people into zone counts and posts them to the backend with a secret token that Unity doesn't have." |
| 1:30 | Students arriving, fans and lights switching on per zone | "stable_hybrid_ppo switches the 6 fans and 6 lights per zone, based on the camera counts." |
| 2:15 | Stop the vision window (Ctrl+C): sidebar turns red **VISION OFFLINE**, the simulation keeps stepping | "If the camera fails, the system degrades gracefully: the last occupancy is held." Restart it and it goes back to ONLINE. |
| 2:45 | Power / energy saving lines | "Energy saved compared with always-on, all without any ground-truth leak." |

## 4. Phase 4 Editor checks still to do

1. **CCTV position:** select `VirtualCCTV` in the Hierarchy. It should sit high in the front-right corner (near the whiteboard wall, opposite the doors) and its preview should show the whole room, all 6 zones and both doors.
2. **Clean frames:** after a few steps, open `Logs\vision_frames\<session>\*.jpg`. You should see textured characters exactly as in the Game view, with **no** sidebar, HUD text, zone grid lines, zone labels, heatmap colours or gizmos. The `*_annotated.jpg` files show what the service detected.
3. **Main view unchanged:** the Game view still has the grid, the heatmap and the sidebar, and the room view sits left of the sidebar (the CCTV is not affected by the HUD viewport).
4. **VISION OFFLINE:** stop the vision window. The sidebar shows red `VISION OFFLINE (occupancy held at last value)`, steps keep coming (simulated time increases) and the detected counts stay frozen. Restart it (`.\venv\Scripts\python.exe -m vision.service`) and the sidebar goes back to `Vision: ONLINE`.
5. **Detected vs truth:** the sidebar shows both `Detected (camera → backend)` (Z1..Z6) and, in the bottom panel, the yellow `Ground truth (evaluation only)` (Z1..Z6). Expect differences: the baseline detector misses many seated students (see docs/VISION_BASELINE.md).
6. **Calibration staleness:** move VirtualCCTV slightly and press Play. The console self-check FAILS with "calibration STALE", and the sidebar shows a red CCTV line. Fix it with **SRACE → Vision → Calibrate VirtualCCTV**, or undo the move. If you keep a new pose, commit `config/camera_calib_unity.json`.
7. **Preset mode (optional):** restart the backend with `$env:SRACE_OCCUPANCY_MODE="preset"`. The sidebar shows `Vision: idle (preset mode)` and keys 1–5 work. Afterwards remove the variable (`Remove-Item Env:SRACE_OCCUPANCY_MODE`) and restart the backend.

## 5. After the run

```powershell
.\venv\Scripts\python.exe scripts\evaluate_blind_run.py --evaluate
```

Uses the newest `runs\eval\ground_truth_*.csv` plus the recorded backend log. It reports the count error per zone, the reaction delay, energy vs always-on, and occupied zones left without a fan or light.
