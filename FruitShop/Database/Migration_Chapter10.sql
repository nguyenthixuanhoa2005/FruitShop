-- Migration Chương 10: Phân quyền (RBAC), Least Privilege, Ghi log hoạt động & Đánh giá quyền định kỳ
-- Chạy an toàn nhiều lần (idempotent) trên SQL Server database fruit_shop

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- 1. Bổ sung các vai trò vận hành theo nguyên tắc Least Privilege (nếu chưa tồn tại)
IF NOT EXISTS (SELECT 1 FROM dbo.roles WHERE id = 4)
BEGIN
    SET IDENTITY_INSERT dbo.roles ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.roles WHERE name = N'staff_orders')
        INSERT INTO dbo.roles (id, name) VALUES (4, N'staff_orders');
    IF NOT EXISTS (SELECT 1 FROM dbo.roles WHERE id = 5 AND name = N'staff_inventory')
        INSERT INTO dbo.roles (id, name) VALUES (5, N'staff_inventory');
    IF NOT EXISTS (SELECT 1 FROM dbo.roles WHERE id = 6 AND name = N'security_auditor')
        INSERT INTO dbo.roles (id, name) VALUES (6, N'security_auditor');
    SET IDENTITY_INSERT dbo.roles OFF;
END
GO

-- 2. Bảng danh mục quyền hạn chi tiết (Permissions)
IF OBJECT_ID('dbo.permissions', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.permissions (
        id INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        code NVARCHAR(80) NOT NULL UNIQUE,
        name NVARCHAR(150) NOT NULL,
        module NVARCHAR(80) NOT NULL,
        description NVARCHAR(300) NULL,
        is_sensitive BIT NOT NULL CONSTRAINT DF_permissions_sensitive DEFAULT 0
    );
END
GO

-- 3. Bảng gán quyền cho vai trò (Role - Permission Mapping)
IF OBJECT_ID('dbo.role_permissions', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.role_permissions (
        role_id TINYINT NOT NULL,
        permission_id INT NOT NULL,
        granted_at_utc DATETIME2 NOT NULL CONSTRAINT DF_role_permissions_granted DEFAULT GETUTCDATE(),
        granted_by NVARCHAR(150) NOT NULL CONSTRAINT DF_role_permissions_by DEFAULT N'System',
        CONSTRAINT PK_role_permissions PRIMARY KEY (role_id, permission_id),
        CONSTRAINT FK_role_permissions_roles FOREIGN KEY (role_id) REFERENCES dbo.roles(id) ON DELETE CASCADE,
        CONSTRAINT FK_role_permissions_permissions FOREIGN KEY (permission_id) REFERENCES dbo.permissions(id) ON DELETE CASCADE
    );
END
GO

-- 4. Bảng nhật ký hoạt động chi tiết & phát hiện bất thường (Activity Audit Logs)
IF OBJECT_ID('dbo.activity_audit_logs', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.activity_audit_logs (
        id BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        timestamp_utc DATETIME2 NOT NULL CONSTRAINT DF_activity_audit_ts DEFAULT GETUTCDATE(),
        user_id INT NULL,
        user_email NVARCHAR(150) NOT NULL CONSTRAINT DF_activity_audit_email DEFAULT N'anonymous',
        role_id TINYINT NULL,
        role_name NVARCHAR(50) NOT NULL CONSTRAINT DF_activity_audit_role DEFAULT N'guest',
        actor_type NVARCHAR(20) NOT NULL,
        action NVARCHAR(100) NOT NULL,
        module NVARCHAR(80) NOT NULL,
        target_resource NVARCHAR(255) NOT NULL,
        http_method NVARCHAR(16) NOT NULL,
        status_code INT NOT NULL,
        client_ip NVARCHAR(64) NOT NULL,
        user_agent NVARCHAR(255) NOT NULL,
        detail NVARCHAR(1000) NOT NULL,
        is_anomaly BIT NOT NULL CONSTRAINT DF_activity_audit_anomaly DEFAULT 0,
        anomaly_reason NVARCHAR(300) NULL,
        risk_level NVARCHAR(20) NOT NULL CONSTRAINT DF_activity_audit_risk DEFAULT N'Info'
    );
    CREATE INDEX idx_activity_audit_ts ON dbo.activity_audit_logs(timestamp_utc DESC);
    CREATE INDEX idx_activity_audit_user ON dbo.activity_audit_logs(user_id, timestamp_utc DESC);
    CREATE INDEX idx_activity_audit_anomaly ON dbo.activity_audit_logs(is_anomaly, timestamp_utc DESC);
END
GO

-- 5. Bảng đánh giá quyền truy cập định kỳ (Periodic Access Reviews)
IF OBJECT_ID('dbo.access_reviews', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.access_reviews (
        id INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        review_cycle NVARCHAR(50) NOT NULL,
        reviewed_user_id INT NOT NULL,
        reviewed_user_email NVARCHAR(150) NOT NULL,
        current_role_id TINYINT NULL,
        recommended_action NVARCHAR(50) NOT NULL,
        finding_reason NVARCHAR(500) NOT NULL,
        decision NVARCHAR(50) NOT NULL CONSTRAINT DF_access_reviews_decision DEFAULT N'Pending',
        reviewer_email NVARCHAR(150) NULL,
        reviewed_at_utc DATETIME2 NULL,
        created_at_utc DATETIME2 NOT NULL CONSTRAINT DF_access_reviews_created DEFAULT GETUTCDATE()
    );
    CREATE INDEX idx_access_reviews_cycle ON dbo.access_reviews(review_cycle, decision);
END
GO
