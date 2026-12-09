using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CloudinaryDotNet;
using CloudinaryDotNet.Actions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace FruitShop.Services
{
    public sealed class BackupJobRecord
    {
        public long Id { get; set; }
        public string BackupCode { get; set; } = "";
        public string ScheduleTier { get; set; } = "";
        public string Scope { get; set; } = "";
        public DateTime CreatedAtUtc { get; set; }
        public string CompressedFileName { get; set; } = "";
        public long FileSizeBytes { get; set; }
        public string Sha256Hash { get; set; } = "";
        public string LocalPath { get; set; } = "";
        public string OfflineVaultPath { get; set; } = "";
        public string CloudStatus { get; set; } = "";
        public string CloudLocation { get; set; } = "";
        public string IntegrityStatus { get; set; } = "";
        public DateTime? LastVerifiedAtUtc { get; set; }
        public string RestoreTestStatus { get; set; } = "";
        public DateTime? LastRestoreTestAtUtc { get; set; }
        public string? RestoreTestDetail { get; set; }
        public string TriggeredBy { get; set; } = "";
    }

    public sealed class BackupScheduleRecord
    {
        public string Tier { get; set; } = "";
        public string CronDescription { get; set; } = "";
        public int RetentionDays { get; set; }
        public string CompressFormat { get; set; } = "ZIP+SHA256";
        public bool PushToCloud { get; set; } = true;
        public bool AutoVerifyRestore { get; set; } = true;
        public bool IsEnabled { get; set; } = true;
        public DateTime? LastRunUtc { get; set; }
        public DateTime? NextRunUtc { get; set; }
    }

    public sealed class BackupSummaryStats
    {
        public int TotalBackups { get; set; }
        public int VerifiedCount { get; set; }
        public int RestorePassedCount { get; set; }
        public int CloudSyncedCount { get; set; }
        public long TotalSizeBytes { get; set; }
        public string LocalRoot { get; set; } = "";
        public string OfflineVaultRoot { get; set; } = "";
        public string CloudMirrorRoot { get; set; } = "";
        public string CloudProvider { get; set; } = "";
    }

    /// <summary>
    /// Dịch vụ Sao lưu & Phục hồi dữ liệu (Chương 13):
    /// - Sao lưu định kỳ Daily / Weekly / Monthly & Image hạ tầng (Dockerfile / IaC).
    /// - Nén ZIP + SHA-256 và lưu đa nơi: Local + Offline Read-Only Vault + Cloud (Google Drive Sync / rclone / Cloudinary).
    /// - Kiểm tra toàn vẹn SHA-256 đa nơi và diễn tập phục hồi cách ly (Restore Drill).
    /// </summary>
    public sealed class BackupRecoveryService
    {
        private readonly string? _connectionString;
        private readonly string _contentRoot;
        private readonly string _localRoot;
        private readonly string _offlineRoot;
        private readonly string _cloudRoot;
        private readonly string _restoreDrillRoot;
        private readonly string _cloudProvider;
        private readonly string _gdriveRemote;
        private readonly bool _autoCloudinary;
        private readonly Cloudinary? _cloudinary;
        private readonly SemaphoreSlim _jobLock = new(1, 1);

        public BackupRecoveryService(IConfiguration configuration, IHostEnvironment env)
        {
            _contentRoot = env.ContentRootPath;
            var rawConn = configuration.GetConnectionString("MyProductDb");
            if (!string.IsNullOrWhiteSpace(rawConn))
            {
                var csb = new SqlConnectionStringBuilder(rawConn) { ConnectTimeout = 3 };
                _connectionString = csb.ConnectionString;
            }

            var sec = configuration.GetSection("BackupPolicy");
            _localRoot = ResolvePath(sec["LocalBackupRoot"] ?? "..\\PrivateStorage\\Backups\\Local");
            _offlineRoot = ResolvePath(sec["OfflineVaultRoot"] ?? "..\\PrivateStorage\\Backups\\OfflineImmutableVault");
            _cloudRoot = ResolvePath(sec["CloudMirrorRoot"] ?? "..\\PrivateStorage\\Backups\\CloudDriveSync");
            _restoreDrillRoot = Path.Combine(Directory.GetParent(_localRoot)?.FullName ?? _localRoot, "RestoreDrill");

            _cloudProvider = sec["CloudProvider"] ?? "Google Drive Sync + Cloudinary Raw Vault";
            _gdriveRemote = sec["GoogleDriveRemote"] ?? "gdrive:FruitShopBackups";
            _autoCloudinary = sec.GetValue("AutoUploadToCloudinary", false);

            var cloudName = configuration["CloudinarySettings:CloudName"];
            var apiKey = configuration["CloudinarySettings:ApiKey"];
            var apiSecret = configuration["CloudinarySettings:ApiSecret"];
            if (!string.IsNullOrWhiteSpace(cloudName) && !string.IsNullOrWhiteSpace(apiKey) && !string.IsNullOrWhiteSpace(apiSecret))
            {
                _cloudinary = new Cloudinary(new Account(cloudName, apiKey, apiSecret));
            }

            Directory.CreateDirectory(_localRoot);
            Directory.CreateDirectory(_offlineRoot);
            Directory.CreateDirectory(_cloudRoot);
            Directory.CreateDirectory(_restoreDrillRoot);
        }

        private string ResolvePath(string configured)
            => Path.IsPathRooted(configured) ? configured : Path.GetFullPath(Path.Combine(_contentRoot, configured));

        public async Task<BackupJobRecord> CreateBackupAsync(
            string tier = "Manual",
            string triggeredBy = "Admin",
            bool pushToCloud = true,
            bool verifyRestoreImmediately = true)
        {
            await _jobLock.WaitAsync();
            var nowUtc = DateTime.UtcNow;
            var stamp = nowUtc.AddHours(7).ToString("yyyyMMdd-HHmmss");
            var safeTier = string.IsNullOrWhiteSpace(tier) ? "Manual" : tier.Trim();
            var backupCode = $"FS-{safeTier.ToUpperInvariant()}-{stamp}";
            var zipName = $"{backupCode}.zip";
            var stageDir = Path.Combine(_restoreDrillRoot, $"_stage_{backupCode}");

            try
            {
                Directory.CreateDirectory(stageDir);

                // 1. Xuất dữ liệu CSDL (Snapshot JSON chuẩn + thử BACKUP DATABASE SQL Server nếu được phép)
                var dbDir = Path.Combine(stageDir, "database");
                Directory.CreateDirectory(dbDir);
                var snapshotSummary = await ExportDatabaseSnapshotAsync(dbDir);

                // 2. Sao lưu cấu hình, khóa bảo mật & nhật ký an ninh quan trọng
                var configDir = Path.Combine(stageDir, "config");
                Directory.CreateDirectory(configDir);
                CopyIfExists(Path.Combine(_contentRoot, "appsettings.json"), Path.Combine(configDir, "appsettings.json"));
                CopyIfExists(Path.Combine(_contentRoot, "web.config"), Path.Combine(configDir, "web.config"));
                CopyIfExists(Path.Combine(_contentRoot, "Program.cs"), Path.Combine(configDir, "Program.cs"));
                CopyIfExists(Path.Combine(_contentRoot, "FruitShop.csproj"), Path.Combine(configDir, "FruitShop.csproj"));

                var keysDir = Path.GetFullPath(Path.Combine(_contentRoot, "..", "Keys"));
                if (Directory.Exists(keysDir))
                {
                    CopyDirectorySafe(keysDir, Path.Combine(stageDir, "keys"));
                }

                var secLogsDir = Path.GetFullPath(Path.Combine(_contentRoot, "..", "PrivateStorage", "SecurityLogs"));
                if (Directory.Exists(secLogsDir))
                {
                    CopyDirectorySafe(secLogsDir, Path.Combine(stageDir, "security_logs"));
                }

                // 3. Sao lưu hạ tầng theo Image / IaC (Dockerfile, docker-compose, script rule)
                var infraDir = Path.Combine(stageDir, "infrastructure_image");
                Directory.CreateDirectory(infraDir);
                CopyIfExists(Path.Combine(_contentRoot, "Dockerfile"), Path.Combine(infraDir, "Dockerfile"));
                CopyIfExists(Path.Combine(_contentRoot, "Dockerfile.sandbox"), Path.Combine(infraDir, "Dockerfile.sandbox"));
                CopyIfExists(Path.Combine(_contentRoot, "docker-compose.yml"), Path.Combine(infraDir, "docker-compose.yml"));
                CopyIfExists(Path.Combine(_contentRoot, "Deploy", "backup_infra_and_cloud_rule.ps1"), Path.Combine(infraDir, "backup_infra_and_cloud_rule.ps1"));

                var dockerImageCaptured = false;
                if (safeTier is "Monthly" or "InfraImage")
                {
                    dockerImageCaptured = TryExportDockerImageTar(Path.Combine(infraDir, "fruitshop-web-image.tar"));
                }

                var manifest = new
                {
                    BackupCode = backupCode,
                    Tier = safeTier,
                    CreatedAtUtc = nowUtc,
                    TriggeredBy = triggeredBy,
                    DatabaseSnapshot = snapshotSummary,
                    DockerImageTarIncluded = dockerImageCaptured,
                    StorageStrategy = "3-2-1 (Local + Offline Immutable Vault + Cloud Mirror/Drive)"
                };
                await File.WriteAllTextAsync(
                    Path.Combine(stageDir, "backup_manifest.json"),
                    JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
                    Encoding.UTF8);

                // 4. Nén ZIP mức Optimal & tính SHA-256
                var localZipPath = Path.Combine(_localRoot, zipName);
                if (File.Exists(localZipPath)) File.Delete(localZipPath);
                ZipFile.CreateFromDirectory(stageDir, localZipPath, CompressionLevel.Optimal, includeBaseDirectory: false);

                var fileInfo = new FileInfo(localZipPath);
                var sha256 = ComputeSha256(localZipPath);

                // 5. Lưu trữ ngoại tuyến (Offline Read-Only Vault) chống ransomware sửa/xóa
                var offlineZipPath = Path.Combine(_offlineRoot, zipName);
                if (File.Exists(offlineZipPath))
                {
                    File.SetAttributes(offlineZipPath, FileAttributes.Normal);
                    File.Delete(offlineZipPath);
                }
                File.Copy(localZipPath, offlineZipPath, overwrite: true);
                File.SetAttributes(offlineZipPath, FileAttributes.ReadOnly);

                // 6. Đẩy về Cloud (Google Drive Sync Mirror + rclone / Cloudinary nếu bật)
                var cloudZipPath = Path.Combine(_cloudRoot, zipName);
                var cloudStatus = "Disabled";
                var cloudLocation = cloudZipPath;
                if (pushToCloud)
                {
                    File.Copy(localZipPath, cloudZipPath, overwrite: true);
                    cloudStatus = "Synced (Google Drive Desktop)";

                    if (TryPushWithRclone(localZipPath))
                    {
                        cloudStatus = "Uploaded (Google Drive rclone)";
                        cloudLocation = $"{_gdriveRemote}/{zipName}";
                    }
                    else if (_autoCloudinary && _cloudinary != null && fileInfo.Length <= 9_500_000)
                    {
                        var cloudUrl = await TryUploadCloudinaryRawAsync(localZipPath, backupCode);
                        if (!string.IsNullOrWhiteSpace(cloudUrl))
                        {
                            cloudStatus = "Uploaded (Cloudinary Cloud)";
                            cloudLocation = cloudUrl;
                        }
                    }
                }

                var scope = safeTier == "InfraImage"
                    ? "Infra Image (Dockerfile + Compose + IaC + Config)"
                    : "Full (SQL Snapshot + Config + Keys + Logs + Infra Image)";

                var record = new BackupJobRecord
                {
                    BackupCode = backupCode,
                    ScheduleTier = safeTier,
                    Scope = scope,
                    CreatedAtUtc = nowUtc,
                    CompressedFileName = zipName,
                    FileSizeBytes = fileInfo.Length,
                    Sha256Hash = sha256,
                    LocalPath = localZipPath,
                    OfflineVaultPath = offlineZipPath,
                    CloudStatus = cloudStatus,
                    CloudLocation = cloudLocation,
                    IntegrityStatus = "Verified",
                    LastVerifiedAtUtc = nowUtc,
                    RestoreTestStatus = "NotTested",
                    TriggeredBy = triggeredBy
                };

                record.Id = await InsertBackupJobAsync(record);
                await UpdateScheduleLastRunAsync(safeTier, nowUtc);

                if (verifyRestoreImmediately && record.Id > 0)
                {
                    await VerifyIntegrityAndRestoreDrillInternalAsync(record, triggeredBy);
                    record = (await GetBackupJobsAsync()).FirstOrDefault(j => j.Id == record.Id) ?? record;
                }

                return record;
            }
            finally
            {
                try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true); } catch { }
                _jobLock.Release();
            }
        }

        public async Task<(bool Success, string Message)> VerifyIntegrityAndRestoreDrillAsync(long jobId, string actorEmail)
        {
            await _jobLock.WaitAsync();
            try
            {
                var job = (await GetBackupJobsAsync()).FirstOrDefault(j => j.Id == jobId);
                if (job == null) return (false, "Không tìm thấy bản sao lưu.");
                return await VerifyIntegrityAndRestoreDrillInternalAsync(job, actorEmail);
            }
            finally
            {
                _jobLock.Release();
            }
        }

        private async Task<(bool Success, string Message)> VerifyIntegrityAndRestoreDrillInternalAsync(BackupJobRecord job, string actorEmail)
        {
            var nowUtc = DateTime.UtcNow;
            var drillDir = Path.Combine(_restoreDrillRoot, $"drill_{job.BackupCode}_{nowUtc:HHmmss}");

            try
            {
                if (!File.Exists(job.LocalPath))
                {
                    await UpdateVerificationResultAsync(job.Id, "Missing", "Failed", "Không tìm thấy tệp ZIP tại kho Local.", nowUtc);
                    return (false, "Không tìm thấy tệp sao lưu tại kho Local.");
                }

                // 1. Kiểm tra toàn vẹn SHA-256 trên cả Local và Offline Vault
                var localHash = ComputeSha256(job.LocalPath);
                var hashOk = string.Equals(localHash, job.Sha256Hash, StringComparison.OrdinalIgnoreCase);

                var offlineOk = File.Exists(job.OfflineVaultPath) &&
                                string.Equals(ComputeSha256(job.OfflineVaultPath), job.Sha256Hash, StringComparison.OrdinalIgnoreCase);

                if (!hashOk || !offlineOk)
                {
                    var detail = $"Sai lệch checksum SHA-256 (LocalOK={hashOk}, OfflineVaultOK={offlineOk}).";
                    await UpdateVerificationResultAsync(job.Id, "Corrupted", "Failed", detail, nowUtc);
                    return (false, detail);
                }

                // 2. Diễn tập giải nén & phục hồi trong vùng cách ly (Restore Drill)
                Directory.CreateDirectory(drillDir);
                ZipFile.ExtractToDirectory(job.LocalPath, drillDir, overwriteFiles: true);

                var manifestPath = Path.Combine(drillDir, "backup_manifest.json");
                var dbSnapPath = Path.Combine(drillDir, "database", "database_snapshot.json");
                var dockerPath = Path.Combine(drillDir, "infrastructure_image", "Dockerfile");

                if (!File.Exists(manifestPath) || !File.Exists(dbSnapPath) || !File.Exists(dockerPath))
                {
                    var missingMsg = "Giải nén thành công nhưng thiếu thành phần thiết yếu (manifest / db_snapshot / Dockerfile).";
                    await UpdateVerificationResultAsync(job.Id, "Verified", "Failed", missingMsg, nowUtc);
                    return (false, missingMsg);
                }

                using var snapDoc = JsonDocument.Parse(await File.ReadAllTextAsync(dbSnapPath));
                int tableCount = 0;
                int totalRows = 0;
                if (snapDoc.RootElement.TryGetProperty("Tables", out var tablesEl))
                {
                    foreach (var prop in tablesEl.EnumerateObject())
                    {
                        tableCount++;
                        if (prop.Value.ValueKind == JsonValueKind.Array)
                        {
                            totalRows += prop.Value.GetArrayLength();
                        }
                    }
                }

                var okDetail = $"Toàn vẹn SHA-256 (Local + Offline Read-Only Vault) & Diễn tập phục hồi thành công {tableCount} bảng / {totalRows} bản ghi + Dockerfile hạ tầng (bởi {actorEmail}).";
                await UpdateVerificationResultAsync(job.Id, "Verified", "Passed", okDetail, nowUtc);
                return (true, okDetail);
            }
            catch (Exception ex)
            {
                var err = $"Lỗi diễn tập phục hồi: {ex.Message}";
                await UpdateVerificationResultAsync(job.Id, "Corrupted", "Failed", err, nowUtc);
                return (false, err);
            }
            finally
            {
                try { if (Directory.Exists(drillDir)) Directory.Delete(drillDir, true); } catch { }
            }
        }

        public async Task<List<BackupJobRecord>> GetBackupJobsAsync(int limit = 100)
        {
            var list = new List<BackupJobRecord>();
            if (string.IsNullOrWhiteSpace(_connectionString)) return list;

            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT TOP (@limit)
                        id, backup_code, schedule_tier, scope, created_at_utc,
                        compressed_file_name, file_size_bytes, sha256_hash,
                        local_path, offline_vault_path, cloud_status, cloud_location,
                        integrity_status, last_verified_at_utc,
                        restore_test_status, last_restore_test_at_utc, restore_test_detail, triggered_by
                    FROM dbo.backup_jobs
                    ORDER BY id DESC";
                cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 10, 300));

                using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    list.Add(new BackupJobRecord
                    {
                        Id = r.GetInt64(0),
                        BackupCode = r.GetString(1),
                        ScheduleTier = r.GetString(2),
                        Scope = r.GetString(3),
                        CreatedAtUtc = r.GetDateTime(4),
                        CompressedFileName = r.GetString(5),
                        FileSizeBytes = r.GetInt64(6),
                        Sha256Hash = r.GetString(7),
                        LocalPath = r.GetString(8),
                        OfflineVaultPath = r.GetString(9),
                        CloudStatus = r.GetString(10),
                        CloudLocation = r.GetString(11),
                        IntegrityStatus = r.GetString(12),
                        LastVerifiedAtUtc = r.IsDBNull(13) ? null : r.GetDateTime(13),
                        RestoreTestStatus = r.GetString(14),
                        LastRestoreTestAtUtc = r.IsDBNull(15) ? null : r.GetDateTime(15),
                        RestoreTestDetail = r.IsDBNull(16) ? null : r.GetString(16),
                        TriggeredBy = r.GetString(17)
                    });
                }
            }
            catch { }

            return list;
        }

        public async Task<List<BackupScheduleRecord>> GetSchedulesAsync()
        {
            var list = new List<BackupScheduleRecord>();
            if (string.IsNullOrWhiteSpace(_connectionString)) return list;

            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT tier, cron_description, retention_days, compress_format, push_to_cloud, auto_verify_restore, is_enabled, last_run_utc, next_run_utc
                    FROM dbo.backup_schedules
                    ORDER BY CASE tier WHEN N'Daily' THEN 1 WHEN N'Weekly' THEN 2 ELSE 3 END";
                using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    list.Add(new BackupScheduleRecord
                    {
                        Tier = r.GetString(0),
                        CronDescription = r.GetString(1),
                        RetentionDays = r.GetInt32(2),
                        CompressFormat = r.GetString(3),
                        PushToCloud = r.GetBoolean(4),
                        AutoVerifyRestore = r.GetBoolean(5),
                        IsEnabled = r.GetBoolean(6),
                        LastRunUtc = r.IsDBNull(7) ? null : r.GetDateTime(7),
                        NextRunUtc = r.IsDBNull(8) ? null : r.GetDateTime(8)
                    });
                }
            }
            catch { }

            return list;
        }

        public async Task UpdateScheduleAsync(string tier, int retentionDays, bool pushToCloud, bool autoVerifyRestore, bool isEnabled)
        {
            if (string.IsNullOrWhiteSpace(_connectionString)) return;
            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE dbo.backup_schedules
                    SET retention_days = @ret,
                        push_to_cloud = @cloud,
                        auto_verify_restore = @verify,
                        is_enabled = @en
                    WHERE tier = @tier";
                cmd.Parameters.AddWithValue("@ret", Math.Clamp(retentionDays, 1, 3650));
                cmd.Parameters.AddWithValue("@cloud", pushToCloud);
                cmd.Parameters.AddWithValue("@verify", autoVerifyRestore);
                cmd.Parameters.AddWithValue("@en", isEnabled);
                cmd.Parameters.AddWithValue("@tier", tier.Trim());
                await cmd.ExecuteNonQueryAsync();
            }
            catch { }
        }

        public async Task<BackupSummaryStats> GetSummaryStatsAsync()
        {
            var jobs = await GetBackupJobsAsync(200);
            return new BackupSummaryStats
            {
                TotalBackups = jobs.Count,
                VerifiedCount = jobs.Count(j => j.IntegrityStatus == "Verified"),
                RestorePassedCount = jobs.Count(j => j.RestoreTestStatus == "Passed"),
                CloudSyncedCount = jobs.Count(j => j.CloudStatus.StartsWith("Synced", StringComparison.OrdinalIgnoreCase) || j.CloudStatus.StartsWith("Uploaded", StringComparison.OrdinalIgnoreCase)),
                TotalSizeBytes = jobs.Sum(j => j.FileSizeBytes),
                LocalRoot = _localRoot,
                OfflineVaultRoot = _offlineRoot,
                CloudMirrorRoot = _cloudRoot,
                CloudProvider = _cloudProvider
            };
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "All export queries are compile-time constant SQL statements with zero user input.")]
        private async Task<object> ExportDatabaseSnapshotAsync(string dbDir)
        {
            var tablesData = new Dictionary<string, List<Dictionary<string, object?>>>();
            var counts = new Dictionary<string, int>();
            bool sqlBakCreated = false;
            string sqlBakNote = "Portable JSON Snapshot";

            if (!string.IsNullOrWhiteSpace(_connectionString))
            {
                try
                {
                    using var conn = new SqlConnection(_connectionString);
                    await conn.OpenAsync();

                    // Thử xuất .bak SQL Server gốc nếu tài khoản dịch vụ SQL Server có quyền ghi
                    try
                    {
                        var bakPath = Path.Combine(dbDir, "fruit_shop.bak");
                        using var bakCmd = conn.CreateCommand();
                        bakCmd.CommandTimeout = 30;
                        bakCmd.CommandText = "BACKUP DATABASE [fruit_shop] TO DISK = @p WITH INIT, COPY_ONLY";
                        bakCmd.Parameters.AddWithValue("@p", bakPath);
                        await bakCmd.ExecuteNonQueryAsync();
                        sqlBakCreated = File.Exists(bakPath);
                        if (sqlBakCreated) sqlBakNote = "SQL Server .BAK + Portable JSON Snapshot";
                    }
                    catch
                    {
                        sqlBakNote = "Portable JSON Snapshot (SQL Service account restricted local path)";
                    }

                    var targetTables = new[]
                    {
                        "roles", "users", "categories", "suppliers", "products",
                        "orders", "order_items", "coupons", "security_incidents",
                        "activity_audit_logs", "ddos_geo_events"
                    };

                    foreach (var tbl in targetTables)
                    {
                        var rows = new List<Dictionary<string, object?>>();
                        try
                        {
                            using var cmd = conn.CreateCommand();
                            cmd.CommandText = tbl switch
                            {
                                "roles" => "SELECT * FROM dbo.roles",
                                "users" => "SELECT id, role_id, full_name, email, status, is_verified, two_factor_enabled, created_at FROM dbo.users",
                                "categories" => "SELECT * FROM dbo.categories",
                                "suppliers" => "SELECT * FROM dbo.suppliers",
                                "products" => "SELECT * FROM dbo.products",
                                "orders" => "SELECT TOP 500 * FROM dbo.orders ORDER BY id DESC",
                                "order_items" => "SELECT TOP 1000 * FROM dbo.order_items ORDER BY id DESC",
                                "coupons" => "SELECT * FROM dbo.coupons",
                                "security_incidents" => "SELECT TOP 200 * FROM dbo.security_incidents ORDER BY id DESC",
                                "activity_audit_logs" => "SELECT TOP 300 * FROM dbo.activity_audit_logs ORDER BY id DESC",
                                "ddos_geo_events" => "SELECT TOP 300 * FROM dbo.ddos_geo_events ORDER BY id DESC",
                                _ => ""
                            };
                            if (string.IsNullOrEmpty(cmd.CommandText)) continue;

                            using var r = await cmd.ExecuteReaderAsync();
                            while (await r.ReadAsync())
                            {
                                var row = new Dictionary<string, object?>();
                                for (int i = 0; i < r.FieldCount; i++)
                                {
                                    row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
                                }
                                rows.Add(row);
                            }
                        }
                        catch { }

                        tablesData[tbl] = rows;
                        counts[tbl] = rows.Count;
                    }
                }
                catch { }
            }

            var snapshot = new
            {
                Database = "fruit_shop",
                ExportedAtUtc = DateTime.UtcNow,
                SqlBakCreated = sqlBakCreated,
                Mode = sqlBakNote,
                RowCounts = counts,
                Tables = tablesData
            };

            await File.WriteAllTextAsync(
                Path.Combine(dbDir, "database_snapshot.json"),
                JsonSerializer.Serialize(snapshot),
                Encoding.UTF8);

            return new { sqlBakCreated, sqlBakNote, RowCounts = counts };
        }

        private async Task<long> InsertBackupJobAsync(BackupJobRecord rec)
        {
            if (string.IsNullOrWhiteSpace(_connectionString)) return 0;
            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO dbo.backup_jobs
                    (backup_code, schedule_tier, scope, created_at_utc, compressed_file_name, file_size_bytes, sha256_hash,
                     local_path, offline_vault_path, cloud_status, cloud_location, integrity_status, last_verified_at_utc,
                     restore_test_status, triggered_by)
                    VALUES
                    (@code, @tier, @scope, @ts, @fname, @size, @hash,
                     @local, @offline, @cstatus, @cloc, @istatus, @vts,
                     @rstatus, @by);
                    SELECT SCOPE_IDENTITY();";
                cmd.Parameters.AddWithValue("@code", rec.BackupCode);
                cmd.Parameters.AddWithValue("@tier", rec.ScheduleTier);
                cmd.Parameters.AddWithValue("@scope", rec.Scope);
                cmd.Parameters.AddWithValue("@ts", rec.CreatedAtUtc);
                cmd.Parameters.AddWithValue("@fname", rec.CompressedFileName);
                cmd.Parameters.AddWithValue("@size", rec.FileSizeBytes);
                cmd.Parameters.AddWithValue("@hash", rec.Sha256Hash);
                cmd.Parameters.AddWithValue("@local", rec.LocalPath);
                cmd.Parameters.AddWithValue("@offline", rec.OfflineVaultPath);
                cmd.Parameters.AddWithValue("@cstatus", rec.CloudStatus);
                cmd.Parameters.AddWithValue("@cloc", rec.CloudLocation);
                cmd.Parameters.AddWithValue("@istatus", rec.IntegrityStatus);
                cmd.Parameters.AddWithValue("@vts", (object?)rec.LastVerifiedAtUtc ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@rstatus", rec.RestoreTestStatus);
                cmd.Parameters.AddWithValue("@by", rec.TriggeredBy);
                var scalar = await cmd.ExecuteScalarAsync();
                return Convert.ToInt64(scalar);
            }
            catch
            {
                return 0;
            }
        }

        private async Task UpdateVerificationResultAsync(long jobId, string integrityStatus, string restoreStatus, string detail, DateTime verifiedAtUtc)
        {
            if (string.IsNullOrWhiteSpace(_connectionString)) return;
            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE dbo.backup_jobs
                    SET integrity_status = @istatus,
                        last_verified_at_utc = @ts,
                        restore_test_status = @rstatus,
                        last_restore_test_at_utc = @ts,
                        restore_test_detail = @detail
                    WHERE id = @id";
                cmd.Parameters.AddWithValue("@istatus", integrityStatus);
                cmd.Parameters.AddWithValue("@rstatus", restoreStatus);
                cmd.Parameters.AddWithValue("@detail", detail.Length > 500 ? detail.Substring(0, 500) : detail);
                cmd.Parameters.AddWithValue("@ts", verifiedAtUtc);
                cmd.Parameters.AddWithValue("@id", jobId);
                await cmd.ExecuteNonQueryAsync();
            }
            catch { }
        }

        private async Task UpdateScheduleLastRunAsync(string tier, DateTime nowUtc)
        {
            if (string.IsNullOrWhiteSpace(_connectionString)) return;
            if (tier is not ("Daily" or "Weekly" or "Monthly")) return;
            var next = tier switch
            {
                "Daily" => nowUtc.AddDays(1),
                "Weekly" => nowUtc.AddDays(7),
                _ => nowUtc.AddDays(30)
            };
            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE dbo.backup_schedules SET last_run_utc = @now, next_run_utc = @next WHERE tier = @tier";
                cmd.Parameters.AddWithValue("@now", nowUtc);
                cmd.Parameters.AddWithValue("@next", next);
                cmd.Parameters.AddWithValue("@tier", tier);
                await cmd.ExecuteNonQueryAsync();
            }
            catch { }
        }

        private async Task<string?> TryUploadCloudinaryRawAsync(string filePath, string backupCode)
        {
            if (_cloudinary == null) return null;
            try
            {
                using var stream = File.OpenRead(filePath);
                var uploadParams = new RawUploadParams
                {
                    File = new FileDescription(Path.GetFileName(filePath), stream),
                    Folder = "fruitshop/backups",
                    PublicId = backupCode,
                    Type = "authenticated",
                    Overwrite = true
                };
                var res = await _cloudinary.UploadAsync(uploadParams);
                return res?.SecureUrl?.ToString() ?? res?.PublicId;
            }
            catch
            {
                return null;
            }
        }

        private bool TryPushWithRclone(string localZipPath)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "rclone",
                    Arguments = $"copy \"{localZipPath}\" \"{_gdriveRemote}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi);
                if (proc == null) return false;
                proc.WaitForExit(15000);
                return proc.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        private bool TryExportDockerImageTar(string outputTarPath)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "docker",
                    Arguments = $"save -o \"{outputTarPath}\" fruitshop-web:latest",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi);
                if (proc == null) return false;
                proc.WaitForExit(10000);
                return proc.ExitCode == 0 && File.Exists(outputTarPath);
            }
            catch
            {
                return false;
            }
        }

        private static string ComputeSha256(string filePath)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            var hash = sha.ComputeHash(stream);
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        private static void CopyIfExists(string src, string dst)
        {
            if (File.Exists(src))
            {
                File.Copy(src, dst, overwrite: true);
            }
        }

        private static void CopyDirectorySafe(string srcDir, string dstDir)
        {
            Directory.CreateDirectory(dstDir);
            foreach (var file in Directory.GetFiles(srcDir))
            {
                try { File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), true); } catch { }
            }
        }
    }
}
