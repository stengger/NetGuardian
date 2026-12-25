param(
    [string]$TaskName = 'NetGuardian',
    [string]$InstallDirectory,
    [string]$OwnershipScriptPath
)
$ErrorActionPreference = 'Stop'
$ownershipHelper = if ([string]::IsNullOrWhiteSpace($OwnershipScriptPath)) { Join-Path $PSScriptRoot 'guardian-task-ownership.ps1' } else { $OwnershipScriptPath }
. $ownershipHelper
$targetDirectory = Resolve-NetGuardianInstallDirectory -ScriptDirectory $PSScriptRoot -InstallDirectory $InstallDirectory
$ownershipError = '已有外来或指向其他目录的 NetGuardian 同名任务，已拒绝停止或移除。'

# 整体预检：任一任务查询失败或归属不匹配均立即拒绝。
$existingTasks = @()
foreach ($name in @("$TaskName-Watchdog", $TaskName)) {
    $task = Get-NetGuardianScheduledTaskStrict -TaskName $name
    if ($null -ne $task) { $existingTasks += $task }
}
Assert-NetGuardianTaskOwnership -Tasks $existingTasks -InstallDirectory $targetDirectory -TaskName $TaskName -ErrorMessage $ownershipError

foreach ($name in @("$TaskName-Watchdog", $TaskName)) {
    $task = Get-NetGuardianScheduledTaskStrict -TaskName $name
    if ($null -ne $task) {
        # 每次实际停止或注销前重新核验最新任务归属，防止二次查询或等待期间被替换。
        Assert-NetGuardianTaskOwnership -Tasks @($task) -InstallDirectory $targetDirectory -TaskName $TaskName -ErrorMessage $ownershipError
        if ($name -eq $TaskName -and $task.State -eq 'Running') {
            $request = Join-Path $env:ProgramData 'NetGuardian\stop.request'
            Set-Content -LiteralPath $request -Value '停止并等待网络恢复收尾' -Encoding UTF8
            $deadline = (Get-Date).AddSeconds(90)
            do {
                Start-Sleep -Milliseconds 500
                $task = Get-NetGuardianScheduledTaskStrict -TaskName $name
                if ($null -eq $task) { break }
                Assert-NetGuardianTaskOwnership -Tasks @($task) -InstallDirectory $targetDirectory -TaskName $TaskName -ErrorMessage $ownershipError
            } while ($task.State -eq 'Running' -and (Get-Date) -lt $deadline)
            if ($null -ne $task -and $task.State -eq 'Running') { throw '后台未能在90秒内安全停止，未强制终止。请检查心跳和恢复日志后在维护窗口处理。' }
        }
        elseif ($null -ne $task) {
            Stop-ScheduledTask -TaskName $name -TaskPath '\' -ErrorAction SilentlyContinue
        }
        $latest = Get-NetGuardianScheduledTaskStrict -TaskName $name
        if ($null -ne $latest) {
            Assert-NetGuardianTaskOwnership -Tasks @($latest) -InstallDirectory $targetDirectory -TaskName $TaskName -ErrorMessage $ownershipError
            Unregister-ScheduledTask -TaskName $name -TaskPath '\' -Confirm:$false
            Write-Output "已停止并移除任务：$name"
        }
    }
}

# 完成后回读确认两个任务均已移除。
foreach ($name in @("$TaskName-Watchdog", $TaskName)) {
    $remaining = Get-NetGuardianScheduledTaskStrict -TaskName $name
    if ($null -ne $remaining) { throw "任务 $name 移除后回读仍存在，请检查任务计划程序状态。" }
}
Write-Output '配置与日志已保留。'
