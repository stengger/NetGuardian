$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$temporaryDirectory = Join-Path ([IO.Path]::GetTempPath()) ('NetGuardian-script-' + [guid]::NewGuid().ToString('N'))
$originalProgramData = $env:ProgramData
$originalSdkOverride = $env:NETGUARDIAN_DOTNET
$env:ProgramData = $temporaryDirectory
$statusDirectory = Join-Path $temporaryDirectory 'NetGuardian'
New-Item -ItemType Directory -Path $statusDirectory -Force | Out-Null
$guardianPath = 'C:\Program Files\NetGuardian\guardian\NetGuardian.Guardian.exe'
$startedAt = [DateTimeOffset]::UtcNow.AddHours(-1)
$global:NetGuardianTestState = [pscustomobject]@{ TaskState = 'Running'; ProcessPath = $guardianPath; ActualProcessId = 123; Starts = 0; Stops = 0; Launches = 0; Removing = $false; Removed = 0; MainActions = $null; WatchdogActions = $null; RemovedNames = @(); QueryHook = $null; StopHook = $null; InfoHook = $null; WatchdogStopped = $false }
function Start-Process { [CmdletBinding()]param($FilePath, $ArgumentList, $WindowStyle, $Verb) $global:NetGuardianTestState.Launches++ }
function Get-ScheduledTask {
    [CmdletBinding()]param($TaskName, $TaskPath)
    if ($TaskPath -ne '\') { throw '任务查询必须限定根任务文件夹，不能命中其他文件夹的同名任务。' }
    if ($null -ne $global:NetGuardianTestState.QueryHook) {
        return (& $global:NetGuardianTestState.QueryHook $TaskName $TaskPath)
    }
    if ($global:NetGuardianTestState.RemovedNames -contains $TaskName) {
        throw [InvalidOperationException]::new("No MSFT_ScheduledTask objects found with property 'TaskName' equal to '$TaskName'.")
    }
    $state = $global:NetGuardianTestState.TaskState
    if ($global:NetGuardianTestState.Removing -and $TaskName -eq 'NetGuardian' -and (Test-Path -LiteralPath (Join-Path $env:ProgramData 'NetGuardian\stop.request'))) { $state = 'Ready' }
    if ($global:NetGuardianTestState.Removing -and $TaskName -eq 'NetGuardian-Watchdog' -and $global:NetGuardianTestState.WatchdogStopped) { $state = 'Ready' }
    if ($TaskName -eq 'NetGuardian-Watchdog') {
        $watchdogActions = if ($null -ne $global:NetGuardianTestState.WatchdogActions) {
            $global:NetGuardianTestState.WatchdogActions
        } else {
            @([pscustomobject]@{
                Execute = (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe')
                Arguments = ('-NoProfile -ExecutionPolicy Bypass -File "{0}" -TaskName "NetGuardian" -GuardianPath "{1}"' -f 'C:\Program Files\NetGuardian\scripts\watch-netguardian.ps1', $guardianPath)
            })
        }
        return [pscustomobject]@{ TaskName = $TaskName; TaskPath = '\'; State = $state; Actions = $watchdogActions }
    }
    $mainActions = if ($null -ne $global:NetGuardianTestState.MainActions) {
        $global:NetGuardianTestState.MainActions
    } else {
        @([pscustomobject]@{ Execute = $global:NetGuardianTestState.ProcessPath; Arguments = '' })
    }
    [pscustomobject]@{ TaskName = $TaskName; TaskPath = '\'; State = $state; Actions = $mainActions }
}
function Unregister-ScheduledTask {
    [CmdletBinding(SupportsShouldProcess)]param($TaskName, $TaskPath)
    if ($TaskPath -ne '\') { throw '禁止注销其他任务文件夹中的同名任务。' }
    $global:NetGuardianTestState.Removed++
    $global:NetGuardianTestState.RemovedNames += $TaskName
}
function Start-ScheduledTask {
    param($TaskName, $TaskPath)
    if ($TaskPath -ne '\') { throw '禁止启动其他任务文件夹中的同名任务。' }
    $global:NetGuardianTestState.Starts++
}
function Stop-ScheduledTask {
    [CmdletBinding()]param($TaskName, $TaskPath)
    if ($TaskPath -ne '\') { throw '禁止停止其他任务文件夹中的同名任务。' }
    if ($null -ne $global:NetGuardianTestState.StopHook) {
        & $global:NetGuardianTestState.StopHook $TaskName $TaskPath
    }
    if ($TaskName -eq 'NetGuardian-Watchdog') { $global:NetGuardianTestState.WatchdogStopped = $true }
    $global:NetGuardianTestState.Stops++
}
function Get-ScheduledTaskInfo {
    param($TaskName, $TaskPath)
    if ($TaskPath -ne '\') { throw '任务运行信息查询必须限定根任务文件夹。' }
    if ($null -ne $global:NetGuardianTestState.InfoHook) {
        & $global:NetGuardianTestState.InfoHook $TaskName $TaskPath
    }
    [pscustomobject]@{ LastRunTime = (Get-Date).AddMinutes(-10) }
}
function Get-Process { [CmdletBinding()]param($Id) [pscustomobject]@{ Id = $global:NetGuardianTestState.ActualProcessId; Path = $global:NetGuardianTestState.ProcessPath; StartTime = $startedAt.LocalDateTime; HasExited = $false } }
function Invoke-Watchdog { & (Join-Path $root 'scripts\watch-netguardian.ps1') -GuardianPath $guardianPath }
function Assert-Counts($expectedStarts, $expectedStops) {
    if ($global:NetGuardianTestState.Starts -ne $expectedStarts -or $global:NetGuardianTestState.Stops -ne $expectedStops) { throw ("监督动作错误：启动={0}，停止={1}" -f $global:NetGuardianTestState.Starts, $global:NetGuardianTestState.Stops) }
    $global:NetGuardianTestState.Starts = 0; $global:NetGuardianTestState.Stops = 0
}
function Write-Heartbeat {
    param(
        [DateTimeOffset]$heartbeatAt,
        [string]$state = 'Healthy',
        [int]$processId = 123,
        [DateTimeOffset]$processStartedAt = $startedAt
    )
    @{ ProcessId = $processId; ProcessStartedAt = $processStartedAt.ToString('o'); HeartbeatAt = $heartbeatAt.ToString('o'); State = $state } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $statusDirectory 'guardian-status.json') -Encoding utf8
}
try {
    foreach ($scriptFile in Get-ChildItem -LiteralPath (Join-Path $root 'scripts') -Filter '*.ps1') {
        $parseErrors = $null; $tokens = $null
        [void][System.Management.Automation.Language.Parser]::ParseFile($scriptFile.FullName, [ref]$tokens, [ref]$parseErrors)
        if ($parseErrors.Count) { throw ($parseErrors | Out-String) }
    }
    $global:NetGuardianTestState.TaskState = 'Ready'; Invoke-Watchdog; Assert-Counts 1 0
    $global:NetGuardianTestState.TaskState = 'Running'; Write-Heartbeat ([DateTimeOffset]::UtcNow); Invoke-Watchdog; Assert-Counts 0 0
    Write-Heartbeat ([DateTimeOffset]::UtcNow.AddMinutes(-5)); Invoke-Watchdog; Assert-Counts 1 1
    Write-Heartbeat -heartbeatAt ([DateTimeOffset]::UtcNow) -state 'Stopped'; Invoke-Watchdog; Assert-Counts 1 1
    Write-Heartbeat -heartbeatAt ([DateTimeOffset]::UtcNow) -state 'Healthy' -processId 999; Invoke-Watchdog; Assert-Counts 1 1
    $oldHeartbeat = ([DateTimeOffset]::UtcNow.AddMinutes(-10))
    $futureProcessStart = ([DateTimeOffset]::UtcNow.AddMinutes(10))
    Write-Heartbeat -heartbeatAt $oldHeartbeat -state 'Healthy' -processId 123 -processStartedAt $futureProcessStart
    Invoke-Watchdog; Assert-Counts 1 1
    $global:NetGuardianTestState.ProcessPath = 'C:\Windows\System32\other.exe'; Invoke-Watchdog; Assert-Counts 0 0
    $global:NetGuardianTestState.ProcessPath = $guardianPath
    $global:NetGuardianTestState.MainActions = @(
        [pscustomobject]@{ Execute = $guardianPath; Arguments = '' },
        [pscustomobject]@{ Execute = 'C:\Windows\System32\cmd.exe'; Arguments = '/c echo extra' }
    )
    Invoke-Watchdog; Assert-Counts 0 0
    $global:NetGuardianTestState.MainActions = $null

    # 监督脚本在 Get-ScheduledTaskInfo 期间若任务被替换为外来任务，不得停止或重启该外来任务；且拒绝非标准 Guardian 路径。
    Write-Heartbeat ([DateTimeOffset]::UtcNow.AddMinutes(-5))
    $global:NetGuardianTestState.InfoHook = {
        param($name, $path)
        $global:NetGuardianTestState.ProcessPath = 'C:\外来目录\evil.exe'
    }
    Invoke-Watchdog; Assert-Counts 0 0
    $global:NetGuardianTestState.InfoHook = $null
    $global:NetGuardianTestState.ProcessPath = $guardianPath
    $global:NetGuardianTestState.TaskState = 'Ready'
    & (Join-Path $root 'scripts\watch-netguardian.ps1') -GuardianPath 'C:\Temp\other.exe'
    Assert-Counts 0 0
    $global:NetGuardianTestState.TaskState = 'Running'
    Set-Content -LiteralPath (Join-Path $statusDirectory 'guardian-status.json') -Value '{损坏'
    Invoke-Watchdog; Assert-Counts 1 1
    # 瞬态独占读锁冲突在有限重试内恢复后，不能误杀健康守护进程。
    Write-Heartbeat ([DateTimeOffset]::UtcNow)
    $statusFilePath = Join-Path $statusDirectory 'guardian-status.json'
    $lockHandle = [IO.File]::Open($statusFilePath, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    $unlockJob = [PowerShell]::Create()
    [void]$unlockJob.AddScript({ param($handle) Start-Sleep -Milliseconds 180; $handle.Dispose() }).AddArgument($lockHandle)
    $asyncUnlock = $unlockJob.BeginInvoke()
    try {
        Invoke-Watchdog
        Assert-Counts 0 0
    }
    finally {
        try { $unlockJob.EndInvoke($asyncUnlock) } catch { }
        $unlockJob.Dispose()
        try { $lockHandle.Dispose() } catch { }
    }
    # 核对注册脚本已限定根任务路径、使用系统绝对 powershell.exe 路径、分步核验归属、回滚回读及 -RunNow 启动前复核。
    $registerText = Get-Content -Raw -LiteralPath (Join-Path $root 'scripts\register-netguardian-task.ps1')
    if ($registerText -notmatch "Register-ScheduledTask[^\r\n]*-TaskPath\s+'\\'" -or $registerText -notmatch "WindowsPowerShell\\v1\.0\\powershell\.exe" -or $registerText -notmatch "Assert-NetGuardianTaskOwnership" -or $registerText -notmatch "启动前检测到主任务归属已变化" -or $registerText -notmatch "回滚时发现主任务归属已变化") {
        throw '注册脚本必须限定根任务路径、使用绝对 powershell.exe 路径、完整校验回滚并在 -RunNow 前复核归属。'
    }
    $fixture = Join-Path $temporaryDirectory '启动入口'
    New-Item -ItemType Directory -Path (Join-Path $fixture 'scripts'), (Join-Path $fixture 'dist\NetGuardian') -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $root 'scripts\start-netguardian.ps1') -Destination (Join-Path $fixture 'scripts')
    Set-Content -LiteralPath (Join-Path $fixture 'dist\NetGuardian\NetGuardian.exe') -Value '模拟发布文件'
    $env:NETGUARDIAN_DOTNET = 'C:\不存在的SDK\dotnet.exe'
    & (Join-Path $fixture 'scripts\start-netguardian.ps1')
    if ($global:NetGuardianTestState.Launches -ne 1) { throw '正式版启动不应依赖 SDK。' }

    # 外来或指向其他目录的主任务/监督任务/多动作任务必须被安全卸载脚本整体拒绝。
    $stopRequestFile = Join-Path $env:ProgramData 'NetGuardian\stop.request'
    if (Test-Path -LiteralPath $stopRequestFile) { Remove-Item -LiteralPath $stopRequestFile -Force }
    foreach ($foreignCase in @(
        @{ Name = 'foreign-main'; Main = @([pscustomobject]@{ Execute = 'C:\其他安装\guardian\NetGuardian.Guardian.exe'; Arguments = '' }); Watchdog = $null },
        @{ Name = 'multi-action-main'; Main = @([pscustomobject]@{ Execute = $guardianPath; Arguments = '' }, [pscustomobject]@{ Execute = 'C:\Windows\System32\cmd.exe'; Arguments = '' }); Watchdog = $null },
        @{ Name = 'foreign-watchdog-args'; Main = $null; Watchdog = @([pscustomobject]@{ Execute = 'powershell.exe'; Arguments = '-NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\NetGuardian\scripts\watch-netguardian.ps1" -TaskName "NetGuardian" -GuardianPath "C:\其他\NetGuardian.Guardian.exe"' }) },
        @{ Name = 'foreign-watchdog-exe'; Main = $null; Watchdog = @([pscustomobject]@{ Execute = 'C:\Tools\pwsh.exe'; Arguments = ('-NoProfile -ExecutionPolicy Bypass -File "{0}" -TaskName "NetGuardian" -GuardianPath "{1}"' -f 'C:\Program Files\NetGuardian\scripts\watch-netguardian.ps1', $guardianPath) }) }
    )) {
        $global:NetGuardianTestState.MainActions = $foreignCase.Main
        $global:NetGuardianTestState.WatchdogActions = $foreignCase.Watchdog
        $rejected = $false
        try {
            & (Join-Path $root 'scripts\unregister-netguardian-task.ps1') -InstallDirectory 'C:\Program Files\NetGuardian'
        } catch {
            if ($_.Exception.Message -like '*外来*' -or $_.Exception.Message -like '*其他目录*') { $rejected = $true } else { throw }
        }
        if (-not $rejected) { throw "未拒绝外来任务场景：$($foreignCase.Name)" }
        if ($global:NetGuardianTestState.Removed -ne 0 -or $global:NetGuardianTestState.Stops -ne 0 -or (Test-Path -LiteralPath $stopRequestFile)) {
            throw "拒绝外来任务场景 $($foreignCase.Name) 时不得停止或移除任务。"
        }
    }
    $global:NetGuardianTestState.MainActions = $null

    # 监督脚本在 Get-ScheduledTaskInfo 期间若任务被替换为外来任务，不得停止或重启该外来任务；且拒绝非标准 Guardian 路径。
    Write-Heartbeat ([DateTimeOffset]::UtcNow.AddMinutes(-5))
    $global:NetGuardianTestState.InfoHook = {
        param($name, $path)
        $global:NetGuardianTestState.ProcessPath = 'C:\外来目录\evil.exe'
    }
    Invoke-Watchdog; Assert-Counts 0 0
    $global:NetGuardianTestState.InfoHook = $null
    $global:NetGuardianTestState.ProcessPath = $guardianPath
    $global:NetGuardianTestState.TaskState = 'Ready'
    & (Join-Path $root 'scripts\watch-netguardian.ps1') -GuardianPath 'C:\Temp\other.exe'
    Assert-Counts 0 0
    $global:NetGuardianTestState.TaskState = 'Running'
    $global:NetGuardianTestState.WatchdogActions = $null

    # 验证统一归属校验对自定义任务名、非根任务路径、多动作及路径规范化的边界处理。
    . (Join-Path $root 'scripts\guardian-task-ownership.ps1')
    $customDir = 'C:\Program Files\NetGuardian\'
    $customMain = [pscustomobject]@{ TaskName = 'CustomGuard'; TaskPath = '\'; Actions = @([pscustomobject]@{ Execute = 'c:\program files\netguardian\guardian\NetGuardian.Guardian.exe'; Arguments = '' }) }
    $customWatch = [pscustomobject]@{
        TaskName = 'CustomGuard-Watchdog'; TaskPath = '\'
        Actions = @([pscustomobject]@{
            Execute = 'powershell.exe'
            Arguments = '-NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\NetGuardian\scripts\watch-netguardian.ps1" -TaskName "CustomGuard" -GuardianPath "C:\Program Files\NetGuardian\guardian\NetGuardian.Guardian.exe"'
        })
    }
    Assert-NetGuardianTaskOwnership -Tasks @($customMain, $customWatch) -InstallDirectory $customDir -TaskName 'CustomGuard'
    $wrongPathTask = [pscustomobject]@{ TaskName = 'CustomGuard'; TaskPath = '\Other\'; Actions = $customMain.Actions }
    if (Test-NetGuardianTaskOwned -Task $wrongPathTask -InstallDirectory $customDir -TaskName 'CustomGuard') {
        throw '非根路径任务不得通过归属校验。'
    }

    # 0) 验证 Windows PowerShell 5.1 双条件空查询（CmdletizationQuery_NotFound 与英文 matching 消息）能被严格识别为“任务不存在”。
    foreach ($dualNotFoundCase in @(
        { param($n, $p) $err = [System.Management.Automation.ErrorRecord]::new([InvalidOperationException]::new('没有匹配的 MSFT_ScheduledTask 对象。'), 'CmdletizationQuery_NotFound,Get-ScheduledTask', [System.Management.Automation.ErrorCategory]::ObjectNotFound, $n); throw $err },
        { param($n, $p) throw [InvalidOperationException]::new("No matching MSFT_ScheduledTask objects found by CIM query for instances of the ROOT/Microsoft/Windows/TaskScheduler/MSFT_ScheduledTask class on the CIM server: SELECT * FROM MSFT_ScheduledTask WHERE ((TaskName LIKE '$n')) AND ((TaskPath LIKE '\')).") }
    )) {
        $global:NetGuardianTestState.QueryHook = $dualNotFoundCase
        $notFoundResult = Get-NetGuardianScheduledTaskStrict -TaskName 'NetGuardian'
        if ($null -ne $notFoundResult) { throw '双条件空查询必须识别为任务不存在（返回 null）。' }
    }

    # 0b) 携带非 NotFound NativeErrorCode 的 CIM 类异常即使错误标识或消息看似 NotFound，也必须严格拒绝。
    $conflictEx = [InvalidOperationException]::new('No matching MSFT_ScheduledTask objects found by CIM query.')
    $conflictEx | Add-Member -NotePropertyName NativeErrorCode -NotePropertyValue 'Ok'
    $conflictRecord = [System.Management.Automation.ErrorRecord]::new($conflictEx, 'CmdletizationQuery_NotFound,Get-ScheduledTask', [System.Management.Automation.ErrorCategory]::ObjectNotFound, 'NetGuardian')
    if (Test-NetGuardianTaskNotFoundError $conflictRecord) {
        throw '非 NotFound 的 CIM NativeErrorCode 不得被误判为任务不存在。'
    }

    # 1) 查询权限不足、模块缺失、命令缺失、Provider 缺失均必须明确报错拒绝，不得当作“任务不存在”静默放行。
    foreach ($nonTaskErrorCase in @(
        @{ Name = 'AccessDenied'; Action = { param($n, $p) throw [UnauthorizedAccessException]::new('拒绝访问计划任务服务。') } },
        @{ Name = 'CommandNotFound'; Action = { param($n, $p) throw [System.Management.Automation.CommandNotFoundException]::new('The term Get-ScheduledTask is not recognized.') } },
        @{ Name = 'ModuleNotFound'; Action = { param($n, $p) $err = [System.Management.Automation.ErrorRecord]::new([InvalidOperationException]::new('The module ScheduledTasks was not found.'), 'ModuleNotFound,Get-ScheduledTask', [System.Management.Automation.ErrorCategory]::ResourceUnavailable, $n); throw $err } },
        @{ Name = 'ProviderNotFound'; Action = { param($n, $p) $err = [System.Management.Automation.ErrorRecord]::new([InvalidOperationException]::new('Cannot find provider.'), 'ProviderNotFound,Get-ScheduledTask', [System.Management.Automation.ErrorCategory]::ObjectNotFound, $n); throw $err } }
    )) {
        $global:NetGuardianTestState.QueryHook = $nonTaskErrorCase.Action
        $errRejected = $false
        try { & (Join-Path $root 'scripts\unregister-netguardian-task.ps1') -InstallDirectory 'C:\Program Files\NetGuardian' }
        catch { $errRejected = $true }
        if (-not $errRejected -or $global:NetGuardianTestState.Removed -ne 0 -or $global:NetGuardianTestState.Stops -ne 0) {
            throw "非任务不存在错误 $($nonTaskErrorCase.Name) 必须拒绝注销并报错。"
        }
    }

    # 1b) Watchdog Stop-ScheduledTask 返回权限错误时必须失败阻断，不得静默继续注销。
    $global:NetGuardianTestState.QueryHook = $null
    $global:NetGuardianTestState.StopHook = { param($n, $p) throw [UnauthorizedAccessException]::new('停止监督任务被拒绝。') }
    $stopDenied = $false
    try { & (Join-Path $root 'scripts\unregister-netguardian-task.ps1') -InstallDirectory 'C:\Program Files\NetGuardian' }
    catch { if ($_.Exception.Message -like '*停止计划任务*' -or $_.Exception.Message -like '*拒绝*') { $stopDenied = $true } else { throw } }
    if (-not $stopDenied -or $global:NetGuardianTestState.Removed -ne 0) {
        throw '停止监督任务失败时不得继续执行注销。'
    }
    $global:NetGuardianTestState.StopHook = $null

    # 1c) 主任务首次检查为 Ready，注销前突然转为 Running 时必须进入安全写 stop.request 优雅停止流程，不得直接注销。
    $script:ReRunCalls = 0
    if (Test-Path -LiteralPath $stopRequestFile) { Remove-Item -LiteralPath $stopRequestFile -Force }
    $global:NetGuardianTestState.QueryHook = {
        param($name, $path)
        if ($name -eq 'NetGuardian-Watchdog') { throw [InvalidOperationException]::new("No MSFT_ScheduledTask objects found for $name") }
        if ($global:NetGuardianTestState.RemovedNames -contains $name) {
            throw [InvalidOperationException]::new("No MSFT_ScheduledTask objects found for $name")
        }
        $script:ReRunCalls++
        $st = if ($script:ReRunCalls -le 2) { 'Ready' } elseif (-not (Test-Path -LiteralPath $stopRequestFile)) { 'Running' } else { 'Ready' }
        return [pscustomobject]@{ TaskName = $name; TaskPath = '\'; State = $st; Actions = @([pscustomobject]@{ Execute = $guardianPath; Arguments = '' }) }
    }
    & (Join-Path $root 'scripts\unregister-netguardian-task.ps1') -InstallDirectory 'C:\Program Files\NetGuardian'
    if (-not (Test-Path -LiteralPath $stopRequestFile) -or $global:NetGuardianTestState.Removed -ne 1) {
        throw '主任务注销前重新运行时必须先发 stop.request 优雅停止后再移除。'
    }
    Remove-Item -LiteralPath $stopRequestFile -Force
    $global:NetGuardianTestState.Removed = 0
    $global:NetGuardianTestState.Stops = 0
    $global:NetGuardianTestState.RemovedNames = @()

    # 1d) Watchdog 停止命令返回成功但回读持续处于 Running 状态时，必须拒绝注销并报错（用局部虚拟时钟加速验证 10 秒超时）。
    & {
        $global:NetGuardianVirtualNow = [datetime]'2026-12-25T12:00:00Z'
        function Get-Date { $global:NetGuardianVirtualNow }
        function Start-Sleep { param([int]$Milliseconds) $global:NetGuardianVirtualNow = $global:NetGuardianVirtualNow.AddMilliseconds($Milliseconds) }
        try {
            $global:NetGuardianTestState.QueryHook = {
                param($name, $path)
                if ($name -eq 'NetGuardian') { throw [InvalidOperationException]::new("No matching MSFT_ScheduledTask objects found for $name") }
                return [pscustomobject]@{
                    TaskName = $name; TaskPath = '\'; State = 'Running'
                    Actions = @([pscustomobject]@{
                        Execute = (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe')
                        Arguments = ('-NoProfile -ExecutionPolicy Bypass -File "{0}" -TaskName "NetGuardian" -GuardianPath "{1}"' -f 'C:\Program Files\NetGuardian\scripts\watch-netguardian.ps1', $guardianPath)
                    })
                }
            }
            $stillRunningRejected = $false
            try { & (Join-Path $root 'scripts\unregister-netguardian-task.ps1') -InstallDirectory 'C:\Program Files\NetGuardian' }
            catch { if ($_.Exception.Message -like '*仍处于运行状态*') { $stillRunningRejected = $true } else { throw } }
            if (-not $stillRunningRejected -or $global:NetGuardianTestState.Removed -ne 0) {
                throw '监督任务停止后回读仍在运行时不得继续注销。'
            }
        } finally {
            Remove-Variable -Name NetGuardianVirtualNow -Scope Global -ErrorAction SilentlyContinue
        }
    }

    # 1e) 主任务两次进入优雅停止流程时必须共用同一 90 秒截止时间，累计等待不得超出 90 秒。
    & {
        $global:NetGuardianVirtualNow = [datetime]'2026-12-25T12:00:00Z'
        $startVirtual = $global:NetGuardianVirtualNow
        $global:NetGuardianSharedTimeoutPhase = 0
        function Get-Date { $global:NetGuardianVirtualNow }
        function Start-Sleep { param([int]$Milliseconds) $global:NetGuardianVirtualNow = $global:NetGuardianVirtualNow.AddMilliseconds($Milliseconds) }
        try {
            $global:NetGuardianTestState.QueryHook = {
                param($name, $path)
                if ($name -eq 'NetGuardian-Watchdog') { throw [InvalidOperationException]::new("No matching MSFT_ScheduledTask objects found for $name") }
                $elapsedSec = ($global:NetGuardianVirtualNow - $startVirtual).TotalSeconds
                # 第一次优雅停止在 65 秒变为 Ready，注销前复查时又重新 Running，第二次须在 90 秒总截止（再等 25 秒）即报错，而非再等 90 秒。
                if ($global:NetGuardianSharedTimeoutPhase -eq 0 -and $elapsedSec -ge 65) {
                    $global:NetGuardianSharedTimeoutPhase = 1
                    return [pscustomobject]@{ TaskName = $name; TaskPath = '\'; State = 'Ready'; Actions = @([pscustomobject]@{ Execute = $guardianPath; Arguments = '' }) }
                }
                return [pscustomobject]@{ TaskName = $name; TaskPath = '\'; State = 'Running'; Actions = @([pscustomobject]@{ Execute = $guardianPath; Arguments = '' }) }
            }
            $sharedDeadlineHit = $false
            try { & (Join-Path $root 'scripts\unregister-netguardian-task.ps1') -InstallDirectory 'C:\Program Files\NetGuardian' }
            catch { if ($_.Exception.Message -like '*90秒*') { $sharedDeadlineHit = $true } else { throw } }
            $totalWaitedSec = ($global:NetGuardianVirtualNow - $startVirtual).TotalSeconds
            if (-not $sharedDeadlineHit -or $totalWaitedSec -gt 91 -or $global:NetGuardianTestState.Removed -ne 0) {
                throw ("两次进入优雅停止必须共用同一 90 秒截止时间，实际等待={0}秒。" -f $totalWaitedSec)
            }
            if (Test-Path -LiteralPath $stopRequestFile) { Remove-Item -LiteralPath $stopRequestFile -Force }
        } finally {
            Remove-Variable -Name NetGuardianVirtualNow, NetGuardianSharedTimeoutPhase -Scope Global -ErrorAction SilentlyContinue
        }
    }
    $global:NetGuardianTestState.QueryHook = $null
    $global:NetGuardianTestState.Removed = 0
    $global:NetGuardianTestState.Stops = 0
    $global:NetGuardianTestState.RemovedNames = @()
    $global:NetGuardianTestState.WatchdogStopped = $false

    # 2) 二次查询 TOCTOU：预检时不存在，实际操作前突现外来同名任务，必须拒绝停止或移除。
    $script:ToctouCalls = 0
    $global:NetGuardianTestState.QueryHook = {
        param($name, $path)
        $script:ToctouCalls++
        if ($script:ToctouCalls -le 2) { throw [InvalidOperationException]::new("No MSFT_ScheduledTask objects found for $name") }
        return [pscustomobject]@{ TaskName = $name; TaskPath = '\'; State = 'Ready'; Actions = @([pscustomobject]@{ Execute = 'C:\外来\other.exe'; Arguments = '' }) }
    }
    $toctouRejected = $false
    try { & (Join-Path $root 'scripts\unregister-netguardian-task.ps1') -InstallDirectory 'C:\Program Files\NetGuardian' }
    catch { if ($_.Exception.Message -like '*外来*' -or $_.Exception.Message -like '*其他目录*') { $toctouRejected = $true } else { throw } }
    if (-not $toctouRejected -or $global:NetGuardianTestState.Removed -ne 0 -or $global:NetGuardianTestState.Stops -ne 0) {
        throw '二次查询出现外来任务时必须拒绝停止与移除。'
    }

    # 3) 等待主任务优雅退出期间若任务被替换为外来任务，必须中止且不得继续注销。
    $script:WaitSwapCalls = 0
    $global:NetGuardianTestState.QueryHook = {
        param($name, $path)
        if ($name -eq 'NetGuardian-Watchdog') { throw [InvalidOperationException]::new("No MSFT_ScheduledTask objects found for $name") }
        $script:WaitSwapCalls++
        if ($script:WaitSwapCalls -le 2) {
            return [pscustomobject]@{ TaskName = $name; TaskPath = '\'; State = 'Running'; Actions = @([pscustomobject]@{ Execute = $guardianPath; Arguments = '' }) }
        }
        return [pscustomobject]@{ TaskName = $name; TaskPath = '\'; State = 'Ready'; Actions = @([pscustomobject]@{ Execute = 'C:\外来\evil.exe'; Arguments = '' }) }
    }
    $swapRejected = $false
    try { & (Join-Path $root 'scripts\unregister-netguardian-task.ps1') -InstallDirectory 'C:\Program Files\NetGuardian' }
    catch { if ($_.Exception.Message -like '*外来*' -or $_.Exception.Message -like '*其他目录*') { $swapRejected = $true } else { throw } }
    if (-not $swapRejected -or $global:NetGuardianTestState.Removed -ne 0) {
        throw '等待退出期间任务被替换时不得执行注销。'
    }
    if (Test-Path -LiteralPath $stopRequestFile) { Remove-Item -LiteralPath $stopRequestFile -Force }

    # 4) 注销后回读仍存在同名任务时必须明确失败。
    $global:NetGuardianTestState.QueryHook = {
        param($name, $path)
        if ($name -eq 'NetGuardian-Watchdog') { throw [InvalidOperationException]::new("No MSFT_ScheduledTask objects found for $name") }
        return [pscustomobject]@{ TaskName = $name; TaskPath = '\'; State = 'Ready'; Actions = @([pscustomobject]@{ Execute = $guardianPath; Arguments = '' }) }
    }
    $readbackFailed = $false
    try { & (Join-Path $root 'scripts\unregister-netguardian-task.ps1') -InstallDirectory 'C:\Program Files\NetGuardian' }
    catch { if ($_.Exception.Message -like '*回读仍存在*') { $readbackFailed = $true } else { throw } }
    if (-not $readbackFailed) { throw '任务移除后回读仍存在时必须报错。' }
    $global:NetGuardianTestState.QueryHook = $null
    $global:NetGuardianTestState.Removed = 0
    $global:NetGuardianTestState.Stops = 0
    $global:NetGuardianTestState.RemovedNames = @()

    $global:NetGuardianTestState.Removing = $true
    & (Join-Path $root 'scripts\unregister-netguardian-task.ps1') -InstallDirectory 'C:\Program Files\NetGuardian'
    Assert-Counts 0 1
    if ($global:NetGuardianTestState.Removed -ne 2) { throw '卸载必须同时移除主任务和监督任务。' }
    Write-Output '脚本语法、监督场景、任务归属校验、无 SDK 启动入口及安全卸载全部通过；任务和进程调用均为替身。'
}
finally {
    $env:ProgramData = $originalProgramData
    $env:NETGUARDIAN_DOTNET = $originalSdkOverride
    Remove-Variable -Name NetGuardianTestState -Scope Global -ErrorAction SilentlyContinue
    $resolvedTemporary = [IO.Path]::GetFullPath($temporaryDirectory)
    if ($resolvedTemporary.StartsWith([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) -and (Test-Path -LiteralPath $resolvedTemporary)) {
        Remove-Item -LiteralPath $resolvedTemporary -Recurse -Force
    }
}
