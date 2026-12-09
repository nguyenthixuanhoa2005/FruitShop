-- Migration Chương 6 (kèm bảng nhật ký LFI/LFD): Lưu bền vững lịch sử chặn bảo mật & phiên thực thi Sandbox
-- Chạy an toàn nhiều lần (idempotent) trên SQL Server database fruit_shop

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('dbo.lfi_blocked_events', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.lfi_blocked_events (
        id BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        timestamp_utc DATETIME2 NOT NULL,
        client_ip NVARCHAR(64) NOT NULL,
        method NVARCHAR(16) NOT NULL,
        path NVARCHAR(260) NOT NULL,
        parameter_name NVARCHAR(100) NOT NULL,
        raw_payload NVARCHAR(500) NOT NULL,
        matched_rule NVARCHAR(255) NOT NULL
    );
    CREATE INDEX idx_lfi_blocked_events_ts ON dbo.lfi_blocked_events(timestamp_utc DESC);
END
GO

IF OBJECT_ID('dbo.rfi_blocked_events', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.rfi_blocked_events (
        id BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        timestamp_utc DATETIME2 NOT NULL,
        client_ip NVARCHAR(64) NOT NULL,
        method NVARCHAR(16) NOT NULL,
        path NVARCHAR(260) NOT NULL,
        parameter_name NVARCHAR(100) NOT NULL,
        raw_payload NVARCHAR(500) NOT NULL,
        matched_rule NVARCHAR(255) NOT NULL,
        category NVARCHAR(50) NOT NULL
    );
    CREATE INDEX idx_rfi_blocked_events_ts ON dbo.rfi_blocked_events(timestamp_utc DESC);
END
GO

IF OBJECT_ID('dbo.sandbox_execution_audits', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.sandbox_execution_audits (
        execution_id NVARCHAR(32) NOT NULL PRIMARY KEY,
        started_at_utc DATETIME2 NOT NULL,
        task_type NVARCHAR(80) NOT NULL,
        isolation_mode NVARCHAR(255) NOT NULL,
        status NVARCHAR(40) NOT NULL,
        summary NVARCHAR(1000) NOT NULL,
        allocation_ms FLOAT NOT NULL,
        execution_ms FLOAT NOT NULL,
        teardown_ms FLOAT NOT NULL,
        total_lifetime_ms FLOAT NOT NULL,
        is_released BIT NOT NULL,
        residual_files_count INT NOT NULL,
        workspace_path NVARCHAR(500) NOT NULL
    );
    CREATE INDEX idx_sandbox_audits_started ON dbo.sandbox_execution_audits(started_at_utc DESC);
END
GO

IF OBJECT_ID('dbo.rfi_trusted_domains', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.rfi_trusted_domains (
        domain NVARCHAR(255) NOT NULL PRIMARY KEY,
        created_at_utc DATETIME2 NOT NULL CONSTRAINT DF_rfi_trusted_domains_created DEFAULT GETUTCDATE()
    );
END
GO

IF OBJECT_ID('dbo.login_security_events', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.login_security_events (
        id BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        timestamp_utc DATETIME2 NOT NULL,
        event_type NVARCHAR(50) NOT NULL,
        email NVARCHAR(255) NOT NULL,
        client_ip NVARCHAR(64) NOT NULL,
        user_agent NVARCHAR(255) NOT NULL,
        detail NVARCHAR(500) NOT NULL
    );
    CREATE INDEX idx_login_security_events_ts ON dbo.login_security_events(timestamp_utc DESC);
END
GO

IF OBJECT_ID('dbo.ip_bans', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ip_bans (
        ip NVARCHAR(64) NOT NULL PRIMARY KEY,
        is_permanent BIT NOT NULL,
        banned_at_utc DATETIME2 NOT NULL,
        expires_at_utc DATETIME2 NULL,
        reason NVARCHAR(300) NOT NULL,
        banned_by NVARCHAR(150) NOT NULL
    );
END
GO
