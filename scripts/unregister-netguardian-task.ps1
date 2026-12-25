param(
    [string]$TaskName = 'NetGuardian',
    [string]$InstallDirectory,
    [string]$OwnershipScriptPath
)
$ErrorActionPreference = 'Stop'
$ownershipHelper = if ([string]::IsNullOrWhiteSpace($OwnershipScriptPath)) { Join-Path $PSScriptRoot 'guardian-task-ownership.ps1' } else { $OwnershipScriptPath }
. $ownershipHelper
$targetDirectory = Resolve-NetGuardianInstallDirectory -ScriptDirectory $PSScriptRoot -InstallDirectory $InstallDirectory
$existingTasks = @()
foreach ($name in @("$TaskName-Watchdog", $TaskName)) {
    $task = Get-ScheduledTask -TaskName $name -TaskPath '\' -ErrorAction SilentlyContinue
    if ($null -ne $task) { $existingTasks += $task }
}
Assert-NetGuardianTaskOwnership -Tasks $existingTasks -InstallDirectory $targetDirectory -TaskName $TaskName -ErrorMessage '已有外来或指向其他目录的 NetGuardian 同名任务，已拒绝停止或移除。'
foreach ($name in @("$TaskName-Watchdog", $TaskName)) {
    $task = Get-ScheduledTask -TaskName $name -TaskPath '\' -ErrorAction SilentlyContinue
    if ($null -ne $task) {
        if ($name -eq $TaskName -and $task.State -eq 'Running') {
            $request = Join-Path $env:ProgramData 'NetGuardian\stop.request'
            Set-Content -LiteralPath $request -Value '停止并等待网络恢复收尾' -Encoding UTF8
            $deadline = (Get-Date).AddSeconds(90)
            do {
                Start-Sleep -Milliseconds 500
                $task = Get-ScheduledTask -TaskName $name -TaskPath '\'
            } while ($task.State -eq 'Running' -and (Get-Date) -lt $deadline)
            if ($task.State -eq 'Running') { throw '后台未能在90秒内安全停止，未强制终止。请检查心跳和恢复日志后在维护窗口处理。' }
        }
        else { Stop-ScheduledTask -TaskName $name -TaskPath '\' -ErrorAction SilentlyContinue }
        Unregister-ScheduledTask -TaskName $name -TaskPath '\' -Confirm:$false
        Write-Output "已停止并移除任务：$name"
    }
}
Write-Output '配置与日志已保留。'
