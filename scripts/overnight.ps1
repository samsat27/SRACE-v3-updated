# scripts/overnight.ps1 - unattended phase-5 run (Windows PowerShell 5.1+).
#
#   cd C:\Projects\SRACE-v3
#   powershell -ExecutionPolicy Bypass -File .\scripts\overnight.ps1
#
# Steps (stops at the first failure, everything logged to Logs\overnight_<timestamp>.log):
#   1. stop whatever listens on :8000/:8001 and any batch-mode Unity.exe
#   2. install CUDA PyTorch into .\venv (cu128 -> cu130 -> cu126 -> unpinned cu128);
#      if CUDA is still unavailable: continue on CPU, skip training/evaluation
#   3. generate the full synthetic dataset (2500/400/400), resumable, with timeout
#   4. train scripts\train_sim_yolo.py on the GPU
#   5. evaluate with scripts\baseline_check.py --model on the 72 baseline frames,
#      append the comparison table to docs\VISION_BASELINE.md
#   6. summary
# Does NOT start the backend or the vision service afterwards.
#
# Options: -Steps 1,3 (run a subset)  -DatasetTimeoutMinutes 240  -TrainTimeoutMinutes 480
#          -TestRun (a dataset timeout counts as a clean, resumable stop instead of a failure)

param(
    [string]$Steps = "1,2,3,4,5,6",      # e.g. -Steps 1,3 (a string, so it also works with -File)
    [int]$DatasetTimeoutMinutes = 240,
    [int]$TrainTimeoutMinutes = 480,
    [int]$EvalTimeoutMinutes = 90,
    [switch]$TestRun
)

# Every step checks exit codes explicitly; "Continue" stops PowerShell 5.1 from
# turning a native program's stderr output into a terminating error.
$ErrorActionPreference = "Continue"
$StepList = @($Steps -split "[,\s]+" | Where-Object { $_ -ne "" } | ForEach-Object { [int]$_ })
$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Set-Location $Root
$Py = Join-Path $Root "venv\Scripts\python.exe"
$Stamp = Get-Date -Format "yyyyMMdd_HHmmss"
New-Item -ItemType Directory -Force (Join-Path $Root "Logs") | Out-Null
$LogFile = Join-Path $Root "Logs\overnight_$Stamp.log"
$Weights = Join-Path $Root "models\yolo_sim\srace_sim\weights\best.pt"
$Status = [ordered]@{}
$CudaOk = $false

function Log([string]$msg, [string]$color = "") {
    $line = "[{0}] {1}" -f (Get-Date -Format "HH:mm:ss"), $msg
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
    if ($color) { Write-Host $line -ForegroundColor $color } else { Write-Host $line }
}

function Fail([string]$step, [string]$msg) {
    $Status[$step] = "FAILED"
    Log "FAILED at $step : $msg" "Red"
    Log "Log file: $LogFile" "Red"
    Summary
    exit 1
}

# Runs an exe, streams its stdout+stderr into the log, enforces a timeout.
# Returns the exit code, or -999 on timeout (the whole process tree is killed).
function Run([string]$exe, [string[]]$arguments, [int]$timeoutMinutes) {
    $out = Join-Path $env:TEMP "overnight_$Stamp.out.txt"
    $err = Join-Path $env:TEMP "overnight_$Stamp.err.txt"
    Remove-Item $out, $err -ErrorAction SilentlyContinue
    $quoted = $arguments | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }
    Log ("> " + $exe + " " + ($quoted -join " "))
    $p = Start-Process -FilePath $exe -ArgumentList $quoted -NoNewWindow -PassThru `
        -RedirectStandardOutput $out -RedirectStandardError $err
    $null = $p.Handle   # keep the handle so ExitCode is available later
    $deadline = (Get-Date).AddMinutes($timeoutMinutes)
    $seenOut = 0; $seenErr = 0
    while ($true) {
        $done = $p.WaitForExit(5000)
        foreach ($pair in @(@($out, [ref]$seenOut), @($err, [ref]$seenErr))) {
            if (Test-Path $pair[0]) {
                $lines = @(Get-Content $pair[0] -ErrorAction SilentlyContinue)
                for ($i = $pair[1].Value; $i -lt $lines.Count; $i++) {
                    # Progress bars use carriage returns: keep only the last segment.
                    $text = ($lines[$i] -split "`r")[-1]
                    if ($text.Trim()) { Log ("  " + $text) }
                }
                $pair[1].Value = $lines.Count
            }
        }
        if ($done) { return $p.ExitCode }
        if ((Get-Date) -gt $deadline) {
            Log "Timeout after $timeoutMinutes min: stopping process tree $($p.Id)" "Yellow"
            & taskkill.exe /T /F /PID $p.Id 2>&1 | Out-Null
            Stop-BatchUnity
            return -999
        }
    }
}

