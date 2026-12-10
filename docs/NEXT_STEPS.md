# SRACE-v3: next steps (handover)

Last updated: 2026-12-11 (phase 4 session). Branch `unity-integration`, all commits local (nothing pushed).
Run every command from the repo root in PowerShell: `cd C:\Projects\SRACE-v3`

## Done
- Phase 4 sensing side: VirtualCCTV (Unity), the vision service (`vision/service.py`), the frame → ack → step loop, the calibration tool, the sidebar (detected vs ground truth), and the isolation tests.
- Baseline detection check: `docs/VISION_BASELINE.md`. Result: phase 5 (synthetic fine-tuning) is needed.

## Left (in order)
1. Phase 4 Editor checks (see DEMO_RUNBOOK.md once it exists).
2. Phase 5: generate the synthetic dataset, install CUDA PyTorch, train, evaluate, switch the vision service to the new model.
3. Demo.

(The sections below are filled in as each part lands.)
