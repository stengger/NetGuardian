param([string]$TaskName = 'NetGuardian', [Parameter(Mandatory)][string]$GuardianPath)
$ErrorActionPreference = 'Stop'
$task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
if ($null -eq $task) { return }
# 只监督目标可执行文件对应的任务，不根据磁盘旧 PID 终止任何进程。
if (-not ($task.Actions | Where-Object { $_.Execute -and [IO.Path]::GetFullPath($_.Execute) -eq [IO.Path]::GetFullPath($GuardianPath) })) { return }
if ($task.State -ne 'Running') { Start-ScheduledTask -TaskName $TaskName; return }
$statusPath = Join-Path $env:ProgramData 'NetGuardian\guardian-status.json'
try { $status = Get-Content -Raw -LiteralPath $statusPath | ConvertFrom-Json }
catch {
    $info = Get-ScheduledTaskInfo -TaskName $TaskName
    if (((Get-Date) - $info.LastRunTime).TotalMinutes -gt 3) {
        Stop-ScheduledTask -TaskName $TaskName
        Start-ScheduledTask -TaskName $TaskName
    }
    return
}
# 新进程写首次心跳前给予三分钟宽限；旧进程的心跳不能永久屏蔽恢复。
$info = Get-ScheduledTaskInfo -TaskName $TaskName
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

Stop-ScheduledTask -TaskName $TaskName
Start-ScheduledTask -TaskName $TaskName