function Stop-BatchUnity {
    Get-CimInstance Win32_Process -Filter "Name='Unity.exe'" | Where-Object { $_.CommandLine -match "-batchmode" } |
        ForEach-Object { Log "Stopping batch Unity.exe pid $($_.ProcessId)"; Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
}

function PyCheck([string]$code) {
    $r = & $Py -c $code 2>$null
    return ($r | Out-String).Trim()
}

function Summary {
    Log "==================== SUMMARY ====================" "Cyan"
    foreach ($k in $Status.Keys) { Log ("{0,-28} {1}" -f $k, $Status[$k]) "Cyan" }
    if (Test-Path $Weights) { Log "New weights: $Weights" "Cyan" }
    foreach ($tag in "custom_srace_sim_imgsz1280", "custom_srace_sim", "yolov8n_stock_imgsz1280") {
        $m = Join-Path $Root "runs\eval\baseline_check\$tag\metrics.json"
        if (Test-Path $m) {
            $j = Get-Content $m -Raw | ConvertFrom-Json
            Log ("{0}: zone MAE mean {1}, worst {2}, total MAE {3}, seated recall {4}, occluded recall {5}" -f $tag,
                $j.count_mae_mean_over_zones, $j.count_mae_max_zone, $j.count_mae_total,
                $j.recall_by_category.seated.recall, $j.recall_by_category.partly_occluded.recall) "Cyan"
        }
    }
    Log "Full log: $LogFile" "Cyan"
}

Log "SRACE-v3 overnight run, steps $($StepList -join ',') (repo $Root)" "Green"
if (-not (Test-Path $Py)) { Fail "setup" "venv python not found at $Py" }

# ---------------------------------------------------------------- 1
if ($StepList -contains 1) {
    Log "STEP 1: stop backend / vision service / batch Unity" "Green"
    foreach ($port in 8000, 8001) {
        $owners = @(Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue | Select-Object -ExpandProperty OwningProcess -Unique)
        foreach ($procId in $owners) {
            $proc = Get-Process -Id $procId -ErrorAction SilentlyContinue
            Log "Stopping $($proc.ProcessName) pid $procId (port $port)"
            Stop-Process -Id $procId -Force -ErrorAction SilentlyContinue
        }
        if (-not $owners) { Log "Nothing listening on :$port" }
    }
    Stop-BatchUnity
    $editor = @(Get-CimInstance Win32_Process -Filter "Name='Unity.exe'" | Where-Object { $_.CommandLine -notmatch "-batchmode" })
    if ($editor.Count -gt 0) { Fail "1 stop services" "the Unity Editor is open (pid $($editor[0].ProcessId)). Close it and rerun." }
    Start-Sleep -Seconds 2
    $Status["1 stop services"] = "OK"
}

# ---------------------------------------------------------------- 2
if ($StepList -contains 2) {
    Log "STEP 2: CUDA PyTorch" "Green"
    $check = "import torch; print(torch.__version__, torch.cuda.is_available(), torch.cuda.get_device_name(0) if torch.cuda.is_available() else '-')"
    $now = PyCheck $check
    Log "Current torch: $now"
    if ($now -match " True ") {
        Log "CUDA already available, skipping install."
    } else {
        $attempts = @(
            @("torch==2.15.0", "torchvision==0.29.2", "https://download.pytorch.org/whl/cu128"),
            @("torch==2.15.0", "torchvision==0.29.2", "https://download.pytorch.org/whl/cu130"),
            @("torch==2.15.0", "torchvision==0.29.2", "https://download.pytorch.org/whl/cu126"),
            @("torch", "torchvision", "https://download.pytorch.org/whl/cu128")
        )
        foreach ($a in $attempts) {
            $code = Run $Py @("-m", "pip", "install", "--upgrade", "--force-reinstall", "--no-deps", $a[0], $a[1], "--index-url", $a[2]) 60
            if ($code -eq 0) {
                # torch's own dependencies (from PyPI), in case the new build needs others
                $null = Run $Py @("-m", "pip", "install", $a[0], $a[1], "--extra-index-url", $a[2]) 30
                $now = PyCheck $check
                Log "After install from $($a[2]): $now"
                if ($now -match " True ") { break }
            } else {
                Log "pip failed for $($a[0]) from $($a[2]) (exit $code), trying next option" "Yellow"
            }
        }
    }
    $now = PyCheck $check
    if ($now -match " True ") {
        $CudaOk = $true
        $Status["2 CUDA PyTorch"] = "OK ($now)"
        Log "CUDA OK: $now" "Green"
    } elseif ($now -eq "") {
        Fail "2 CUDA PyTorch" "torch no longer imports after the install. Repair: .\venv\Scripts\python.exe -m pip install --force-reinstall torch==2.15.0 torchvision==0.29.2"
    } else {
        $Status["2 CUDA PyTorch"] = "NO CUDA - continuing on CPU, training skipped ($now)"
        Log "CUDA is NOT available ($now). Continuing on CPU; training (step 4) and evaluation of a new model (step 5) will be skipped." "Yellow"
    }
} else {
    $CudaOk = (PyCheck "import torch; print(torch.cuda.is_available())") -eq "True"
}

# ---------------------------------------------------------------- 3
if ($StepList -contains 3) {
    Log "STEP 3: synthetic dataset 2500/400/400 (resumable, timeout $DatasetTimeoutMinutes min)" "Green"
    $code = -1
    for ($try = 1; $try -le 3; $try++) {
        $code = Run $Py @("-u", "scripts\generate_sim_dataset.py", "--train", "2500", "--val", "400", "--test", "400") $DatasetTimeoutMinutes
        if ($code -eq 0 -or $code -eq -999) { break }
        Log "Dataset generator exit $code (attempt $try/3); finished chunks are kept, retrying" "Yellow"
        Stop-BatchUnity
    }
    if ($code -eq -999) {
        if ($TestRun) {
            $Status["3 dataset"] = "STOPPED by test timeout (resumable)"
            Log "Test run: dataset step stopped after $DatasetTimeoutMinutes min as requested (resumable)." "Yellow"
        } else {
            Fail "3 dataset" "timed out after $DatasetTimeoutMinutes min. Rerun the script: finished chunks are skipped."
        }
    } elseif ($code -ne 0) {
        Fail "3 dataset" "generator failed 3 times (see datasets\srace_sim\logs\)."
    } else {
        $Status["3 dataset"] = "OK"
    }
}

# ---------------------------------------------------------------- 4
if ($StepList -contains 4) {
    if (-not $CudaOk) {
        $Status["4 train"] = "SKIPPED (no CUDA)"
        Log "STEP 4 skipped: CUDA not available (CPU training at imgsz 1280 would take days)." "Yellow"
    } else {
        Log "STEP 4: training (timeout $TrainTimeoutMinutes min)" "Green"
        $code = Run $Py @("-u", "scripts\train_sim_yolo.py") $TrainTimeoutMinutes
        if ($code -ne 0 -and $code -ne -999) {
            Log "Training exit $code; retrying once with --batch 4 (GPU memory)" "Yellow"
            $code = Run $Py @("-u", "scripts\train_sim_yolo.py", "--batch", "4") $TrainTimeoutMinutes
        }
        if ($code -eq -999) { Fail "4 train" "timed out after $TrainTimeoutMinutes min (last.pt is in models\yolo_sim\srace_sim\weights)" }
        if ($code -ne 0) { Fail "4 train" "train_sim_yolo.py exit $code" }
        if (-not (Test-Path $Weights)) { Fail "4 train" "no weights at $Weights" }
        $Status["4 train"] = "OK"
    }
}

# ---------------------------------------------------------------- 5
if ($StepList -contains 5) {
    if (-not (Test-Path $Weights)) {
        $Status["5 evaluate"] = "SKIPPED (no trained weights)"
        Log "STEP 5 skipped: $Weights does not exist." "Yellow"
    } else {
        Log "STEP 5: baseline comparison on the 72 baseline frames" "Green"
        $code = Run $Py @("-u", "scripts\baseline_check.py", "--evaluate", "--model", $Weights) $EvalTimeoutMinutes
        if ($code -ne 0) { Fail "5 evaluate" "baseline_check.py exit $code" }
        $report = Join-Path $Root "runs\eval\baseline_check\report.md"
        $body = (Get-Content $report -Raw -Encoding UTF8) -replace "(?m)^# Vision baseline check", "" -replace "(?m)^## ", "#### "
        $section = "`r`n`r`n## Phase 5 fine-tuned model ($(Get-Date -Format 'yyyy-MM-dd HH:mm'), overnight.ps1)`r`n`r`n" +
            "Weights: ``models/yolo_sim/srace_sim/weights/best.pt`` (matched against amodal GT boxes; the other columns repeat the baseline).`r`n" + $body
        Add-Content -Path (Join-Path $Root "docs\VISION_BASELINE.md") -Value $section -Encoding UTF8
        Log "Comparison table appended to docs\VISION_BASELINE.md:"
        Get-Content $report -Encoding UTF8 | Where-Object { $_ -match '^\|' -or $_ -match '^- \*\*' } | ForEach-Object { Log $_ }
        $Status["5 evaluate"] = "OK (docs\VISION_BASELINE.md updated)"
    }
}

# ---------------------------------------------------------------- 6
Summary
Log "Done. The backend and vision service were NOT restarted." "Green"
exit 0
