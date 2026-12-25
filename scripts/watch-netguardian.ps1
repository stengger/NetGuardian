param([string]$TaskName = 'NetGuardian', [Parameter(Mandatory)][string]$GuardianPath)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'guardian-task-ownership.ps1')

function Read-NetGuardianStatusFile([string]$Path, [int]$MaxAttempts = 4, [int]$RetryDelayMilliseconds = 150) {
    for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
        try {
            $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
            try {
                $reader = New-Object IO.StreamReader($stream, [Text.Encoding]::UTF8)
                try { $raw = $reader.ReadToEnd() } finally { $reader.Dispose() }
            } finally { $stream.Dispose() }
            if ([string]::IsNullOrWhiteSpace($raw)) { throw 'guardian-status.json 为空。' }
            return ($raw | ConvertFrom-Json)
        }
        catch {
            if ($attempt -ge $MaxAttempts) { throw }
            Start-Sleep -Milliseconds $RetryDelayMilliseconds
        }
    }
}

$task = Get-NetGuardianScheduledTaskStrict -TaskName $TaskName
if ($null -eq $task) { return }
# 复用公共单动作任务归属校验，不根据磁盘旧 PID 终止任何进程。
$resolvedGuardian = [IO.Path]::GetFullPath($GuardianPath)
$guardianParent = Split-Path -Parent $resolvedGuardian
$installRoot = Split-Path -Parent $guardianParent
if ([IO.Path]::GetFileName($guardianParent) -ine 'guardian' -or [IO.Path]::GetFileName($resolvedGuardian) -ine 'NetGuardian.Guardian.exe') {
    $actions = @($task.Actions)
    if ($actions.Count -ne 1 -or -not $actions[0].Execute -or [IO.Path]::GetFullPath($actions[0].Execute) -ine $resolvedGuardian) { return }
} elseif (-not (Test-NetGuardianTaskOwned -Task $task -InstallDirectory $installRoot -TaskName $TaskName)) {
    return
}
if ($task.State -ne 'Running') { Start-ScheduledTask -TaskName $TaskName -TaskPath '\'; return }
$statusPath = Join-Path $env:ProgramData 'NetGuardian\guardian-status.json'
try { $status = Read-NetGuardianStatusFile -Path $statusPath }
catch {
    $info = Get-ScheduledTaskInfo -TaskName $TaskName -TaskPath '\'
    if (((Get-Date) - $info.LastRunTime).TotalMinutes -gt 3) {
        Stop-ScheduledTask -TaskName $TaskName -TaskPath '\'
        Start-ScheduledTask -TaskName $TaskName -TaskPath '\'
    }
    return
}
# 新进程写首次心跳前给予三分钟宽限；旧进程的心跳不能永久屏蔽恢复。
$info = Get-ScheduledTaskInfo -TaskName $TaskName -TaskPath '\'
$taskAgeMinutes = ((Get-Date) - $info.LastRunTime).TotalMinutes
if ($taskAgeMinutes -lt 3) { return }

$processMatchesStatus = $false
try {
    $process = Get-Process -Id ([int]$status.ProcessId) -ErrorAction Stop
    if ([int]$process.Id -ne [int]$status.ProcessId) { throw '状态中的进程 ID 与实际进程不一致。' }
    $processPath = [IO.Path]::GetFullPath([string]$process.Path)
    $targetPath = [IO.Path]::GetFullPath($GuardianPath)
    $processStartedAt = [DateTimeOffset]$process.StartTime
    $statusStartedAt = [DateTimeOffset]$status.ProcessStartedAt
    $processMatchesStatus = $processPath -eq $targetPath -and
        [math]::Abs(($processStartedAt.ToUniversalTime() - $statusStartedAt.ToUniversalTime()).TotalSeconds) -le 15
}
catch {
    $processMatchesStatus = $false
}

$heartbeatAgeMinutes = ([DateTimeOffset]::UtcNow - [DateTimeOffset]$status.HeartbeatAt).TotalMinutes
$statusIsRunning = [string]$status.State -ne 'Stopped'
if ($processMatchesStatus -and $statusIsRunning -and $heartbeatAgeMinutes -ge -2 -and $heartbeatAgeMinutes -lt 3) { return }

Stop-ScheduledTask -TaskName $TaskName -TaskPath '\'
Start-ScheduledTask -TaskName $TaskName -TaskPath '\'
