# start_demo.ps1 - start the SRACE-v3 backend (blind mode) and the vision
# service in two new PowerShell windows, then check /health on both.
#
#   cd C:\Projects\SRACE-v3
#   powershell -ExecutionPolicy Bypass -File .\start_demo.ps1
#   powershell -ExecutionPolicy Bypass -File .\start_demo.ps1 -VisionModel models\yolo_sim\srace_sim\weights\best.pt
#
# Close the two windows (or Ctrl+C in each) to stop.

param(
    [string]$VisionModel = "",          # default: the service default (yolov8n.pt)
    [int]$VisionImgsz = 1280
)

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$py = Join-Path $root "venv\Scripts\python.exe"

if (-not (Test-Path $py)) { Write-Host "venv not found at $py" -ForegroundColor Red; exit 1 }

function Test-Port([int]$port) {
    try { Invoke-RestMethod -Uri "http://127.0.0.1:$port/health" -TimeoutSec 2 | Out-Null; return $true } catch { return $false }
}

if (Test-Port 8000) {
    Write-Host "Backend already running on :8000 (left as is)." -ForegroundColor Yellow
} else {
    Write-Host "Starting backend (blind mode) on :8000 ..."
    Start-Process powershell -WorkingDirectory $root -ArgumentList @(
        "-NoExit", "-Command",
        "`$Host.UI.RawUI.WindowTitle='SRACE backend :8000'; Remove-Item Env:SRACE_OCCUPANCY_MODE -ErrorAction SilentlyContinue; & '$py' -m uvicorn backend.api:app --host 127.0.0.1 --port 8000")
}

# The vision service reads the camera token the backend writes, so give the backend a head start.
for ($i = 0; $i -lt 60 -and -not (Test-Port 8000); $i++) { Start-Sleep -Seconds 1 }

if (Test-Port 8001) {
    Write-Host "Vision service already running on :8001 (left as is)." -ForegroundColor Yellow
} else {
    $modelArg = ""
    if ($VisionModel -ne "") { $modelArg = "--model '$VisionModel'" }
    Write-Host "Starting vision service on :8001 ..."
    Start-Process powershell -WorkingDirectory $root -ArgumentList @(
        "-NoExit", "-Command",
        "`$Host.UI.RawUI.WindowTitle='SRACE vision :8001'; & '$py' -m vision.service --port 8001 --imgsz $VisionImgsz $modelArg")
}

for ($i = 0; $i -lt 120 -and -not (Test-Port 8001); $i++) { Start-Sleep -Seconds 1 }

$ok = $true
foreach ($port in 8000, 8001) {
    try {
        $h = Invoke-RestMethod -Uri "http://127.0.0.1:$port/health" -TimeoutSec 5
        Write-Host ("OK  :{0}  {1}" -f $port, ($h | ConvertTo-Json -Compress)) -ForegroundColor Green
        if ($port -eq 8000 -and $h.occupancy_mode -ne "blind") { Write-Host "WARNING: backend is not in blind mode" -ForegroundColor Yellow }
        if ($port -eq 8001 -and $h.status -ne "ready") { Write-Host "WARNING: vision service degraded: $($h.errors) $($h.last_error)" -ForegroundColor Yellow; $ok = $false }
    } catch {
        Write-Host "FAIL :$port not answering /health" -ForegroundColor Red
        $ok = $false
    }
}

if ($ok) { Write-Host "`nReady. Open Unity, load Assets/room1.unity and press Play." -ForegroundColor Green }
