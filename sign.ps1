param(
    [string]$ExePath = (Join-Path $PSScriptRoot 'dist\DeepSeekChat-win-x64\DeepSeekChat.exe')
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $ExePath)) {
    throw "找不到要签名的文件：$ExePath"
}

$thumbFile = Join-Path $PSScriptRoot 'signing-thumbprint.txt'
if (-not (Test-Path $thumbFile)) {
    Write-Warning "缺少 signing-thumbprint.txt，跳过签名"
    return
}

$thumbprint = (Get-Content $thumbFile -Raw).Trim()
$cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Thumbprint -eq $thumbprint } | Select-Object -First 1
if (-not $cert) {
    Write-Warning "当前用户证书存储里找不到证书 $thumbprint，跳过签名"
    return
}

$timestampServer = "http://timestamp.digicert.com"
try {
    $signature = Set-AuthenticodeSignature -FilePath $ExePath -Certificate $cert -HashAlgorithm SHA256 -TimestampServer $timestampServer
} catch {
    Write-Warning "时间戳服务不可用，改为不带时间戳签名：$($_.Exception.Message)"
    $signature = Set-AuthenticodeSignature -FilePath $ExePath -Certificate $cert -HashAlgorithm SHA256
}
if ($signature.Status -ne 'Valid') {
    throw "签名失败：$($signature.Status) / $($signature.StatusMessage)"
}

Unblock-File -Path $ExePath -ErrorAction SilentlyContinue
Write-Host "已签名：$ExePath"
Write-Host "发行商：$($cert.Subject)"
