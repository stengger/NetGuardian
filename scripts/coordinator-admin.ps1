[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory, Position = 0)]
    [ValidateSet('init-admin', 'self-signed-cert', 'invite', 'list-pairs', 'revoke', 'health')]
    [string]$Command,

    [Parameter()]
    [string]$BinaryPath,

    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$Arguments
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'initialize-build.ps1')

if (-not $BinaryPath) {
    $candidates = @(
        (Join-Path $root 'src\NetGuardian.Coordinator\bin\Release\net8.0\NetGuardian.Coordinator.dll'),
        (Join-Path $root 'src\NetGuardian.Coordinator\bin\Debug\net8.0\NetGuardian.Coordinator.dll')
    )
    $BinaryPath = $candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}

if (-not $BinaryPath) {
    $project = Join-Path $root 'src\NetGuardian.Coordinator\NetGuardian.Coordinator.csproj'
    & $dotnet build $project --no-restore --verbosity quiet
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $BinaryPath = Join-Path $root 'src\NetGuardian.Coordinator\bin\Debug\net8.0\NetGuardian.Coordinator.dll'
}

$forwardArgs = if ($Arguments) { $Arguments } else { @() }
if ($BinaryPath.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) {
    & $dotnet $BinaryPath $Command @forwardArgs
} else {
    & $BinaryPath $Command @forwardArgs
}
exit $LASTEXITCODE
