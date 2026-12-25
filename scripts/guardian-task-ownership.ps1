function Resolve-NetGuardianInstallDirectory {
    param(
        [Parameter(Mandatory)][string]$ScriptDirectory,
        [string]$InstallDirectory
    )
    if (-not [string]::IsNullOrWhiteSpace($InstallDirectory)) {
        return [IO.Path]::GetFullPath($InstallDirectory).TrimEnd('\')
    }
    $root = Split-Path -Parent $ScriptDirectory
    if (Test-Path -LiteralPath (Join-Path $root 'guardian\NetGuardian.Guardian.exe')) {
        return [IO.Path]::GetFullPath($root).TrimEnd('\')
    }
    return [IO.Path]::GetFullPath((Join-Path $env:ProgramFiles 'NetGuardian')).TrimEnd('\')
}

function Test-NetGuardianTaskOwned {
    param(
        [Parameter(Mandatory)]$Task,
        [Parameter(Mandatory)][string]$InstallDirectory,
        [string]$TaskName = 'NetGuardian'
    )
    if ($null -eq $Task) { return $false }
    if ($Task.PSObject.Properties['TaskPath'] -and -not [string]::IsNullOrEmpty([string]$Task.TaskPath) -and [string]$Task.TaskPath -ne '\') {
        return $false
    }
    $actions = @($Task.Actions)
    if ($actions.Count -ne 1) { return $false }
    $action = $actions[0]
    $execute = [string]$action.Execute
    if ([string]::IsNullOrWhiteSpace($execute)) { return $false }

    $directory = [IO.Path]::GetFullPath($InstallDirectory).TrimEnd('\')
    $guardianPath = Join-Path $directory 'guardian\NetGuardian.Guardian.exe'

    if ([string]$Task.TaskName -ieq $TaskName) {
        try {
            return [IO.Path]::GetFullPath($execute) -ieq $guardianPath
        } catch {
            return $false
        }
    }

    if ([string]$Task.TaskName -ieq "$TaskName-Watchdog") {
        $shell = [IO.Path]::GetFullPath((Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'))
        $executeMatches = $execute -ieq 'powershell.exe'
        if (-not $executeMatches) {
            try {
                $executeMatches = [IO.Path]::GetFullPath($execute) -ieq $shell
            } catch {
                $executeMatches = $false
            }
        }
        if (-not $executeMatches) { return $false }
        $expectedArguments = '-NoProfile -ExecutionPolicy Bypass -File "{0}" -TaskName "{1}" -GuardianPath "{2}"' -f (Join-Path $directory 'scripts\watch-netguardian.ps1'), $TaskName, $guardianPath
        return ([string]$action.Arguments) -ieq $expectedArguments
    }

    return $false
}

function Test-NetGuardianTaskNotFoundError($ErrorRecord) {
    if ($null -eq $ErrorRecord) { return $false }
    $exception = $ErrorRecord.Exception
    if ($exception -is [System.Management.Automation.CommandNotFoundException]) { return $false }
    $fqid = [string]$ErrorRecord.FullyQualifiedErrorId
    if ($fqid -match 'CommandNotFound|ModuleNotFound|ProviderNotFound|ItemNotFound|DriveNotFound') { return $false }

    # 仅放行 ScheduledTasks 查询明确返回“目标任务不存在”的白名单错误标识（含单条件与 -TaskName/-TaskPath 双条件）。
    if ($fqid -match '^(CmdletizationQuery_NotFound|CmdletizationQuery_NotFound_TaskName|MSFT_ScheduledTask_RootElement_NotFound)(,Get-ScheduledTask)?$') {
        return $true
    }
    if ($null -ne $exception) {
        $typeName = $exception.GetType().FullName
        if ($typeName -eq 'Microsoft.Management.Infrastructure.CimException' -and
            $exception.PSObject.Properties['NativeErrorCode'] -and [string]$exception.NativeErrorCode -eq 'NotFound') {
            return $true
        }
        $message = [string]$exception.Message
        if ($message -match 'No (matching )?MSFT_ScheduledTask objects found') {
            return $true
        }
    }
    return $false
}

function Get-NetGuardianScheduledTaskStrict {
    param([Parameter(Mandatory)][string]$TaskName)
    try {
        return Get-ScheduledTask -TaskName $TaskName -TaskPath '\' -ErrorAction Stop
    } catch {
        if (Test-NetGuardianTaskNotFoundError $_) { return $null }
        throw ("无法核对计划任务 {0}：{1}" -f $TaskName, $_.Exception.Message)
    }
}

function Assert-NetGuardianTaskOwnership {
    param(
        $Tasks,
        [Parameter(Mandatory)][string]$InstallDirectory,
        [string]$TaskName = 'NetGuardian',
        [string]$ErrorMessage = '已有外来或指向其他目录的 NetGuardian 同名任务，已拒绝操作。'
    )
    foreach ($task in @($Tasks)) {
        if (-not (Test-NetGuardianTaskOwned -Task $task -InstallDirectory $InstallDirectory -TaskName $TaskName)) {
            throw $ErrorMessage
        }
    }
}
