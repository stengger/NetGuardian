$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$script = Get-Content -LiteralPath (Join-Path $root 'scripts\build-installer.ps1') -Raw
if ($script -notmatch '(?m)\& git -C \$root status --porcelain') { throw '安装包构建必须先检查 Git 工作区。' }
if ($script -notmatch '\$dirty\) \{ throw') { throw '安装包构建必须拒绝脏工作区。' }
if ($script -notmatch '(?s)finally\s*\{.*?Remove-Item -LiteralPath \$resolvedPackage -Recurse -Force') {
    throw '安装包构建必须在 finally 中清理暂存目录。'
}
if ($script -notmatch '\$allowedStageRoot' -or $script -notmatch 'StartsWith\(\$allowedStageRoot') {
    throw '暂存目录清理必须限制在 .dotnet-home 下。'
}
Write-Output '安装包构建的脏工作区门禁和暂存目录清理检查通过。'
