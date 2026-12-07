<#
.SYNOPSIS
    Detached operator launcher & status monitor for RustToDust ArenaBench on Yggdrasil.
.DESCRIPTION
    Manages remote ArenaBench bootstrap, detached nohup trainer loops, status polling,
    and one-off league/eval-candidate invocations on Yggdrasil over SSH without holding
    an attached long-running session.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet("bootstrap", "start", "status", "stop", "league-status", "eval-candidate")]
    [string]$Action,

    [string]$SshHost = "yggdrasil",
    [string]$RemoteRoot = "~/rtd-arenabench",
    [string]$Branch = "nibu/rtd-prototype",
    [string]$AgentId = "trainer_01",
    [string]$Arch = "",
    [string]$Strategy = "",
    [int]$Threads = 8,
    [double]$MinLift = 0.5,
    [string]$CandidateRemotePath = "",
    [switch]$Promote,
    [int]$TailLines = 40,
    [switch]$DryRun
)

$ErrorActionPreference = "Stop"

function Assert-SafeToken {
    param([string]$Value, [string]$Name)
    if ($Value -match "['`"`r`n;`$]") {
        throw "Parameter -$Name contains unsafe shell characters: '$Value'"
    }
}

function Expand-RemoteRootExpr {
    param([string]$Root)
    Assert-SafeToken -Value $Root -Name "RemoteRoot"
    if ($Root -eq "~") { return '$HOME' }
    if ($Root.StartsWith("~/")) { return '$HOME/' + $Root.Substring(2) }
    return $Root
}

function Invoke-YggCommand {
    param([string]$BashScript)
    if ($BashScript.Contains("'")) {
        throw "Internal error: bash script body must not contain single quotes."
    }
    $remoteCmd = "bash -lc '$BashScript'"
    if ($DryRun) {
        Write-Output $remoteCmd
        return
    }
    & ssh $SshHost $remoteCmd
    if ($LASTEXITCODE -ne 0) {
        throw "Remote SSH command failed with exit code $LASTEXITCODE."
    }
}

Assert-SafeToken -Value $Branch -Name "Branch"
Assert-SafeToken -Value $AgentId -Name "AgentId"
Assert-SafeToken -Value $Arch -Name "Arch"
Assert-SafeToken -Value $Strategy -Name "Strategy"
$rootExpr = Expand-RemoteRootExpr -Root $RemoteRoot
$minLiftStr = $MinLift.ToString([System.Globalization.CultureInfo]::InvariantCulture)

switch ($Action) {
    "bootstrap" {
        $bash = 'ROOT="{0}"; mkdir -p "$ROOT/logs" && nohup "$ROOT/repos/RustToDust/tools/arenabench/ygg-bootstrap.sh" --root "$ROOT" --branch "{1}" > "$ROOT/logs/bootstrap.log" 2>&1 < /dev/null & echo "PID=$! LOG=$ROOT/logs/bootstrap.log"' -f $rootExpr, $Branch
        if (-not $DryRun) { Write-Host "[arenabench-ygg] Launching detached bootstrap on $SshHost..." }
        Invoke-YggCommand $bash
        if (-not $DryRun) { Write-Host "Poll with: ssh $SshHost `"tail -n 30 $RemoteRoot/logs/bootstrap.log`"" }
    }

    "start" {
        $extra = ""
        if (-not [string]::IsNullOrWhiteSpace($Arch)) { $extra += " --arch `"$Arch`"" }
        if (-not [string]::IsNullOrWhiteSpace($Strategy)) { $extra += " --strategy `"$Strategy`"" }
        $bash = 'ROOT="{0}"; mkdir -p "$ROOT/logs" "$ROOT/state/{1}" && nohup "$ROOT/repos/RustToDust/tools/arenabench/ygg-trainer-loop.sh" --agent-id "{1}" --root "$ROOT" --threads {2} --min-lift {3}{4} > "$ROOT/logs/{1}_nohup.log" 2>&1 < /dev/null & echo "PID=$! STATUS=$ROOT/state/{1}/status.json LOG=$ROOT/logs/{1}.log"' -f $rootExpr, $AgentId, $Threads, $minLiftStr, $extra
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
        $candExpr = Expand-RemoteRootExpr -Root $CandidateRemotePath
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
        if (-not $DryRun) { Write-Host "Poll with: ssh $SshHost `"tail -n 40 $RemoteRoot/logs/$logName`"" }
    }
}
