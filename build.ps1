<#
  构建 / 发布 DeepSeek Chat CE

  用法：
    .\build.ps1                  # Debug 构建
    .\build.ps1 -Publish         # 发布自包含 win-x64（exe + dll）
    .\build.ps1 -Publish -Runtime win-arm64 -OutDir dist\arm64
#>
[CmdletBinding()]
param(
  [switch]$Publish,
  [string]$Runtime = 'win-x64',
  [string]$OutDir = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

# .NET 的“环境”可以放在 C 盘，但 NuGet 缓存、obj/bin、发布产物都留在工程目录
$env:DOTNET_CLI_HOME = Join-Path $root '.dotnet-home'
$env:NUGET_PACKAGES = Join-Path $root '.nuget-packages'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
New-Item -ItemType Directory -Force -Path $env:DOTNET_CLI_HOME, $env:NUGET_PACKAGES | Out-Null

# 优先用用户目录下的 .NET 10 SDK（dotnet-install 的默认位置）
$dotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) {
  $command = Get-Command dotnet -ErrorAction SilentlyContinue
  if (-not $command) {
    throw '找不到 dotnet。请先安装 .NET 10 SDK：https://dotnet.microsoft.com/download'
  }
  $dotnet = $command.Source
}

$project = Join-Path $root 'src\DeepSeekChat.App\DeepSeekChat.App.csproj'
if (-not (Test-Path $project)) {
  throw "找不到项目文件：$project"
}

if ($Publish) {
  if (-not $OutDir) {
    $OutDir = Join-Path $root "dist\DeepSeekChat-$Runtime"
  }

  & $dotnet publish $project -c Release -r $Runtime --self-contained true -o $OutDir -p:PublishSingleFile=false -p:DebugType=none
  if ($LASTEXITCODE -ne 0) {
    throw "发布失败（exit $LASTEXITCODE）"
  }

  # 便携模式：数据写在程序目录的 data\ 下，不落到 C 盘
  New-Item -ItemType File -Force -Path (Join-Path $OutDir 'portable.txt') | Out-Null
  $licenseDir = Join-Path $root "licenses"
  if (Test-Path $licenseDir) {
    $targetLicenseDir = Join-Path $OutDir "licenses"
    New-Item -ItemType Directory -Force -Path $targetLicenseDir | Out-Null
    Copy-Item (Join-Path $licenseDir "*") $targetLicenseDir -Recurse -Force
  }
  Copy-Item (Join-Path $root "LICENSE") (Join-Path $OutDir "LICENSE.txt") -Force
  Copy-Item (Join-Path $root "THIRD_PARTY_NOTICES.md") (Join-Path $OutDir "THIRD_PARTY_NOTICES.md") -Force

  Write-Host "发布完成：$OutDir"

  $signScript = Join-Path $root "sign.ps1"
  if (Test-Path $signScript) {
    & $signScript -ExePath (Join-Path $OutDir "DeepSeekChat.exe")
  }
} else {
  & $dotnet build $project -c Debug -nodeReuse:false
  if ($LASTEXITCODE -ne 0) {
    throw "构建失败（exit $LASTEXITCODE）"
  }
}
