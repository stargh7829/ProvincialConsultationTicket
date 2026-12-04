#requires -Version 7.0

[CmdletBinding()]
param([string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$repo = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
$project = Join-Path $repo 'src/TechSupportBatchSubmitter.Wpf/TechSupportBatchSubmitter.Wpf.csproj'
$projectXml = [xml](Get-Content -Raw -LiteralPath $project)
$version = [string]($projectXml.Project.PropertyGroup.Version | Select-Object -First 1)
$assemblyName = [string]($projectXml.Project.PropertyGroup.AssemblyName | Select-Object -First 1)
if ($assemblyName -ne 'ProvincialConsultation' -or -not $version) {
    throw '当前工作树没有省人社运维协同应用配置。'
}

$dotnet = @(
    (Join-Path $repo '.tools/dotnet/dotnet.exe')
    (Join-Path $repo '../../.tools/dotnet/dotnet.exe')
) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if ($dotnet) { $dotnet = (Get-Item -LiteralPath $dotnet).FullName }
else { $dotnet = (Get-Command dotnet -ErrorAction Stop).Source }

if (-not $OutputDirectory) { $OutputDirectory = Join-Path $repo 'artifacts' }
$releaseDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$stagingRoot = Join-Path $repo ('artifacts/package-' + [Guid]::NewGuid().ToString('N'))
$appDirectory = Join-Path $stagingRoot '省人社运维协同咨询工单工具'
$manualPath = Join-Path $repo "docs/操作手册/省人社运维协同咨询工单操作手册-v$version.pdf"
$manualName = '操作手册.pdf'
if (-not (Test-Path -LiteralPath $manualPath -PathType Leaf)) {
    $manualPath = Join-Path $repo "docs/操作手册/省人社运维协同咨询工单操作步骤-v$version.txt"
    $manualName = '操作步骤.txt'
}
if (-not (Test-Path -LiteralPath $manualPath -PathType Leaf)) {
    throw '缺少与版本对应的操作说明。'
}
New-Item -ItemType Directory -Path $appDirectory,$releaseDirectory -Force | Out-Null

& $dotnet publish $project -c Release -r win-x64 --self-contained true -o $appDirectory --nologo
if ($LASTEXITCODE -ne 0) { throw '省平台便携版构建失败。' }

$executable = Join-Path $appDirectory "$assemblyName.exe"
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw '省平台可执行文件未生成。' }
Copy-Item -LiteralPath $manualPath -Destination (Join-Path $appDirectory $manualName)

$zipName = "ProvincialConsultationTicket-v$version-win-x64.zip"
$temporaryZip = Join-Path $stagingRoot $zipName
[IO.Compression.ZipFile]::CreateFromDirectory(
    $appDirectory, $temporaryZip, [IO.Compression.CompressionLevel]::Optimal, $true)
$finalZip = Join-Path $releaseDirectory $zipName
[IO.File]::Move($temporaryZip, $finalZip, $true)
Get-Item -LiteralPath $finalZip | Select-Object FullName,Length
