"""
SRACE-v3 crowd / ground-truth isolation checks (blindness rule).

Run:
    python test_crowd_isolation.py

The hidden crowd world (seats, scenarios, agents, ground truth) must never
reach the controller. These checks prove it structurally:

  1. Nothing in backend/, core/, ml/, vision/ (or config/) names the crowd
     world, its files, or the ground-truth logs.
  2. The Unity runtime assembly (Assets/SRACE/Scripts, incl. SRACEApiClient)
     has no reference to crowd, scheduler, seat, scenario or ground-truth code.
  3. SRACE.Runtime.asmdef does not reference SRACE.Crowd (Unity forbids the
     reverse cycle, so the API client cannot even compile against it).
  4. No seat or scenario data lives under any Resources/ folder or config/.
  5. The crowd assembly has no networking code at all.
  6. The ground-truth logger writes only under runs/eval.
"""

import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent
UNITY_RUNTIME = ROOT / "Assets" / "SRACE" / "Scripts"
CROWD = ROOT / "Assets" / "SRACE" / "Crowd"
SCENARIOS = ROOT / "Assets" / "SRACE" / "Scenarios"

PYTHON_PACKAGES = ["backend", "core", "ml", "vision", "config"]

# Identifiers of the hidden world, as they would appear in code or paths.
WORLD_TERMS = [
    r"ground_truth",
    r"GroundTruth",
    r"runs[/\\]+eval",
    r"seats\.json",
    r"Assets[/\\]+SRACE",
    r"SRACE[/\\]+Scenarios",
    r"CrowdScheduler",
    r"StudentAgent",
    r"SRACE\.Crowd",
    r"regular_lecture",
    r"sparse_lab",
    r"break_and_return",
]

RUNTIME_FORBIDDEN = [
    r"Crowd",
    r"Scheduler",
    r"GroundTruth",
    r"ground_truth",
    r"\bSeat",
    r"Scenario",
    r"StudentAgent",
    r"runs[/\\]+eval",
]

NETWORK_TERMS = [
    r"UnityWebRequest",
    r"UnityEngine\.Networking",
    r"System\.Net",
    r"HttpClient",
    r"WebClient",
    r"Socket",
    r"TcpClient",
    r"UdpClient",
]

TEXT_SUFFIXES = {".py", ".json", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".txt", ".md", ".sh", ".csv"}

failures = []


def check(condition, message):
    if not condition:
        failures.append(message)
    print(("PASS " if condition else "FAIL ") + message)


def scan(files, patterns):
    hits = []
    for f in files:
        try:
            text = f.read_text(encoding="utf-8", errors="ignore")
        except OSError:
            continue
        for pattern in patterns:
            for m in re.finditer(pattern, text):
                line = text.count("\n", 0, m.start()) + 1
                hits.append(f"{f.relative_to(ROOT)}:{line}: {m.group(0)}")
    return hits


def python_side_files():
    for pkg in PYTHON_PACKAGES:
        base = ROOT / pkg
        if not base.exists():
            continue
        for f in base.rglob("*"):
            if f.is_file() and f.suffix in TEXT_SUFFIXES and "__pycache__" not in f.parts:
                yield f


# 1. Python side never names the hidden world.
hits = scan(list(python_side_files()), WORLD_TERMS)
check(not hits, "backend/core/ml/vision/config never reference the crowd world or runs/eval"
      + ("" if not hits else "\n    " + "\n    ".join(hits)))

# 2. Unity runtime assembly (API client, manager, HUD) never names the crowd.
runtime_cs = sorted(UNITY_RUNTIME.rglob("*.cs"))
check(any(f.name == "SRACEApiClient.cs" for f in runtime_cs), "SRACEApiClient.cs found in the runtime assembly folder")
hits = scan(runtime_cs, RUNTIME_FORBIDDEN)
check(not hits, "Assets/SRACE/Scripts (incl. SRACEApiClient) has no crowd/seat/scenario/ground-truth reference"
      + ("" if not hits else "\n    " + "\n    ".join(hits)))

# 3. Assembly definitions.
runtime_asmdef = json.loads((UNITY_RUNTIME / "SRACE.Runtime.asmdef").read_text(encoding="utf-8"))
crowd_asmdef = json.loads((CROWD / "SRACE.Crowd.asmdef").read_text(encoding="utf-8"))
check(runtime_asmdef["name"] == "SRACE.Runtime", "runtime asmdef is named SRACE.Runtime")
check("SRACE.Crowd" not in runtime_asmdef.get("references", []), "SRACE.Runtime does not reference SRACE.Crowd")
check("SRACE.Runtime" in crowd_asmdef.get("references", []), "SRACE.Crowd references SRACE.Runtime (one-way)")
check(crowd_asmdef.get("autoReferenced") is False, "SRACE.Crowd is not auto-referenced by other assemblies")

# 4. Seats and scenarios are Unity-only, never in Resources/ or config/.
resources_files = [f for f in (ROOT / "Assets").rglob("*") if f.is_file() and "Resources" in f.parts]
bad = [str(f.relative_to(ROOT)) for f in resources_files
       if f.stem in {"seats", "regular_lecture", "sparse_lab", "break_and_return"}]
check(not bad, "no seat or scenario file under any Resources/ folder" + ("" if not bad else ": " + ", ".join(bad)))

config_dir = ROOT / "config"
bad = [str(f.relative_to(ROOT)) for f in config_dir.rglob("*")
       if f.is_file() and f.stem in {"seats", "regular_lecture", "sparse_lab", "break_and_return"}] if config_dir.exists() else []
check(not bad, "no seat or scenario file under config/" + ("" if not bad else ": " + ", ".join(bad)))

for name in ["seats", "regular_lecture", "sparse_lab", "break_and_return"]:
    check((SCENARIOS / f"{name}.json").exists(), f"Assets/SRACE/Scenarios/{name}.json exists")

# 5. Crowd assembly never touches the network.
crowd_cs = sorted(CROWD.rglob("*.cs"))
hits = scan(crowd_cs, NETWORK_TERMS)
check(not hits, "Assets/SRACE/Crowd has no networking code"
      + ("" if not hits else "\n    " + "\n    ".join(hits)))

# 6. Ground truth goes to runs/eval only.
logger = (CROWD / "GroundTruthLogger.cs").read_text(encoding="utf-8")
check('"runs", "eval"' in logger, "GroundTruthLogger writes under runs/eval")
check("ground_truth_" in logger, "GroundTruthLogger file names start with ground_truth_")

print()
if failures:
    print(f"FAILED: {len(failures)} check(s)")
    sys.exit(1)
print("All crowd isolation checks passed.")
