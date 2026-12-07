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
    [int]$TailLines = 40
)

$ErrorActionPreference = "Stop"

function Invoke-YggCommand {
    param([string]$RemoteCmd)
    & ssh $SshHost $RemoteCmd
    if ($LASTEXITCODE -ne 0) {
        throw "Remote SSH command failed with exit code $LASTEXITCODE."
    }
}

switch ($Action) {
    "bootstrap" {
        $cmd = "bash -lc 'mkdir -p $RemoteRoot/logs && nohup $RemoteRoot/repos/RustToDust/tools/arenabench/ygg-bootstrap.sh --root $RemoteRoot --branch $Branch > $RemoteRoot/logs/bootstrap.log 2>&1 < /dev/null & echo PID=\$! LOG=$RemoteRoot/logs/bootstrap.log'"
        Write-Host "[arenabench-ygg] Launching detached bootstrap on $SshHost..."
        Invoke-YggCommand $cmd
        Write-Host "Poll with: ssh $SshHost `"tail -n 30 $RemoteRoot/logs/bootstrap.log`""
    }

    "start" {
        $extra = ""
        if (-not [string]::IsNullOrWhiteSpace($Arch)) { $extra += " --arch $Arch" }
        if (-not [string]::IsNullOrWhiteSpace($Strategy)) { $extra += " --strategy $Strategy" }
        $script = "$RemoteRoot/repos/RustToDust/tools/arenabench/ygg-trainer-loop.sh"
        $cmd = "bash -lc 'mkdir -p $RemoteRoot/logs $RemoteRoot/state/$AgentId && nohup $script --agent-id $AgentId --root $RemoteRoot --threads $Threads --min-lift $MinLift$extra > $RemoteRoot/logs/${AgentId}_nohup.log 2>&1 < /dev/null & echo PID=\$! STATUS=$RemoteRoot/state/$AgentId/status.json LOG=$RemoteRoot/logs/$AgentId.log'"
        Write-Host "[arenabench-ygg] Starting detached trainer '$AgentId' on $SshHost..."
        Invoke-YggCommand $cmd
        Write-Host "Poll with: .\tools\arenabench\arenabench-ygg.ps1 status -AgentId $AgentId"
    }

    "status" {
        $cmd = "bash -lc 'echo === PID ===; if [ -f $RemoteRoot/state/$AgentId/trainer.pid ]; then pid=\$(cat $RemoteRoot/state/$AgentId/trainer.pid); echo pid=\$pid; ps -p \$pid -o pid,etime,%cpu,%mem,cmd || echo NOT_RUNNING; else echo NO_PID_FILE; fi; echo === STATUS.JSON ===; cat $RemoteRoot/state/$AgentId/status.json 2>/dev/null || echo NO_STATUS_FILE; echo === LOG TAIL ===; tail -n $TailLines $RemoteRoot/logs/$AgentId.log 2>/dev/null || echo NO_LOG_FILE'"
        Invoke-YggCommand $cmd
    }

    "stop" {
        $cmd = "bash -lc 'if [ -f $RemoteRoot/state/$AgentId/trainer.pid ]; then pid=\$(cat $RemoteRoot/state/$AgentId/trainer.pid); kill \$pid 2>/dev/null && echo Sent SIGTERM to \$pid || echo Process \$pid not running; else echo No PID file for $AgentId; fi'"
        Invoke-YggCommand $cmd
    }

    "league-status" {
        $dll = "$RemoteRoot/repos/RustToDust/src/RustToDust.ArenaBench/bin/Release/net8.0/RustToDust.ArenaBench.dll"
        $cmd = "bash -lc 'RTD_ASSETS_DIR=/srv/rtd-server/assets dotnet $dll league status --league-dir $RemoteRoot/league'"
        Invoke-YggCommand $cmd
    }

    "eval-candidate" {
        if ([string]::IsNullOrWhiteSpace($CandidateRemotePath)) {
            throw "Specify -CandidateRemotePath <remote-json-path> for eval-candidate."
        }
        $dll = "$RemoteRoot/repos/RustToDust/src/RustToDust.ArenaBench/bin/Release/net8.0/RustToDust.ArenaBench.dll"
        $promFlag = if ($Promote) { "--suite eval --promote --min-lift $MinLift" } else { "--suite dev" }
        $logPath = "$RemoteRoot/logs/eval_manual_$(Get-Date -Format 'yyyyMMdd_HHmmss').log"
        $cmd = "bash -lc 'mkdir -p $RemoteRoot/logs && RTD_ASSETS_DIR=/srv/rtd-server/assets nohup dotnet $dll eval-candidate --candidate $CandidateRemotePath --league-dir $RemoteRoot/league $promFlag --threads $Threads > $logPath 2>&1 < /dev/null & echo PID=\$! LOG=$logPath'"
        Write-Host "[arenabench-ygg] Launching detached eval-candidate on $SshHost..."
        Invoke-YggCommand $cmd
        Write-Host "Poll with: ssh $SshHost `"tail -n 40 $logPath`""
    }
}
