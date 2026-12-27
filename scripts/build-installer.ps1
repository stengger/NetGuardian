param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+(\.\d+)?$')][string]$Version,
    [string]$CompilerPath = $env:NETGUARDIAN_ISCC,
    [string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
[xml]$versionProperties = Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw
$sourceVersion = [string]$versionProperties.Project.PropertyGroup.Version
if ($Version -ne $sourceVersion) { throw "安装包版本 $Version 与源码版本 $sourceVersion 不一致。" }
if (-not $CompilerPath) {
    $compilerCommand = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($compilerCommand) { $CompilerPath = $compilerCommand.Source }
}
if (-not $CompilerPath -or -not (Test-Path -LiteralPath $CompilerPath -PathType Leaf)) {
    throw '未找到 Inno Setup 7 编译器，请设置 NETGUARDIAN_ISCC 或传入 -CompilerPath。'
}
$dirty = & git -C $root status --porcelain --untracked-files=all
if ($LASTEXITCODE -ne 0) { throw '无法确认工作区状态，已中止安装包构建。' }
if ($dirty) { throw "工作区存在未提交改动，已中止安装包构建：`n$($dirty -join [Environment]::NewLine)" }
& (Join-Path $root 'tests\Test-InstallerScripts.ps1')
& (Join-Path $root 'tests\Test-GuardianScripts.ps1')
& (Join-Path $root 'tests\Test-UpdateScripts.ps1')
$scriptTest = Join-Path $root 'tests\Test-BuildInstallerScript.ps1'
if (Test-Path -LiteralPath $scriptTest -PathType Leaf) { & $scriptTest }
$out = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $root 'dist\releases' }
New-Item -ItemType Directory -Path $out -Force | Out-Null
# 每次使用新的发布目录，避免将旧日志、配置或过期文件混入安装包。
$package = Join-Path $root ('.dotnet-home\installer-stage-' + [guid]::NewGuid().ToString('N'))
try {
    & (Join-Path $PSScriptRoot 'publish.ps1') -OutputDirectory $package -Runtime win-x64 -SelfContained
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    foreach ($relative in @('NetGuardian.exe', 'coreclr.dll', 'PresentationFramework.dll', 'guardian\NetGuardian.Guardian.exe',
        'NetGuardian.Mcp.exe', 'NetGuardian.Mcp.dll', 'NetGuardian.Mcp.runtimeconfig.json', 'NetGuardian.Mcp.deps.json',
        'guardian\coreclr.dll', 'scripts\guardian-task-ownership.ps1', 'scripts\installer-maintenance.ps1', 'scripts\update-netguardian.ps1')) {
        if (-not (Test-Path -LiteralPath (Join-Path $package $relative) -PathType Leaf)) { throw "自包含发布缺少文件：$relative" }
    }
    $appVersion = ([Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $package 'NetGuardian.dll')).ProductVersion -split '\+')[0]
    $guardianVersion = ([Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $package 'guardian\NetGuardian.Guardian.dll')).ProductVersion -split '\+')[0]
    $mcpVersion = ([Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $package 'NetGuardian.Mcp.dll')).ProductVersion -split '\+')[0]
    if ($appVersion -ne $Version -or $guardianVersion -ne $Version -or $mcpVersion -ne $Version) { throw '发布程序集与安装包版本不一致。' }
    & $CompilerPath ('/DAppVersion=' + $Version) ('/DPackageDirectory=' + $package) ('/DOutputDirectory=' + $out) (Join-Path $root 'installer\NetGuardian.iss')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $installer = Join-Path $out "NetGuardian-$Version-win-x64-Setup.exe"
    if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) { throw '编译器未生成预期安装包。' }
    $hash = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText($installer + '.sha256', "$hash  $([IO.Path]::GetFileName($installer))`r`n", [Text.UTF8Encoding]::new($false))
    Write-Output "安装包：$installer"
    Write-Output "SHA-256：$hash"
}
finally {
    $resolvedPackage = [IO.Path]::GetFullPath($package)
    $allowedStageRoot = [IO.Path]::GetFullPath((Join-Path $root '.dotnet-home')) + [IO.Path]::DirectorySeparatorChar
    if (-not $resolvedPackage.StartsWith($allowedStageRoot, [StringComparison]::OrdinalIgnoreCase)) { throw '安装包暂存目录越界，拒绝清理。' }
    if (Test-Path -LiteralPath $resolvedPackage) { Remove-Item -LiteralPath $resolvedPackage -Recurse -Force }
}
