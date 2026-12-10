# SRACE-v3 working rules
- Environment: Windows 11, PowerShell, Python 3.12 venv at .\venv, Unity 6000.3.14f1 at "C:\Program Files\Unity\Hub\Editor\6000.3.14f1\Editor\Unity.exe". Backend: python -m uvicorn backend.api:app --host 127.0.0.1 --port 8000
- Goal: a Unity digital twin where simulated students (NavMesh agents) enter and leave a 6-zone classroom, a virtual ceiling camera films them, a Python YOLO vision service turns frames into 6 zone counts, and the backend controller (default stable_hybrid_ppo) controls 6 fans and 6 lights.
- BLINDNESS RULE (non-negotiable): the controller and backend may only receive occupancy derived from camera frames by the vision service. They must never receive or read the crowd schedule, agent positions, seat assignments, or ground-truth counts, through any API field, file, shared config, or import. Ground truth goes only to evaluation logs (runs/eval/) that only offline evaluation scripts read.
- Keyboard occupancy presets (1–5) must be disabled in "blind mode". They remain available only in an explicitly separate "preset mode".
- SYNTHETIC YOLO TRAINING RULES: (1) strict train/test separation: held-out character models, scenarios, lighting and seeds for the test split; the demo/evaluation scenarios (regular_lecture, sparse_lab, break_and_return) never appear in train or val; (2) domain randomisation of characters, clothing, lighting, camera jitter, textures and occupancy levels; (3) occlusion-aware labels from visible pixels via a per-agent ID mask, skipping agents under 15% visible. Never overwrite the teammate's runs/detect/runs/airc/yolov8n_classroom/weights/best.pt.
- Python is authoritative for physics and decisions; Unity only visualises. Only one client sends POST /step.
- Do not retrain the PPO model. Do not change physics or controller logic unless asked.
- Commit after each working step on branch unity-integration.

# Current state (2026-12-11)
- Phase 4 (VirtualCCTV + vision service on :8001) is implemented and committed; the Editor checks are still pending (DEMO_RUNBOOK.md §4). Vision service default: yolov8n.pt at imgsz 1280 (the best baseline config; see docs/VISION_BASELINE.md, where every model failed, so phase 5 is needed).
- Phase 5 tooling is ready: scripts/generate_sim_dataset.py (resumable; pilot of 150 frames done; amodal labels), scripts/train_sim_yolo.py (models/yolo_sim/), baseline_check.py --model. The venv still has CPU torch; the CUDA install command is in docs/NEXT_STEPS.md.
- The handover with exact commands is docs/NEXT_STEPS.md. The demo is start_demo.ps1 + DEMO_RUNBOOK.md.
