param(
    [string]$Godot = "F:\Applications\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64_console.exe",
    [string]$ProjectPath = "",
    [string]$OutDir = "",
    [string]$Scenario = "all",
    [int]$Fps = 120,
    [double]$SlowMo = 0,
    [double]$DurationSim = 0,
    [switch]$KeepFrames,
    [switch]$SkipGodot
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($ProjectPath)) {
    $repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
    $ProjectPath = Join-Path $repoRoot "client"
}
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path "tools\vfx\out"
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$gitCommit = (git -C (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path rev-parse --short HEAD 2>$null)
if ([string]::IsNullOrWhiteSpace($gitCommit)) { $gitCommit = "unknown" }

if (-not $SkipGodot) {
    $godotArgs = @(
        "--path", $ProjectPath,
        "--rendering-method", "forward_plus",
        "--resolution", "1280x720",
        "--fixed-fps", "$Fps",
        "res://tests/VfxLookDevProbe.tscn",
        "--",
        "--scenario", $Scenario,
        "--fps", "$Fps",
        "--out", $OutDir,
        "--commit", $gitCommit.Trim()
    )
    if ($SlowMo -gt 0) {
        $godotArgs += @("--slowmo", $SlowMo.ToString([System.Globalization.CultureInfo]::InvariantCulture))
    }
    if ($DurationSim -gt 0) {
        $godotArgs += @("--duration-sim", $DurationSim.ToString([System.Globalization.CultureInfo]::InvariantCulture))
    }
    Write-Host "Running VfxLookDevProbe ($Scenario) -> $OutDir"
    & $Godot @godotArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Godot VfxLookDevProbe exited with code $LASTEXITCODE"
    }
}

$scenarioDirs = Get-ChildItem -Path $OutDir -Directory | Where-Object {
    ($Scenario -eq "all") -or ($_.Name -ieq $Scenario)
} | Sort-Object Name

foreach ($dir in $scenarioDirs) {
    $telemetryPath = Join-Path $dir.FullName "telemetry.json"
    if (-not (Test-Path $telemetryPath)) {
        Write-Warning "Skipping $($dir.Name): no telemetry.json"
        continue
    }
    $tel = Get-Content $telemetryPath -Raw | ConvertFrom-Json
    $frames = Get-ChildItem -Path $dir.FullName -Filter "frame_*.png" | Sort-Object Name
    if ($frames.Count -eq 0) {
        Write-Warning "Skipping $($dir.Name): no frame_*.png"
        continue
    }

    $frameCount = $frames.Count
    $stepUs = [int][Math]::Round([double]$tel.StepDt * 1000000.0)
    $slowMoVal = [double]$tel.SlowMo
    $fpsVal = [int]$tel.Fps

    # Encode smooth MP4 (libx264 yuv420p, frame counter + sim ms overlay).
    $mp4Path = Join-Path $dir.FullName "slowmo_120fps.mp4"
    $framePattern = Join-Path $dir.FullName "frame_%04d.png"
    $vfMp4 = "drawtext=fontfile='C\:/Windows/Fonts/arial.ttf':text='$($dir.Name)  n=%{n}  t=%{eif\:n*$stepUs/1000\:d}ms  $($slowMoVal.ToString('0.00', [System.Globalization.CultureInfo]::InvariantCulture))x':x=14:y=14:fontsize=20:fontcolor=white:box=1:boxcolor=black@0.58"
    & ffmpeg -y -loglevel error -framerate $fpsVal -i $framePattern `
        -c:v libx264 -pix_fmt yuv420p -crf 18 -preset fast `
        -vf $vfMp4 `
        $mp4Path
    if ($LASTEXITCODE -ne 0) {
        throw "ffmpeg mp4 encode failed for $($dir.Name)"
    }

    # Build exact 4x4 (16 evenly spaced frames) contact sheet using Pillow for crisp labels.
    $sheetPath = Join-Path $dir.FullName "contact_sheet.png"
    $sheetScript = Join-Path $PSScriptRoot "make_contact_sheet.py"
    python $sheetScript $dir.FullName $sheetPath
    if ($LASTEXITCODE -ne 0) {
        throw "Python contact sheet build failed for $($dir.Name)"
    }

    if (-not $KeepFrames) {
        Remove-Item -Path (Join-Path $dir.FullName "frame_*.png") -Force
    }
    Write-Host "Encoded $($dir.Name): slowmo_120fps.mp4 + contact_sheet.png ($frameCount frames)"
}
