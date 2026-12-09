using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace FruitShop.Services
{
    public sealed class ActivityAuditEntry
    {
        public long Id { get; set; }
        public DateTime TimestampUtc { get; set; }
        public int? UserId { get; set; }
        public string UserEmail { get; set; } = "anonymous";
        public byte? RoleId { get; set; }
        public string RoleName { get; set; } = "guest";
        public string ActorType { get; set; } = "Guest";
        public string Action { get; set; } = "";
        public string Module { get; set; } = "";
        public string TargetResource { get; set; } = "";
        public string HttpMethod { get; set; } = "GET";
        public int StatusCode { get; set; } = 200;
        public string ClientIp { get; set; } = "unknown";
        public string UserAgent { get; set; } = "";
        public string Detail { get; set; } = "";
        public bool IsAnomaly { get; set; }
        public string? AnomalyReason { get; set; }
        public string RiskLevel { get; set; } = "Info";
    }

    public sealed class ActivityAuditSummary
    {
        public int TotalLogs24h { get; set; }
        public int AnomalyCount24h { get; set; }
        public int DeniedCount24h { get; set; }
        public int AdminActions24h { get; set; }
        public int UserActions24h { get; set; }
    }

    /// <summary>
    /// Dịch vụ ghi nhật ký hoạt động chi tiết (User & Admin) và phát hiện bất thường theo thời gian thực (Chương 10).
    /// </summary>
    public sealed class ActivityAuditService
    {
        private readonly string? _connectionString;
        private readonly IMemoryCache _cache;
        private readonly string? _fallbackFile;
        private readonly object _fileLock = new();

        public ActivityAuditService(IConfiguration configuration, IMemoryCache cache)
        {
            _cache = cache;
            var rawConn = configuration.GetConnectionString("MyProductDb");
            if (!string.IsNullOrWhiteSpace(rawConn))
            {
                var csb = new SqlConnectionStringBuilder(rawConn) { ConnectTimeout = 2 };
                _connectionString = csb.ConnectionString;
            }

            var storageRoot = configuration["Storage:Root"];
            if (!string.IsNullOrWhiteSpace(storageRoot))
            {
                var baseDir = Path.IsPathRooted(storageRoot)
                    ? storageRoot
                    : Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), storageRoot));
                var dir = Path.Combine(baseDir, "SecurityLogs");
                try
                {
                    Directory.CreateDirectory(dir);
                    _fallbackFile = Path.Combine(dir, "activity_audit.jsonl");
                }
                catch
                {
                    _fallbackFile = null;
                }
            }
        }

        public static string ResolveActorType(byte? roleId)
        {
            return roleId switch
            {
                1 => "Admin",
                4 or 5 or 6 => "Staff",
                2 => "User",
                _ => "Guest"
            };
        }

        public async Task LogAsync(
            int? userId,
            string? userEmail,
            byte? roleId,
            string? roleName,
            string action,
            string module,
            string targetResource,
            string httpMethod,
            int statusCode,
            string clientIp,
            string? userAgent,
            string detail,
            string? sessionIp = null)
        {
            var actorType = ResolveActorType(roleId);
            var safeEmail = string.IsNullOrWhiteSpace(userEmail) ? "anonymous" : userEmail.Trim();
            var safeRoleName = string.IsNullOrWhiteSpace(roleName) ? (roleId.HasValue ? $"role_{roleId}" : "guest") : roleName.Trim();
            var safeIp = string.IsNullOrWhiteSpace(clientIp) ? "unknown" : clientIp.Trim();
            var safeUa = Truncate(userAgent ?? "", 250);

            var (isAnomaly, anomalyReason, riskLevel) = DetectAnomalies(
                actorType, safeEmail, action, httpMethod, statusCode, safeIp, sessionIp);

            var entry = new ActivityAuditEntry
            {
                TimestampUtc = DateTime.UtcNow,
                UserId = userId,
                UserEmail = Truncate(safeEmail, 150),
                RoleId = roleId,
                RoleName = Truncate(safeRoleName, 50),
                ActorType = actorType,
                Action = Truncate(action, 100),
                Module = Truncate(module, 80),
                TargetResource = Truncate(targetResource, 255),
                HttpMethod = Truncate(httpMethod, 16),
                StatusCode = statusCode,
                ClientIp = Truncate(safeIp, 64),
                UserAgent = safeUa,
                Detail = Truncate(detail, 1000),
                IsAnomaly = isAnomaly,
                AnomalyReason = anomalyReason == null ? null : Truncate(anomalyReason, 300),
                RiskLevel = riskLevel
            };

            if (!string.IsNullOrWhiteSpace(_connectionString))
            {
                try
                {
                    using var conn = new SqlConnection(_connectionString);
                    await conn.OpenAsync();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        INSERT INTO dbo.activity_audit_logs
                        (timestamp_utc, user_id, user_email, role_id, role_name, actor_type, action, module, target_resource, http_method, status_code, client_ip, user_agent, detail, is_anomaly, anomaly_reason, risk_level)
                        VALUES
                        (@ts, @uid, @email, @rid, @rname, @actor, @action, @module, @target, @method, @status, @ip, @ua, @detail, @anomaly, @reason, @risk)";
                    cmd.Parameters.AddWithValue("@ts", entry.TimestampUtc);
                    cmd.Parameters.AddWithValue("@uid", (object?)entry.UserId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@email", entry.UserEmail);
                    cmd.Parameters.AddWithValue("@rid", (object?)entry.RoleId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@rname", entry.RoleName);
                    cmd.Parameters.AddWithValue("@actor", entry.ActorType);
                    cmd.Parameters.AddWithValue("@action", entry.Action);
                    cmd.Parameters.AddWithValue("@module", entry.Module);
                    cmd.Parameters.AddWithValue("@target", entry.TargetResource);
                    cmd.Parameters.AddWithValue("@method", entry.HttpMethod);
                    cmd.Parameters.AddWithValue("@status", entry.StatusCode);
                    cmd.Parameters.AddWithValue("@ip", entry.ClientIp);
                    cmd.Parameters.AddWithValue("@ua", entry.UserAgent);
                    cmd.Parameters.AddWithValue("@detail", entry.Detail);
                    cmd.Parameters.AddWithValue("@anomaly", entry.IsAnomaly);
                    cmd.Parameters.AddWithValue("@reason", (object?)entry.AnomalyReason ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@risk", entry.RiskLevel);
                    await cmd.ExecuteNonQueryAsync();
                    return;
                }
                catch
                {
                    // Fallback xuống file nếu DB tạm thời lỗi
                }
            }

            WriteFallbackFile(entry);
        }

        private (bool IsAnomaly, string? Reason, string RiskLevel) DetectAnomalies(
            string actorType,
            string email,
            string action,
            string httpMethod,
            int statusCode,
            string clientIp,
            string? sessionIp)
        {
            var reasons = new List<string>();
            var risk = "Info";

            // 1. Thử truy cập trái phép / leo thang đặc quyền
            if (statusCode == 403 || action is "ACCESS_DENIED" or "PRIVILEGE_ESCALATION_ATTEMPT")
            {
                reasons.Add("Truy cập trái phép / vi phạm Least Privilege (HTTP 403)");
                risk = "High";
            }

            // 2. Thay đổi IP đột ngột trong phiên Admin/Staff
            if ((actorType is "Admin" or "Staff") &&
                !string.IsNullOrWhiteSpace(sessionIp) &&
                !string.Equals(sessionIp, clientIp, StringComparison.OrdinalIgnoreCase))
            {
                reasons.Add($"IP phiên quản trị thay đổi đột ngột ({sessionIp} -> {clientIp})");
                risk = "Critical";
            }

            // 3. Tần suất thao tác bất thường (>25 hành động ghi/nhạy cảm trong 1 phút)
            var rateKey = $"audit_rate_{clientIp}_{email}";
            var count = _cache.GetOrCreate(rateKey, entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1);
                return 0;
            });
            count++;
            _cache.Set(rateKey, count, TimeSpan.FromMinutes(1));
            if (count > 25)
            {
                reasons.Add($"Tần suất thao tác cao bất thường ({count} yêu cầu/phút)");
                if (risk != "Critical") risk = "High";
            }

            // 4. Thao tác quản trị ngoài giờ hành chính (00:00 - 05:00 giờ VN)
            if ((actorType is "Admin" or "Staff") &&
                (httpMethod is "POST" or "PUT" or "DELETE" or "PATCH"))
            {
                var localHour = DateTime.UtcNow.AddHours(7).Hour;
                if (localHour >= 0 && localHour < 5)
                {
                    reasons.Add("Thao tác quản trị ghi dữ liệu vào khung giờ 00:00 - 05:00");
                    if (risk == "Info") risk = "Medium";
                }
            }

            // 5. Các hành động nhạy cảm cần chú ý
            if (risk == "Info" && action is "ROLE_CHANGED" or "PERMISSION_TOGGLED" or "ACCESS_REVIEW_REVOKED" or "USER_DELETED" or "IP_BANNED")
            {
                risk = "Medium";
            }

            return (reasons.Count > 0, reasons.Count > 0 ? string.Join("; ", reasons) : null, risk);
        }

        public async Task<List<ActivityAuditEntry>> GetLogsAsync(
            string? actorType = null,
            string? riskLevel = null,
            bool anomaliesOnly = false,
            string? search = null,
            int limit = 150)
        {
            var result = new List<ActivityAuditEntry>();
            if (string.IsNullOrWhiteSpace(_connectionString)) return result;

            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT TOP (@limit)
                        id, timestamp_utc, user_id, user_email, role_id, role_name,
                        actor_type, action, module, target_resource, http_method,
                        status_code, client_ip, user_agent, detail,
                        is_anomaly, anomaly_reason, risk_level
                    FROM dbo.activity_audit_logs
                    WHERE (@actorType IS NULL OR actor_type = @actorType)
                      AND (@riskLevel IS NULL OR risk_level = @riskLevel)
                      AND (@anomaliesOnly = 0 OR is_anomaly = 1)
                      AND (@q IS NULL OR user_email LIKE @q OR client_ip LIKE @q OR target_resource LIKE @q OR action LIKE @q OR detail LIKE @q)
                    ORDER BY id DESC";

                cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 10, 500));
                cmd.Parameters.AddWithValue("@actorType", string.IsNullOrWhiteSpace(actorType) ? (object)DBNull.Value : actorType.Trim());
                cmd.Parameters.AddWithValue("@riskLevel", string.IsNullOrWhiteSpace(riskLevel) ? (object)DBNull.Value : riskLevel.Trim());
                cmd.Parameters.AddWithValue("@anomaliesOnly", anomaliesOnly ? 1 : 0);
                cmd.Parameters.AddWithValue("@q", string.IsNullOrWhiteSpace(search) ? (object)DBNull.Value : $"%{search.Trim()}%");

                using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    result.Add(new ActivityAuditEntry
                    {
                        Id = reader.GetInt64(0),
                        TimestampUtc = reader.GetDateTime(1),
                        UserId = reader.IsDBNull(2) ? null : reader.GetInt32(2),
                        UserEmail = reader.GetString(3),
                        RoleId = reader.IsDBNull(4) ? null : reader.GetByte(4),
                        RoleName = reader.GetString(5),
                        ActorType = reader.GetString(6),
                        Action = reader.GetString(7),
                        Module = reader.GetString(8),
                        TargetResource = reader.GetString(9),
                        HttpMethod = reader.GetString(10),
                        StatusCode = reader.GetInt32(11),
                        ClientIp = reader.GetString(12),
                        UserAgent = reader.GetString(13),
                        Detail = reader.GetString(14),
                        IsAnomaly = reader.GetBoolean(15),
                        AnomalyReason = reader.IsDBNull(16) ? null : reader.GetString(16),
                        RiskLevel = reader.GetString(17)
                    });
                }
            }
            catch
            {
                // Bỏ qua nếu bảng chưa sẵn sàng
            }

            return result;
        }

        public async Task<ActivityAuditSummary> GetSummaryAsync()
        {
            var summary = new ActivityAuditSummary();
            if (string.IsNullOrWhiteSpace(_connectionString)) return summary;

            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT
                        COUNT(1),
                        SUM(CASE WHEN is_anomaly = 1 THEN 1 ELSE 0 END),
                        SUM(CASE WHEN status_code = 403 OR action = N'ACCESS_DENIED' THEN 1 ELSE 0 END),
                        SUM(CASE WHEN actor_type IN (N'Admin', N'Staff') THEN 1 ELSE 0 END),
                        SUM(CASE WHEN actor_type = N'User' THEN 1 ELSE 0 END)
                    FROM dbo.activity_audit_logs
                    WHERE timestamp_utc >= DATEADD(HOUR, -24, GETUTCDATE())";

                using var reader = await cmd.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    summary.TotalLogs24h = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                    summary.AnomalyCount24h = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                    summary.DeniedCount24h = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                    summary.AdminActions24h = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
                    summary.UserActions24h = reader.IsDBNull(4) ? 0 : reader.GetInt32(4);
                }
            }
            catch
            {
                // Ignore
            }

            return summary;
        }

        private void WriteFallbackFile(ActivityAuditEntry entry)
        {
            if (string.IsNullOrWhiteSpace(_fallbackFile)) return;
            try
            {
                var line = JsonSerializer.Serialize(entry) + Environment.NewLine;
                lock (_fileLock)
                {
                    File.AppendAllText(_fallbackFile, line, Encoding.UTF8);
                }
            }
            catch
            {
                // Best effort
            }
        }

        private static string Truncate(string value, int maxLen)
            => value.Length <= maxLen ? value : value.Substring(0, maxLen);
    }
}
