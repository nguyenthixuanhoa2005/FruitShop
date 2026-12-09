-- Migration Chương 12: Phòng chống DDoS, CDN & Geo-Blocking (Chỉ cho phép IP Việt Nam)
-- Chạy an toàn nhiều lần (idempotent) trên SQL Server database fruit_shop

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('dbo.ddos_geo_events', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ddos_geo_events (
        id BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        timestamp_utc DATETIME2 NOT NULL CONSTRAINT DF_ddos_geo_events_ts DEFAULT GETUTCDATE(),
        event_type NVARCHAR(40) NOT NULL,
        client_ip NVARCHAR(64) NOT NULL,
        country_code NVARCHAR(10) NOT NULL,
        country_name NVARCHAR(80) NOT NULL,
        method NVARCHAR(16) NOT NULL,
        path NVARCHAR(260) NOT NULL,
        status_code INT NOT NULL,
        reason NVARCHAR(300) NOT NULL,
        user_agent NVARCHAR(255) NOT NULL
    );
    CREATE INDEX idx_ddos_geo_events_ts ON dbo.ddos_geo_events(timestamp_utc DESC);
    CREATE INDEX idx_ddos_geo_events_type ON dbo.ddos_geo_events(event_type, timestamp_utc DESC);
END
GO

IF OBJECT_ID('dbo.ddos_policy_settings', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.ddos_policy_settings (
        setting_key NVARCHAR(80) NOT NULL PRIMARY KEY,
        setting_value NVARCHAR(200) NOT NULL,
        updated_at_utc DATETIME2 NOT NULL CONSTRAINT DF_ddos_policy_updated DEFAULT GETUTCDATE(),
        updated_by NVARCHAR(150) NOT NULL CONSTRAINT DF_ddos_policy_by DEFAULT N'System'
    );
END
GO
