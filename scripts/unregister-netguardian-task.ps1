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

$script:MainStopDeadline = $null
function Stop-OwnedMainGuardianGracefully([string]$MainTaskName) {
    if ($null -eq $script:MainStopDeadline) {
        # 多次进入优雅停止流程共用同一个 90 秒总截止时间，避免累计超时超出桌面端 120 秒上限。
        $script:MainStopDeadline = (Get-Date).AddSeconds(90)
    }
    $request = Join-Path $env:ProgramData 'NetGuardian\stop.request'
    Set-Content -LiteralPath $request -Value '停止并等待网络恢复收尾' -Encoding UTF8
    $current = $null
    do {
        if ((Get-Date) -ge $script:MainStopDeadline) {
            $current = Get-NetGuardianScheduledTaskStrict -TaskName $MainTaskName
            if ($null -eq $current) { return $null }
            Assert-NetGuardianTaskOwnership -Tasks @($current) -InstallDirectory $targetDirectory -TaskName $TaskName -ErrorMessage $ownershipError
            break
        }
        Start-Sleep -Milliseconds 500
        $current = Get-NetGuardianScheduledTaskStrict -TaskName $MainTaskName
        if ($null -eq $current) { return $null }
        Assert-NetGuardianTaskOwnership -Tasks @($current) -InstallDirectory $targetDirectory -TaskName $TaskName -ErrorMessage $ownershipError
    } while ($current.State -eq 'Running' -and (Get-Date) -lt $script:MainStopDeadline)
    if ($null -ne $current -and $current.State -eq 'Running') {
        throw '后台未能在90秒内安全停止，未强制终止。请检查心跳和恢复日志后在维护窗口处理。'
    }
    return $current
}

function Stop-OwnedWatchdogAndVerify([string]$WatchdogTaskName) {
    try {
        Stop-ScheduledTask -TaskName $WatchdogTaskName -TaskPath '\' -ErrorAction Stop
    } catch {
        if (-not (Test-NetGuardianTaskNotFoundError $_)) {
            throw ("停止计划任务 {0} 失败：{1}" -f $WatchdogTaskName, $_.Exception.Message)
        }
    }
    $watchDeadline = (Get-Date).AddSeconds(10)
    while ($true) {
        $current = Get-NetGuardianScheduledTaskStrict -TaskName $WatchdogTaskName
        if ($null -eq $current) { return $null }
        Assert-NetGuardianTaskOwnership -Tasks @($current) -InstallDirectory $targetDirectory -TaskName $TaskName -ErrorMessage $ownershipError
        if ($current.State -ne 'Running') { return $current }
        if ((Get-Date) -ge $watchDeadline) {
            throw "监督任务 $WatchdogTaskName 在停止请求后仍处于运行状态，已拒绝注销。"
        }
        Start-Sleep -Milliseconds 250
    }
}

$removedNames = @()
foreach ($name in @("$TaskName-Watchdog", $TaskName)) {
    $task = Get-NetGuardianScheduledTaskStrict -TaskName $name
    if ($null -ne $task) {
        # 每次实际停止或注销前重新核验最新任务归属，防止二次查询或等待期间被替换。
        Assert-NetGuardianTaskOwnership -Tasks @($task) -InstallDirectory $targetDirectory -TaskName $TaskName -ErrorMessage $ownershipError
        if ($name -eq $TaskName) {
            if ($task.State -eq 'Running') {
                $task = Stop-OwnedMainGuardianGracefully -MainTaskName $name
            }
        }
        else {
            $task = Stop-OwnedWatchdogAndVerify -WatchdogTaskName $name
        }

        $latest = Get-NetGuardianScheduledTaskStrict -TaskName $name
        if ($null -ne $latest) {
            Assert-NetGuardianTaskOwnership -Tasks @($latest) -InstallDirectory $targetDirectory -TaskName $TaskName -ErrorMessage $ownershipError
            if ($name -eq $TaskName -and $latest.State -eq 'Running') {
                # 首次检查未运行但注销前重新启动时，仍须在共享总时限内进入安全优雅停止流程，禁止直接强行注销。
                $latest = Stop-OwnedMainGuardianGracefully -MainTaskName $name
            }
            elseif ($name -ne $TaskName -and $latest.State -eq 'Running') {
                $latest = Stop-OwnedWatchdogAndVerify -WatchdogTaskName $name
            }
            if ($null -ne $latest) {
                Assert-NetGuardianTaskOwnership -Tasks @($latest) -InstallDirectory $targetDirectory -TaskName $TaskName -ErrorMessage $ownershipError
                if ($latest.State -eq 'Running') {
                    throw "任务 $name 仍在运行，拒绝直接注销。"
                }
                Unregister-ScheduledTask -TaskName $name -TaskPath '\' -Confirm:$false -ErrorAction Stop
                $removedNames += $name
            }
        }
    }
}

# 完成后回读确认两个任务均已移除，确认成功后再输出移除提示。
foreach ($name in @("$TaskName-Watchdog", $TaskName)) {
    $remaining = Get-NetGuardianScheduledTaskStrict -TaskName $name
    if ($null -ne $remaining) { throw "任务 $name 移除后回读仍存在，请检查任务计划程序状态。" }
}
foreach ($name in $removedNames) {
    Write-Output "已停止并移除任务：$name"
}
Write-Output '配置与日志已保留。'
