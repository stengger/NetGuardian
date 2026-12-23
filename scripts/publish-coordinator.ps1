param(
    [string]$OutputDirectory,
    [ValidateSet('', 'linux-x64', 'linux-arm64', 'win-x64', 'win-arm64')][string]$Runtime = '',
    [switch]$SelfContained,
    [switch]$NoRestore
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'initialize-build.ps1')
$project = Join-Path $root 'src\NetGuardian.Coordinator\NetGuardian.Coordinator.csproj'
$out = if ($OutputDirectory) {
    [IO.Path]::GetFullPath($OutputDirectory)
} else {
    $suffix = if ($Runtime) { $Runtime } else { 'portable' }
    Join-Path $root "dist\coordinator-$suffix"
}
if ($SelfContained -and -not $Runtime) {
    throw '自包含发布必须指定 -Runtime（如 linux-x64 或 win-x64）。'
}

$runtimeArgs = if ($Runtime) { @('--runtime', $Runtime) } else { @() }
if (-not $NoRestore) {
    & $dotnet restore $project --configfile (Join-Path $root 'NuGet.Config') @runtimeArgs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$contained = if ($SelfContained) { 'true' } else { 'false' }
& $dotnet publish $project --configuration Release --self-contained $contained --no-restore --output $out @runtimeArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Output "协调节点发布完成：$out"
