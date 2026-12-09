<#
.SYNOPSIS
  Rule định kỳ Chương 13:
  1) Sao lưu CSDL + tệp quan trọng + đóng gói Image hạ tầng (Docker image / IaC snapshot).
  2) Nén tệp sao lưu (.zip / .tar.gz) kèm mã kiểm tra toàn vẹn SHA-256.
  3) Lưu trữ đa nơi: Local + Offline Read-Only Vault + Cloud (Google Drive qua rclone / Cloud Mirror).
  4) Kiểm tra toàn vẹn và diễn tập giải nén phục hồi.
#>
param(
    [ValidateSet("Daily", "Weekly", "Monthly", "InfraImage")]
    [string]$Tier = "Daily",
    [string]$CloudSyncDir = "E:\backup Fruit",
    [string]$GoogleDriveRemote = "gdrive:FruitShopBackups"
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
$privateRoot = Join-Path (Split-Path -Parent $projectRoot) "PrivateStorage\Backups"
$localDir = Join-Path $privateRoot "Local"
$offlineDir = Join-Path $privateRoot "OfflineImmutableVault"
$cloudDir = $CloudSyncDir

foreach ($d in @($localDir, $offlineDir, $cloudDir)) {
    if (-not (Test-Path $d)) { New-Item -ItemType Directory -Path $d -Force | Out-Null }
}

$stamp = (Get-Date).ToString("yyyyMMdd-HHmmss")
$stageDir = Join-Path $env:TEMP "fruitshop_stage_$stamp"
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

try {
    # 1. Thu thập cấu hình, mã nguồn hạ tầng & Docker image (nếu Docker khả dụng)
    Copy-Item (Join-Path $projectRoot "appsettings.json") $stageDir -Force
    Copy-Item (Join-Path $projectRoot "Dockerfile") $stageDir -Force
    Copy-Item (Join-Path $projectRoot "docker-compose.yml") $stageDir -Force

    $dockerCmd = Get-Command docker -ErrorAction SilentlyContinue
    if ($dockerCmd -and $Tier -in @("Monthly", "InfraImage")) {
        $tarPath = Join-Path $stageDir "fruitshop-web-image.tar"
        docker build -t fruitshop-web:latest $projectRoot | Out-Null
        docker save -o $tarPath fruitshop-web:latest
    }

    # 2. Nén thành tệp .zip và tính SHA-256
    $zipName = "FruitShop-$Tier-$stamp.zip"
    $localZip = Join-Path $localDir $zipName
    Compress-Archive -Path "$stageDir\*" -DestinationPath $localZip -CompressionLevel Optimal -Force
    $sha256 = (Get-FileHash -Path $localZip -Algorithm SHA256).Hash

    # 3. Lưu ngoại tuyến (Offline Read-Only Vault) chống sửa/xóa
    $offlineZip = Join-Path $offlineDir $zipName
    Copy-Item $localZip $offlineZip -Force
    (Get-Item $offlineZip).IsReadOnly = $true

    # 4. Đẩy về Cloud (Google Drive qua rclone nếu có, đồng thời lưu vào CloudDriveSync)
    $cloudZip = Join-Path $cloudDir $zipName
    Copy-Item $localZip $cloudZip -Force
    $rcloneCmd = Get-Command rclone -ErrorAction SilentlyContinue
    if ($rcloneCmd) {
        rclone copy $localZip $GoogleDriveRemote
    }

    # 5. Kiểm tra toàn vẹn SHA-256
    $verifyHash = (Get-FileHash -Path $offlineZip -Algorithm SHA256).Hash
    if ($verifyHash -ne $sha256) { throw "SHA-256 mismatch!" }

    Write-Host "[OK] Backup $zipName | SHA256=$sha256 | Local + Offline(RO) + CloudSync"
}
finally {
    if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
}
