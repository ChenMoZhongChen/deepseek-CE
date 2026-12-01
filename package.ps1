param(
    [string]$Version = '0.1.0',
    [switch]$SkipAppBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$appDir = Join-Path $root 'dist\DeepSeekChat-win-x64'
$setupProject = Join-Path $root 'installer\DeepSeekCE.Setup\DeepSeekCE.Setup.csproj'
$payloadPath = Join-Path $root 'installer\DeepSeekCE.Setup\payload.zip'
$setupOut = Join-Path $root 'dist\setup'
$uninstallProject = Join-Path $root 'installer\DeepSeekCE.Uninstall\DeepSeekCE.Uninstall.csproj'
$uninstallOut = Join-Path $root 'dist\uninstall'
$sourceDir = Join-Path $root "release\DeepSeekCE-src-$Version"

$dotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) {
    $dotnet = 'dotnet'
}

Write-Host "== 1/5 build app =="
if (-not $SkipAppBuild) {
    & cmd.exe /c "`"$root\build.cmd`" -Publish"
    if ($LASTEXITCODE -ne 0) {
        throw "app publish failed (exit $LASTEXITCODE)"
    }
}

if (-not (Test-Path (Join-Path $appDir 'DeepSeekChat.exe'))) {
    throw "missing app output: $appDir"
}

Write-Host "== 2/5 build payload =="
if (Test-Path $payloadPath) {
    Remove-Item $payloadPath -Force
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::Open($payloadPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    $files = Get-ChildItem $appDir -Recurse -File | Where-Object {
        $_.FullName -notmatch '\\data(\\|$)' -and $_.Name -ne 'portable.txt'
    }

    foreach ($file in $files) {
        $relative = $file.FullName.Substring($appDir.Length + 1)
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip, $file.FullName, $relative, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
}
finally {
    $zip.Dispose()
}

Write-Host "== 3/5 build uninstaller =="
if (Test-Path $uninstallOut) {
    Remove-Item $uninstallOut -Recurse -Force
}

& $dotnet publish $uninstallProject -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -o $uninstallOut
if ($LASTEXITCODE -ne 0) {
    throw "uninstaller publish failed (exit $LASTEXITCODE)"
}

Copy-Item (Join-Path $uninstallOut 'DeepSeekCE-Uninstall.exe') `
    (Join-Path $root 'installer\DeepSeekCE.Setup\Uninstaller.exe') -Force

Write-Host "== 4/5 build setup =="
if (Test-Path $setupOut) {
    Remove-Item $setupOut -Recurse -Force
}

& $dotnet publish $setupProject -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=false `
    -p:IncludeNativeLibrariesForSelfExtract=false -o $setupOut
if ($LASTEXITCODE -ne 0) {
    throw "setup publish failed (exit $LASTEXITCODE)"
}

$setupExe = Join-Path $setupOut 'DeepSeekCE-Setup.exe'
& (Join-Path $root 'sign.ps1') -ExePath $setupExe
Copy-Item $setupExe (Join-Path $root 'dist\DeepSeekCE-Setup.exe') -Force

Copy-Item (Join-Path $root 'LICENSE') (Join-Path $root 'dist\LICENSE.txt') -Force
Copy-Item (Join-Path $root 'THIRD_PARTY_NOTICES.md') (Join-Path $root 'dist\THIRD_PARTY_NOTICES.md') -Force
$distLicenses = Join-Path $root 'dist\licenses'
New-Item -ItemType Directory -Force -Path $distLicenses | Out-Null
Copy-Item (Join-Path $root 'licenses\*') $distLicenses -Recurse -Force
Write-Host "== 5/5 export source =="
if (Test-Path $sourceDir) {
    Remove-Item $sourceDir -Recurse -Force
}

New-Item -ItemType Directory -Force -Path $sourceDir | Out-Null

function Copy-SourceTree($from, $to, [string[]]$excludeDirs, [string[]]$excludeFiles) {
    if (-not (Test-Path $to)) {
        New-Item -ItemType Directory -Force -Path $to | Out-Null
    }

    $arguments = @($from, $to, '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/NP')
    if ($excludeDirs.Count -gt 0) { $arguments += @('/XD') + $excludeDirs }
    if ($excludeFiles.Count -gt 0) { $arguments += @('/XF') + $excludeFiles }
    & robocopy @arguments | Out-Null
    if ($LASTEXITCODE -ge 8) {
        throw "source copy failed: $from"
    }
}

Copy-SourceTree (Join-Path $root 'src\DeepSeekChat.App') (Join-Path $sourceDir 'src\DeepSeekChat.App') @('bin', 'obj', 'wwwroot') @()
Copy-SourceTree (Join-Path $root 'frontend') (Join-Path $sourceDir 'frontend') @('node_modules', 'dist') @('licenses.json')
Copy-SourceTree (Join-Path $root 'installer\DeepSeekCE.Setup') (Join-Path $sourceDir 'installer\DeepSeekCE.Setup') @('bin', 'obj') @('payload.zip', 'Uninstaller.exe')
Copy-SourceTree (Join-Path $root 'installer\DeepSeekCE.Uninstall') (Join-Path $sourceDir 'installer\DeepSeekCE.Uninstall') @('bin', 'obj') @()
Copy-SourceTree (Join-Path $root 'licenses') (Join-Path $sourceDir 'licenses') @() @()

$topFiles = @(
    'README.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md', 'global.json', 'DeepSeekChat.slnx',
    'build.cmd', 'build.ps1', 'run.cmd', 'run.ps1', 'sign.ps1', 'sign.cmd', 'package.ps1', 'package.cmd', '.gitignore'
)
foreach ($name in $topFiles) {
    $from = Join-Path $root $name
    if (Test-Path $from) {
        Copy-Item $from (Join-Path $sourceDir $name) -Force
    }
}

$sourceZip = Join-Path $root "release\DeepSeekCE-src-$Version.zip"
if (Test-Path $sourceZip) {
    Remove-Item $sourceZip -Force
}

[System.IO.Compression.ZipFile]::CreateFromDirectory($sourceDir, $sourceZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Write-Host "done: dist\DeepSeekCE-Setup.exe"
