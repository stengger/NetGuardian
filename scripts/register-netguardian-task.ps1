[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidatePattern('^[A-Za-z0-9_-]+$')][string]$TaskName = 'NetGuardian',
    [string]$SettingsPath,
    [switch]$RunNow
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$packageRoot = Join-Path $root 'dist\NetGuardian'
if (-not (Test-Path -LiteralPath (Join-Path $packageRoot 'guardian\NetGuardian.Guardian.exe'))) { $packageRoot = $root }
$guardian = Join-Path $packageRoot 'guardian\NetGuardian.Guardian.exe'
$watchdog = Join-Path $PSScriptRoot 'watch-netguardian.ps1'
$machineDirectory = Join-Path $env:ProgramData 'NetGuardian'
$machineSettings = Join-Path $machineDirectory 'settings.json'
if ([string]::IsNullOrWhiteSpace($SettingsPath)) {
    $SettingsPath = if (Test-Path -LiteralPath $machineSettings) { $machineSettings } else { Join-Path $env:APPDATA 'NetGuardian\settings.json' }
}
if (-not (Test-Path -LiteralPath $guardian)) { throw '未找到后台守护，请先运行 scripts\publish.ps1。' }
if (-not (Test-Path -LiteralPath $SettingsPath)) { throw "未找到配置：$SettingsPath。请先在界面保存两个 Wi-Fi 配置。" }
& $guardian --validate --settings $SettingsPath
if ($LASTEXITCODE -ne 0) { throw '配置校验失败，未安装后台。' }
if (-not $PSCmdlet.ShouldProcess($machineDirectory, '安装开机后台守护和心跳监督任务')) { return }
$installDirectory = if (Test-Path -LiteralPath (Join-Path $root 'guardian\NetGuardian.Guardian.exe')) {
    # 从安装包内运行时，后台沿用用户选择的安装目录。
    $root
} else { Join-Path $env:ProgramFiles 'NetGuardian' }
. (Join-Path $PSScriptRoot 'guardian-task-ownership.ps1')
. (Join-Path $PSScriptRoot 'installer-maintenance.ps1') -InstallDirectory $installDirectory
Assert-NetGuardianMachineInstallPath -InstallDirectory $installDirectory
$existingTasks = @()
foreach ($name in @($TaskName, "$TaskName-Watchdog")) {
    $task = Get-NetGuardianScheduledTaskStrict -TaskName $name
    if ($null -ne $task) { $existingTasks += $task }
}
Assert-NetGuardianTaskOwnership -Tasks $existingTasks -InstallDirectory $installDirectory -TaskName $TaskName -ErrorMessage '已有外来或指向其他目录的 NetGuardian 同名任务，已拒绝覆盖。'
if (@($existingTasks | Where-Object { $_.State -eq 'Running' }).Count) { throw '后台正在运行，请在维护窗口停止旧后台后再升级。' }
New-Item -ItemType Directory -Path $installDirectory -Force | Out-Null
if ([IO.Path]::GetFullPath($packageRoot) -ne [IO.Path]::GetFullPath($installDirectory)) {
    Copy-Item -LiteralPath (Join-Path $packageRoot 'guardian') -Destination $installDirectory -Recurse -Force
    Get-ChildItem -LiteralPath $packageRoot -File | Copy-Item -Destination $installDirectory -Force
}
$installedScripts = Join-Path $installDirectory 'scripts'
New-Item -ItemType Directory -Path $installedScripts -Force | Out-Null
foreach ($scriptName in @('guardian-task-ownership.ps1','watch-netguardian.ps1','register-netguardian-task.ps1','unregister-netguardian-task.ps1','start-netguardian.ps1','installer-maintenance.ps1','update-netguardian.ps1')) {
    $sourceScript = Join-Path $PSScriptRoot $scriptName
    $targetScript = Join-Path $installedScripts $scriptName
    if ([IO.Path]::GetFullPath($sourceScript) -ne [IO.Path]::GetFullPath($targetScript)) { Copy-Item -LiteralPath $sourceScript -Destination $targetScript -Force }
}
$sourceLauncher = Join-Path $root 'Start-NetGuardian.vbs'
$targetLauncher = Join-Path $installDirectory 'Start-NetGuardian.vbs'
if ([IO.Path]::GetFullPath($sourceLauncher) -ne [IO.Path]::GetFullPath($targetLauncher)) { Copy-Item -LiteralPath $sourceLauncher -Destination $targetLauncher -Force }
$guardian = Join-Path $installDirectory 'guardian\NetGuardian.Guardian.exe'
$watchdog = Join-Path $installedScripts 'watch-netguardian.ps1'
New-Item -ItemType Directory -Path $machineDirectory -Force | Out-Null
# 机器级配置只允许管理员和 SYSTEM 修改。
$acl = New-Object System.Security.AccessControl.DirectorySecurity
$acl.SetAccessRuleProtection($true, $false)
foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
    $identity = New-Object System.Security.Principal.SecurityIdentifier($sid)
    $rule = New-Object System.Security.AccessControl.FileSystemAccessRule($identity, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
    $acl.AddAccessRule($rule)
}
Set-Acl -LiteralPath $machineDirectory -AclObject $acl
if ([IO.Path]::GetFullPath($SettingsPath) -ne [IO.Path]::GetFullPath($machineSettings)) {
    if (Test-Path -LiteralPath $machineSettings) { Copy-Item -LiteralPath $machineSettings -Destination "$machineSettings.bak" -Force }
    Copy-Item -LiteralPath $SettingsPath -Destination $machineSettings -Force
}
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$action = New-ScheduledTaskAction -Execute $guardian -Argument ('--settings "{0}"' -f $machineSettings) -WorkingDirectory (Split-Path -Parent $guardian)
$trigger = New-ScheduledTaskTrigger -AtStartup
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 10 -RestartInterval (New-TimeSpan -Minutes 1)
# 先构造监督任务定义，避免监督任务参数构造失败时已先写入主任务。
$powerShellExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$watchAction = New-ScheduledTaskAction -Execute $powerShellExe -Argument ('-NoProfile -ExecutionPolicy Bypass -File "{0}" -TaskName "{1}" -GuardianPath "{2}"' -f $watchdog, $TaskName, $guardian)
$watchTriggers = @((New-ScheduledTaskTrigger -AtStartup), (New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 1)))
$watchSettings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 1)

