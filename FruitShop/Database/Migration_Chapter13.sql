-- Migration Chương 13: Sao lưu tự động (Daily/Weekly/Monthly), Lưu trữ đa nơi, Ngoại tuyến, Image hạ tầng & Kiểm tra phục hồi
-- Chạy an toàn nhiều lần (idempotent) trên SQL Server database fruit_shop

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('dbo.backup_jobs', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.backup_jobs (
        id BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        backup_code NVARCHAR(80) NOT NULL UNIQUE,
        schedule_tier NVARCHAR(30) NOT NULL,
        scope NVARCHAR(120) NOT NULL,
        created_at_utc DATETIME2 NOT NULL CONSTRAINT DF_backup_jobs_created DEFAULT GETUTCDATE(),
        compressed_file_name NVARCHAR(255) NOT NULL,
        file_size_bytes BIGINT NOT NULL,
        sha256_hash NVARCHAR(64) NOT NULL,
        local_path NVARCHAR(500) NOT NULL,
        offline_vault_path NVARCHAR(500) NOT NULL,
        cloud_status NVARCHAR(80) NOT NULL,
        cloud_location NVARCHAR(500) NOT NULL,
        integrity_status NVARCHAR(40) NOT NULL CONSTRAINT DF_backup_jobs_integrity DEFAULT N'Verified',
        last_verified_at_utc DATETIME2 NULL,
        restore_test_status NVARCHAR(40) NOT NULL CONSTRAINT DF_backup_jobs_restore DEFAULT N'NotTested',
        last_restore_test_at_utc DATETIME2 NULL,
        restore_test_detail NVARCHAR(500) NULL,
        triggered_by NVARCHAR(150) NOT NULL
    );
    CREATE INDEX idx_backup_jobs_created ON dbo.backup_jobs(created_at_utc DESC);
END
GO

IF OBJECT_ID('dbo.backup_schedules', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.backup_schedules (
        tier NVARCHAR(30) NOT NULL PRIMARY KEY,
        cron_description NVARCHAR(150) NOT NULL,
        retention_days INT NOT NULL,
        compress_format NVARCHAR(20) NOT NULL CONSTRAINT DF_backup_sched_fmt DEFAULT N'ZIP+SHA256',
        push_to_cloud BIT NOT NULL CONSTRAINT DF_backup_sched_cloud DEFAULT 1,
        auto_verify_restore BIT NOT NULL CONSTRAINT DF_backup_sched_verify DEFAULT 1,
        is_enabled BIT NOT NULL CONSTRAINT DF_backup_sched_enabled DEFAULT 1,
        last_run_utc DATETIME2 NULL,
        next_run_utc DATETIME2 NULL
    );

    INSERT INTO dbo.backup_schedules (tier, cron_description, retention_days, push_to_cloud, auto_verify_restore, is_enabled, next_run_utc)
    VALUES
        (N'Daily',   N'Hàng ngày lúc 02:00 (UTC+7) — Nén ZIP & đẩy Cloud + Offline Vault', 7,   1, 1, 1, DATEADD(DAY, 1, GETUTCDATE())),
        (N'Weekly',  N'Hàng tuần Chủ Nhật lúc 03:00 (UTC+7) — Full System + Kiểm tra phục hồi', 30,  1, 1, 1, DATEADD(DAY, 7, GETUTCDATE())),
        (N'Monthly', N'Ngày 01 hàng tháng lúc 04:00 (UTC+7) — Lưu trữ dài hạn & Image hạ tầng', 365, 1, 1, 1, DATEADD(DAY, 30, GETUTCDATE()));
END
GO
