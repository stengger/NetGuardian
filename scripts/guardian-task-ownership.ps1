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