# 写入主任务前再次核验主任务归属与运行状态。
$latestMain = Get-NetGuardianScheduledTaskStrict -TaskName $TaskName
if ($null -ne $latestMain) {
    Assert-NetGuardianTaskOwnership -Tasks @($latestMain) -InstallDirectory $installDirectory -TaskName $TaskName -ErrorMessage '已有外来或指向其他目录的 NetGuardian 同名任务，已拒绝覆盖。'
    if ($latestMain.State -eq 'Running') { throw '后台正在运行，请在维护窗口停止旧后台后再升级。' }
}
$mainExistedBefore = ($null -ne $latestMain)
Register-ScheduledTask -TaskName $TaskName -TaskPath '\' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Description '无人登录时监测网络并执行分级恢复。' -Force | Out-Null
try {
    # 写入监督任务前单独再次复核监督任务归属与运行状态。
    $latestWatchdog = Get-NetGuardianScheduledTaskStrict -TaskName "$TaskName-Watchdog"
    if ($null -ne $latestWatchdog) {
        Assert-NetGuardianTaskOwnership -Tasks @($latestWatchdog) -InstallDirectory $installDirectory -TaskName $TaskName -ErrorMessage '已有外来或指向其他目录的 NetGuardian 同名任务，已拒绝覆盖。'
        if ($latestWatchdog.State -eq 'Running') { throw '监督任务正在运行，请在维护窗口停止后再升级。' }
    }
    Register-ScheduledTask -TaskName "$TaskName-Watchdog" -TaskPath '\' -Action $watchAction -Trigger $watchTriggers -Principal $principal -Settings $watchSettings -Description '心跳超时或进程退出后重新启动网络守护。' -Force | Out-Null
} catch {
    $watchError = $_.Exception.Message
    if (-not $mainExistedBefore) {
        $rollbackNote = ''
        try {
            $writtenMain = Get-NetGuardianScheduledTaskStrict -TaskName $TaskName
            if ($null -eq $writtenMain) {
                $rollbackNote = '本次新建的主任务已不存在。'
            } elseif (-not (Test-NetGuardianTaskOwned -Task $writtenMain -InstallDirectory $installDirectory -TaskName $TaskName)) {
                $rollbackNote = '回滚时发现主任务归属已变化，未删除外来任务，请人工核查任务计划程序。'
            } elseif ($writtenMain.State -eq 'Running') {
                $rollbackNote = '回滚时本次新建的主任务已进入运行状态，未强制移除，请人工核查任务计划程序。'
            } else {
                Unregister-ScheduledTask -TaskName $TaskName -TaskPath '\' -Confirm:$false -ErrorAction Stop
                $afterRollback = Get-NetGuardianScheduledTaskStrict -TaskName $TaskName
                if ($null -eq $afterRollback) {
                    $rollbackNote = '已回滚移除本次新建的主任务。'
                } else {
                    $rollbackNote = '尝试回滚移除本次新建的主任务后回读仍存在，请人工核查任务计划程序。'
                }
            }
        } catch {
            throw ("监督任务注册失败（{0}），且无法确认新建主任务回滚结果（{1}）；请人工核查任务计划程序。" -f $watchError, $_.Exception.Message)
        }
        throw ("监督任务注册失败：{0}。{1}" -f $watchError, $rollbackNote)
    }
    throw ("监督任务注册失败：{0}。原主任务定义已更新，请检查任务计划程序并重新执行注册。" -f $watchError)
}

# 注册完成后回读核实主任务与监督任务均存在且归属当前安装目录。
foreach ($name in @($TaskName, "$TaskName-Watchdog")) {
    $verified = Get-NetGuardianScheduledTaskStrict -TaskName $name
    if ($null -eq $verified) { throw "任务 $name 注册后回读不存在，请检查任务计划程序状态。" }
    Assert-NetGuardianTaskOwnership -Tasks @($verified) -InstallDirectory $installDirectory -TaskName $TaskName -ErrorMessage "任务 $name 注册后回读归属不匹配，已中止后续操作。"
}

if ($RunNow) {
    $runTarget = Get-NetGuardianScheduledTaskStrict -TaskName $TaskName
    if ($null -eq $runTarget) { throw "未找到主任务 $TaskName，无法启动。" }
    Assert-NetGuardianTaskOwnership -Tasks @($runTarget) -InstallDirectory $installDirectory -TaskName $TaskName -ErrorMessage '启动前检测到主任务归属已变化，已拒绝启动外来任务。'
    Start-ScheduledTask -TaskName $TaskName -TaskPath '\'
}
Write-Output "已安装开机守护：$TaskName；程序：$installDirectory；配置：$machineSettings。请重新打开界面以使用共享配置。"
