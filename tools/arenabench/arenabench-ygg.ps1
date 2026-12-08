<#
.SYNOPSIS
    Detached operator launcher & status monitor for RustToDust ArenaBench on Yggdrasil.
.DESCRIPTION
    Manages remote ArenaBench bootstrap, detached nohup trainer/evolution loops, status polling,
    cross-architecture championships, preset export sync, and one-off league/eval-candidate
    invocations on Yggdrasil over SSH without holding an attached long-running session.
    Remote bash payloads are Base64-encoded before passing to native ssh.exe so Windows PowerShell 5.1
    argument quoting never strips embedded double quotes or permits shell injection.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet("bootstrap", "start", "status", "stop", "league-status", "eval-candidate", "evolve", "championship", "export-presets")]
    [string]$Action,

    [string]$SshHost = "yggdrasil",
    [string]$RemoteRoot = "~/rtd-arenabench",
    [string]$Branch = "nibu/rtd-prototype",
    [string]$AgentId = "trainer_01",
    [string]$Arch = "",
    [string]$Strategy = "",
    [string]$Slot = "",
    [int]$Threads = 12,
    [int]$Iterations = 0,
    [int]$BatchSize = 4,
    [ValidateSet("quick", "dev", "eval")]
    [string]$Suite = "eval",
    [int]$Mirrors = 3,
    [double]$MinLift = 0.5,
    [string]$CandidateRemotePath = "",
    [string]$OutCsRemotePath = "",
    [switch]$Promote,
    [switch]$WithDrop,
    [int]$TailLines = 40,
    [switch]$DryRun
)

$ErrorActionPreference = "Stop"

function Assert-SafeToken {
    param([string]$Value, [string]$Name, [switch]$AllowEmpty)
    if ([string]::IsNullOrEmpty($Value)) {
        if ($AllowEmpty) { return }
        throw "Parameter -$Name cannot be empty."
    }
    if ($Value -notmatch '^[A-Za-z0-9_./:@+-]+$') {
        throw "Parameter -$Name contains disallowed characters: '$Value'"
    }
}

function Assert-SafeRemotePath {
    param([string]$Value, [string]$Name)
    if ([string]::IsNullOrWhiteSpace($Value)) {
        throw "Parameter -$Name cannot be empty."
    }
    # Reject shell metacharacters including backticks, $, ;, |, &, <, >, (), *, ?, quotes, backslash, CR/LF
    if ($Value -notmatch '^[A-Za-z0-9_./~:@+ -]+$') {
        throw "Parameter -$Name contains unsafe path/shell characters: '$Value'"
    }
}

function Expand-RemotePathExpr {
    param([string]$PathValue, [string]$Name)
    Assert-SafeRemotePath -Value $PathValue -Name $Name
    if ($PathValue -eq "~") { return '$HOME' }
    if ($PathValue.StartsWith("~/")) { return '$HOME/' + $PathValue.Substring(2) }
    return $PathValue
}

function Invoke-YggCommand {
    param([string]$BashScript)
    $lfScript = $BashScript.Replace("`r`n", "`n").Replace("`r", "`n")
    $b64 = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($lfScript))
    # Pure ASCII single-quoted Base64 transport: zero double quotes for Windows PS 5.1 -> ssh.exe CreateProcess!
    $transportCmd = "printf '%s' '$b64' | base64 -d | bash -l"
    if ($DryRun) {
        Write-Output "TRANSPORT: $transportCmd"
        Write-Output "SCRIPT:"
        Write-Output $lfScript
        return
    }
    & ssh $SshHost $transportCmd
    if ($LASTEXITCODE -ne 0) {
        throw "Remote SSH command failed with exit code $LASTEXITCODE."
    }
}

Assert-SafeToken -Value $SshHost -Name "SshHost"
Assert-SafeToken -Value $Branch -Name "Branch"
Assert-SafeToken -Value $AgentId -Name "AgentId"
Assert-SafeToken -Value $Arch -Name "Arch" -AllowEmpty
Assert-SafeToken -Value $Strategy -Name "Strategy" -AllowEmpty
Assert-SafeToken -Value $Slot -Name "Slot" -AllowEmpty

$rootExpr = Expand-RemotePathExpr -PathValue $RemoteRoot -Name "RemoteRoot"
$minLiftStr = $MinLift.ToString([System.Globalization.CultureInfo]::InvariantCulture)

