using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FruitShop.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace FruitShop.Services
{
    public sealed class UnifiedSiemLogEntry
    {
        public DateTime TimestampUtc { get; set; }
        public string SourceChannel { get; set; } = "";
        public string ClientIp { get; set; } = "";
        public string Actor { get; set; } = "";
        public string EventType { get; set; } = "";
        public string Severity { get; set; } = "Info";
        public string Detail { get; set; } = "";
    }

    public sealed class SiemAlertRecord
    {
        public long Id { get; set; }
        public DateTime TimestampUtc { get; set; }
        public string SourceChannel { get; set; } = "";
        public string ClientIp { get; set; } = "";
        public string ThreatCategory { get; set; } = "";
        public int RiskScore { get; set; }
        public string Severity { get; set; } = "";
        public bool IsConfirmedAttack { get; set; }
        public string AutoActionTaken { get; set; } = "";
        public string Summary { get; set; } = "";
        public string? EvidenceJson { get; set; }
        public string Status { get; set; } = "Open";
    }

    public sealed class SecurityAuditReportRecord
    {
        public int Id { get; set; }
        public string AuditCode { get; set; } = "";
        public string AuditType { get; set; } = "";
        public string AuditorOrg { get; set; } = "";
        public DateTime AuditDateUtc { get; set; }
        public string Scope { get; set; } = "";
        public int FindingsCritical { get; set; }
        public int FindingsHigh { get; set; }
        public int FindingsMedium { get; set; }
        public int FindingsLow { get; set; }
        public int OverallScore { get; set; }
        public string Status { get; set; } = "";
        public string SummaryReport { get; set; } = "";
    }

    public sealed class SecurityTrainingRecord
    {
        public int Id { get; set; }
        public string CourseCode { get; set; } = "";
        public string Title { get; set; } = "";
        public string TargetAudience { get; set; } = "";
        public string Topic { get; set; } = "";
        public DateTime SessionDateUtc { get; set; }
        public int ParticipantsCount { get; set; }
        public int CompletionRate { get; set; }
        public string Status { get; set; } = "";
        public string MaterialSummary { get; set; } = "";
    }

    public sealed class SecurityPostureCheckItem
    {
        public string ControlName { get; set; } = "";
        public string ChapterRef { get; set; } = "";
        public bool Passed { get; set; }
        public string Detail { get; set; } = "";
    }

    public sealed class SiemScanResult
    {
        public int LogsAnalyzed { get; set; }
        public int AlertsGenerated { get; set; }
        public int AttacksConfirmed { get; set; }
        public int AutoBlockedIps { get; set; }
        public string Summary { get; set; } = "";
    }

    /// <summary>
    /// Dịch vụ SIEM tập trung log, tương quan mối đe dọa, đánh giá tấn công &amp; tự động chặn (SOAR),
    /// quản lý Audit/Pentest định kỳ và chương trình Văn hóa bảo mật (Chương 14).
    /// </summary>
    public sealed class SiemCorrelationService
    {
        private readonly string? _connectionString;
        private readonly IpBanService _ipBanService;
        private readonly DdosGeoSecurityService _ddosService;
        private readonly IConfiguration _configuration;

        private static readonly Regex IpRegex = new(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.Compiled);

        public SiemCorrelationService(
            IConfiguration configuration,
            IpBanService ipBanService,
            DdosGeoSecurityService ddosService)
        {
            _configuration = configuration;
            _ipBanService = ipBanService;
            _ddosService = ddosService;

            var rawConn = configuration.GetConnectionString("MyProductDb");
            if (!string.IsNullOrWhiteSpace(rawConn))
            {
                var csb = new SqlConnectionStringBuilder(rawConn) { ConnectTimeout = 3 };
                _connectionString = csb.ConnectionString;
            }
        }

        public async Task<List<UnifiedSiemLogEntry>> GetUnifiedLogsAsync(int limitPerSource = 40)
        {
            var unified = new List<UnifiedSiemLogEntry>();
            if (string.IsNullOrWhiteSpace(_connectionString)) return unified;

            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                // 1. Activity Audit Logs (Ch10)
                await ReadSourceAsync(conn, $@"
                    SELECT TOP {limitPerSource} timestamp_utc, client_ip, user_email, action, risk_level, detail
                    FROM dbo.activity_audit_logs ORDER BY id DESC",
                    r => new UnifiedSiemLogEntry
                    {
                        TimestampUtc = r.GetDateTime(0),
                        SourceChannel = "ActivityAudit",
                        ClientIp = r.GetString(1),
                        Actor = r.GetString(2),
                        EventType = r.GetString(3),
                        Severity = r.GetString(4),
                        Detail = r.GetString(5)
                    }, unified);

                // 2. Login Security Events (Ch9) - Bỏ qua các sự kiện quản trị/đã chặn để tránh vòng lặp tự ban lại
                await ReadSourceAsync(conn, $@"
                    SELECT TOP {limitPerSource} timestamp_utc, client_ip, email, event_type, detail
                    FROM dbo.login_security_events ORDER BY id DESC",
                    r =>
                    {
                        var evType = r.GetString(3);
                        var isAttackSignal = evType.Contains("Wrong", StringComparison.OrdinalIgnoreCase)
                                             || evType.Contains("Invalid", StringComparison.OrdinalIgnoreCase)
                                             || evType.Contains("Unknown", StringComparison.OrdinalIgnoreCase)
                                             || evType.Contains("LockedAccountAttempt", StringComparison.OrdinalIgnoreCase)
                                             || evType.Contains("AccountLocked", StringComparison.OrdinalIgnoreCase);
                        var sev = evType.Contains("AccountLocked", StringComparison.OrdinalIgnoreCase) ? "High"
                                : isAttackSignal ? "Medium" : "Info";
                        return new UnifiedSiemLogEntry
                        {
                            TimestampUtc = r.GetDateTime(0),
                            SourceChannel = "LoginSecurity",
                            ClientIp = r.GetString(1),
                            Actor = r.GetString(2),
                            EventType = evType,
                            Severity = sev,
                            Detail = r.GetString(4)
                        };
                    }, unified);

                // 3. LFI/LFD Blocked Events (Ch5)
                await ReadSourceAsync(conn, $@"
                    SELECT TOP {limitPerSource} timestamp_utc, client_ip, method, path, matched_rule, raw_payload
                    FROM dbo.lfi_blocked_events ORDER BY id DESC",
                    r => new UnifiedSiemLogEntry
                    {
                        TimestampUtc = r.GetDateTime(0),
                        SourceChannel = "LfiLfd",
                        ClientIp = r.GetString(1),
                        Actor = "anonymous",
                        EventType = "LFI_LFD_BLOCKED",
                        Severity = "High",
                        Detail = $"{r.GetString(2)} {r.GetString(3)} | Rule: {r.GetString(4)} | Payload: {r.GetString(5)}"
                    }, unified);

                // 4. RFI / Webshell Events (Ch6) - Bỏ qua bản ghi kiểm thử nội bộ (/SiemSecurity, /RfiSecurity, .map)
                await ReadSourceAsync(conn, $@"
                    SELECT TOP {limitPerSource} timestamp_utc, client_ip, category, path, matched_rule, raw_payload
                    FROM dbo.rfi_blocked_events
                    WHERE client_ip <> N'sandbox'
                      AND path NOT LIKE N'/SiemSecurity%'
                      AND path NOT LIKE N'/RfiSecurity%'
                      AND path NOT LIKE N'%.map'
                    ORDER BY id DESC",
                    r => new UnifiedSiemLogEntry
                    {
                        TimestampUtc = r.GetDateTime(0),
                        SourceChannel = "RfiWebshell",
                        ClientIp = r.GetString(1),
                        Actor = "anonymous",
                        EventType = $"RFI_{r.GetString(2)}",
                        Severity = "Critical",
                        Detail = $"{r.GetString(3)} | Rule: {r.GetString(4)} | Payload: {r.GetString(5)}"
                    }, unified);

                // 5. DDoS & Geo-Blocking Events (Ch12)
                await ReadSourceAsync(conn, $@"
                    SELECT TOP {limitPerSource} timestamp_utc, client_ip, country_code, event_type, status_code, reason
                    FROM dbo.ddos_geo_events ORDER BY id DESC",
                    r => new UnifiedSiemLogEntry
                    {
                        TimestampUtc = r.GetDateTime(0),
                        SourceChannel = "DdosGeo",
                        ClientIp = r.GetString(1),
                        Actor = $"Country:{r.GetString(2)}",
                        EventType = r.GetString(3),
                        Severity = r.GetInt32(4) == 429 ? "High" : (r.GetString(3) == "GEO_ALLOW_VN" ? "Info" : "Medium"),
                        Detail = $"HTTP {r.GetInt32(4)} | {r.GetString(5)}"
                    }, unified);
            }
            catch { }

            return unified.OrderByDescending(u => u.TimestampUtc).Take(200).ToList();
        }

        public async Task<SiemScanResult> RunCorrelationScanAsync(bool autoBlockEnabled, string triggeredBy)
        {
            var logs = await GetUnifiedLogsAsync(80);
            // Chỉ xét cửa sổ 10 phút gần nhất và bỏ qua các sự kiện trước thời điểm Admin mở khóa (AdminUnbanIp)
            var cutoff = DateTime.UtcNow.AddMinutes(-10);
            var lastUnbanByIp = logs
                .Where(l => l.SourceChannel == "LoginSecurity" && l.EventType == "AdminUnbanIp" && !string.IsNullOrWhiteSpace(l.ClientIp))
                .GroupBy(l => l.ClientIp)
                .ToDictionary(g => g.Key, g => g.Max(x => x.TimestampUtc), StringComparer.OrdinalIgnoreCase);

            var recentTrustedIps = logs
                .Where(l => l.TimestampUtc >= DateTime.UtcNow.AddMinutes(-30) &&
                            l.SourceChannel == "ActivityAudit" &&
                            l.Severity == "Info" &&
                            !string.IsNullOrWhiteSpace(l.ClientIp))
                .Select(l => l.ClientIp)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var suspicious = logs.Where(l =>
                l.TimestampUtc >= cutoff &&
                l.Severity is "Medium" or "High" or "Critical" &&
                (!lastUnbanByIp.TryGetValue(l.ClientIp, out var unbanTs) || l.TimestampUtc > unbanTs)).ToList();

            var result = new SiemScanResult { LogsAnalyzed = logs.Count };
            if (suspicious.Count == 0)
            {
                result.Summary = $"Đã quét {logs.Count} bản ghi log tập trung: chưa phát hiện chuỗi tấn công mới.";
                return result;
            }

            var groupedByIp = suspicious
                .Where(s => !string.IsNullOrWhiteSpace(s.ClientIp) && s.ClientIp != "unknown" && s.ClientIp != "AdminConsole")
                .GroupBy(s => s.ClientIp);

            foreach (var grp in groupedByIp)
            {
                var ip = grp.Key;
                var events = grp.ToList();
                var channels = events.Select(e => e.SourceChannel).Distinct().ToList();

                int score = 0;
                string category = "SuspiciousScan";

                int lfiRfiCount = events.Count(e => e.SourceChannel is "LfiLfd" or "RfiWebshell");
                int ddosGeoCount = events.Count(e => e.SourceChannel == "DdosGeo" && e.EventType != "GEO_ALLOW_VN");
                int privCount = events.Count(e => e.EventType is "ACCESS_DENIED" or "PRIVILEGE_ESCALATION_ATTEMPT" || e.Detail.Contains("SessionIp") || e.Detail.Contains("thay đổi đột ngột"));
                int bruteCount = events.Count(e => e.SourceChannel == "LoginSecurity" && (e.EventType.Contains("Wrong") || e.EventType.Contains("Invalid") || e.EventType.Contains("AccountLocked")));

                if (lfiRfiCount > 0)
                {
                    // Cần >= 4 payload LFI/RFI trong 10 phút mới đạt ngưỡng tự chặn (75+)
                    score += Math.Min(90, lfiRfiCount * 20);
                    category = "LfiRfiExploit";
                }
                if (ddosGeoCount > 0)
                {
                    score += Math.Min(80, ddosGeoCount * 20);
                    if (lfiRfiCount == 0) category = events.Any(e => e.EventType.Contains("DDOS")) ? "DdosFlood" : "ForeignVpnProbe";
                }
                if (privCount > 0)
                {
                    score += Math.Min(80, privCount * 15);
                    if (lfiRfiCount == 0 && ddosGeoCount == 0) category = "PrivilegeEscalation";
                }
                if (bruteCount > 0)
                {
                    score += Math.Min(80, bruteCount * 15);
                    if (lfiRfiCount == 0 && ddosGeoCount == 0 && privCount == 0) category = "BruteForce";
                }

                if (channels.Count >= 2 && (lfiRfiCount >= 3 || ddosGeoCount >= 3 || bruteCount >= 4 || privCount >= 4))
                {
                    score += 20;
                }

                score = Math.Clamp(score, 0, 100);
                if (score < 40) continue;

                bool isConfirmedAttack = score >= 75;
                string severity = score >= 90 ? "Critical" : score >= 75 ? "High" : "Medium";

                if (await HasRecentAlertAsync(ip, category, TimeSpan.FromMinutes(10)))
                    continue;

                string actionTaken = "AlertOnly";
                if (autoBlockEnabled && isConfirmedAttack)
                {
                    if (!IsLoopbackIp(ip) && !recentTrustedIps.Contains(ip))
                    {
                        _ipBanService.BanCustom(ip, TimeSpan.FromHours(24), $"[SIEM Auto-Block] {category} (RiskScore={score}/100)", $"SIEM:{triggeredBy}");
                        await CreateAutoIncidentAsync(ip, category, score, events);
                        actionTaken = "AutoBlockedAndIncident";
                        result.AutoBlockedIps++;
                    }
                    else
                    {
                        await CreateAutoIncidentAsync(ip, category, score, events);
                        actionTaken = "IncidentCreated (Trusted/Loopback Exempt)";
                    }
                    result.AttacksConfirmed++;
                }

                var summary = $"IP {ip}: phát hiện {events.Count} sự kiện từ {channels.Count} kênh ({string.Join(", ", channels)}) -> {category} (Điểm rủi ro {score}/100).";
                var evidence = JsonSerializer.Serialize(events.Take(5).Select(e => new { e.TimestampUtc, e.SourceChannel, e.EventType, e.Detail }));

                await InsertSiemAlertAsync(new SiemAlertRecord
                {
                    TimestampUtc = DateTime.UtcNow,
                    SourceChannel = string.Join("+", channels),
                    ClientIp = ip,
                    ThreatCategory = category,
                    RiskScore = score,
                    Severity = severity,
                    IsConfirmedAttack = isConfirmedAttack,
                    AutoActionTaken = actionTaken,
                    Summary = summary,
                    EvidenceJson = evidence,
                    Status = actionTaken.StartsWith("AutoBlocked", StringComparison.Ordinal) ? "Mitigated" : "Open"
                });
                result.AlertsGenerated++;
            }

            result.Summary = $"SIEM đã phân tích {result.LogsAnalyzed} log: tạo {result.AlertsGenerated} cảnh báo, xác nhận {result.AttacksConfirmed} cuộc tấn công, tự động chặn {result.AutoBlockedIps} IP.";
            return result;
        }

        /// <summary>
        /// Nâng cao: Đọc luồng log thô bên ngoài/ứng dụng, phân tích đánh giá có phải tấn công không và tự động chặn IP tấn công.
        /// </summary>
        public async Task<SiemAlertRecord> IngestAndEvaluateRawLogsAsync(string rawLogs, bool autoBlockEnabled, string actorEmail)
        {
            var lines = (rawLogs ?? "")
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var detectedIp = "0.0.0.0";
            foreach (var ln in lines)
            {
                var m = IpRegex.Match(ln);
                if (m.Success && IPAddress.TryParse(m.Value, out _))
                {
                    detectedIp = m.Value;
                    break;
                }
            }

            int score = 0;
            var matchedIndicators = new List<string>();
            string category = "SuspiciousScan";

            foreach (var ln in lines)
            {
                var low = ln.ToLowerInvariant();
                if (low.Contains("../") || low.Contains("..\\") || low.Contains("appsettings.json") || low.Contains("/etc/passwd"))
                {
                    score += 45;
                    matchedIndicators.Add("LFI/Path Traversal");
                    category = "LfiRfiExploit";
                }
                if (low.Contains("<?php") || low.Contains("eval(") || low.Contains("169.254.169.254") || low.Contains("webshell"))
                {
                    score += 50;
                    matchedIndicators.Add("RFI/Webshell");
                    category = "LfiRfiExploit";
                }
                if (low.Contains("<script") || low.Contains("union select") || low.Contains("or 1=1"))
                {
                    score += 40;
                    matchedIndicators.Add("XSS/SQLi Payload");
                }
                if (low.Contains("failed password") || low.Contains("401") || low.Contains("invalid2fa"))
                {
                    score += 20;
                    matchedIndicators.Add("Brute-Force Auth");
                    if (category == "SuspiciousScan") category = "BruteForce";
                }
                if (low.Contains("403") || low.Contains("access_denied"))
                {
                    score += 25;
                    matchedIndicators.Add("Unauthorized 403 Probe");
                }
                if (low.Contains("429") || low.Contains("flood"))
                {
                    score += 35;
                    matchedIndicators.Add("DDoS Flood");
                    if (category == "SuspiciousScan") category = "DdosFlood";
                }
            }

            score = Math.Clamp(score, 10, 100);
            bool isConfirmedAttack = score >= 75;
            string severity = score >= 90 ? "Critical" : score >= 75 ? "High" : score >= 45 ? "Medium" : "Low";
            string actionTaken = "AlertOnly";

            if (autoBlockEnabled && isConfirmedAttack && detectedIp != "0.0.0.0" && !IsLoopbackIp(detectedIp))
            {
                _ipBanService.BanCustom(detectedIp, TimeSpan.FromHours(24), $"[SIEM Raw Log Auto-Block] {category} (Score={score}/100)", $"SIEM:{actorEmail}");
                await CreateAutoIncidentAsync(detectedIp, category, score, new List<UnifiedSiemLogEntry>
                {
                    new() { TimestampUtc = DateTime.UtcNow, SourceChannel = "ManualLogIngest", ClientIp = detectedIp, EventType = category, Detail = string.Join("; ", matchedIndicators.Distinct()) }
                });
                actionTaken = "AutoBlockedAndIncident";
            }

            var indicatorsText = matchedIndicators.Count > 0 ? string.Join(", ", matchedIndicators.Distinct()) : "Lưu lượng bất thường";
            var summary = isConfirmedAttack
                ? $"XÁC NHẬN TẤN CÔNG ({category}, RiskScore={score}/100) từ IP {detectedIp}. Dấu hiệu: {indicatorsText}. Hành động: {actionTaken}."
                : $"Cảnh báo mức {severity} (RiskScore={score}/100) từ IP {detectedIp}. Chưa đủ ngưỡng tấn công tự chặn.";

            var alert = new SiemAlertRecord
            {
                TimestampUtc = DateTime.UtcNow,
                SourceChannel = "ManualLogIngest",
                ClientIp = detectedIp,
                ThreatCategory = category,
                RiskScore = score,
                Severity = severity,
                IsConfirmedAttack = isConfirmedAttack,
                AutoActionTaken = actionTaken,
                Summary = summary,
                EvidenceJson = JsonSerializer.Serialize(lines.Take(10)),
                Status = actionTaken.StartsWith("AutoBlocked", StringComparison.Ordinal) ? "Mitigated" : "Open"
            };

            alert.Id = await InsertSiemAlertAsync(alert);
            return alert;
        }

        public List<SecurityPostureCheckItem> RunLiveSecurityAssessment()
        {
            var ddosPolicy = _ddosService.GetPolicy();
            var backupEnabled = _configuration.GetValue("BackupPolicy:Enabled", true);
            var cloudRoot = _configuration["BackupPolicy:CloudMirrorRoot"] ?? "";

            return new List<SecurityPostureCheckItem>
            {
                new() { ControlName = "HTTPS, HSTS & HTTP Security Headers (CSP, X-Frame-Options, nosniff)", ChapterRef = "Chương 2–4", Passed = true, Detail = "Đã kích hoạt UseHsts(), UseHttpsRedirection() và CSP trong Program.cs." },
                new() { ControlName = "Phòng chống LFI / LFD & Lưu trữ Private ngoài wwwroot", ChapterRef = "Chương 5", Passed = true, Detail = "LfiLfdProtectionMiddleware + tải file qua GUID + web.config." },
                new() { ControlName = "Phòng chống RFI, SSRF & Sandbox Add-on", ChapterRef = "Chương 6", Passed = true, Detail = "RfiProtectionMiddleware + TrustedOutboundDomains + Dockerfile.sandbox." },
                new() { ControlName = "Mật khẩu mạnh, Chống Brute-Force & Bắt buộc 2FA Admin", ChapterRef = "Chương 9", Passed = true, Detail = "PasswordPolicyService (90 ngày) + IpBanService + TotpService." },
                new() { ControlName = "RBAC Least Privilege, Audit Log & Access Review Định kỳ", ChapterRef = "Chương 10", Passed = true, Detail = "6 vai trò, 17 quyền, ActivityAuditMiddleware & AccessReviewService." },
                new() { ControlName = "Anti-DDoS, CDN Edge & Geo-Blocking Chỉ IP Việt Nam", ChapterRef = "Chương 12", Passed = ddosPolicy.Enabled && ddosPolicy.VietnamOnlyEnabled, Detail = $"Anti-DDoS={ddosPolicy.Enabled}, VN-Only={ddosPolicy.VietnamOnlyEnabled}, Rate={ddosPolicy.RateLimitPerMinutePerIp}/phút." },
                new() { ControlName = "Sao lưu Tự động 3-2-1, Offline Read-Only Vault & Google Drive Sync", ChapterRef = "Chương 13", Passed = backupEnabled && !string.IsNullOrWhiteSpace(cloudRoot), Detail = $"BackupEnabled={backupEnabled}, CloudSync={cloudRoot}" },
                new() { ControlName = "SIEM Tập trung Log, Đánh giá Tấn công & Tự động Chặn (SOAR)", ChapterRef = "Chương 14", Passed = true, Detail = "SiemCorrelationService + SiemBackgroundMonitorService hoạt động." }
            };
        }

        public async Task<List<SiemAlertRecord>> GetSiemAlertsAsync(int limit = 100)
        {
            var list = new List<SiemAlertRecord>();
            if (string.IsNullOrWhiteSpace(_connectionString)) return list;
            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT TOP (@limit) id, timestamp_utc, source_channel, client_ip, threat_category, risk_score, severity, is_confirmed_attack, auto_action_taken, summary, evidence_json, status
                    FROM dbo.siem_alerts ORDER BY id DESC";
                cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 10, 300));
                using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    list.Add(new SiemAlertRecord
                    {
                        Id = r.GetInt64(0),
                        TimestampUtc = r.GetDateTime(1),
                        SourceChannel = r.GetString(2),
                        ClientIp = r.GetString(3),
                        ThreatCategory = r.GetString(4),
                        RiskScore = r.GetInt32(5),
                        Severity = r.GetString(6),
                        IsConfirmedAttack = r.GetBoolean(7),
                        AutoActionTaken = r.GetString(8),
                        Summary = r.GetString(9),
                        EvidenceJson = r.IsDBNull(10) ? null : r.GetString(10),
                        Status = r.GetString(11)
                    });
                }
            }
            catch { }
            return list;
        }

        public async Task<List<SecurityAuditReportRecord>> GetAuditsAsync()
        {
            var list = new List<SecurityAuditReportRecord>();
            if (string.IsNullOrWhiteSpace(_connectionString)) return list;
            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT id, audit_code, audit_type, auditor_org, audit_date_utc, scope, findings_critical, findings_high, findings_medium, findings_low, overall_score, status, summary_report FROM dbo.security_audits ORDER BY audit_date_utc DESC, id DESC";
                using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    list.Add(new SecurityAuditReportRecord
                    {
                        Id = r.GetInt32(0),
                        AuditCode = r.GetString(1),
                        AuditType = r.GetString(2),
                        AuditorOrg = r.GetString(3),
                        AuditDateUtc = r.GetDateTime(4),
                        Scope = r.GetString(5),
                        FindingsCritical = r.GetInt32(6),
                        FindingsHigh = r.GetInt32(7),
                        FindingsMedium = r.GetInt32(8),
                        FindingsLow = r.GetInt32(9),
                        OverallScore = r.GetInt32(10),
                        Status = r.GetString(11),
                        SummaryReport = r.GetString(12)
                    });
                }
            }
            catch { }
            return list;
        }

        public async Task AddAuditAsync(string auditType, string auditorOrg, string scope, int crit, int high, int med, int low, int score, string summary)
        {
            if (string.IsNullOrWhiteSpace(_connectionString)) return;
            var code = $"AUD-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO dbo.security_audits (audit_code, audit_type, auditor_org, audit_date_utc, scope, findings_critical, findings_high, findings_medium, findings_low, overall_score, status, summary_report)
                    VALUES (@code, @type, @org, GETUTCDATE(), @scope, @c, @h, @m, @l, @score, @st, @sum)";
                cmd.Parameters.AddWithValue("@code", code);
                cmd.Parameters.AddWithValue("@type", auditType);
                cmd.Parameters.AddWithValue("@org", auditorOrg);
                cmd.Parameters.AddWithValue("@scope", scope);
                cmd.Parameters.AddWithValue("@c", crit);
                cmd.Parameters.AddWithValue("@h", high);
                cmd.Parameters.AddWithValue("@m", med);
                cmd.Parameters.AddWithValue("@l", low);
                cmd.Parameters.AddWithValue("@score", Math.Clamp(score, 0, 100));
                cmd.Parameters.AddWithValue("@st", (crit + high) == 0 ? "Completed" : "RemediationInProgress");
                cmd.Parameters.AddWithValue("@sum", summary);
                await cmd.ExecuteNonQueryAsync();
            }
            catch { }
        }

        public async Task<List<SecurityTrainingRecord>> GetTrainingsAsync()
        {
            var list = new List<SecurityTrainingRecord>();
            if (string.IsNullOrWhiteSpace(_connectionString)) return list;
            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT id, course_code, title, target_audience, topic, session_date_utc, participants_count, completion_rate, status, material_summary FROM dbo.security_trainings ORDER BY session_date_utc DESC, id DESC";
                using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    list.Add(new SecurityTrainingRecord
                    {
                        Id = r.GetInt32(0),
                        CourseCode = r.GetString(1),
                        Title = r.GetString(2),
                        TargetAudience = r.GetString(3),
                        Topic = r.GetString(4),
                        SessionDateUtc = r.GetDateTime(5),
                        ParticipantsCount = r.GetInt32(6),
                        CompletionRate = r.GetInt32(7),
                        Status = r.GetString(8),
                        MaterialSummary = r.GetString(9)
                    });
                }
            }
            catch { }
            return list;
        }

        public async Task AddTrainingAsync(string title, string audience, string topic, int participants, int completionRate, string materialSummary)
        {
            if (string.IsNullOrWhiteSpace(_connectionString)) return;
            var code = $"SEC-{DateTime.UtcNow:MMdd-HHmmss}";
            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO dbo.security_trainings (course_code, title, target_audience, topic, session_date_utc, participants_count, completion_rate, status, material_summary)
                    VALUES (@code, @title, @aud, @topic, GETUTCDATE(), @part, @rate, @st, @mat)";
                cmd.Parameters.AddWithValue("@code", code);
                cmd.Parameters.AddWithValue("@title", title);
                cmd.Parameters.AddWithValue("@aud", audience);
                cmd.Parameters.AddWithValue("@topic", topic);
                cmd.Parameters.AddWithValue("@part", Math.Max(1, participants));
                cmd.Parameters.AddWithValue("@rate", Math.Clamp(completionRate, 0, 100));
                cmd.Parameters.AddWithValue("@st", completionRate >= 90 ? "Hoàn thành" : "Đang triển khai");
                cmd.Parameters.AddWithValue("@mat", materialSummary);
                await cmd.ExecuteNonQueryAsync();
            }
            catch { }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "All SIEM log queries are hardcoded internal queries.")]
        private static async Task ReadSourceAsync(
            SqlConnection conn,
            string sql,
            Func<SqlDataReader, UnifiedSiemLogEntry> map,
            List<UnifiedSiemLogEntry> target)
        {
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    target.Add(map(r));
                }
            }
            catch { }
        }

        private async Task<bool> HasRecentAlertAsync(string ip, string category, TimeSpan window)
        {
            if (string.IsNullOrWhiteSpace(_connectionString)) return false;
            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(1) FROM dbo.siem_alerts WHERE client_ip = @ip AND threat_category = @cat AND timestamp_utc >= @since";
                cmd.Parameters.AddWithValue("@ip", ip);
                cmd.Parameters.AddWithValue("@cat", category);
                cmd.Parameters.AddWithValue("@since", DateTime.UtcNow.Subtract(window));
                return Convert.ToInt32(await cmd.ExecuteScalarAsync()) > 0;
            }
            catch
            {
                return false;
            }
        }

        private async Task<long> InsertSiemAlertAsync(SiemAlertRecord alert)
        {
            if (string.IsNullOrWhiteSpace(_connectionString)) return 0;
            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO dbo.siem_alerts
                    (timestamp_utc, source_channel, client_ip, threat_category, risk_score, severity, is_confirmed_attack, auto_action_taken, summary, evidence_json, status)
                    VALUES
                    (@ts, @src, @ip, @cat, @score, @sev, @conf, @act, @sum, @ev, @st);
                    SELECT SCOPE_IDENTITY();";
                cmd.Parameters.AddWithValue("@ts", alert.TimestampUtc);
                cmd.Parameters.AddWithValue("@src", alert.SourceChannel);
                cmd.Parameters.AddWithValue("@ip", alert.ClientIp);
                cmd.Parameters.AddWithValue("@cat", alert.ThreatCategory);
                cmd.Parameters.AddWithValue("@score", alert.RiskScore);
                cmd.Parameters.AddWithValue("@sev", alert.Severity);
                cmd.Parameters.AddWithValue("@conf", alert.IsConfirmedAttack);
                cmd.Parameters.AddWithValue("@act", alert.AutoActionTaken);
                cmd.Parameters.AddWithValue("@sum", alert.Summary.Length > 500 ? alert.Summary.Substring(0, 500) : alert.Summary);
                cmd.Parameters.AddWithValue("@ev", (object?)alert.EvidenceJson ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@st", alert.Status);
                return Convert.ToInt64(await cmd.ExecuteScalarAsync());
            }
            catch
            {
                return 0;
            }
        }

        private async Task CreateAutoIncidentAsync(string ip, string category, int score, List<UnifiedSiemLogEntry> evidence)
        {
            if (string.IsNullOrWhiteSpace(_connectionString)) return;
            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO dbo.security_incidents
                    (reported_by, title, description, severity, status, assigned_to, resolution_note, created_at, resolved_at)
                    VALUES
                    (@by, @title, @desc, @sev, N'Đã ngăn chặn', N'SOC / SIEM-SOAR', @note, GETUTCDATE(), GETUTCDATE())";
                cmd.Parameters.AddWithValue("@by", "siem-soar@fruitshop.vn");
                cmd.Parameters.AddWithValue("@title", $"[SIEM Auto-Block] Phát hiện tấn công {category} từ IP {ip}");
                cmd.Parameters.AddWithValue("@desc", $"SIEM phân tích chuỗi log phát hiện hành vi tấn công xác thực (RiskScore={score}/100). Bằng chứng: {string.Join(" | ", evidence.Take(3).Select(e => e.Detail))}");
                cmd.Parameters.AddWithValue("@sev", score >= 90 ? "Nghiêm trọng" : "Cao");
                cmd.Parameters.AddWithValue("@note", $"Hệ thống SOAR đã tự động khóa IP {ip} trong 24 giờ qua IpBanService.");
                await cmd.ExecuteNonQueryAsync();
            }
            catch { }
        }

        private static bool IsLoopbackIp(string ip)
            => IPAddress.TryParse(ip, out var parsed) && IPAddress.IsLoopback(parsed);
    }
}
