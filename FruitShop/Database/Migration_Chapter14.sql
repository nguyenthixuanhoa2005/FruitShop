-- Migration Chương 14: SIEM tập trung log & Tự động chặn tấn công, Audit/Pentest định kỳ, Văn hóa bảo mật
-- Chạy an toàn nhiều lần (idempotent) trên SQL Server database fruit_shop

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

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
GO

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
GO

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
END
GO
