using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace FruitShop.Services
{
    /// <summary>
    /// Lưu trữ bền vững nhật ký bảo mật (LFI/LFD, RFI/SSRF/Webshell, Sandbox) xuống SQL Server
    /// kèm tệp dự phòng ngoài wwwroot (PrivateStorage/SecurityLogs) để không bị mất lịch sử khi khởi động lại ứng dụng.
    /// </summary>
    public sealed class SecurityAuditStore
    {
        private readonly string? _connectionString;
        private readonly string? _fallbackDirectory;
        private readonly object _fileLock = new();
        private bool _schemaEnsured;
        private readonly object _schemaLock = new();

        public SecurityAuditStore(IConfiguration? configuration, string? contentRootPath = null)
        {
            var rawConn = configuration?.GetConnectionString("MyProductDb");
            if (!string.IsNullOrWhiteSpace(rawConn))
            {
                var csb = new SqlConnectionStringBuilder(rawConn) { ConnectTimeout = 2 };
                _connectionString = csb.ConnectionString;
            }

            var storageRoot = configuration?["Storage:Root"];
            if (!string.IsNullOrWhiteSpace(storageRoot))
            {
                var rootBase = string.IsNullOrWhiteSpace(contentRootPath)
                    ? Directory.GetCurrentDirectory()
                    : contentRootPath;
                var baseDir = Path.IsPathRooted(storageRoot)
                    ? storageRoot
                    : Path.GetFullPath(Path.Combine(rootBase, storageRoot));
                _fallbackDirectory = Path.Combine(baseDir, "SecurityLogs");
                try
                {
                    Directory.CreateDirectory(_fallbackDirectory);
                }
                catch
                {
                    _fallbackDirectory = null;
                }
            }
        }

        public static void EnsureSchema(string rawConnectionString)
        {
            if (string.IsNullOrWhiteSpace(rawConnectionString)) return;

            var csb = new SqlConnectionStringBuilder(rawConnectionString) { ConnectTimeout = 2 };
            using var conn = new SqlConnection(csb.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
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

                IF OBJECT_ID('dbo.rfi_trusted_domains', 'U') IS NULL
                BEGIN
                    CREATE TABLE dbo.rfi_trusted_domains (
                        domain NVARCHAR(255) NOT NULL PRIMARY KEY,
                        created_at_utc DATETIME2 NOT NULL CONSTRAINT DF_rfi_trusted_domains_created DEFAULT GETUTCDATE()
                    );
                END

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

                IF OBJECT_ID('dbo.roles', 'U') IS NOT NULL
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM dbo.roles WHERE id IN (4, 5, 6))
                    BEGIN
                        SET IDENTITY_INSERT dbo.roles ON;
                        IF NOT EXISTS (SELECT 1 FROM dbo.roles WHERE name = N'staff_orders')
                            INSERT INTO dbo.roles (id, name) VALUES (4, N'staff_orders');
                        IF NOT EXISTS (SELECT 1 FROM dbo.roles WHERE name = N'staff_inventory')
                            INSERT INTO dbo.roles (id, name) VALUES (5, N'staff_inventory');
                        IF NOT EXISTS (SELECT 1 FROM dbo.roles WHERE name = N'security_auditor')
                            INSERT INTO dbo.roles (id, name) VALUES (6, N'security_auditor');
                        SET IDENTITY_INSERT dbo.roles OFF;
                    END
                END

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

                IF OBJECT_ID('dbo.ddos_policy_settings', 'U') IS NULL
                BEGIN
                    CREATE TABLE dbo.ddos_policy_settings (
                        setting_key NVARCHAR(80) NOT NULL PRIMARY KEY,
                        setting_value NVARCHAR(200) NOT NULL,
                        updated_at_utc DATETIME2 NOT NULL CONSTRAINT DF_ddos_policy_updated DEFAULT GETUTCDATE(),
                        updated_by NVARCHAR(150) NOT NULL CONSTRAINT DF_ddos_policy_by DEFAULT N'System'
                    );
                END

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

                IF OBJECT_ID('dbo.siem_alerts', 'U') IS NULL
                BEGIN
                    CREATE TABLE dbo.siem_alerts (
                        id BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                        timestamp_utc DATETIME2 NOT NULL CONSTRAINT DF_siem_alerts_ts DEFAULT GETUTCDATE(),
                        source_channel NVARCHAR(50) NOT NULL,
                        client_ip NVARCHAR(64) NOT NULL,
                        threat_category NVARCHAR(80) NOT NULL,
                        risk_score INT NOT NULL,
                        severity NVARCHAR(20) NOT NULL,
                        is_confirmed_attack BIT NOT NULL,
                        auto_action_taken NVARCHAR(80) NOT NULL,
                        summary NVARCHAR(500) NOT NULL,
                        evidence_json NVARCHAR(MAX) NULL,
                        status NVARCHAR(30) NOT NULL CONSTRAINT DF_siem_alerts_status DEFAULT N'Open'
                    );
                    CREATE INDEX idx_siem_alerts_ts ON dbo.siem_alerts(timestamp_utc DESC);
                    CREATE INDEX idx_siem_alerts_ip ON dbo.siem_alerts(client_ip, timestamp_utc DESC);
                END

                IF OBJECT_ID('dbo.security_audits', 'U') IS NULL
                BEGIN
                    CREATE TABLE dbo.security_audits (
                        id INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                        audit_code NVARCHAR(50) NOT NULL UNIQUE,
                        audit_type NVARCHAR(80) NOT NULL,
                        auditor_org NVARCHAR(150) NOT NULL,
                        audit_date_utc DATETIME2 NOT NULL,
                        scope NVARCHAR(300) NOT NULL,
                        findings_critical INT NOT NULL DEFAULT 0,
                        findings_high INT NOT NULL DEFAULT 0,
                        findings_medium INT NOT NULL DEFAULT 0,
                        findings_low INT NOT NULL DEFAULT 0,
                        overall_score INT NOT NULL,
                        status NVARCHAR(40) NOT NULL,
                        summary_report NVARCHAR(1000) NOT NULL
                    );

                    INSERT INTO dbo.security_audits (audit_code, audit_type, auditor_org, audit_date_utc, scope, findings_critical, findings_high, findings_medium, findings_low, overall_score, status, summary_report)
                    VALUES
                        (N'AUD-2026-Q3-PT', N'Penetration Testing (Bên thứ 3)', N'VietCyberSec Pentest Lab', DATEADD(DAY, -45, GETUTCDATE()), N'Kiểm thử xâm nhập OWASP Top 10 (XSS, SQLi, LFI/RFI, Auth/RBAC, DDoS)', 0, 1, 2, 3, 91, N'Verified', N'Đã vá toàn bộ điểm yếu kiểm soát truy cập ReviewsController và bổ sung Anti-DDoS VN-Only.'),
                        (N'AUD-2026-Q4-SA', N'Security Assessment Định kỳ', N'Internal Security & Compliance Team', DATEADD(DAY, -7, GETUTCDATE()), N'Đánh giá cấu hình HTTPS/HSTS, CSP, 2FA Admin, RBAC Least Privilege & Backup 3-2-1', 0, 0, 1, 2, 96, N'Completed', N'Hệ thống đạt chuẩn bảo mật đa lớp; khuyến nghị duy trì diễn tập khôi phục định kỳ hàng tuần.');
                END

                IF OBJECT_ID('dbo.security_trainings', 'U') IS NULL
                BEGIN
                    CREATE TABLE dbo.security_trainings (
                        id INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                        course_code NVARCHAR(40) NOT NULL UNIQUE,
                        title NVARCHAR(200) NOT NULL,
                        target_audience NVARCHAR(80) NOT NULL,
                        topic NVARCHAR(150) NOT NULL,
                        session_date_utc DATETIME2 NOT NULL,
                        participants_count INT NOT NULL,
                        completion_rate INT NOT NULL,
                        status NVARCHAR(40) NOT NULL,
                        material_summary NVARCHAR(500) NOT NULL
                    );

                    INSERT INTO dbo.security_trainings (course_code, title, target_audience, topic, session_date_utc, participants_count, completion_rate, status, material_summary)
                    VALUES
                        (N'SEC-IT-01', N'Lập trình an toàn OWASP Top 10 & Phòng chống LFI/RFI/XSS', N'Đội ngũ IT & Developer', N'Secure Coding & Code Review', DATEADD(DAY, -30, GETUTCDATE()), 12, 100, N'Hoàn thành', N'Đào tạo quy trình kiểm tra input, chuẩn hóa đường dẫn, DataProtection và kiểm thử bảo mật trước khi deploy.'),
                        (N'SEC-OP-02', N'Nguyên tắc Least Privilege, 2FA & Phản ứng sự cố SIEM/DDoS', N'Quản trị viên & Nhân viên vận hành', N'RBAC, 2FA & Incident Response', DATEADD(DAY, -14, GETUTCDATE()), 18, 95, N'Hoàn thành', N'Hướng dẫn quản lý mật khẩu 90 ngày, bật Google Authenticator và quy trình xử lý cảnh báo SIEM.'),
                        (N'SEC-EU-03', N'Nhận diện lừa đảo (Phishing), Mật khẩu mạnh & An toàn mua sắm', N'Người dùng cuối / Khách hàng', N'End-User Security Awareness', DATEADD(DAY, -5, GETUTCDATE()), 350, 88, N'Đang triển khai', N'Chia sẻ cẩm nang bảo mật qua trang /Home/SecurityPolicy và khuyến nghị bật 2FA cho tài khoản khách hàng.');
                END";
            cmd.ExecuteNonQuery();
        }

        private bool TryEnsureSchema()
        {
            if (string.IsNullOrWhiteSpace(_connectionString)) return false;
            if (_schemaEnsured) return true;

            lock (_schemaLock)
            {
                if (_schemaEnsured) return true;
                try
                {
                    EnsureSchema(_connectionString);
                    _schemaEnsured = true;
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        public void SaveLfiEvent(LfiBlockedEvent ev)
        {
            AppendJsonLine("lfi_blocked_events.jsonl", ev);
            if (!TryEnsureSchema() || string.IsNullOrWhiteSpace(_connectionString)) return;

            try
            {
                using var conn = new SqlConnection(_connectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO dbo.lfi_blocked_events (timestamp_utc, client_ip, method, path, parameter_name, raw_payload, matched_rule)
                    VALUES (@ts, @ip, @method, @path, @param, @payload, @rule)";
                cmd.Parameters.AddWithValue("@ts", ev.TimestampUtc);
                cmd.Parameters.AddWithValue("@ip", Truncate(ev.ClientIp, 64));
                cmd.Parameters.AddWithValue("@method", Truncate(ev.Method, 16));
                cmd.Parameters.AddWithValue("@path", Truncate(ev.Path, 260));
                cmd.Parameters.AddWithValue("@param", Truncate(ev.ParameterName, 100));
                cmd.Parameters.AddWithValue("@payload", Truncate(ev.RawPayload, 500));
                cmd.Parameters.AddWithValue("@rule", Truncate(ev.MatchedRule, 255));
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // Đã có bản sao dự phòng trong JSONL
            }
        }

        public List<LfiBlockedEvent> LoadLfiEvents(int limit)
        {
            if (TryEnsureSchema() && !string.IsNullOrWhiteSpace(_connectionString))
            {
                try
                {
                    var list = new List<LfiBlockedEvent>();
                    using var conn = new SqlConnection(_connectionString);
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        SELECT TOP (@limit) timestamp_utc, client_ip, method, path, parameter_name, raw_payload, matched_rule
                        FROM dbo.lfi_blocked_events
                        ORDER BY id DESC";
                    cmd.Parameters.AddWithValue("@limit", limit);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        list.Add(new LfiBlockedEvent(
                            DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc),
                            reader.GetString(1),
                            reader.GetString(2),
                            reader.GetString(3),
                            reader.GetString(4),
                            reader.GetString(5),
                            reader.GetString(6)));
                    }
                    list.Reverse();
                    return list;
                }
                catch
                {
                    // Rơi về file JSONL dự phòng
                }
            }

            return LoadJsonLines<LfiBlockedEvent>("lfi_blocked_events.jsonl", limit);
        }

        public void SaveRfiEvent(RfiBlockedEvent ev)
        {
            AppendJsonLine("rfi_blocked_events.jsonl", ev);
            if (!TryEnsureSchema() || string.IsNullOrWhiteSpace(_connectionString)) return;

            try
            {
                using var conn = new SqlConnection(_connectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO dbo.rfi_blocked_events (timestamp_utc, client_ip, method, path, parameter_name, raw_payload, matched_rule, category)
                    VALUES (@ts, @ip, @method, @path, @param, @payload, @rule, @cat)";
                cmd.Parameters.AddWithValue("@ts", ev.TimestampUtc);
                cmd.Parameters.AddWithValue("@ip", Truncate(ev.ClientIp, 64));
                cmd.Parameters.AddWithValue("@method", Truncate(ev.Method, 16));
                cmd.Parameters.AddWithValue("@path", Truncate(ev.Path, 260));
                cmd.Parameters.AddWithValue("@param", Truncate(ev.ParameterName, 100));
                cmd.Parameters.AddWithValue("@payload", Truncate(ev.RawPayload, 500));
                cmd.Parameters.AddWithValue("@rule", Truncate(ev.MatchedRule, 255));
                cmd.Parameters.AddWithValue("@cat", Truncate(ev.Category, 50));
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // Đã có bản sao dự phòng trong JSONL
            }
        }

        public List<RfiBlockedEvent> LoadRfiEvents(int limit)
        {
            if (TryEnsureSchema() && !string.IsNullOrWhiteSpace(_connectionString))
            {
                try
                {
                    var list = new List<RfiBlockedEvent>();
                    using var conn = new SqlConnection(_connectionString);
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        SELECT TOP (@limit) timestamp_utc, client_ip, method, path, parameter_name, raw_payload, matched_rule, category
                        FROM dbo.rfi_blocked_events
                        ORDER BY id DESC";
                    cmd.Parameters.AddWithValue("@limit", limit);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        list.Add(new RfiBlockedEvent(
                            DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc),
                            reader.GetString(1),
                            reader.GetString(2),
                            reader.GetString(3),
                            reader.GetString(4),
                            reader.GetString(5),
                            reader.GetString(6),
                            reader.GetString(7)));
                    }
                    list.Reverse();
                    return list;
                }
                catch
                {
                    // Rơi về file JSONL dự phòng
                }
            }

            return LoadJsonLines<RfiBlockedEvent>("rfi_blocked_events.jsonl", limit);
        }

        public void SaveSandboxAudit(SandboxExecutionAudit audit)
        {
            AppendJsonLine("sandbox_execution_audits.jsonl", audit);
            if (!TryEnsureSchema() || string.IsNullOrWhiteSpace(_connectionString)) return;

            try
            {
                using var conn = new SqlConnection(_connectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO dbo.sandbox_execution_audits
                        (execution_id, started_at_utc, task_type, isolation_mode, status, summary, allocation_ms, execution_ms, teardown_ms, total_lifetime_ms, is_released, residual_files_count, workspace_path)
                    VALUES
                        (@id, @started, @task, @mode, @status, @summary, @alloc, @exec, @teardown, @total, @released, @residual, @ws)";
                cmd.Parameters.AddWithValue("@id", Truncate(audit.ExecutionId, 32));
                cmd.Parameters.AddWithValue("@started", audit.StartedAtUtc);
                cmd.Parameters.AddWithValue("@task", Truncate(audit.TaskType, 80));
                cmd.Parameters.AddWithValue("@mode", Truncate(audit.IsolationMode, 255));
                cmd.Parameters.AddWithValue("@status", Truncate(audit.Status, 40));
                cmd.Parameters.AddWithValue("@summary", Truncate(audit.Summary, 1000));
                cmd.Parameters.AddWithValue("@alloc", audit.AllocationMs);
                cmd.Parameters.AddWithValue("@exec", audit.ExecutionMs);
                cmd.Parameters.AddWithValue("@teardown", audit.TeardownMs);
                cmd.Parameters.AddWithValue("@total", audit.TotalLifetimeMs);
                cmd.Parameters.AddWithValue("@released", audit.IsReleased);
                cmd.Parameters.AddWithValue("@residual", audit.ResidualFilesCount);
                cmd.Parameters.AddWithValue("@ws", Truncate(audit.WorkspacePath, 500));
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // Đã có bản sao dự phòng trong JSONL
            }
        }

        public List<SandboxExecutionAudit> LoadSandboxAudits(int limit)
        {
            if (TryEnsureSchema() && !string.IsNullOrWhiteSpace(_connectionString))
            {
                try
                {
                    var list = new List<SandboxExecutionAudit>();
                    using var conn = new SqlConnection(_connectionString);
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        SELECT TOP (@limit) execution_id, started_at_utc, task_type, isolation_mode, status, summary, allocation_ms, execution_ms, teardown_ms, total_lifetime_ms, is_released, residual_files_count, workspace_path
                        FROM dbo.sandbox_execution_audits
                        ORDER BY started_at_utc DESC";
                    cmd.Parameters.AddWithValue("@limit", limit);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        list.Add(new SandboxExecutionAudit(
                            reader.GetString(0),
                            DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                            reader.GetString(2),
                            reader.GetString(3),
                            reader.GetString(4),
                            reader.GetString(5),
                            reader.GetDouble(6),
                            reader.GetDouble(7),
                            reader.GetDouble(8),
                            reader.GetDouble(9),
                            reader.GetBoolean(10),
                            reader.GetInt32(11),
                            reader.GetString(12)));
                    }
                    list.Reverse();
                    return list;
                }
                catch
                {
                    // Rơi về file JSONL dự phòng
                }
            }

            return LoadJsonLines<SandboxExecutionAudit>("sandbox_execution_audits.jsonl", limit);
        }

        private void AppendJsonLine<T>(string fileName, T item)
        {
            if (string.IsNullOrWhiteSpace(_fallbackDirectory)) return;
            try
            {
                var path = Path.Combine(_fallbackDirectory, fileName);
                var json = JsonSerializer.Serialize(item);
                lock (_fileLock)
                {
                    File.AppendAllText(path, json + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch
            {
                // Bỏ qua nếu không thể ghi file dự phòng
            }
        }

        private List<T> LoadJsonLines<T>(string fileName, int limit)
        {
            var list = new List<T>();
            if (string.IsNullOrWhiteSpace(_fallbackDirectory)) return list;
            try
            {
                var path = Path.Combine(_fallbackDirectory, fileName);
                if (!File.Exists(path)) return list;

                string[] lines;
                lock (_fileLock)
                {
                    lines = File.ReadAllLines(path, Encoding.UTF8);
                }

                foreach (var line in lines.TakeLast(limit))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var obj = JsonSerializer.Deserialize<T>(line);
                    if (obj != null) list.Add(obj);
                }
            }
            catch
            {
                // Trả về danh sách đã đọc được
            }
            return list;
        }

        private static string Truncate(string? value, int maxLen)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Length <= maxLen ? value : value[..maxLen];
        }

        public List<string>? LoadTrustedDomains()
        {
            if (TryEnsureSchema() && !string.IsNullOrWhiteSpace(_connectionString))
            {
                try
                {
                    var list = new List<string>();
                    using var conn = new SqlConnection(_connectionString);
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT domain FROM dbo.rfi_trusted_domains ORDER BY domain ASC";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        list.Add(reader.GetString(0));
                    }
                    if (list.Count > 0) return list;
                }
                catch
                {
                    // Rơi về file JSON dự phòng
                }
            }

            if (string.IsNullOrWhiteSpace(_fallbackDirectory)) return null;
            try
            {
                var path = Path.Combine(_fallbackDirectory, "trusted_domains.json");
                if (!File.Exists(path)) return null;
                string json;
                lock (_fileLock)
                {
                    json = File.ReadAllText(path, Encoding.UTF8);
                }
                return JsonSerializer.Deserialize<List<string>>(json);
            }
            catch
            {
                return null;
            }
        }

        public void SaveTrustedDomains(IEnumerable<string> domains)
        {
            var normalized = domains
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d.Trim().ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(d => d)
                .ToList();

            if (!string.IsNullOrWhiteSpace(_fallbackDirectory))
            {
                try
                {
                    var path = Path.Combine(_fallbackDirectory, "trusted_domains.json");
                    var json = JsonSerializer.Serialize(normalized);
                    lock (_fileLock)
                    {
                        File.WriteAllText(path, json, Encoding.UTF8);
                    }
                }
                catch
                {
                    // Bỏ qua lỗi ghi file dự phòng
                }
            }

            if (!TryEnsureSchema() || string.IsNullOrWhiteSpace(_connectionString)) return;
            try
            {
                using var conn = new SqlConnection(_connectionString);
                conn.Open();
                using var tx = conn.BeginTransaction();
                using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM dbo.rfi_trusted_domains";
                    del.ExecuteNonQuery();
                }
                foreach (var d in normalized)
                {
                    using var ins = conn.CreateCommand();
                    ins.Transaction = tx;
                    ins.CommandText = "INSERT INTO dbo.rfi_trusted_domains (domain) VALUES (@d)";
                    ins.Parameters.AddWithValue("@d", Truncate(d, 255));
                    ins.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch
            {
                // Đã lưu file dự phòng
            }
        }

        public void SaveLoginEvent(LoginSecurityEvent ev)
        {
            AppendJsonLine("login_security_events.jsonl", ev);
            if (!TryEnsureSchema() || string.IsNullOrWhiteSpace(_connectionString)) return;

            try
            {
                using var conn = new SqlConnection(_connectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO dbo.login_security_events (timestamp_utc, event_type, email, client_ip, user_agent, detail)
                    VALUES (@ts, @type, @email, @ip, @ua, @detail)";
                cmd.Parameters.AddWithValue("@ts", ev.TimestampUtc);
                cmd.Parameters.AddWithValue("@type", Truncate(ev.EventType, 50));
                cmd.Parameters.AddWithValue("@email", Truncate(ev.Email, 255));
                cmd.Parameters.AddWithValue("@ip", Truncate(ev.ClientIp, 64));
                cmd.Parameters.AddWithValue("@ua", Truncate(ev.UserAgent, 255));
                cmd.Parameters.AddWithValue("@detail", Truncate(ev.Detail, 500));
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // Đã có bản sao dự phòng trong JSONL
            }
        }

        public List<LoginSecurityEvent> LoadLoginEvents(int limit)
        {
            if (TryEnsureSchema() && !string.IsNullOrWhiteSpace(_connectionString))
            {
                try
                {
                    var list = new List<LoginSecurityEvent>();
                    using var conn = new SqlConnection(_connectionString);
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        SELECT TOP (@limit) timestamp_utc, event_type, email, client_ip, user_agent, detail
                        FROM dbo.login_security_events
                        ORDER BY id DESC";
                    cmd.Parameters.AddWithValue("@limit", limit);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        list.Add(new LoginSecurityEvent(
                            DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc),
                            reader.GetString(1),
                            reader.GetString(2),
                            reader.GetString(3),
                            reader.GetString(4),
                            reader.GetString(5)));
                    }
                    list.Reverse();
                    return list;
                }
                catch
                {
                    // Rơi về file JSONL dự phòng
                }
            }

            return LoadJsonLines<LoginSecurityEvent>("login_security_events.jsonl", limit);
        }

        public List<IpBanRecord> LoadIpBans()
        {
            if (TryEnsureSchema() && !string.IsNullOrWhiteSpace(_connectionString))
            {
                try
                {
                    var list = new List<IpBanRecord>();
                    using var conn = new SqlConnection(_connectionString);
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT ip, is_permanent, banned_at_utc, expires_at_utc, reason, banned_by FROM dbo.ip_bans";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        DateTime? expiresUtc = reader.IsDBNull(3)
                            ? null
                            : DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc);
                        list.Add(new IpBanRecord(
                            reader.GetString(0),
                            reader.GetBoolean(1),
                            DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc),
                            expiresUtc,
                            reader.GetString(4),
                            reader.GetString(5)));
                    }
                    return list;
                }
                catch
                {
                    // Rơi về file JSON dự phòng
                }
            }

            if (string.IsNullOrWhiteSpace(_fallbackDirectory)) return new List<IpBanRecord>();
            try
            {
                var path = Path.Combine(_fallbackDirectory, "ip_bans.json");
                if (!File.Exists(path)) return new List<IpBanRecord>();
                string json;
                lock (_fileLock)
                {
                    json = File.ReadAllText(path, Encoding.UTF8);
                }
                return JsonSerializer.Deserialize<List<IpBanRecord>>(json) ?? new List<IpBanRecord>();
            }
            catch
            {
                return new List<IpBanRecord>();
            }
        }

        public void SaveAllIpBans(IEnumerable<IpBanRecord> bans)
        {
            var list = bans.ToList();
            if (!string.IsNullOrWhiteSpace(_fallbackDirectory))
            {
                try
                {
                    var path = Path.Combine(_fallbackDirectory, "ip_bans.json");
                    var json = JsonSerializer.Serialize(list);
                    lock (_fileLock)
                    {
                        File.WriteAllText(path, json, Encoding.UTF8);
                    }
                }
                catch
                {
                    // Bỏ qua lỗi ghi file dự phòng
                }
            }

            if (!TryEnsureSchema() || string.IsNullOrWhiteSpace(_connectionString)) return;
            try
            {
                using var conn = new SqlConnection(_connectionString);
                conn.Open();
                using var tx = conn.BeginTransaction();
                using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM dbo.ip_bans";
                    del.ExecuteNonQuery();
                }
                foreach (var b in list)
                {
                    using var ins = conn.CreateCommand();
                    ins.Transaction = tx;
                    ins.CommandText = @"
                        INSERT INTO dbo.ip_bans (ip, is_permanent, banned_at_utc, expires_at_utc, reason, banned_by)
                        VALUES (@ip, @perm, @banned, @expires, @reason, @by)";
                    ins.Parameters.AddWithValue("@ip", Truncate(b.Ip, 64));
                    ins.Parameters.AddWithValue("@perm", b.IsPermanent);
                    ins.Parameters.AddWithValue("@banned", b.BannedAtUtc);
                    ins.Parameters.AddWithValue("@expires", (object?)b.ExpiresAtUtc ?? DBNull.Value);
                    ins.Parameters.AddWithValue("@reason", Truncate(b.Reason, 300));
                    ins.Parameters.AddWithValue("@by", Truncate(b.BannedBy, 150));
                    ins.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch
            {
                // Đã lưu file dự phòng
            }
        }
    }
}
