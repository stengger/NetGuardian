$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $root 'scripts\installer-maintenance.ps1')
. (Join-Path $root 'scripts\package-support.ps1')
$registerScriptText = Get-Content -LiteralPath (Join-Path $root 'scripts\register-netguardian-task.ps1') -Raw
if ($registerScriptText -notmatch "'update-netguardian\.ps1'" -or $registerScriptText -notmatch "'guardian-task-ownership\.ps1'") { throw '后台注册脚本必须复制应用内更新脚本与任务归属校验脚本。' }

function Assert-Throws([scriptblock]$Action, [string]$Expected) {
    try { & $Action } catch {
        if ($_.Exception.Message -notlike "*$Expected*") { throw }
        return
    }
    throw "预期拒绝操作：$Expected"
}

$installerScript = Get-Content -LiteralPath (Join-Path $root 'installer\NetGuardian.iss') -Raw -Encoding UTF8
$runSection = [regex]::Match($installerScript, '(?ims)^[ \t]*\[Run\][ \t]*\r?\n(.*?)(?=^[ \t]*\[|\z)')
$launchEntries = @($runSection.Groups[1].Value -split '\r?\n' | Where-Object {
    $_ -notmatch '^\s*;' -and $_ -match '(?:^|;)\s*Filename\s*:\s*"\{app\}\\NetGuardian\.exe"\s*(?:;|$)'
})
if ($launchEntries.Count -ne 1) { throw '安装脚本的 [Run] 段应包含一条 NetGuardian.exe 启动项。' }

$launchFields = @{}
foreach ($field in $launchEntries[0] -split ';') {
    $name, $value = $field.Trim() -split '\s*:\s*', 2
    $launchFields[$name] = $value
}
$expectedLaunchFields = @{
    Parameters = '"--show-window"'
    WorkingDir = '"{app}"'
    Description = '"{cm:LaunchProgram,NetGuardian}"'
}
foreach ($name in $expectedLaunchFields.Keys) {
    if ($launchFields[$name] -cne $expectedLaunchFields[$name]) {
        throw "安装脚本的启动项字段 $name 应为 $($expectedLaunchFields[$name])。"
    }
}
$launchFlags = $launchFields['Flags'] -split '\s+'
# postinstall 默认使用提权前的身份，直接启动要求管理员权限的主程序会触发错误 740。
if ($installerScript -notmatch '(?im)^[ \t]*PrivilegesRequired[ \t]*=[ \t]*admin[ \t]*\r?$') {
    throw '安装程序必须请求管理员权限。'
}
if ($launchFlags -notcontains 'runascurrentuser' -or $launchFlags -contains 'runasoriginaluser') {
    throw '安装完成页必须沿用安装器的管理员身份启动 NetGuardian，避免错误 740。'
}
foreach ($flag in 'nowait', 'postinstall', 'skipifsilent') {
    if ($launchFlags -notcontains $flag) { throw "安装脚本的启动项缺少 $flag 标志。" }
}
if ($launchFlags -contains 'unchecked') { throw '安装完成页的运行选项应默认勾选。' }
if ($installerScript -notmatch "ExtractTemporaryFile\('guardian-task-ownership\.ps1'\)") {
    throw '安装前检查必须同步提取 guardian-task-ownership.ps1。'
}

