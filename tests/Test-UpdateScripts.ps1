$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$scriptPath = Join-Path $root 'scripts\update-netguardian.ps1'
if (-not (Test-Path -LiteralPath $scriptPath)) { throw '缺少独立更新协调脚本，安装事务尚未实现。' }
. $scriptPath
$script:ProtectedDirectoryImplementation = ${function:Assert-NetGuardianUpdateProtectedDirectory}
$script:RestoreTasksImplementation = ${function:Restore-NetGuardianUpdateTasks}
$script:GetParentImplementation = ${function:Get-NetGuardianUpdateParent}
$script:WaitParentImplementation = ${function:Wait-NetGuardianUpdateParent}
$script:StopBackgroundImplementation = ${function:Stop-NetGuardianUpdateBackground}
$script:WaitGuardianImplementation = ${function:Wait-NetGuardianUpdateGuardian}

function Assert-Update($Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Assert-UpdateThrows([scriptblock]$Action, [string]$Expected) {
    try { & $Action } catch { if ($_.Exception.Message -notlike "*$Expected*") { throw }; return }
    throw "预期拒绝操作：$Expected"
}
foreach ($rawVersion in @('1.1.0                                             ', '1.1.0+hash', ' 1.1.0+hash  ')) {
    Assert-Update ((ConvertTo-NetGuardianUpdateVersion $rawVersion) -eq '1.1.0') '安装包空格和构建元数据必须归一为目标版本。'
}
Assert-Update ((ConvertTo-NetGuardianUpdateVersion '1.2.0     ') -ne '1.1.0') '版本归一化不得掩盖真实版本不匹配。'
$fixture = Join-Path $root ('.dotnet-home\update-test-' + [guid]::NewGuid().ToString('N'))
$script:TestInstall = Join-Path $fixture 'Program Files\NetGuardian'
$script:TestUpdates = Join-Path $fixture 'ProgramData\NetGuardian\updates'
$script:TestProgramFiles = Join-Path $fixture 'Program Files'
$script:TestMode = 'Success'
$script:RuntimeFiles = @('NetGuardian.exe', 'coreclr.dll', 'PresentationCore.dll', 'PresentationFramework.dll', 'WindowsBase.dll', 'wpfgfx_cor3.dll', 'guardian\NetGuardian.Guardian.exe', 'guardian\coreclr.dll')
$script:VersionedFiles = @('NetGuardian.dll', 'NetGuardian.Core.dll', 'guardian\NetGuardian.Guardian.dll', 'guardian\NetGuardian.Core.dll')
$script:InstallCalls = 0
$script:LaunchCalls = 0
$script:RestoreCalls = 0
$script:TestTasks = @()
$script:TestParentPresent = $true
$script:MutexReleases = 0
$script:MutexDisposals = 0
$script:MutexHeld = $false
$script:MutexProbesRejected = 0

# 仅替换操作系统边界；路径、文件备份、哈希、事务与恢复仍执行生产实现。
function Assert-NetGuardianUpdateProtectedDirectory([string]$Path) {
    if (($script:TestMode -eq 'UnsafeStopScript' -and $Path -ieq (Join-Path $script:TestInstall 'scripts\unregister-netguardian-task.ps1')) -or ($script:TestMode -eq 'UnsafeStopParent' -and $Path -ieq (Join-Path $script:TestInstall 'scripts'))) { throw '停止脚本或父目录允许非管理员写入。' }
}
function New-NetGuardianUpdateMutex {
    $mutex = New-Object PSObject
    $mutex | Add-Member NoteProperty IsProbe $script:MutexHeld
    $mutex | Add-Member ScriptMethod WaitOne { param($Milliseconds) if ($script:MutexHeld -or $script:TestMode -eq 'MutexBusy') { return $false }; $script:MutexHeld = $true; return $true }
    $mutex | Add-Member ScriptMethod ReleaseMutex { $script:MutexReleases++; $script:MutexHeld = $false }
    $mutex | Add-Member ScriptMethod Dispose { if (-not $this.IsProbe) { $script:MutexDisposals++ } }
    return $mutex
}
function Get-NetGuardianUpdateTasks { $script:TestTasks }
function Get-NetGuardianUpdateProcesses {
    if ($script:TestMode -eq 'UnmanagedGuardian') { [pscustomobject]@{ Path = (Join-Path $script:TestInstall 'guardian\NetGuardian.Guardian.exe') } }
}
function Get-NetGuardianUpdateParent([int]$ProcessId) {
    if (-not $script:TestParentPresent) { return }
    $script:ParentLookups++
    if ($script:TestMode -eq 'ParentMissing') { return }
    $process = [pscustomobject]@{
        Id = 123; Path = (Join-Path $script:TestInstall 'NetGuardian.exe')
        StartedAt = ([datetime]'2026-11-10T01:00:00Z').AddTicks(2660)
        HasExited = $false; Handle = $null
    }
    switch ($script:TestMode) {
        'EarlyExit' { $process.HasExited = $true }
        'WrongPid' { $process.Id++ }
        'NoPath' { $process.Path = $null }
        'WrongPath' { $process.Path = Join-Path $script:TestInstall 'Other.exe' }
        'NoStart' { $process.StartedAt = $null }
        'WrongStart' { $process.StartedAt = ([datetime]'2026-11-10T01:00:00Z').AddMilliseconds(1) }
        'NoHandle' { $process | Add-Member NoteProperty HandleUnavailable $true }
    }
    if ($script:TestMode -eq 'RealParentHandle') {
        if ($script:ParentLookups -gt 1) { throw '持有进程句柄时不得重新按 PID 查询。' }
        $process.Handle = $script:RealParent.Handle
    }
    if ($script:ParentLookups -gt 1) {
        switch ($script:TestMode) {
            'ParentPathUnavailable' {
                if ($script:ParentLookups -gt 2) { return }
                $process.Path = $null
            }
            'ParentHasExited' {
                $process.Path = $null
                $process.StartedAt = $null
                $process.HasExited = $true
            }
            'ParentPidReused' {
                $process.Path = Join-Path $script:TestInstall 'Other.exe'
                $process.StartedAt = $process.StartedAt.AddSeconds(1)
            }
        }
    }
    return $process
}
function Wait-NetGuardianUpdateParent($Request, $ParentProcess) {
    $ready = Get-Content -Raw -LiteralPath (Join-Path $Request.JobDirectory 'ready.json') | ConvertFrom-Json
    Assert-Update ($ready.Ready -and $ready.Version -eq $Request.Version) '必须先向旧版界面发送匹配的退出握手。'
    if ($script:TestMode -in @('CancelWhileWaiting', 'CancelWhileWaitingAfterExit')) {
        if ($script:TestMode -eq 'CancelWhileWaitingAfterExit') { $script:TestParentPresent = $false }
        [IO.File]::WriteAllText((Join-Path $Request.JobDirectory 'cancel.request'), '')
        & $script:WaitParentImplementation $Request $ParentProcess
        return
    }
    if ($script:TestMode -in @('ParentPathUnavailable', 'ParentHasExited', 'ParentPidReused', 'RealParentHandle')) {
        if ($script:TestMode -eq 'RealParentHandle') { $script:RealParentChild.StandardInput.Close() }
        & $script:WaitParentImplementation $Request $ParentProcess
        return
    }
    $script:TestParentPresent = $false
    if ($script:TestMode -eq 'TempBeforeInstall') { [IO.File]::WriteAllText((Join-Path $script:TestInstall 'is-late.tmp'), '外部文件') }
    if ($script:TestMode -eq 'TransientFileLock') {
        $script:HeldFile = [IO.File]::Open((Join-Path $script:TestInstall 'PresentationCore.dll'), 'Open', 'Read', 'Read')
    }
    if ($script:TestMode -eq 'CancelAfterExit') { [IO.File]::WriteAllText((Join-Path $Request.JobDirectory 'cancel.request'), '') }
}
function Get-NetGuardianUpdateVersion([string]$Path) {
    if ($Path.EndsWith('Setup.exe')) { if ($script:TestMode -eq 'BadVersion') { '1.2.0' } else { $script:TargetVersion } } else { (Get-Content -Raw -LiteralPath $Path).Trim() }
}
function Get-NetGuardianUpdateFreeBytes([string]$Path) { [long]10000000000 }
function Export-NetGuardianUpdateUninstall([string]$Destination) { [IO.File]::WriteAllText($Destination, $script:UninstallVersion) }
function Restore-NetGuardianUpdateUninstall([string]$Source) { $script:UninstallVersion = [IO.File]::ReadAllText($Source) }
function Test-NetGuardianUpdateUninstall([string]$Source) { $script:UninstallVersion -eq [IO.File]::ReadAllText($Source) }
function Get-NetGuardianPendingFileRenames { $script:PendingFileRenames }
function Set-NetGuardianPendingFileRenames([string[]]$Paths) { $script:PendingFileRenames = $Paths }
function Export-NetGuardianUpdateTask($Task) { '<原任务 />' }
function Restore-NetGuardianUpdateTasks($Tasks) {
    $script:RestoreCalls++
    if ($script:TestMode -eq 'RollbackFails' -or ($script:TestMode -eq 'LaunchRollbackFails' -and $script:LaunchCalls -gt 0)) { throw '模拟任务恢复失败' }
    $script:TestTasks = @($Tasks)
}
function Wait-NetGuardianUpdateGuardian {
    $script:GuardianChecks++
    if ($script:TestMode -eq 'NoHeartbeat' -and $script:UninstallVersion -eq '1.1.0') { throw '未收到当前守护进程的新鲜心跳。' }
}
function Test-NetGuardianUpdateTasks($Tasks) {
    return ($script:TestTasks.Count -eq @($Tasks).Count)
}
function Stop-NetGuardianUpdateBackground([string]$Directory) {
    Assert-Update $script:MutexHeld '停止后台期间必须持有维护锁。'
    $script:StopCalls++
    if ($script:TestMode -eq 'StopTimeout') { throw '后台未能在90秒内安全停止' }
    $script:TestTasks = @()
}
function Invoke-NetGuardianUpdateInstaller($Request) {
    Assert-Update $script:MutexHeld '安装期间的界面启动探测必须被维护锁阻止。'
    $startupProbe = New-NetGuardianUpdateMutex
    try {
        Assert-Update (-not $startupProbe.WaitOne(0)) '模拟另一个界面在安装期间启动，维护门必须拒绝。'
        $script:MutexProbesRejected++
    } finally { $startupProbe.Dispose() }
    $script:InstallCalls++
    $script:UninstallVersion = $Request.Version
    foreach ($component in ($script:VersionedFiles + $script:RuntimeFiles)) {
        [IO.File]::WriteAllText((Join-Path $script:TestInstall $component), $Request.Version)
    }
    if ($script:TestMode -eq 'MissingPresentationCore') { [IO.File]::Delete((Join-Path $script:TestInstall 'PresentationCore.dll')) }
    if ($script:TestMode -eq 'EmptyRuntime') { [IO.File]::WriteAllText((Join-Path $script:TestInstall 'coreclr.dll'), '') }
    if ($script:TestMode -eq 'SetupTemp') { [IO.File]::WriteAllText((Join-Path $script:TestInstall 'config\IS-abc12.TMP'), '安装器残留') }
    if ($script:TestMode -eq 'NestedTempChanged') { [IO.File]::WriteAllText((Join-Path $script:TestInstall 'config\IS-old.TMP'), 'changed!') }
    if ($script:TestMode -in @('TempChanged', 'TempReplaced', 'TempTouched', 'TempGrew')) {
        $stamp = [IO.File]::GetLastWriteTimeUtc($script:Historical)
        switch ($script:TestMode) {
            'TempChanged' { [IO.File]::WriteAllText($script:Historical, 'changed!') }
            'TempReplaced' {
                $replacement = $script:Historical + '.new'
                [IO.File]::Copy($script:Historical, $replacement)
                [IO.File]::Replace($replacement, $script:Historical, (Join-Path $fixture 'replaced.bak'))
            }
            'TempTouched' { $stamp = $stamp.AddSeconds(2) }
            'TempGrew' { [IO.File]::AppendAllText($script:Historical, 'more') }
        }
        [IO.File]::SetLastWriteTimeUtc($script:Historical, $stamp)
    }
    if ($script:TestMode -eq 'PendingRename') {
        $script:PendingFileRenames += @('\??\C:\Windows\Temp\netguardian.tmp', ('!\??\' + (Join-Path $script:TestInstall 'PresentationCore.dll')))
    }
    if ($script:TestMode -eq 'OldGuardian') { [IO.File]::WriteAllText((Join-Path $script:TestInstall 'guardian\NetGuardian.Guardian.dll'), '1.0.1') }
    [IO.File]::WriteAllText((Join-Path $script:TestInstall '新增.dll'), 'new')
    if ($script:TestMode -eq 'RestartFails') {
        New-Item -ItemType Directory -Path (Join-Path $script:TestInstall '新增目录\子目录') -Force | Out-Null
        [IO.File]::WriteAllText((Join-Path $script:TestInstall '新增目录\子目录\新增文件.dll'), 'new')
    }
    if ($script:TestMode -in @('InstallerFails', 'RollbackFails')) { return 5 }
    return 0
}
# 只替换系统进程入口，保留生产启动参数、就绪判断与退出处理。
function Start-Process {
    param([string]$FilePath, [string]$WorkingDirectory, [string[]]$ArgumentList, [switch]$PassThru)
    Assert-Update (-not $script:MutexHeld) '界面必须在释放维护锁后重新启动。'
    $script:LaunchCalls++
    $isNewVersion = $script:UninstallVersion -eq $script:TargetVersion
    if ($isNewVersion) {
        Assert-Update ($ArgumentList.Count -eq 2 -and $ArgumentList[0] -ceq '--update-ready' -and $ArgumentList[1] -match '^[0-9a-f]{32}$') '新版必须带就绪令牌启动。'
        $script:InstallerPresentAtLaunch = Test-Path -LiteralPath $script:TestInstaller
        $crashed = $script:TestMode -in @('RestartFails', 'LaunchRollbackFails')
        if (-not $crashed) {
            $signal = [Threading.EventWaitHandle]::OpenExisting('Local\NetGuardian.UpdateReady.' + $ArgumentList[1])
            try { $null = $signal.Set() } finally { $signal.Dispose() }
        }
    } else {
        Assert-Update ($ArgumentList.Count -eq 1 -and $ArgumentList[0] -ceq '--show-window') '恢复旧版时必须传入 --show-window。'
        $crashed = $false
    }
    $process = [pscustomobject]@{ HasExited = $crashed; ExitCode = -532462766 }
    $process | Add-Member ScriptMethod WaitForExit { param($Milliseconds) $this.HasExited }
    $process | Add-Member ScriptMethod Dispose { }
    return $process
}

function New-TestUpdateRequest([string]$Mode, [string]$TargetVersion = '1.1.0') {
    $script:TargetVersion = $TargetVersion
    $script:TestMode = $Mode; $script:InstallCalls = 0; $script:LaunchCalls = 0; $script:RestoreCalls = 0; $script:TestParentPresent = $true
    $script:ParentLookups = 0
    $script:StopCalls = 0; $script:GuardianChecks = 0; $script:InstallerPresentAtLaunch = $null
    $script:RetrySleeps = 0
    $script:UninstallVersion = '1.0.1'
    # 模拟兄弟目录和与本更新无关的重启删除。
    $script:OtherPendingFileRenames = @(('\??\' + $script:TestInstall + '-other\file.dll'), '')
    $script:PendingFileRenames = $script:OtherPendingFileRenames.Clone()
    New-Item -ItemType Directory -Path $script:TestInstall -Force | Out-Null
    $addedFile = Join-Path $script:TestInstall '新增.dll'
    if (Test-Path -LiteralPath $addedFile) { Remove-Item -LiteralPath $addedFile -Force }
    foreach ($folder in @('guardian', 'config', '原空目录')) {
        New-Item -ItemType Directory -Path (Join-Path $script:TestInstall $folder) -Force | Out-Null
    }
    foreach ($component in ($script:VersionedFiles + $script:RuntimeFiles)) {
        [IO.File]::WriteAllText((Join-Path $script:TestInstall $component), '1.0.1')
    }
    New-Item -ItemType Directory -Path (Join-Path $script:TestInstall 'scripts') -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $script:TestInstall 'scripts\unregister-netguardian-task.ps1'), '# 隔离测试占位，不调用系统任务。')
    Copy-Item -LiteralPath (Join-Path $root 'scripts\guardian-task-ownership.ps1') -Destination (Join-Path $script:TestInstall 'scripts\guardian-task-ownership.ps1') -Force
    $script:TestTasks = @([pscustomobject]@{ TaskName = 'NetGuardian'; TaskPath = '\'; State = 'Running'; Settings = [pscustomobject]@{ Enabled = $true }; Actions = @([pscustomobject]@{ Execute = (Join-Path $script:TestInstall 'guardian\NetGuardian.Guardian.exe'); Arguments = '' }) })
    $job = Join-Path $script:TestUpdates ('jobs\' + [guid]::NewGuid().ToString('D'))
    New-Item -ItemType Directory -Path $job -Force | Out-Null
    $downloads = Join-Path $script:TestUpdates 'downloads'
    New-Item -ItemType Directory -Path $downloads -Force | Out-Null
    $installer = Join-Path $downloads "NetGuardian-$TargetVersion-win-x64-Setup.exe"
    $script:TestInstaller = $installer
    [IO.File]::WriteAllText($installer, '安装包')
    $request = [ordered]@{ InstallDirectory = $script:TestInstall; InstallerPath = $installer; Sha256 = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash; Version = $TargetVersion; ParentProcessId = 123; ParentStartedAt = '2026-11-10T01:00:00Z'; JobDirectory = $job }
    $path = Join-Path $job 'request.json'
    [IO.File]::WriteAllText($path, ($request | ConvertTo-Json))
    return $path
}
function Invoke-TestUpdate([string]$Path) {
    Invoke-NetGuardianUpdateTransaction -RequestFile $Path -ProgramFilesDirectory $script:TestProgramFiles -UpdatesDirectory $script:TestUpdates -FileRetryTimeoutMilliseconds 200 -FileRetryIntervalMilliseconds 10
}
function Start-Sleep {
    param([int]$Milliseconds)
    # 用真实只读句柄造成共享冲突，在生产代码第一次退避时释放，避免依赖线程调度。
    if ($script:TestMode -eq 'TransientFileLock' -and $script:HeldFile) {
        $script:HeldFile.Dispose()
        $script:HeldFile = $null
        $script:RetrySleeps++
    }
    Microsoft.PowerShell.Utility\Start-Sleep -Milliseconds $Milliseconds
}
function Get-TestInstalledFiles {
    Get-ChildItem -LiteralPath $script:TestInstall -Recurse -Force | Sort-Object FullName | ForEach-Object {
        if ($_.PSIsContainer) { $_.FullName }
        else { $_.FullName + ' ' + (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    }
}
try {
    $path = New-TestUpdateRequest 'MutexBusy'
    Assert-UpdateThrows { Invoke-TestUpdate $path } '另一个更新'
    Assert-Update ($script:InstallCalls -eq 0 -and $script:RestoreCalls -eq 0 -and $script:MutexReleases -eq 0 -and $script:MutexDisposals -eq 1) '互斥忙时不得安装、修改任务或释放未拥有的锁。'
    foreach ($mode in @('CancelBeforeReady', 'CancelWhileWaiting', 'CancelAfterExit')) {
        $path = New-TestUpdateRequest $mode
        if ($mode -eq 'CancelBeforeReady') { [IO.File]::WriteAllText((Join-Path (Split-Path -Parent $path) 'cancel.request'), '') }
        $result = Invoke-TestUpdate $path
        Assert-Update (-not $result.Success -and $result.Message -like '*取消*' -and $script:InstallCalls -eq 0 -and $script:RestoreCalls -eq 0) ("$mode 必须在安装和任务变更之前退出。")
        if ($mode -eq 'CancelAfterExit') { Assert-Update ($script:LaunchCalls -eq 1) '取消时原进程已经退出，必须恢复界面。' }
        if ($mode -eq 'CancelWhileWaiting') { Assert-Update ($script:LaunchCalls -eq 0) '取消时原界面还在运行，不得重复打开。' }
        if ($mode -eq 'CancelBeforeReady') { Assert-Update (-not (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $path) 'ready.json'))) '准备前取消不得生成就绪信号。' }
    }
    Assert-Update ($script:MutexReleases -eq 3 -and $script:MutexDisposals -eq 4) '取消作业必须释放并销毁其拥有的互斥锁。'
    $path = New-TestUpdateRequest 'Success'
    $result = Invoke-TestUpdate $path
    Assert-Update $result.Success ('成功安装没有返回成功：' + ($result | ConvertTo-Json -Compress))
    Assert-Update $script:InstallerPresentAtLaunch '等待新版界面就绪前必须保留安装包。'
    Assert-Update ($script:InstallCalls -eq 1 -and $script:LaunchCalls -eq 1) '成功安装必须调用一次安装器并启动界面。'
    Assert-Update ($script:MutexProbesRejected -eq 1) '必须实际探测安装期间的模拟界面启动被拒绝。'
    Assert-Update ($script:MutexReleases -eq 4 -and $script:MutexDisposals -eq 5) '成功作业必须释放并销毁互斥锁。'
    Assert-Update (Test-Path -LiteralPath (Join-Path (Split-Path $path) 'ready.json')) '缺少准备握手。'
    Assert-Update (Test-Path -LiteralPath (Join-Path $script:TestUpdates 'last-result.json')) '缺少全局结果。'

    $installer = (Get-Content -Raw -LiteralPath $path | ConvertFrom-Json).InstallerPath
    Assert-Update (-not (Test-Path -LiteralPath $installer)) '安装和版本、任务核验通过后必须删除本次安装包。'
    Assert-Update $result.InstallerRemoved '成功清理必须写入结果。'

    # 旧版请求只有 PID 和 UTC 启动时间，历史文件不能导致本次升级被误判。
    $path = New-TestUpdateRequest 'ParentPathUnavailable' '1.8.12'
    $script:UninstallVersion = '1.6.0'
    foreach ($component in $script:VersionedFiles) {
        [IO.File]::WriteAllText((Join-Path $script:TestInstall $component), $script:UninstallVersion)
    }
    $request = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
    $request.ParentStartedAt = '2026-11-10T01:00:00.0002660Z'
    [IO.File]::WriteAllText($path, ($request | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($true))
    $script:Historical = Join-Path $script:TestInstall 'is-OLD.tmp'
    $nested = Join-Path $script:TestInstall 'config\IS-old.TMP'
    foreach ($file in @($script:Historical, $nested)) {
        [IO.File]::WriteAllText($file, 'original')
        [IO.File]::SetLastWriteTimeUtc($file, [datetime]::UtcNow.AddDays(-16))
    }
    $result = Invoke-TestUpdate $path
    Assert-Update ($result.Success -and $script:ParentLookups -eq 3) ("旧版握手和未变化的历史文件应通过：" + ($result | ConvertTo-Json -Compress))
    $settings = Join-Path $script:TestInstall 'config\settings.json'
    [IO.File]::WriteAllText($settings, '{"preserve":true}')
    foreach ($mode in @('TempChanged','TempReplaced','TempTouched','TempGrew','NestedTempChanged','SetupTemp')) {
        $path = New-TestUpdateRequest $mode
        $before = @(Get-TestInstalledFiles)
        $result = Invoke-TestUpdate $path
        $reason = if ($mode -eq 'SetupTemp') { '*新增*IS-abc12.TMP*' } else { '*变化*is-OLD.tmp*' }
        Assert-Update (-not $result.Success -and $result.Stage -eq 'Installing' -and $result.RollbackSucceeded -and $result.Message -like $reason) ("$mode 应拒绝并回滚：" + ($result | ConvertTo-Json -Compress))
        Assert-Update (-not (Compare-Object $before @(Get-TestInstalledFiles))) "$mode 回滚必须保留历史文件和配置。"
    }
    foreach ($file in @($script:Historical, $nested)) {
        Assert-Update ([IO.File]::ReadAllText($file) -ceq 'original') '不得删除或改写历史文件。'
        [IO.File]::Delete($file)
    }

    $path = New-TestUpdateRequest 'TempBeforeInstall'
    $result = Invoke-TestUpdate $path
    $late = Join-Path $script:TestInstall 'is-late.tmp'
    Assert-Update (-not $result.Success -and $result.Message -like '*准备期间新增*' -and $script:InstallCalls -eq 0 -and $result.RollbackSucceeded -and [IO.File]::ReadAllText($late) -eq '外部文件') '握手期间出现的文件应保留，并在运行安装器之前安全中止。'
    [IO.File]::Delete($late)
    $path = New-TestUpdateRequest 'CleanupLocked'
    $installer = (Get-Content -Raw -LiteralPath $path | ConvertFrom-Json).InstallerPath
    $otherInstaller = Join-Path (Split-Path -Parent $installer) 'NetGuardian-0.9.0-win-x64-Setup.exe'
    [IO.File]::WriteAllText($otherInstaller, '其他版本不得清理')
    $locked = [IO.File]::Open($installer, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $result = Invoke-TestUpdate $path
        Assert-Update ($result.Success -and -not $result.InstallerRemoved -and $result.CleanupWarning) '安装包被占用时只记录清理警告，不得回滚已核验安装。'
        Assert-Update (Test-Path -LiteralPath $installer) '删除失败必须保留安装包。'
        Assert-Update ((Get-Content -Raw (Join-Path $script:TestInstall 'NetGuardian.dll')) -eq '1.1.0') '清理失败不能恢复旧程序。'
        Assert-Update (Test-Path -LiteralPath $otherInstaller) '不能清理其他版本安装包。'
    } finally { $locked.Dispose() }
    $path = New-TestUpdateRequest 'CleanupSafety'
    $request = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
    $installer = $request.InstallerPath
    [IO.File]::AppendAllText($installer, '已发生变化')
    Assert-UpdateThrows { Remove-NetGuardianUpdateInstaller $request $script:TestUpdates } '已变化'
    Assert-Update (Test-Path -LiteralPath $installer) '摘要变化的文件不得删除。'
    $request.InstallerPath = Join-Path $script:TestUpdates '外部安装包.exe'
    [IO.File]::WriteAllText($request.InstallerPath, '不在 downloads 内')
    Assert-UpdateThrows { Remove-NetGuardianUpdateInstaller $request $script:TestUpdates } '子目录'
    Assert-Update (Test-Path -LiteralPath $request.InstallerPath) '不得清理 downloads 之外的文件。'
    $request.InstallerPath = Join-Path (Split-Path -Parent $installer) 'NetGuardian-0.9.0-win-x64-Setup.exe'
    Assert-UpdateThrows { Remove-NetGuardianUpdateInstaller $request $script:TestUpdates } '不是本次更新'
    Assert-Update (Test-Path -LiteralPath $request.InstallerPath) '不得清理其他版本安装包。'
    $path = New-TestUpdateRequest 'NoHeartbeat'
    $result = Invoke-TestUpdate $path
    Assert-Update (-not $result.Success -and $result.RollbackSucceeded -and $result.Message -like '*心跳*') '后台任务运行但守护未就绪不能算更新成功。'
    $path = New-TestUpdateRequest 'TransientFileLock'
    try {
        $result = Invoke-TestUpdate $path
        Assert-Update ($result.Success -and $script:RetrySleeps -eq 1 -and $script:InstallCalls -eq 1) '只读共享锁释放后必须退避成功并完成安装。'
    } finally { if ($script:HeldFile) { $script:HeldFile.Dispose(); $script:HeldFile = $null } }
    $path = New-TestUpdateRequest 'LockedDesktop'
    $target = Join-Path $script:TestInstall 'NetGuardian.dll'
    $before = @(Get-TestInstalledFiles)
    $locked = [IO.File]::Open($target, 'Open', 'Read', 'Read')
    try {
        $result = Invoke-TestUpdate $path
        Assert-Update ($result.Stage -eq 'CheckingFiles' -and $script:InstallCalls -eq 0 -and $script:RestoreCalls -eq 0 -and $script:LaunchCalls -eq 1) '桌面 DLL 被占用时应在停止后台前返回并重新打开界面。'
        Assert-Update ($result.Message -like '*200*NetGuardian.dll*' -and $script:StopCalls -eq 0) '持续占用时应报告重试时限和文件，且不得停止后台。'
    } finally { $locked.Dispose() }
    Assert-Update (-not (Compare-Object $before @(Get-TestInstalledFiles))) '持续占用不得修改安装目录。'
    foreach ($case in @(
        @{ Mode = 'MissingPresentationCore'; Reason = '*PresentationCore.dll*' },
        @{ Mode = 'EmptyRuntime'; Reason = '*coreclr.dll*' },
        @{ Mode = 'SetupTemp'; Reason = '*IS-abc12.TMP*' },
        @{ Mode = 'PendingRename'; Reason = '*挂起*PresentationCore.dll*' }
    )) {
        $path = New-TestUpdateRequest $case.Mode
        $before = @(Get-TestInstalledFiles)
        $result = Invoke-TestUpdate $path
        Assert-Update (-not $result.Success -and $result.RollbackSucceeded -and $result.Message -like $case.Reason) ("安装核验未回滚 $($case.Mode)：" + ($result | ConvertTo-Json -Compress))
        Assert-Update (-not (Compare-Object $before @(Get-TestInstalledFiles)) -and $script:UninstallVersion -eq '1.0.1') '必须恢复原目录所有文件及卸载项。'
        Assert-Update ($script:LaunchCalls -eq 1 -and $script:StopCalls -eq 2) '核验失败后必须安全停止并重新打开旧界面。'
        Assert-Update ([Linq.Enumerable]::SequenceEqual([string[]]$script:OtherPendingFileRenames, [string[]]$script:PendingFileRenames)) '回滚后只应保留无关的挂起项。'
    }
    $path = New-TestUpdateRequest 'OldGuardian'
    $result = Invoke-TestUpdate $path
    Assert-Update (-not $result.Success -and $result.RollbackSucceeded -and $result.Message -like '*Guardian.dll*版本不匹配*') '旧版守护必须触发恢复。'
    $path = New-TestUpdateRequest 'RestartFails'
    $before = @(Get-TestInstalledFiles)
    $releasesBefore = $script:MutexReleases
    $result = Invoke-TestUpdate $path
    Assert-Update (-not $result.Success -and $result.Stage -eq 'RolledBackAfterLaunchFailure' -and $result.RollbackSucceeded -and $result.Message -like '*就绪前退出*') '新版界面就绪前退出必须记录原因并回滚。'
    Assert-Update (-not (Compare-Object $before @(Get-TestInstalledFiles)) -and $script:UninstallVersion -eq '1.0.1') '启动故障回滚必须恢复原目录所有文件及卸载项。'
    Assert-Update ($script:MutexReleases -eq ($releasesBefore + 2) -and $script:StopCalls -eq 2 -and $script:GuardianChecks -eq 2) '启动故障必须重新持锁安全停止新后台，并等待旧守护恢复。'
    Assert-Update ($script:InstallerPresentAtLaunch -and (Test-Path -LiteralPath $script:TestInstaller) -and -not $result.InstallerRemoved) '启动故障后必须保留已验证安装包。'
    $persisted = Get-Content -Raw (Join-Path (Split-Path -Parent $path) 'result.json') | ConvertFrom-Json
    Assert-Update ($persisted.Stage -eq 'RolledBackAfterLaunchFailure' -and $script:LaunchCalls -eq 2) '回滚结果必须落盘并再次打开旧版界面。'
    $latest = Get-Content -Raw (Join-Path $script:TestUpdates 'last-result.json') | ConvertFrom-Json
    Assert-Update ($latest.Stage -eq 'RolledBackAfterLaunchFailure' -and $latest.RollbackSucceeded) '启动失败必须同步写入全局回滚结果。'

    $path = New-TestUpdateRequest 'LaunchRollbackFails'
    $result = Invoke-TestUpdate $path
    Assert-Update (-not $result.Success -and -not $result.RollbackSucceeded -and $result.Message -like '*就绪前退出*模拟任务恢复失败*' -and $script:LaunchCalls -eq 1) '启动故障后的回滚失败必须保留原始原因并阻止再次启动。'
    foreach ($resultPath in @((Join-Path (Split-Path -Parent $path) 'result.json'), (Join-Path $script:TestUpdates 'last-result.json'))) {
        $saved = Get-Content -Raw -LiteralPath $resultPath | ConvertFrom-Json
        Assert-Update ($saved.Stage -eq 'RollbackFailedAfterLaunchFailure' -and -not $saved.RollbackSucceeded) '二次回滚失败必须落盘。'
    }

    foreach ($mode in @('UnsafeStopScript', 'UnsafeStopParent')) {
        $path = New-TestUpdateRequest $mode
        $result = Invoke-TestUpdate $path
        Assert-Update (-not $result.Success -and $result.Message -like '*非管理员写入*' -and $script:InstallCalls -eq 0 -and $script:RestoreCalls -eq 0) '停止脚本或父目录权限宽松时不得修改任务或安装。'
        Assert-Update (-not (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $path) 'ready.json'))) '停止脚本未经保护链核验不得发送就绪信号。'
    }
    $path = New-TestUpdateRequest 'ChangedStopScript'
    $stopScript = Join-Path $script:TestInstall 'scripts\unregister-netguardian-task.ps1'
    $stopHash = (Get-FileHash -LiteralPath $stopScript -Algorithm SHA256).Hash
    [IO.File]::AppendAllText($stopScript, '# 已发生变化')
    Assert-UpdateThrows { & $script:StopBackgroundImplementation -Directory $script:TestInstall -StopScriptPath $stopScript -ExpectedSha256 $stopHash -ProgramFilesDirectory $script:TestProgramFiles -ScriptProtectionRoot $script:TestProgramFiles } '哈希'

    $path = New-TestUpdateRequest 'ChangedOwnershipScript'
    $stopScript = Join-Path $script:TestInstall 'scripts\unregister-netguardian-task.ps1'
    $stopHash = (Get-FileHash -LiteralPath $stopScript -Algorithm SHA256).Hash
    $ownershipScript = Join-Path $script:TestInstall 'scripts\guardian-task-ownership.ps1'
    $ownershipHash = (Get-FileHash -LiteralPath $ownershipScript -Algorithm SHA256).Hash
    [IO.File]::AppendAllText($ownershipScript, '# 已发生变化')
    Assert-UpdateThrows { & $script:StopBackgroundImplementation -Directory $script:TestInstall -StopScriptPath $stopScript -ExpectedSha256 $stopHash -ProgramFilesDirectory $script:TestProgramFiles -ScriptProtectionRoot $script:TestProgramFiles -OwnershipScriptPath $ownershipScript -ExpectedOwnershipSha256 $ownershipHash } '哈希'

    $path = New-TestUpdateRequest 'StopScriptReparse'
    $scriptsDirectory = Join-Path $script:TestInstall 'scripts'
    $stopTarget = Join-Path $fixture 'stop-script-target'
    New-Item -ItemType Directory -Path $stopTarget -Force | Out-Null
    Remove-Item -LiteralPath (Join-Path $scriptsDirectory 'unregister-netguardian-task.ps1') -Force
    Remove-Item -LiteralPath (Join-Path $scriptsDirectory 'guardian-task-ownership.ps1') -Force
    [IO.Directory]::Delete($scriptsDirectory)
    New-Item -ItemType Junction -Path $scriptsDirectory -Target $stopTarget | Out-Null
    try {
        $result = Invoke-TestUpdate $path
        Assert-Update (-not $result.Success -and $result.Message -like '*重解析*' -and $script:InstallCalls -eq 0) '停止脚本父目录重解析点必须阻止更新。'
    } finally { [IO.Directory]::Delete($scriptsDirectory) }

    $path = New-TestUpdateRequest 'ForeignTask'
    $script:TestTasks[0].Actions[0].Execute = 'C:\其他安装\NetGuardian.Guardian.exe'
    $result = Invoke-TestUpdate $path
    Assert-Update (-not $result.Success -and $script:InstallCalls -eq 0 -and $script:RestoreCalls -eq 0) '外来任务不得安装或恢复任务。'
    Assert-Update (-not (Test-Path -LiteralPath (Join-Path (Split-Path $path) 'ready.json'))) '外来任务不得发送准备完成信号。'

    $path = New-TestUpdateRequest 'StopTimeout'
    $result = Invoke-TestUpdate $path
    Assert-Update (-not $result.Success -and $script:InstallCalls -eq 0) '后台停止超时必须阻止安装。'
    Assert-Update ((Get-Content -Raw (Join-Path $script:TestInstall 'NetGuardian.dll')) -eq '1.0.1') '停止超时不应修改程序。'

    $path = New-TestUpdateRequest 'InstallerFails'
    $result = Invoke-TestUpdate $path
    Assert-Update (-not $result.Success -and $result.RollbackSucceeded) '安装失败应完成恢复。'
    Assert-Update (Test-Path -LiteralPath ((Get-Content -Raw -LiteralPath $path | ConvertFrom-Json).InstallerPath)) '安装失败时必须保留安装包以便重试。'
    Assert-Update ((Get-Content -Raw (Join-Path $script:TestInstall 'NetGuardian.dll')) -eq '1.0.1') '未恢复原程序文件。'
    Assert-Update (-not (Test-Path (Join-Path $script:TestInstall '新增.dll'))) '恢复未清理新增文件。'
    Assert-Update ($script:TestTasks.Count -eq 1 -and $script:TestTasks[0].Enabled -and $script:TestTasks[0].Running) '未恢复任务启用与运行状态。'
    Assert-Update ($script:LaunchCalls -eq 1) '恢复成功后没有重新打开原界面。'

    $path = New-TestUpdateRequest 'RollbackFails'
    $result = Invoke-TestUpdate $path
    Assert-Update (-not $result.Success -and -not $result.RollbackSucceeded -and $script:LaunchCalls -eq 0) '恢复失败不能启动半更新程序。'

    $reasons = @{
        ParentMissing = '未找到原界面进程'; EarlyExit = '原界面已在握手前退出'
        WrongPid = 'PID 不匹配'; NoPath = '无法读取原界面路径'; WrongPath = '原界面路径不匹配'
        NoStart = '无法读取原界面启动时间'; WrongStart = '启动时间不匹配'; NoHandle = '无法打开原界面进程句柄'
    }
    foreach ($mode in $reasons.Keys) {
        $path = New-TestUpdateRequest $mode
        $result = Invoke-TestUpdate $path
        $saved = Get-Content -Raw (Join-Path $script:TestUpdates 'last-result.json') | ConvertFrom-Json
        Assert-Update (-not $result.Success -and $saved.Stage -eq 'Preparing' -and $saved.Message.Contains($reasons[$mode])) ("$mode 必须记录具体原因：" + $saved.Message)
        Assert-Update ($script:InstallCalls -eq 0 -and $script:StopCalls -eq 0 -and -not (Test-Path (Join-Path (Split-Path $path) 'ready.json'))) '身份核验失败不能通知退出或修改系统。'
    }
    foreach ($mode in @('BadHash', 'BadVersion', 'BadIdentity', 'UnmanagedGuardian')) {
        $path = New-TestUpdateRequest $mode
        $request = Get-Content -Raw $path | ConvertFrom-Json
        if ($mode -eq 'BadHash') { $request.Sha256 = '0' * 64 }
        if ($mode -eq 'BadIdentity') { $request.ParentStartedAt = '2026-11-10T02:00:00Z' }
        if ($mode -eq 'UnmanagedGuardian') { $script:TestTasks = @() }
        [IO.File]::WriteAllText($path, ($request | ConvertTo-Json))
        $result = Invoke-TestUpdate $path
        Assert-Update (-not $result.Success -and $script:InstallCalls -eq 0 -and $script:RestoreCalls -eq 0) ("无效的 $mode 请求不得安装或修改任务。")
        Assert-Update (-not (Test-Path -LiteralPath (Join-Path (Split-Path $path) 'ready.json'))) ("无效的 $mode 请求不得通知界面退出。")
    }

    $foreign = [pscustomobject]@{ TaskName = 'NetGuardian-Watchdog'; Actions = @([pscustomobject]@{ Execute = (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'); Arguments = '-File "C:\外来目录\watch-netguardian.ps1"' }) }
    Assert-UpdateThrows { Assert-NetGuardianUpdateTaskOwnership @($foreign) $script:TestInstall } '外来'
    $ownedWatchdog = [pscustomobject]@{ TaskName = 'NetGuardian-Watchdog'; Actions = @([pscustomobject]@{ Execute = 'powershell.exe'; Arguments = ('-NoProfile -ExecutionPolicy Bypass -File "{0}" -TaskName "NetGuardian" -GuardianPath "{1}"' -f (Join-Path $script:TestInstall 'scripts\watch-netguardian.ps1'), (Join-Path $script:TestInstall 'guardian\NetGuardian.Guardian.exe')) }) }
    Assert-NetGuardianUpdateTaskOwnership @($ownedWatchdog) $script:TestInstall

    # ACL 对象仅在内存中构造，验证普通用户读取权限不会误判为写入权限。
    $script:FakeAcl = New-Object Security.AccessControl.DirectorySecurity
    $script:FakeAcl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    $readers = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
    $script:FakeAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($readers, 'ReadAndExecute', 'Allow'))
    function Get-Acl { param($LiteralPath) $script:FakeAcl }
    & $script:ProtectedDirectoryImplementation $script:TestUpdates
    $script:FakeAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($readers, 'Write', 'Allow'))
    Assert-UpdateThrows { & $script:ProtectedDirectoryImplementation $script:TestUpdates } '非管理员写入'
    foreach ($generic in @('GA', 'GW')) {
        $script:FakeAcl = New-Object Security.AccessControl.DirectorySecurity
        $script:FakeAcl.SetSecurityDescriptorSddlForm(('O:BAG:BAD:(A;;{0};;;AU)' -f $generic))
        Assert-UpdateThrows { & $script:ProtectedDirectoryImplementation $script:TestUpdates } '非管理员写入'
    }
    $script:FakeAcl = New-Object Security.AccessControl.DirectorySecurity
    $script:FakeAcl.SetSecurityDescriptorSddlForm('O:BAG:BAD:(A;CIIO;GA;;;CO)(A;;FRFX;;;BU)')
    & $script:ProtectedDirectoryImplementation $script:TestUpdates

    & {
        # 独立作用域替身验证：安全停止超时后保留仍运行的原守护，只补回监督任务。
        $script:DirectUnregisterCalls = 0; $script:DirectRegisterCalls = 0
        $script:DirectTasks = @([pscustomobject]@{ TaskName = 'NetGuardian'; State = 'Running'; Settings = [pscustomobject]@{ Enabled = $true }; Actions = @([pscustomobject]@{ Execute = (Join-Path $script:TestInstall 'guardian\NetGuardian.Guardian.exe') }); Xml = '<Task><Settings><Enabled>true</Enabled></Settings></Task>' })
        function Get-NetGuardianUpdateTasks { $script:DirectTasks }
        function Export-NetGuardianUpdateTask($Task) { $Task.Xml }
        function Unregister-ScheduledTask { param($TaskName, $TaskPath, $Confirm) $script:DirectUnregisterCalls++ }
        function Register-ScheduledTask { param($TaskName, $TaskPath, $Xml, [switch]$Force) $script:DirectRegisterCalls++ }
        function Enable-ScheduledTask { param($TaskName, $TaskPath) }
        function Disable-ScheduledTask { param($TaskName, $TaskPath) }
        function Start-ScheduledTask { param($TaskName, $TaskPath) throw '不应重复启动运行中的守护。' }
        $saved = @([pscustomobject]@{ TaskName = 'NetGuardian'; Xml = $script:DirectTasks[0].Xml; Enabled = $true; Running = $true }, [pscustomobject]@{ TaskName = 'NetGuardian-Watchdog'; Xml = '<Task />'; Enabled = $true; Running = $false })
        & $script:RestoreTasksImplementation $saved $script:TestInstall
        Assert-Update ($script:DirectUnregisterCalls -eq 0 -and $script:DirectRegisterCalls -eq 1) '必须保留运行中原守护并补回监督任务。'
    }

    Assert-UpdateThrows { Assert-NetGuardianUpdateChildPath $script:TestProgramFiles $script:TestProgramFiles } '子目录'
    Assert-UpdateThrows { Assert-NetGuardianUpdateChildPath ($script:TestProgramFiles + '-other\NetGuardian') $script:TestProgramFiles } '子目录'
    $path = New-TestUpdateRequest 'BadRequest'
    $request = Get-Content -Raw $path | ConvertFrom-Json
    $request.JobDirectory = Join-Path $fixture '外部目录'
    [IO.File]::WriteAllText($path, ($request | ConvertTo-Json))
    Assert-UpdateThrows { Invoke-TestUpdate $path } 'jobs'
    $link = Join-Path $script:TestProgramFiles '重解析目录'
    New-Item -ItemType Junction -Path $link -Target $script:TestInstall | Out-Null
    Assert-UpdateThrows { Assert-NetGuardianUpdateSafePath $link } '重解析'
    # Windows PowerShell 5.1 的 Remove-Item 对目录联接有已知异常；仅删除联接本身。
    [IO.Directory]::Delete($link)

    foreach ($case in @(
        @{ Mode = 'ParentPathUnavailable'; Lookups = 3; Description = '原进程退出时路径暂不可读' },
        @{ Mode = 'ParentHasExited'; Lookups = 2; Description = '进程已退出但路径和启动时间不可读' },
        @{ Mode = 'ParentPidReused'; Lookups = 2; Description = '原进程退出后 PID 被复用' }
    )) {
        $path = New-TestUpdateRequest $case.Mode
        $result = Invoke-TestUpdate $path
        Assert-Update ($result.Success -and $result.Stage -eq 'Completed' -and $script:InstallCalls -eq 1 -and $script:LaunchCalls -eq 1) ("$($case.Description)时应完成更新：" + ($result | ConvertTo-Json -Compress))
        Assert-Update ($script:ParentLookups -eq $case.Lookups) "$($case.Description)时退出判定的轮询次数有误。"
    }

    $path = New-TestUpdateRequest 'CancelWhileWaitingAfterExit'
    $result = Invoke-TestUpdate $path
    Assert-Update (-not $result.Success -and $result.Stage -eq 'WaitingForExit' -and $result.Message -like '*取消*已重新打开原界面*') '等待期间取消且原进程已退出时，必须以 --show-window 打开原界面。'
    Assert-Update ($script:InstallCalls -eq 0 -and $script:StopCalls -eq 0 -and $script:RestoreCalls -eq 0 -and $script:LaunchCalls -eq 1) '等待期间取消应仅重开已退出的旧界面。'

    $path = New-TestUpdateRequest 'RealParentHandle'
    $startInfo = [Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = (Get-Command powershell.exe -CommandType Application).Source
    $startInfo.Arguments = '-NoProfile -NonInteractive -Command "[void][Console]::ReadLine(); Start-Sleep -Milliseconds 300"'
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardInput = $true
    $startInfo.CreateNoWindow = $true
    $script:RealParent = $null
    $script:RealParentChild = [Diagnostics.Process]::Start($startInfo)
    try {
        $script:RealParent = & $script:GetParentImplementation $script:RealParentChild.Id
        Assert-Update ($script:RealParent.Handle -is [Diagnostics.Process] -and -not $script:RealParent.HasExited) '应为仍在运行的子进程保留真实句柄。'
        $safeHandle = $script:RealParent.Handle.SafeHandle
        Assert-Update (-not $safeHandle.IsClosed -and -not $safeHandle.IsInvalid) '准备阶段必须持有有效的 Windows 进程句柄。'
        $result = Invoke-TestUpdate $path
        Assert-Update ($result.Success -and $script:RealParentChild.HasExited -and $script:InstallCalls -eq 1) ("应使用真实句柄等待原进程退出后安装：" + ($result | ConvertTo-Json -Compress))
        Assert-Update $safeHandle.IsClosed '更新事务结束后必须释放真实进程句柄。'
    } finally {
        if ($null -ne $script:RealParent.Handle) { $script:RealParent.Handle.Dispose() }
        if (-not $script:RealParentChild.HasExited) { $script:RealParentChild.Kill() }
        $script:RealParentChild.Dispose()
    }
    & {
        # 独立验证真实的 Wait-NetGuardianUpdateGuardian：瞬态文件锁/损坏后恢复可通过，重解析点立即失败，超时拒绝。
        $guardianDir = Join-Path $fixture 'WaitGuardianInstall'
        $guardianData = Join-Path $fixture 'WaitGuardianData'
        New-Item -ItemType Directory -Path (Join-Path $guardianDir 'guardian'), $guardianData -Force | Out-Null
        $guardianExe = Join-Path $guardianDir 'guardian\NetGuardian.Guardian.exe'
        $statusFile = Join-Path $guardianData 'guardian-status.json'
        $startedAt = [DateTimeOffset]::UtcNow.AddSeconds(-5)
        $script:DirectGuardianProcess = [pscustomobject]@{ Id = 4321; Path = $guardianExe; StartTime = $startedAt.LocalDateTime }
        function Get-NetGuardianUpdateProcesses([string]$Directory) { @($script:DirectGuardianProcess) }

        # 1) 瞬态损坏随后写入新鲜心跳（含轻微负偏移）：应重试通过，不触发回滚。
        [IO.File]::WriteAllText($statusFile, '{half-written')
        $writer = [PowerShell]::Create()
        [void]$writer.AddScript({
            param($target, $started)
            Start-Sleep -Milliseconds 180
            $payload = @{ ProcessId = 4321; ProcessStartedAt = $started; HeartbeatAt = [DateTimeOffset]::UtcNow.AddSeconds(2).ToString('o'); State = 'Healthy' } | ConvertTo-Json -Compress
            [IO.File]::WriteAllText($target, $payload)
        }).AddArgument($statusFile).AddArgument($startedAt.ToString('o'))
        $asyncWrite = $writer.BeginInvoke()
        try {
            & $script:WaitGuardianImplementation $guardianDir $guardianData 5 50
        }
        finally {
            try { $writer.EndInvoke($asyncWrite) } catch { }
            $writer.Dispose()
        }

        # 2) 心跳持续过期/进程不匹配：超时报错。
        $stalePayload = @{ ProcessId = 9999; ProcessStartedAt = $startedAt.ToString('o'); HeartbeatAt = [DateTimeOffset]::UtcNow.ToString('o'); State = 'Healthy' } | ConvertTo-Json -Compress
        [IO.File]::WriteAllText($statusFile, $stalePayload)
        Assert-UpdateThrows { & $script:WaitGuardianImplementation $guardianDir $guardianData 1 50 } '新鲜心跳'

        # 3) 数据目录为重解析点时必须立即失败，绝不吞掉安全校验异常。
        $junctionData = Join-Path $fixture 'WaitGuardianJunction'
        New-Item -ItemType Junction -Path $junctionData -Target $guardianData | Out-Null
        try {
            Assert-UpdateThrows { & $script:WaitGuardianImplementation $guardianDir $junctionData 5 50 } '重解析'
        }
        finally {
            [IO.Directory]::Delete($junctionData)
        }
    }

    Write-Output '进程退出与重启、文件锁退避、安装核验、启动失败回滚及回滚失败阻断等更新事务检查全部通过。'
}
finally {
    $resolved = [IO.Path]::GetFullPath($fixture)
    $allowed = [IO.Path]::GetFullPath((Join-Path $root '.dotnet-home')) + '\'
    if (-not $resolved.StartsWith($allowed, [StringComparison]::OrdinalIgnoreCase)) { throw '测试清理目录越界。' }
    if (Test-Path -LiteralPath $resolved) { Remove-Item -LiteralPath $resolved -Recurse -Force }
}
