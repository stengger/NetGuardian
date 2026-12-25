param([string]$RequestFile)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'guardian-task-ownership.ps1')

function Assert-NetGuardianUpdateChildPath([string]$Path, [string]$Root) {
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $prefix = [IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'
    if (-not [IO.Path]::IsPathRooted($Path) -or -not $full.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -or $Path.IndexOf(':', 2) -ge 0) {
        throw '路径必须是受保护根目录的真实子目录。'
    }
    return $full
}

function Assert-NetGuardianUpdateSafePath([string]$Path) {
    $current = [IO.Path]::GetFullPath($Path)
    while ($current) {
        if (Test-Path -LiteralPath $current) {
            if ((Get-Item -LiteralPath $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "拒绝重解析点路径：$current" }
        }
        $current = Split-Path -Parent $current
    }
}

function Assert-NetGuardianUpdateProtectedDirectory([string]$Path) {
    # 仅 SYSTEM、管理员及 TrustedInstaller 可以写入提升权限读取的请求和脚本。
    $allowed = @('S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    $acl = Get-Acl -LiteralPath $Path
    $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    if ($owner -notin $allowed) { throw "更新目录所有者不受信任：$Path" }
    $write = [int][Security.AccessControl.FileSystemRights]::Write -bor [int][Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor [int][Security.AccessControl.FileSystemRights]::Delete -bor [int][Security.AccessControl.FileSystemRights]::ChangePermissions -bor [int][Security.AccessControl.FileSystemRights]::TakeOwnership -bor 0x10000000 -bor 0x40000000
    foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        # 仅继承规则不作用于当前对象；每个实际读取的子对象另行核验。
        if ($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) { continue }
        if ($rule.AccessControlType -eq 'Allow' -and ([int]$rule.FileSystemRights -band $write) -and $rule.IdentityReference.Value -notin $allowed) { throw "更新目录允许非管理员写入：$Path" }
    }
}

function Assert-NetGuardianUpdateProtectionChain([string]$Path, [string]$Root) {
    $current = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $protectedRoot = [IO.Path]::GetFullPath($Root).TrimEnd('\')
    if ($current -ine $protectedRoot) { $null = Assert-NetGuardianUpdateChildPath $current $protectedRoot }
    Assert-NetGuardianUpdateSafePath $current
    while ($true) {
        Assert-NetGuardianUpdateProtectedDirectory $current
        if ($current -ieq $protectedRoot) { break }
        $current = Split-Path -Parent $current
    }
}

function Write-NetGuardianUpdateJson([string]$Path, $Value) {
    Assert-NetGuardianUpdateSafePath $Path
    $temporary = $Path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    [IO.File]::WriteAllText($temporary, ($Value | ConvertTo-Json -Depth 12), [Text.UTF8Encoding]::new($true))
    Move-Item -LiteralPath $temporary -Destination $Path -Force
}

function ConvertTo-NetGuardianUpdateVersion([string]$Version) { (($Version -split '\+')[0]).Trim() }
function Get-NetGuardianUpdateVersion([string]$Path) { ConvertTo-NetGuardianUpdateVersion ([Diagnostics.FileVersionInfo]::GetVersionInfo($Path).ProductVersion) }
function Get-NetGuardianUpdateParent([int]$ProcessId) {
    $process = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
    if ($null -eq $process) { return }
    $parent = [pscustomobject]@{ Id = $process.Id; Path = $null; StartedAt = $null; HasExited = $false; Handle = $null; HandleUnavailable = $true }
    try {
        # 先打开并保留内核句柄，再读取用于核验身份的进程信息。
        try {
            $handle = $process.SafeHandle
            if ($null -eq $handle -or $handle.IsClosed -or $handle.IsInvalid) { throw '进程句柄无效。' }
        } catch {
            try { $parent.HasExited = $process.HasExited } catch { }
            return $parent
        }
        try { $parent.Path = $process.Path } catch { }
        try { $parent.StartedAt = $process.StartTime.ToUniversalTime() } catch { }
        try { $parent.HasExited = $process.HasExited } catch { return $parent }
        $parent.Handle = $process
        $parent.HandleUnavailable = $false
        return $parent
    } finally {
        if ($null -eq $parent.Handle) { $process.Dispose() }
    }
}
function Get-NetGuardianUpdateParentIssue($Request, $Process, [switch]$AllowMissingIdentity) {
    if ($null -eq $Process) { return '未找到原界面进程。' }
    if ($Process.HasExited) { return '原界面已在握手前退出。' }
    if ($Process.Id -ne $Request.ParentProcessId) { return '原界面 PID 不匹配。' }
    if (-not $AllowMissingIdentity) {
        if ($Process.HandleUnavailable) { return '无法打开原界面进程句柄。' }
        if (-not $Process.Path) { return '无法读取原界面路径。' }
        if ($null -eq $Process.StartedAt) { return '无法读取原界面启动时间。' }
    }
    if ($Process.Path -and $Process.Path -ine (Join-Path $Request.InstallDirectory 'NetGuardian.exe')) { return '原界面路径不匹配。' }
    # Windows PowerShell JSON 日期可能截断亚毫秒。
    if ($null -ne $Process.StartedAt -and [Math]::Abs((([datetime]$Process.StartedAt).ToUniversalTime() - ([datetime]$Request.ParentStartedAt).ToUniversalTime()).TotalMilliseconds) -ge 1) { return '原界面启动时间不匹配（相差至少 1 毫秒）。' }
}
function Assert-NetGuardianUpdateParent($Request, $Process) {
    $issue = Get-NetGuardianUpdateParentIssue $Request $Process
    if ($issue) { throw $issue }
}
function Test-NetGuardianUpdateParentExited($Request, $ParentProcess) {
    if ($ParentProcess.Handle -is [Diagnostics.Process]) {
        try { return $ParentProcess.Handle.HasExited } catch { }
    }
    $process = Get-NetGuardianUpdateParent $Request.ParentProcessId
    try {
        # 路径暂不可读时，仅凭已知字段的明确不匹配来识别 PID 复用。
        return [bool](Get-NetGuardianUpdateParentIssue $Request $process -AllowMissingIdentity)
    } finally {
        if ($process.Handle -is [IDisposable]) { $process.Handle.Dispose() }
    }
}
function Wait-NetGuardianUpdateParent($Request, $ParentProcess) {
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        Assert-NetGuardianUpdateNotCancelled $Request
        if ($elapsed.Elapsed.TotalSeconds -ge 120) { throw '等待原界面正常退出超时，未强制终止。' }
        if ($ParentProcess.Handle -is [Diagnostics.Process]) {
            if ($ParentProcess.Handle.WaitForExit(250)) { return }
        } else {
            if (Test-NetGuardianUpdateParentExited $Request $ParentProcess) { return }
            Start-Sleep -Milliseconds 250
        }
    }
}
function Assert-NetGuardianUpdateNotCancelled($Request) {
    $marker = Join-Path $Request.JobDirectory 'cancel.request'
    Assert-NetGuardianUpdateSafePath $marker
    if (Test-Path -LiteralPath $marker) { throw '更新请求已取消，未开始安装。' }
}
function Get-NetGuardianUpdateProcesses([string]$Directory) {
    @(Get-Process -Name NetGuardian, NetGuardian.Guardian -ErrorAction SilentlyContinue | Where-Object {
        if (-not $_.Path) { throw '无法核对界面或后台进程路径。' }
        $_.Path -ieq (Join-Path $Directory 'NetGuardian.exe') -or $_.Path -ieq (Join-Path $Directory 'guardian\NetGuardian.Guardian.exe')
    })
}
function Get-NetGuardianUpdateTasks {
    @(Get-ScheduledTask -ErrorAction Stop | Where-Object { $_.TaskPath -eq '\' -and $_.TaskName -in @('NetGuardian', 'NetGuardian-Watchdog') })
}
function Assert-NetGuardianUpdateTaskOwnership($Tasks, [string]$Directory) {
    Assert-NetGuardianTaskOwnership -Tasks $Tasks -InstallDirectory $Directory -ErrorMessage '已有外来或无法确认归属的 NetGuardian 同名任务，已拒绝更新。'
}
function Export-NetGuardianUpdateTask($Task) { Export-ScheduledTask -TaskName $Task.TaskName -TaskPath '\' }
function Get-NetGuardianUpdateTaskDefinition([string]$Xml) {
    $document = New-Object Xml.XmlDocument
    $document.PreserveWhitespace = $false
    $document.LoadXml($Xml)
    # 调度服务可以重写注册日期和 URI；其余任务主体、动作、触发器与设置必须一致。
    foreach ($node in @($document.SelectNodes("/*[local-name()='Task']/*[local-name()='RegistrationInfo']/*[local-name()='Date' or local-name()='URI']"))) { $null = $node.ParentNode.RemoveChild($node) }
    return $document.OuterXml
}
function Restore-NetGuardianUpdateTasks($Tasks, [string]$Directory) {
    $current = @(Get-NetGuardianUpdateTasks)
    Assert-NetGuardianUpdateTaskOwnership $current $Directory
    $kept = @()
    foreach ($task in $current) {
        $saved = @($Tasks | Where-Object { $_.TaskName -eq $task.TaskName })
        if ($saved.Count -eq 1 -and [bool]$task.Settings.Enabled -eq $saved[0].Enabled -and (Get-NetGuardianUpdateTaskDefinition (Export-NetGuardianUpdateTask $task)) -eq (Get-NetGuardianUpdateTaskDefinition $saved[0].Xml)) {
            if ($task.State -eq 'Running' -and -not $saved[0].Running) { throw '原本停止的任务已在运行，无法保证恢复状态。' }
            $kept += $task.TaskName
            continue
        }
        if ($task.State -eq 'Running') { throw '任务仍在运行，拒绝覆盖任务定义。' }
        Unregister-ScheduledTask -TaskName $task.TaskName -TaskPath '\' -Confirm:$false | Out-Null
    }
    foreach ($task in @($Tasks)) {
        if ($task.TaskName -notin $kept) {
            Register-ScheduledTask -TaskName $task.TaskName -TaskPath '\' -Xml $task.Xml -Force | Out-Null
            if ($task.Enabled) { Enable-ScheduledTask -TaskName $task.TaskName -TaskPath '\' | Out-Null }
            else { Disable-ScheduledTask -TaskName $task.TaskName -TaskPath '\' | Out-Null }
        }
        $wasRunning = @($current | Where-Object { $_.TaskName -eq $task.TaskName -and $_.State -eq 'Running' }).Count -gt 0
        if ($task.Running -and -not $wasRunning) { Start-ScheduledTask -TaskName $task.TaskName -TaskPath '\' }
    }
}
function Test-NetGuardianUpdateTasks($Tasks) {
    $deadline = [datetime]::UtcNow.AddSeconds(10)
    do {
        $current = @(Get-NetGuardianUpdateTasks)
        $valid = $current.Count -eq @($Tasks).Count
        foreach ($saved in @($Tasks)) {
            $task = @($current | Where-Object { $_.TaskName -eq $saved.TaskName })
            if ($task.Count -ne 1 -or [bool]$task[0].Settings.Enabled -ne $saved.Enabled -or ($task[0].State -eq 'Running') -ne $saved.Running) { $valid = $false; continue }
            if ((Get-NetGuardianUpdateTaskDefinition (Export-NetGuardianUpdateTask $task[0])) -ne (Get-NetGuardianUpdateTaskDefinition $saved.Xml)) { $valid = $false }
        }
        if ($valid) { return $true }
        Start-Sleep -Milliseconds 250
    } while ([datetime]::UtcNow -lt $deadline)
    return $false
}
function Wait-NetGuardianUpdateGuardian([string]$Directory, [string]$DataDirectory, [int]$TimeoutSeconds = 45, [int]$PollMilliseconds = 250) {
    $path = Join-Path $DataDirectory 'guardian-status.json'
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    do {
        $guardian = @(Get-NetGuardianUpdateProcesses $Directory | Where-Object { $_.Path -ieq (Join-Path $Directory 'guardian\NetGuardian.Guardian.exe') })
        if ($guardian.Count -eq 1 -and (Test-Path -LiteralPath $path -PathType Leaf)) {
            # 路径与重解析点安全检查必须立即失败，不纳入瞬态读取重试。
            Assert-NetGuardianUpdateSafePath $path
            $status = $null
            try {
                $stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
                try {
                    $reader = New-Object IO.StreamReader($stream, [Text.Encoding]::UTF8)
                    try { $raw = $reader.ReadToEnd() } finally { $reader.Dispose() }
                } finally { $stream.Dispose() }
                if (-not [string]::IsNullOrWhiteSpace($raw)) {
                    $status = $raw | ConvertFrom-Json
                }
            } catch {
                # 守护进程原子替换状态文件时的瞬态读取冲突或半成品内容继续下一轮重试。
                $status = $null
            }
            if ($null -ne $status -and $status.State -ne 'Stopped' -and $status.ProcessId -eq $guardian[0].Id -and $null -ne $status.ProcessStartedAt -and $null -ne $status.HeartbeatAt) {
                try {
                    $age = [DateTimeOffset]::UtcNow - [DateTimeOffset]$status.HeartbeatAt
                    $startSkew = [Math]::Abs(($guardian[0].StartTime.ToUniversalTime() - ([DateTimeOffset]$status.ProcessStartedAt).UtcDateTime).TotalSeconds)
                    if ($startSkew -le 15 -and $age.TotalSeconds -ge -5 -and $age.TotalSeconds -lt 30) { return }
                } catch { }
            }
        }
        Start-Sleep -Milliseconds $PollMilliseconds
    } while ($elapsed.Elapsed.TotalSeconds -lt $TimeoutSeconds)
    throw '后台任务已恢复，但未收到当前守护进程的新鲜心跳。'
}
function Get-NetGuardianUpdateFreeBytes([string]$Path) {
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot([IO.Path]::GetFullPath($Path)))
    $drive.AvailableFreeSpace
}
function Get-NetGuardianUpdateFiles([string]$Directory, [switch]$IncludeDirectories) {
    Assert-NetGuardianUpdateSafePath $Directory
    foreach ($item in Get-ChildItem -LiteralPath $Directory -Force) {
        Assert-NetGuardianUpdateSafePath $item.FullName
        if ($item.PSIsContainer) {
            if ($item.Name -notin @('logs', 'config', 'configuration')) {
                Get-NetGuardianUpdateFiles $item.FullName -IncludeDirectories:$IncludeDirectories
                if ($IncludeDirectories) { $item }
            } else {
                # 这些目录内只备份、恢复安装临时文件，不触碰实际配置和日志。
                Get-NetGuardianSetupTemporaryFiles $item.FullName
            }
        } elseif ($item.Name -notin @('settings.json', 'config.json', 'stop.request')) { $item }
    }
}
function Backup-NetGuardianUpdateFiles([string]$Directory, [string]$BackupDirectory, $Files) {
    New-Item -ItemType Directory -Path $BackupDirectory -Force | Out-Null
    $manifest = @()
    foreach ($file in $Files) {
        Assert-NetGuardianUpdateSafePath $file.FullName
        $relative = $file.FullName.Substring($Directory.TrimEnd('\').Length + 1)
        $target = Join-Path $BackupDirectory $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $target
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $hash) { throw "备份哈希不一致：$relative" }
        $manifest += [pscustomobject]@{ Path = $relative; Sha256 = $hash; Length = $file.Length }
    }
    return $manifest
}
function Assert-NetGuardianUpdateFilesWritable($Files, [int]$TimeoutMilliseconds = 5000, [int]$IntervalMilliseconds = 250) {
    $retry = [Diagnostics.Stopwatch]::new()
    foreach ($file in $Files) {
        Assert-NetGuardianUpdateSafePath $file.FullName
        while ($true) {
            try {
                # 独占探测共享冲突，不截断或修改现有内容。
                $handle = [IO.File]::Open($file.FullName, 'Open', 'ReadWrite', 'None')
                $handle.Dispose()
                break
            } catch {
                $win32Code = $_.Exception.GetBaseException().HResult -band 0xffff
                if ($win32Code -notin @(32, 33, 1224)) { throw "无法独占打开安装文件：$($file.FullName)。$($_.Exception.Message)" }
                $retry.Start()
                $remaining = $TimeoutMilliseconds - $retry.ElapsedMilliseconds
                if ($remaining -le 0) { throw "在 $TimeoutMilliseconds 毫秒重试时限内无法独占安装文件：$($file.FullName)。请关闭占用程序后重试。$($_.Exception.Message)" }
                Start-Sleep -Milliseconds ([Math]::Min($IntervalMilliseconds, $remaining))
            }
        }
    }
}
function Restore-NetGuardianUpdateFiles([string]$Directory, [string]$BackupDirectory, $Manifest, [string[]]$OriginalDirectories) {
    # 删除范围仅为已核对安装目录内的新增程序文件，配置与日志不参与事务。
    foreach ($file in @(Get-NetGuardianUpdateFiles $Directory)) {
        $relative = $file.FullName.Substring($Directory.TrimEnd('\').Length + 1)
        if (-not @($Manifest | Where-Object { $_.Path -ieq $relative }).Count) {
            $null = Assert-NetGuardianUpdateChildPath $file.FullName $Directory
            Assert-NetGuardianUpdateSafePath $file.FullName
            Remove-Item -LiteralPath $file.FullName -Force
        }
    }
    if ($PSBoundParameters.ContainsKey('OriginalDirectories')) {
        # 遍历先返回子目录，逐层清理本次安装新增并已清空的目录。
        foreach ($item in @(Get-NetGuardianUpdateFiles $Directory -IncludeDirectories | Where-Object PSIsContainer)) {
            if ($item.FullName -notin $OriginalDirectories -and -not (Get-ChildItem -LiteralPath $item.FullName -Force | Select-Object -First 1)) {
                [IO.Directory]::Delete($item.FullName)
            }
        }
        foreach ($path in $OriginalDirectories) {
            Assert-NetGuardianUpdateSafePath $path
            [IO.Directory]::CreateDirectory($path) | Out-Null
        }
    }
    foreach ($entry in @($Manifest)) {
        $source = Assert-NetGuardianUpdateChildPath (Join-Path $BackupDirectory $entry.Path) $BackupDirectory
        $target = Assert-NetGuardianUpdateChildPath (Join-Path $Directory $entry.Path) $Directory
        Assert-NetGuardianUpdateSafePath $source; Assert-NetGuardianUpdateSafePath $target
        if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $entry.Sha256) { throw '恢复备份已被修改。' }
        if ((Test-Path -LiteralPath $target -PathType Leaf) -and (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -eq $entry.Sha256) { continue }
        New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
        Copy-Item -LiteralPath $source -Destination $target -Force
        if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $entry.Sha256) { throw "恢复后哈希不一致：$($entry.Path)" }
    }
}

function Export-NetGuardianUpdateUninstall([string]$Destination) {
    $snapshots = @()
    foreach ($view in @([Microsoft.Win32.RegistryView]::Registry32, [Microsoft.Win32.RegistryView]::Registry64)) {
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, $view)
        $key = $base.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{5DE3E29B-A247-4A86-B139-B522DAB21872}_is1')
        try {
            $values = @()
            if ($null -ne $key) {
                if ($key.SubKeyCount -ne 0) { throw '卸载项包含不支持恢复的子项，拒绝开始更新。' }
                foreach ($name in $key.GetValueNames()) { $values += [pscustomobject]@{ Name = $name; Kind = [int]$key.GetValueKind($name); Value = $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) } }
            }
            $snapshots += [pscustomobject]@{ View = [int]$view; Exists = ($null -ne $key); Values = $values }
        } finally { if ($key) { $key.Dispose() }; $base.Dispose() }
    }
    $snapshots | Export-Clixml -LiteralPath $Destination -Depth 10
}
function Restore-NetGuardianUpdateUninstall([string]$Source) {
    foreach ($snapshot in @(Import-Clixml -LiteralPath $Source)) {
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]$snapshot.View)
        $path = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{5DE3E29B-A247-4A86-B139-B522DAB21872}_is1'
        try {
            $base.DeleteSubKeyTree($path, $false)
            if ($snapshot.Exists) {
                $key = $base.CreateSubKey($path)
                try { foreach ($value in @($snapshot.Values)) { $key.SetValue($value.Name, $value.Value, [Microsoft.Win32.RegistryValueKind]$value.Kind) } } finally { $key.Dispose() }
            }
        } finally { $base.Dispose() }
    }
}
function Test-NetGuardianUpdateUninstall([string]$Source) {
    $temporary = $Source + '.verify'
    try {
        Export-NetGuardianUpdateUninstall $temporary
        return [Linq.Enumerable]::SequenceEqual([byte[]][IO.File]::ReadAllBytes($Source), [byte[]][IO.File]::ReadAllBytes($temporary))
    } finally { if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force } }
}
function Stop-NetGuardianUpdateBackground {
    param(
        [string]$Directory,
        [string]$StopScriptPath,
        [Parameter(Mandatory)][string]$ExpectedSha256,
        [string]$ProgramFilesDirectory = $env:ProgramFiles,
        [string]$ScriptProtectionRoot = $env:ProgramFiles,
        [string]$OwnershipScriptPath,
        [string]$ExpectedOwnershipSha256
    )
    $null = Assert-NetGuardianUpdateChildPath $Directory $ProgramFilesDirectory
    Assert-NetGuardianUpdateProtectionChain $Directory $ProgramFilesDirectory
    Assert-NetGuardianUpdateProtectionChain $StopScriptPath $ScriptProtectionRoot
    if ((Get-FileHash -LiteralPath $StopScriptPath -Algorithm SHA256).Hash -ine $ExpectedSha256) { throw '安全停止脚本哈希已变化，未执行脚本或修改任务。' }
    if (-not [string]::IsNullOrWhiteSpace($OwnershipScriptPath)) {
        Assert-NetGuardianUpdateProtectionChain $OwnershipScriptPath $ScriptProtectionRoot
        if ((Get-FileHash -LiteralPath $OwnershipScriptPath -Algorithm SHA256).Hash -ine $ExpectedOwnershipSha256) { throw '任务归属校验脚本哈希已变化，未执行脚本或修改任务。' }
    }
    Assert-NetGuardianUpdateTaskOwnership @(Get-NetGuardianUpdateTasks) $Directory
    if (-not [string]::IsNullOrWhiteSpace($OwnershipScriptPath)) {
        & $StopScriptPath -InstallDirectory $Directory -OwnershipScriptPath $OwnershipScriptPath | Out-Null
    } else {
        & $StopScriptPath -InstallDirectory $Directory | Out-Null
    }
    if (@(Get-NetGuardianUpdateProcesses $Directory).Count -or @(Get-NetGuardianUpdateTasks).Count) { throw '后台停止后仍有所属进程或任务，拒绝安装。' }
}
function Invoke-NetGuardianUpdateInstaller($Request) {
    $arguments = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /DIR="' + $Request.InstallDirectory + '" /LOG="' + (Join-Path $Request.JobDirectory 'installer.log') + '"'
    $process = Start-Process -FilePath $Request.InstallerPath -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
    return $process.ExitCode
}
function Get-NetGuardianPendingFileRenames {
    $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager')
    if ($null -eq $key) { throw '无法读取会话管理器的挂起重启替换项。' }
    try { $key.GetValue('PendingFileRenameOperations') } finally { $key.Dispose() }
}
function Set-NetGuardianPendingFileRenames([string[]]$Paths, [string[]]$Expected) {
    $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager', $true)
    if ($null -eq $key) { throw '无法更新会话管理器的挂起重启替换项。' }
    try {
        $name = 'PendingFileRenameOperations'
        $current = [string[]]$key.GetValue($name)
        if ($null -eq $current -or -not [Linq.Enumerable]::SequenceEqual($current, $Expected)) { throw '挂起重启替换项已被系统修改。' }
        if ($Paths.Count) { $key.SetValue($name, $Paths, [Microsoft.Win32.RegistryValueKind]::MultiString) }
        else { $key.DeleteValue($name) }
    } finally { $key.Dispose() }
}
function Test-NetGuardianPendingPath([string]$Path, [string]$Directory) {
    # 会话管理器在覆盖目标前加感叹号，并在 DOS 路径前加 NT 命名空间前缀。
    $pathWithoutPrefix = $Path -replace '^!', '' -replace '^(?:\\\?\?\\|\\\\\?\\)', ''
    if ($pathWithoutPrefix -notmatch '^[A-Z]:[\\/]') { return $false }
    $full = [IO.Path]::GetFullPath($pathWithoutPrefix).TrimEnd('\')
    return $full -ieq $Directory -or $full.StartsWith($Directory + '\', [StringComparison]::OrdinalIgnoreCase)
}
function Assert-NetGuardianNoPendingFileRenames([string]$Directory) {
    $root = [IO.Path]::GetFullPath($Directory).TrimEnd('\')
    foreach ($path in @(Get-NetGuardianPendingFileRenames)) {
        if (Test-NetGuardianPendingPath $path $root) { throw "安装目录存在挂起的重启文件替换或删除项：$path" }
    }
}
function Remove-NetGuardianPendingFileRenames([string]$Directory) {
    # 安装前已确认本目录没有挂起项。回滚时只移除涉及本目录的完整操作对。
    $root = [IO.Path]::GetFullPath($Directory).TrimEnd('\')
    $paths = @(Get-NetGuardianPendingFileRenames)
    $remaining = [Collections.Generic.List[string]]::new()
    $changed = $false
    for ($index = 0; $index -lt $paths.Count; $index += 2) {
        $source = $paths[$index]
        $hasDestination = $index + 1 -lt $paths.Count
        $destination = if ($hasDestination) { $paths[$index + 1] } else { '' }
        if ((Test-NetGuardianPendingPath $source $root) -or (Test-NetGuardianPendingPath $destination $root)) {
            $changed = $true
            continue
        }
        $remaining.Add($source)
        if ($hasDestination) { $remaining.Add($destination) }
    }
    if ($changed) {
        Set-NetGuardianPendingFileRenames $remaining.ToArray() $paths
        Assert-NetGuardianNoPendingFileRenames $Directory
    }
}
function Assert-NetGuardianInstalledPayloadComplete($Request, [hashtable]$OriginalSetupTemporaryFiles) {
    $versionedFiles = @('NetGuardian.dll', 'NetGuardian.Core.dll', 'guardian\NetGuardian.Guardian.dll', 'guardian\NetGuardian.Core.dll')
    $runtimeFiles = @('NetGuardian.exe', 'coreclr.dll', 'PresentationCore.dll', 'PresentationFramework.dll', 'WindowsBase.dll', 'wpfgfx_cor3.dll', 'guardian\NetGuardian.Guardian.exe', 'guardian\coreclr.dll')
    foreach ($component in ($versionedFiles + $runtimeFiles)) {
        $path = Join-Path $Request.InstallDirectory $component
        Assert-NetGuardianUpdateSafePath $path
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path -Force).Length -le 0) {
            throw "安装后的 $component 缺失或为空。"
        }
    }
    foreach ($component in $versionedFiles) {
        if ((Get-NetGuardianUpdateVersion (Join-Path $Request.InstallDirectory $component)) -ne $Request.Version) { throw "安装后的 $component 版本不匹配。" }
    }
    Assert-NetGuardianSetupTemporaryFiles $Request.InstallDirectory $OriginalSetupTemporaryFiles
    Assert-NetGuardianNoPendingFileRenames $Request.InstallDirectory
}
function Get-NetGuardianSetupTemporaryFiles([string]$Directory) {
    Get-ChildItem -LiteralPath $Directory -File -Recurse -Force -Filter 'is-*.tmp' | Where-Object { $_.Name -ilike 'is-*.tmp' } | ForEach-Object {
        Assert-NetGuardianUpdateSafePath $_.FullName
        $_
    }
}
function Get-NetGuardianSetupTemporaryIdentity([string]$Path) {
    # 文件名、内容和时间均可被原样复制。通过同一个只读句柄取得卷号、文件 ID 和摘要。
    if (-not ('NetGuardian.SetupFile' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace NetGuardian {
    public static class SetupFile {
        [StructLayout(LayoutKind.Sequential)]
        private struct FileInfo {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint Volume, SizeHigh, SizeLow, Links, IdHigh, IdLow;
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
        public static string Identity(SafeFileHandle handle) {
            FileInfo info;
            if (!GetFileInformationByHandle(handle, out info)) throw new Win32Exception();
            return String.Format("{0:X8}:{1:X8}{2:X8}", info.Volume, info.IdHigh, info.IdLow);
        }
    }
}
'@
    }
    $stream = [IO.File]::Open($Path, 'Open', 'Read', 'Read')
    try {
        $id = [NetGuardian.SetupFile]::Identity($stream.SafeFileHandle)
        $ticks = [IO.File]::GetLastWriteTimeUtc($Path).Ticks
        $hash = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash
        return "$id/$($stream.Length)/$ticks/$hash"
    } finally { $stream.Dispose() }
}
function Assert-NetGuardianSetupTemporaryFiles([string]$Directory, [hashtable]$Original, [switch]$BeforeInstall) {
    $files = @(Get-NetGuardianSetupTemporaryFiles $Directory)
    foreach ($file in $files) {
        if (-not $Original.ContainsKey($file.FullName)) {
            if ($BeforeInstall) { throw "准备期间新增了临时文件，未开始安装：$($file.FullName)" }
            throw "本次安装新增了遗留临时文件：$($file.FullName)"
        }
        if ((Get-NetGuardianSetupTemporaryIdentity $file.FullName) -cne $Original[$file.FullName]) {
            throw "安装临时文件发生变化：$($file.FullName)"
        }
    }
    if ($BeforeInstall -and $files.Count -ne $Original.Count) { throw '准备期间历史临时文件已移除，未开始安装。' }
}
function Remove-NetGuardianUpdateInstaller($Request, [string]$UpdatesDirectory) {
    $downloads = Join-Path $UpdatesDirectory 'downloads'
    $installer = Assert-NetGuardianUpdateChildPath ([string]$Request.InstallerPath) $downloads
    if ((Split-Path -Parent $installer) -ine $downloads -or [IO.Path]::GetFileName($installer) -cne ('NetGuardian-' + $Request.Version + '-win-x64-Setup.exe')) { throw '清理目标不是本次更新的下载安装包。' }
    Assert-NetGuardianUpdateProtectionChain $installer (Split-Path -Parent $UpdatesDirectory)
    if ((Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash -ine $Request.Sha256) { throw '安装包已变化，保留文件并跳过清理。' }
    Remove-Item -LiteralPath $installer -Force
}
function Start-NetGuardianUpdateInterface([string]$Directory, [bool]$RequireReady) {
    $start = @{ FilePath = (Join-Path $Directory 'NetGuardian.exe'); WorkingDirectory = $Directory; PassThru = $true }
    $ready = $null; $process = $null
    try {
        if ($RequireReady) {
            $id = [guid]::NewGuid().ToString('N')
            $ready = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::ManualReset, ('Local\NetGuardian.UpdateReady.' + $id))
            $start.ArgumentList = @('--update-ready', $id)
        } else { $start.ArgumentList = @('--show-window') }
        $process = Start-Process @start
        if ($RequireReady) {
            $elapsed = [Diagnostics.Stopwatch]::StartNew()
            while (-not $ready.WaitOne(200)) {
                if ($process.HasExited) { throw "界面在就绪前退出，退出码 $($process.ExitCode)。" }
                if ($elapsed.Elapsed.TotalSeconds -ge 45) { throw '等待新版界面就绪超时。' }
            }
        }
        if ($process.WaitForExit(1000)) { throw "界面在启动后退出，退出码 $($process.ExitCode)。" }
    } catch {
        $failure = $_
        if ($RequireReady -and $process -and -not $process.HasExited) {
            try {
                # 回收本次启动但未通过就绪检查的进程，释放其安装文件句柄。
                $process.Kill()
                if (-not $process.WaitForExit(5000)) { throw '新版界面进程未退出。' }
            } catch {
                if (-not $process.HasExited) { throw "$($failure.Exception.Message) 结束本次启动的新版界面失败：$($_.Exception.Message)" }
            }
        }
        throw $failure
    } finally {
        if ($process) { $process.Dispose() }
        if ($ready) { $ready.Dispose() }
    }
}

function New-NetGuardianUpdateMutex {
    return [Threading.Mutex]::new($false, 'Global\NetGuardian.Update')
}
function Enter-NetGuardianUpdateMutex {
    $mutex = New-NetGuardianUpdateMutex
    try {
        try { $acquired = $mutex.WaitOne(0) }
        catch [Threading.AbandonedMutexException] { $acquired = $true }
        if (-not $acquired) { throw '另一个更新作业正在执行，请等待完成后重试。' }
        return $mutex
    } catch {
        $mutex.Dispose()
        throw
    }
}

function Save-NetGuardianUpdateResult($Result, [string]$UpdatesDirectory) {
    Write-NetGuardianUpdateJson (Join-Path $Result.JobDirectory 'result.json') $Result
    Write-NetGuardianUpdateJson (Join-Path $UpdatesDirectory 'last-result.json') $Result
    $log = Join-Path $Result.JobDirectory 'update.log'
    Assert-NetGuardianUpdateSafePath $log
    [IO.File]::AppendAllText($log, ([datetime]::UtcNow.ToString('o') + ' ' + ($Result | ConvertTo-Json -Compress) + [Environment]::NewLine), [Text.UTF8Encoding]::new($true))
}

function Invoke-NetGuardianUpdateTransaction {
    param(
        [Parameter(Mandatory)][string]$RequestFile,
        [string]$ProgramFilesDirectory = $env:ProgramFiles,
        [string]$UpdatesDirectory = (Join-Path $env:ProgramData 'NetGuardian\updates'),
        [ValidateRange(0, 60000)][int]$FileRetryTimeoutMilliseconds = 5000,
        [ValidateRange(1, 5000)][int]$FileRetryIntervalMilliseconds = 250
    )
    $restartContext = [pscustomobject]@{ Directory = ''; Recovery = $null }
    $mutex = Enter-NetGuardianUpdateMutex
    try {
        $result = Invoke-NetGuardianUpdateTransactionCore -RequestFile $RequestFile -ProgramFilesDirectory $ProgramFilesDirectory -UpdatesDirectory $UpdatesDirectory -RestartContext $restartContext -FileRetryTimeoutMilliseconds $FileRetryTimeoutMilliseconds -FileRetryIntervalMilliseconds $FileRetryIntervalMilliseconds
    } finally {
        $mutex.ReleaseMutex()
        $mutex.Dispose()
    }
    if (-not $restartContext.Directory) { return $result }
    if ($result.Success) {
        # 应用启动也检查同一维护锁，须等更新进程释放后启动。
        try {
            Start-NetGuardianUpdateInterface $restartContext.Directory $true
        } catch {
            $result.Success = $false
            $result.Stage = 'RollbackFailedAfterLaunchFailure'
            $result.Message = '新版界面启动失败：' + $_.Exception.Message
            $mutex = $null
            try {
                $mutex = Enter-NetGuardianUpdateMutex
                $lastResultPath = Join-Path $UpdatesDirectory 'last-result.json'
                Assert-NetGuardianUpdateSafePath $lastResultPath
                $lastResult = Get-Content -Raw -LiteralPath $lastResultPath | ConvertFrom-Json
                if ($lastResult.JobDirectory -ine $result.JobDirectory -or $lastResult.Stage -ne 'Installed') { throw '更新作业已变化，无法安全恢复原安装。' }
                Restore-NetGuardianUpdate -Recovery $restartContext.Recovery -RestoreFiles
                $result.Stage = 'RolledBackAfterLaunchFailure'
                $result.RollbackSucceeded = $true
            } catch {
                $result.Message += '；恢复失败，未启动程序：' + $_.Exception.Message
            } finally {
                if ($mutex) {
                    $mutex.ReleaseMutex()
                    $mutex.Dispose()
                }
            }
            Save-NetGuardianUpdateResult $result $UpdatesDirectory
            if (-not $result.RollbackSucceeded) { return $result }
        }
        if ($result.Success) {
            $result.Stage = 'Completed'
            $result.Message = '更新成功并已重新打开界面。'
            try {
                Remove-NetGuardianUpdateInstaller $restartContext.Recovery.Request $UpdatesDirectory
                $result.InstallerRemoved = $true
            } catch { $result.CleanupWarning = '安装包清理失败，文件已保留：' + $_.Exception.Message }
        }
    }
    if (-not $result.Success) {
        try {
            Start-NetGuardianUpdateInterface $restartContext.Directory $false
            $result.Message += '；已重新打开原界面。'
        } catch {
            if ($result.Stage -ne 'RolledBackAfterLaunchFailure') { $result.Stage = 'RestartFailed' }
            $result.Message += '；原版界面启动失败：' + $_.Exception.Message
        }
    }
    Save-NetGuardianUpdateResult $result $UpdatesDirectory
    return $result
}

function Restore-NetGuardianUpdate($Recovery, [switch]$RestoreFiles) {
    $directory = $Recovery.Request.InstallDirectory
    if ($RestoreFiles) {
        # 再次安全停止后台，避免恢复时覆盖正在使用的程序。
        Stop-NetGuardianUpdateBackground -Directory $directory -StopScriptPath $Recovery.StopSnapshot -ExpectedSha256 $Recovery.StopScriptSha256 -ProgramFilesDirectory $Recovery.ProgramFilesDirectory -ScriptProtectionRoot $Recovery.DataDirectory -OwnershipScriptPath $Recovery.OwnershipSnapshot -ExpectedOwnershipSha256 $Recovery.OwnershipScriptSha256
        Remove-NetGuardianPendingFileRenames $directory
        # 备份清单已覆盖所有安装临时文件，统一按清单恢复，避免误删同名历史文件。
        Restore-NetGuardianUpdateFiles $directory $Recovery.Backup $Recovery.Manifest -OriginalDirectories $Recovery.OriginalDirectories
        Restore-NetGuardianUpdateUninstall $Recovery.Registry
        if (-not (Test-NetGuardianUpdateUninstall $Recovery.Registry)) { throw '卸载项恢复核验失败。' }
    }
    Restore-NetGuardianUpdateTasks $Recovery.Tasks $directory
    if (-not (Test-NetGuardianUpdateTasks $Recovery.Tasks)) { throw '任务恢复核验失败。' }
    if ($RestoreFiles -and @($Recovery.Tasks | Where-Object { $_.TaskName -eq 'NetGuardian' -and $_.Running }).Count) {
        Wait-NetGuardianUpdateGuardian $directory $Recovery.DataDirectory
    }
}

function Invoke-NetGuardianUpdateTransactionCore {
    param([Parameter(Mandatory)][string]$RequestFile, [string]$ProgramFilesDirectory, [string]$UpdatesDirectory, [Parameter(Mandatory)]$RestartContext, [int]$FileRetryTimeoutMilliseconds = 5000, [int]$FileRetryIntervalMilliseconds = 250)
    # 在信任请求之前不写结果，避免把特权输出写入任意用户指定路径。
    $requestPath = Assert-NetGuardianUpdateChildPath $RequestFile (Join-Path $UpdatesDirectory 'jobs')
    Assert-NetGuardianUpdateSafePath $requestPath
    if ([IO.Path]::GetFileName($requestPath) -ine 'request.json') { throw '请求文件必须是 jobs 目录中的 request.json。' }
    $job = Split-Path -Parent $requestPath
    $jobId = [guid]::Empty
    if ((Split-Path -Parent $job) -ine (Join-Path $UpdatesDirectory 'jobs') -or -not [guid]::TryParse((Split-Path -Leaf $job), [ref]$jobId)) { throw '请求必须位于 updates\jobs\GUID 目录。' }
    Assert-NetGuardianUpdateProtectionChain $requestPath (Split-Path -Parent $UpdatesDirectory)
    if ((Get-Item -LiteralPath $requestPath).Length -gt 65536) { throw '更新请求超出长度限制。' }
    $request = Get-Content -LiteralPath $requestPath -Raw | ConvertFrom-Json
    if ([string]$request.JobDirectory -ine $job) { throw '请求 JobDirectory 必须与受保护 jobs 请求目录一致。' }
    $result = [ordered]@{ Success = $false; Stage = 'Preparing'; Message = ''; RollbackSucceeded = $false; Version = [string]$request.Version; JobDirectory = $job; InstallerRemoved = $false; CleanupWarning = '' }
    $installationStarted = $false; $tasksChanged = $false; $parentExited = $false; $tasks = @(); $manifest = @()
    $parentProcess = $null
    $backup = Join-Path $job 'backup'; $registry = Join-Path $job 'uninstall.clixml'
    try {
        Assert-NetGuardianUpdateNotCancelled $request
        $request.InstallDirectory = Assert-NetGuardianUpdateChildPath ([string]$request.InstallDirectory) $ProgramFilesDirectory
        $request.InstallerPath = Assert-NetGuardianUpdateChildPath ([string]$request.InstallerPath) $UpdatesDirectory
        Assert-NetGuardianUpdateSafePath $request.InstallDirectory; Assert-NetGuardianUpdateSafePath $request.InstallerPath
        Assert-NetGuardianUpdateProtectionChain $request.InstallDirectory $ProgramFilesDirectory
        Assert-NetGuardianUpdateProtectionChain $request.InstallerPath (Split-Path -Parent $UpdatesDirectory)
        $stopScript = Join-Path $request.InstallDirectory 'scripts\unregister-netguardian-task.ps1'
        Assert-NetGuardianUpdateProtectionChain $stopScript $ProgramFilesDirectory
        if (-not (Test-Path -LiteralPath $stopScript -PathType Leaf)) { throw '缺少安装目录所属的安全停止脚本。' }
        $stopScriptSha256 = (Get-FileHash -LiteralPath $stopScript -Algorithm SHA256).Hash
        $ownershipScript = Join-Path $request.InstallDirectory 'scripts\guardian-task-ownership.ps1'
        Assert-NetGuardianUpdateProtectionChain $ownershipScript $ProgramFilesDirectory
        if (-not (Test-Path -LiteralPath $ownershipScript -PathType Leaf)) { throw '缺少安装目录所属的任务归属校验脚本。' }
        $ownershipScriptSha256 = (Get-FileHash -LiteralPath $ownershipScript -Algorithm SHA256).Hash
        if (-not (Test-Path -LiteralPath $request.InstallDirectory -PathType Container)) { throw '安装目录不存在。' }
        $utcStart = if ($request.ParentStartedAt -is [datetime]) { $request.ParentStartedAt.Kind -eq [DateTimeKind]::Utc } else { $request.ParentStartedAt -match '(Z|\+00:00)$' }
        if ($request.Version -notmatch '^\d+\.\d+\.\d+$' -or $request.Sha256 -notmatch '^[a-fA-F0-9]{64}$' -or [int]$request.ParentProcessId -le 0 -or -not $utcStart) { throw '更新版本、SHA256 或界面身份格式无效。' }
        if ((Get-FileHash -LiteralPath $request.InstallerPath -Algorithm SHA256).Hash -ine $request.Sha256 -or (Get-NetGuardianUpdateVersion $request.InstallerPath) -ne $request.Version) { throw '安装包 SHA256 或 ProductVersion 不匹配。' }
        $parentProcess = Get-NetGuardianUpdateParent $request.ParentProcessId
        Assert-NetGuardianUpdateParent $request $parentProcess
        $currentTasks = @(Get-NetGuardianUpdateTasks)
        Assert-NetGuardianUpdateTaskOwnership $currentTasks $request.InstallDirectory
        $guardians = @(Get-NetGuardianUpdateProcesses $request.InstallDirectory | Where-Object { [IO.Path]::GetFileName($_.Path) -ieq 'NetGuardian.Guardian.exe' })
        if ($guardians.Count -gt 1 -or ($guardians.Count -and -not @($currentTasks | Where-Object { $_.TaskName -eq 'NetGuardian' -and $_.State -eq 'Running' }).Count)) { throw '守护未由本安装任务托管，无法可靠恢复原命令，请先正常停止后台。' }
        $items = @(Get-NetGuardianUpdateFiles $request.InstallDirectory -IncludeDirectories)
        $files = @($items | Where-Object { -not $_.PSIsContainer })
        $originalTemporary = @{}
        foreach ($file in $files) {
            if ($file.Name -ilike 'is-*.tmp') {
                $originalTemporary[$file.FullName] = Get-NetGuardianSetupTemporaryIdentity $file.FullName
            }
        }
        $bytes = [long](($files | Measure-Object Length -Sum).Sum) + [long](Get-Item -LiteralPath $request.InstallerPath).Length
        foreach ($directory in @($job, $request.InstallDirectory)) { if ((Get-NetGuardianUpdateFreeBytes $directory) -lt ($bytes * 3 + 268435456)) { throw '磁盘可用空间不足，无法保证备份和恢复。' } }
        # 保留已核验停止脚本及归属校验脚本快照，供安装失败后安全停止使用。
        $stopSnapshot = Join-Path $job 'trusted-unregister-netguardian-task.ps1'
        Copy-Item -LiteralPath $stopScript -Destination $stopSnapshot
        Assert-NetGuardianUpdateProtectionChain $stopSnapshot (Split-Path -Parent $UpdatesDirectory)
        if ((Get-FileHash -LiteralPath $stopSnapshot -Algorithm SHA256).Hash -ine $stopScriptSha256) { throw '安全停止脚本快照哈希不一致。' }
        $ownershipSnapshot = Join-Path $job 'trusted-guardian-task-ownership.ps1'
        Copy-Item -LiteralPath $ownershipScript -Destination $ownershipSnapshot
        Assert-NetGuardianUpdateProtectionChain $ownershipSnapshot (Split-Path -Parent $UpdatesDirectory)
        if ((Get-FileHash -LiteralPath $ownershipSnapshot -Algorithm SHA256).Hash -ine $ownershipScriptSha256) { throw '任务归属校验脚本快照哈希不一致。' }
        foreach ($task in $currentTasks) { $tasks += [pscustomobject]@{ TaskName = $task.TaskName; Xml = (Export-NetGuardianUpdateTask $task); Enabled = [bool]$task.Settings.Enabled; Running = ($task.State -eq 'Running') } }
        Write-NetGuardianUpdateJson (Join-Path $job 'tasks.json') @($tasks)
        Export-NetGuardianUpdateUninstall $registry
        $manifest = @(Backup-NetGuardianUpdateFiles $request.InstallDirectory $backup $files)
        Write-NetGuardianUpdateJson (Join-Path $job 'manifest.json') @($manifest)
        $RestartContext.Recovery = [pscustomobject]@{
            Request = $request; ProgramFilesDirectory = $ProgramFilesDirectory; DataDirectory = Split-Path -Parent $UpdatesDirectory
            StopSnapshot = $stopSnapshot; StopScriptSha256 = $stopScriptSha256
            OwnershipSnapshot = $ownershipSnapshot; OwnershipScriptSha256 = $ownershipScriptSha256
            Backup = $backup; Manifest = $manifest; Registry = $registry; Tasks = $tasks
            OriginalDirectories = @($items | Where-Object PSIsContainer | ForEach-Object FullName)
        }
        Assert-NetGuardianUpdateNotCancelled $request
        Write-NetGuardianUpdateJson (Join-Path $job 'ready.json') @{ Ready = $true; Version = $request.Version }
        $result.Stage = 'WaitingForExit'
        Wait-NetGuardianUpdateParent $request $parentProcess
        $parentExited = $true
        Assert-NetGuardianUpdateNotCancelled $request
        $result.Stage = 'CheckingFiles'
        $guardianPrefix = (Join-Path $request.InstallDirectory 'guardian') + '\'
        Assert-NetGuardianUpdateFilesWritable @($files | Where-Object { -not $_.FullName.StartsWith($guardianPrefix, [StringComparison]::OrdinalIgnoreCase) }) $FileRetryTimeoutMilliseconds $FileRetryIntervalMilliseconds
        $result.Stage = 'StoppingBackground'; $tasksChanged = $true
        Stop-NetGuardianUpdateBackground -Directory $request.InstallDirectory -StopScriptPath $stopScript -ExpectedSha256 $stopScriptSha256 -ProgramFilesDirectory $ProgramFilesDirectory -ScriptProtectionRoot $ProgramFilesDirectory -OwnershipScriptPath $ownershipScript -ExpectedOwnershipSha256 $ownershipScriptSha256
        Assert-NetGuardianUpdateFilesWritable $files $FileRetryTimeoutMilliseconds $FileRetryIntervalMilliseconds
        # 等待界面退出后再次核对安装包与目录，避免准备期间发生文件替换。
        Assert-NetGuardianUpdateSafePath $request.InstallDirectory; Assert-NetGuardianUpdateSafePath $request.InstallerPath
        if ((Get-FileHash -LiteralPath $request.InstallerPath -Algorithm SHA256).Hash -ine $request.Sha256) { throw '准备期间安装包发生变化。' }
        Assert-NetGuardianNoPendingFileRenames $request.InstallDirectory
        Assert-NetGuardianSetupTemporaryFiles $request.InstallDirectory $originalTemporary -BeforeInstall
        $result.Stage = 'Installing'; $installationStarted = $true
        $exitCode = Invoke-NetGuardianUpdateInstaller $request
        if ($exitCode -ne 0) { throw "安装器退出码：$exitCode" }
        Assert-NetGuardianInstalledPayloadComplete $request $originalTemporary
        $result.Stage = 'RestoringTasks'
        Restore-NetGuardianUpdateTasks $tasks $request.InstallDirectory
        if (-not (Test-NetGuardianUpdateTasks $tasks)) { throw '任务定义或启用、运行状态恢复核验失败。' }
        if (@($tasks | Where-Object { $_.TaskName -eq 'NetGuardian' -and $_.Running }).Count) {
            Wait-NetGuardianUpdateGuardian $request.InstallDirectory (Split-Path -Parent $UpdatesDirectory)
        }
        $tasksChanged = $false
        $RestartContext.Directory = $request.InstallDirectory
        $result.Success = $true; $result.Stage = 'Installed'; $result.Message = '安装已完成并通过核验，等待重新打开界面。'
    } catch {
        $result.Message = $_.Exception.Message
        if ($result.Stage -eq 'WaitingForExit' -and -not $parentExited) {
            try { $parentExited = Test-NetGuardianUpdateParentExited $request $parentProcess }
            catch { $result.Message += '；重新核对原界面退出状态失败：' + $_.Exception.Message }
        }
        if ($parentExited -and -not $tasksChanged -and -not $installationStarted) { $RestartContext.Directory = $request.InstallDirectory }
        if ($installationStarted -or $tasksChanged) {
            try {
                Restore-NetGuardianUpdate -Recovery $RestartContext.Recovery -RestoreFiles:$installationStarted
                $result.RollbackSucceeded = $true
                if ($parentExited) { $RestartContext.Directory = $request.InstallDirectory }
            } catch { $result.Message += '；恢复失败，未启动程序：' + $_.Exception.Message; $result.RollbackSucceeded = $false }
        }
    } finally {
        if ($parentProcess.Handle -is [IDisposable]) { $parentProcess.Handle.Dispose() }
    }
    Save-NetGuardianUpdateResult $result $UpdatesDirectory
    return [pscustomobject]$result
}

if ($MyInvocation.InvocationName -ne '.') {
    try {
        $result = Invoke-NetGuardianUpdateTransaction -RequestFile $RequestFile
        if ($result.Success) { exit 0 } else { Write-Error $result.Message; exit 1 }
    } catch { Write-Error $_; exit 1 }
}