switch ($Action) {
    "bootstrap" {
        $bash = 'ROOT="{0}"; mkdir -p "$ROOT/logs" "$ROOT/repos" && if [ ! -f "$ROOT/repos/RustToDust/tools/arenabench/ygg-bootstrap.sh" ]; then git clone -b "{1}" https://eureka.gamecult.org/forge/GameCult/RustToDust.git "$ROOT/repos/RustToDust"; fi && nohup bash "$ROOT/repos/RustToDust/tools/arenabench/ygg-bootstrap.sh" --root "$ROOT" --branch "{1}" > "$ROOT/logs/bootstrap.log" 2>&1 < /dev/null & echo "PID=$! LOG=$ROOT/logs/bootstrap.log"' -f $rootExpr, $Branch
        if (-not $DryRun) { Write-Host "[arenabench-ygg] Launching detached bootstrap on $SshHost..." }
        Invoke-YggCommand $bash
        if (-not $DryRun) { Write-Host "Poll with: ssh $SshHost `"tail -n 30 '$RemoteRoot/logs/bootstrap.log'`"" }
    }

    "start" {
        $extra = ""
        if (-not [string]::IsNullOrWhiteSpace($Arch)) { $extra += " --arch `"$Arch`"" }
        if (-not [string]::IsNullOrWhiteSpace($Strategy)) { $extra += " --strategy `"$Strategy`"" }
        if (-not [string]::IsNullOrWhiteSpace($Slot)) { $extra += " --slot `"$Slot`"" }
        if ($WithDrop) { $extra += " --with-drop" }
        $bash = 'ROOT="{0}"; mkdir -p "$ROOT/logs" "$ROOT/state/{1}" && nohup bash "$ROOT/repos/RustToDust/tools/arenabench/ygg-trainer-loop.sh" --agent-id "{1}" --root "$ROOT" --threads {2} --min-lift {3}{4} > "$ROOT/logs/{1}_nohup.log" 2>&1 < /dev/null & echo "PID=$! STATUS=$ROOT/state/{1}/status.json LOG=$ROOT/logs/{1}.log"' -f $rootExpr, $AgentId, $Threads, $minLiftStr, $extra
        if (-not $DryRun) { Write-Host "[arenabench-ygg] Starting detached trainer '$AgentId' on $SshHost..." }
        Invoke-YggCommand $bash
        if (-not $DryRun) { Write-Host "Poll with: .\tools\arenabench\arenabench-ygg.ps1 status -AgentId $AgentId" }
    }

    "status" {
        $bash = 'ROOT="{0}"; echo "=== PID ==="; if [ -f "$ROOT/state/{1}/trainer.pid" ]; then pid=$(cat "$ROOT/state/{1}/trainer.pid"); echo "pid=$pid"; ps -p "$pid" -o pid,etime,%cpu,%mem,cmd || echo NOT_RUNNING; else echo NO_PID_FILE; fi; echo "=== STATUS.JSON ==="; cat "$ROOT/state/{1}/status.json" 2>/dev/null || echo NO_STATUS_FILE; echo "=== LOG TAIL ==="; tail -n {2} "$ROOT/logs/{1}.log" 2>/dev/null || echo NO_LOG_FILE' -f $rootExpr, $AgentId, $TailLines
        Invoke-YggCommand $bash
    }

    "stop" {
        $bash = 'ROOT="{0}"; if [ -f "$ROOT/state/{1}/trainer.pid" ]; then pid=$(cat "$ROOT/state/{1}/trainer.pid"); kill "$pid" 2>/dev/null && echo "Sent SIGTERM to $pid" || echo "Process $pid not running"; else echo "No PID file for {1}"; fi' -f $rootExpr, $AgentId
        Invoke-YggCommand $bash
    }

    "league-status" {
        $bash = 'ROOT="{0}"; RTD_ASSETS_DIR=/srv/rtd-server/assets dotnet "$ROOT/repos/RustToDust/src/RustToDust.ArenaBench/bin/Release/net8.0/RustToDust.ArenaBench.dll" league status --league-dir "$ROOT/league"' -f $rootExpr
        Invoke-YggCommand $bash
    }

    "eval-candidate" {
        if ([string]::IsNullOrWhiteSpace($CandidateRemotePath)) {
            throw "Specify -CandidateRemotePath <remote-json-path> for eval-candidate."
        }
        $candExpr = Expand-RemotePathExpr -PathValue $CandidateRemotePath -Name "CandidateRemotePath"
        $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
        $logName = "eval_manual_$stamp.log"
        if ($Promote) {
            $bash = 'ROOT="{0}"; mkdir -p "$ROOT/logs" "$ROOT/league" && RTD_ASSETS_DIR=/srv/rtd-server/assets nohup flock -x "$ROOT/league/.eval-promote.flock" dotnet "$ROOT/repos/RustToDust/src/RustToDust.ArenaBench/bin/Release/net8.0/RustToDust.ArenaBench.dll" eval-candidate --candidate "{1}" --league-dir "$ROOT/league" --suite eval --promote --min-lift {2} --threads {3} > "$ROOT/logs/{4}" 2>&1 < /dev/null & echo "PID=$! LOG=$ROOT/logs/{4}"' -f $rootExpr, $candExpr, $minLiftStr, $Threads, $logName
        }
        else {
            $bash = 'ROOT="{0}"; mkdir -p "$ROOT/logs" && RTD_ASSETS_DIR=/srv/rtd-server/assets nohup dotnet "$ROOT/repos/RustToDust/src/RustToDust.ArenaBench/bin/Release/net8.0/RustToDust.ArenaBench.dll" eval-candidate --candidate "{1}" --league-dir "$ROOT/league" --suite dev --threads {2} > "$ROOT/logs/{3}" 2>&1 < /dev/null & echo "PID=$! LOG=$ROOT/logs/{3}"' -f $rootExpr, $candExpr, $Threads, $logName
        }
        if (-not $DryRun) { Write-Host "[arenabench-ygg] Launching detached eval-candidate on $SshHost..." }
        Invoke-YggCommand $bash
        if (-not $DryRun) { Write-Host "Poll with: ssh $SshHost `"tail -n 40 '$RemoteRoot/logs/$logName'`"" }
    }

    "evolve" {
        $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
        $logName = "evolve_$stamp.log"
        $extra = ""
        if (-not [string]::IsNullOrWhiteSpace($Slot)) { $extra += " --slot `"$Slot`"" }
        if ($WithDrop) { $extra += " --with-drop" }
        $bash = 'ROOT="{0}"; mkdir -p "$ROOT/logs" "$ROOT/league" && RTD_ASSETS_DIR=/srv/rtd-server/assets nohup flock -x "$ROOT/league/.eval-promote.flock" dotnet "$ROOT/repos/RustToDust/src/RustToDust.ArenaBench/bin/Release/net8.0/RustToDust.ArenaBench.dll" evolve --league-dir "$ROOT/league" --threads {1} --iterations {2} --batch-size {3} --min-lift {4}{5} > "$ROOT/logs/{6}" 2>&1 < /dev/null & echo "PID=$! LOG=$ROOT/logs/{6}"' -f $rootExpr, $Threads, $Iterations, $BatchSize, $minLiftStr, $extra, $logName
        if (-not $DryRun) { Write-Host "[arenabench-ygg] Launching detached evolve on $SshHost..." }
        Invoke-YggCommand $bash
        if (-not $DryRun) { Write-Host "Poll with: ssh $SshHost `"tail -n 40 '$RemoteRoot/logs/$logName'`"" }
    }

    "championship" {
        $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
        $logName = "championship_$stamp.log"
        $extra = ""
        if ($WithDrop) { $extra = " --with-drop" }
        $bash = 'ROOT="{0}"; mkdir -p "$ROOT/logs" "$ROOT/league/championships" && RTD_ASSETS_DIR=/srv/rtd-server/assets nohup dotnet "$ROOT/repos/RustToDust/src/RustToDust.ArenaBench/bin/Release/net8.0/RustToDust.ArenaBench.dll" championship --league-dir "$ROOT/league" --suite {1} --mirrors {2} --threads {3} --out "$ROOT/league/championships"{4} > "$ROOT/logs/{5}" 2>&1 < /dev/null & echo "PID=$! LOG=$ROOT/logs/{5}"' -f $rootExpr, $Suite, $Mirrors, $Threads, $extra, $logName
        if (-not $DryRun) { Write-Host "[arenabench-ygg] Launching detached championship on $SshHost..." }
        Invoke-YggCommand $bash
        if (-not $DryRun) { Write-Host "Poll with: ssh $SshHost `"tail -n 40 '$RemoteRoot/logs/$logName'`"" }
    }

    "export-presets" {
        if ([string]::IsNullOrWhiteSpace($OutCsRemotePath)) {
            $outExpr = "$rootExpr/repos/RustToDust/src/RustToDust.ArenaBots/Contracts/PromotedPresets.cs"
        }
        else {
            $outExpr = Expand-RemotePathExpr -PathValue $OutCsRemotePath -Name "OutCsRemotePath"
        }
        $bash = 'ROOT="{0}"; RTD_ASSETS_DIR=/srv/rtd-server/assets dotnet "$ROOT/repos/RustToDust/src/RustToDust.ArenaBench/bin/Release/net8.0/RustToDust.ArenaBench.dll" export-presets --league-dir "$ROOT/league" --out-cs "{1}"' -f $rootExpr, $outExpr
        Invoke-YggCommand $bash
    }
}