$fixture = Join-Path $root ('.dotnet-home\installer-test-' + [guid]::NewGuid().ToString('N'))
$install = Join-Path $fixture '中文 安装目录'
$global:InstallerTestProcesses = @()
$global:InstallerTestTasks = @()
$global:InstallerUnregisterCalls = 0
$global:InstallerRemovedLogonTasks = @()
function Get-Process { [CmdletBinding()]param($Name) $global:InstallerTestProcesses }
function Get-ScheduledTask { [CmdletBinding()]param() $global:InstallerTestTasks }
function Unregister-ScheduledTask {
    [CmdletBinding(SupportsShouldProcess)]param($TaskName, $TaskPath)
    $global:InstallerRemovedLogonTasks += $TaskName
}
try {
    Assert-NetGuardianMachineInstallPath -InstallDirectory 'C:\Program Files\NetGuardian' -ProgramFilesDirectory 'C:\Program Files'
    Assert-Throws { Assert-NetGuardianMachineInstallPath -InstallDirectory 'C:\Users\Public\NetGuardian' -ProgramFilesDirectory 'C:\Program Files' } 'Program Files'
    Assert-Throws { Assert-NetGuardianMachineInstallPath -InstallDirectory 'C:\Program Files-other\NetGuardian' -ProgramFilesDirectory 'C:\Program Files' } 'Program Files'
    New-Item -ItemType Directory -Path (Join-Path $install 'scripts') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $install 'scripts\unregister-netguardian-task.ps1') -Value '$global:InstallerUnregisterCalls++; $global:InstallerTestTasks=@(); $global:InstallerTestProcesses=@()'
    Assert-NetGuardianInstallReady -InstallDirectory $install
    $global:InstallerTestProcesses = @([pscustomobject]@{ Path = (Join-Path $install 'NetGuardian.exe') })
    Assert-Throws { Assert-NetGuardianInstallReady -InstallDirectory $install } '退出'
    $global:InstallerTestProcesses = @()
    $global:InstallerTestTasks = @([pscustomobject]@{
        TaskName = 'NetGuardian'; TaskPath = '\'; State = 'Running'
        Actions = @([pscustomobject]@{ Execute = (Join-Path $install 'guardian\NetGuardian.Guardian.exe'); Arguments = '' })
    })
    Assert-Throws { Assert-NetGuardianInstallReady -InstallDirectory $install } '停止后台'
    $global:InstallerTestTasks[0].State = 'Ready'
    Assert-Throws { Assert-NetGuardianInstallReady -InstallDirectory $install } '停止后台'
    $global:InstallerTestTasks[0].Actions[0].Execute = 'C:\其他目录\guardian\NetGuardian.Guardian.exe'
    Assert-Throws { Invoke-NetGuardianUninstallPreparation -InstallDirectory $install } '其他目录'
    if ($global:InstallerUnregisterCalls -ne 0) { throw '不能删除其他安装目录的后台任务。' }
    # 多动作主任务或参数不精确的监督任务同样不得通过归属校验。
    $global:InstallerTestTasks = @([pscustomobject]@{
        TaskName = 'NetGuardian'; TaskPath = '\'; State = 'Ready'
        Actions = @(
            [pscustomobject]@{ Execute = (Join-Path $install 'guardian\NetGuardian.Guardian.exe'); Arguments = '' },
            [pscustomobject]@{ Execute = 'C:\Windows\System32\cmd.exe'; Arguments = '/c whoami' }
        )
    })
    Assert-Throws { Invoke-NetGuardianUninstallPreparation -InstallDirectory $install } '其他目录'
    $global:InstallerTestTasks = @([pscustomobject]@{
        TaskName = 'NetGuardian-Watchdog'; TaskPath = '\'; State = 'Ready'
        Actions = @([pscustomobject]@{ Execute = 'powershell.exe'; Arguments = ('-File "{0}" -Extra bad' -f (Join-Path $install 'scripts\watch-netguardian.ps1')) })
    })
    Assert-Throws { Invoke-NetGuardianUninstallPreparation -InstallDirectory $install } '其他目录'
    if ($global:InstallerUnregisterCalls -ne 0) { throw '严苛归属校验失败时不得调用卸载脚本。' }
    $global:InstallerTestTasks = @([pscustomobject]@{
        TaskName = 'NetGuardian'; TaskPath = '\'; State = 'Ready'
        Actions = @([pscustomobject]@{ Execute = (Join-Path $install 'guardian\NetGuardian.Guardian.exe'); Arguments = '' })
    })
    $global:InstallerTestTasks += @(
        [pscustomobject]@{ TaskName = 'NetGuardian-Logon-current'; TaskPath = '\'; Actions = @([pscustomobject]@{ Execute = (Join-Path $install 'NetGuardian.exe') }) },
        [pscustomobject]@{ TaskName = 'NetGuardian-Logon-other'; TaskPath = '\'; Actions = @([pscustomobject]@{ Execute = 'C:\其他目录\NetGuardian.exe' }) }
    )
    Invoke-NetGuardianUninstallPreparation -InstallDirectory $install
    if ($global:InstallerUnregisterCalls -ne 1) { throw '卸载没有调用安全停止入口。' }
    if ($global:InstallerRemovedLogonTasks.Count -ne 1 -or $global:InstallerRemovedLogonTasks[0] -ne 'NetGuardian-Logon-current') {
        throw '卸载应只移除指向当前安装目录的登录任务。'
    }
    Set-Content -LiteralPath (Join-Path $install 'scripts\unregister-netguardian-task.ps1') -Value 'throw "后台未能安全停止"'
    Assert-Throws { Invoke-NetGuardianUninstallPreparation -InstallDirectory $install } '后台未能安全停止'

    Copy-NetGuardianPackageSupport -SourceRoot $root -OutputDirectory $install
    foreach ($relative in @('README.md', 'Start-NetGuardian.vbs', 'scripts\guardian-task-ownership.ps1', 'scripts\start-netguardian.ps1', 'scripts\watch-netguardian.ps1',
        'scripts\register-netguardian-task.ps1', 'scripts\unregister-netguardian-task.ps1', 'scripts\installer-maintenance.ps1', 'scripts\update-netguardian.ps1')) {
        if (-not (Test-Path -LiteralPath (Join-Path $install $relative))) { throw "缺少发布入口：$relative" }
    }
    foreach ($script in Get-ChildItem (Join-Path $install 'scripts') -Filter '*.ps1') {
        $bytes = [IO.File]::ReadAllBytes($script.FullName)
        if ($bytes[0] -ne 239 -or $bytes[1] -ne 187 -or $bytes[2] -ne 191) { throw "脚本缺少 UTF-8 BOM：$($script.Name)" }
        $errors = $null; $tokens = $null
        [void][System.Management.Automation.Language.Parser]::ParseFile($script.FullName, [ref]$tokens, [ref]$errors)
        if ($errors.Count) { throw ($errors | Out-String) }
    }
    Write-Output '安装运行状态、任务归属、卸载失败阻断、中文路径与发布支持文件检查全部通过；系统调用均为替身。'
}
finally {
    Remove-Variable InstallerTestProcesses, InstallerTestTasks, InstallerUnregisterCalls, InstallerRemovedLogonTasks -Scope Global -ErrorAction SilentlyContinue
    $resolvedFixture = [IO.Path]::GetFullPath($fixture)
    $allowedRoot = [IO.Path]::GetFullPath((Join-Path $root '.dotnet-home')) + [IO.Path]::DirectorySeparatorChar
    if (-not $resolvedFixture.StartsWith($allowedRoot, [StringComparison]::OrdinalIgnoreCase)) { throw '测试清理目录越界。' }
    if (Test-Path -LiteralPath $resolvedFixture) { Remove-Item -LiteralPath $resolvedFixture -Recurse -Force }
}
