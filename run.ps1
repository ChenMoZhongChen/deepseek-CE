<#
  启动开发版（Debug）。
  先用 .\build.ps1 构建，或直接运行本脚本（会自动构建）。
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

& (Join-Path $root 'build.ps1')

$dotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) {
  $dotnet = (Get-Command dotnet -ErrorAction Stop).Source
}

$dll = Join-Path $root 'src\DeepSeekChat.App\bin\Debug\net10.0-windows\DeepSeekChat.dll'
if (-not (Test-Path $dll)) {
  throw "找不到构建产物：$dll"
}

& $dotnet $dll @args
