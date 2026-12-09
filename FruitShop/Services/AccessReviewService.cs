using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FruitShop.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace FruitShop.Services
{
    public sealed class AccessReviewItem
    {
        public int Id { get; set; }
        public string ReviewCycle { get; set; } = "";
        public int ReviewedUserId { get; set; }
        public string ReviewedUserEmail { get; set; } = "";
        public byte? CurrentRoleId { get; set; }
        public string RecommendedAction { get; set; } = "";
        public string FindingReason { get; set; } = "";
        public string Decision { get; set; } = "Pending";
        public string? ReviewerEmail { get; set; }
        public DateTime? ReviewedAtUtc { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    /// <summary>
    /// Dịch vụ đánh giá quyền truy cập định kỳ (Periodic Access Review - Chương 10).
    /// Tự động phát hiện tài khoản dư thừa quyền, không hoạt động hoặc thiếu chuẩn bảo mật để thu hồi.
    /// </summary>
    public sealed class AccessReviewService
    {
        private readonly string? _connectionString;
        private readonly FruitShopContext _context;
        private readonly ActivityAuditService _auditService;

        public AccessReviewService(
            IConfiguration configuration,
            FruitShopContext context,
            ActivityAuditService auditService)
        {
            _context = context;
            _auditService = auditService;
            var rawConn = configuration.GetConnectionString("MyProductDb");
            if (!string.IsNullOrWhiteSpace(rawConn))
            {
                var csb = new SqlConnectionStringBuilder(rawConn) { ConnectTimeout = 2 };
                _connectionString = csb.ConnectionString;
            }
        }

        public static string GetCurrentReviewCycle()
        {
            var now = DateTime.UtcNow;
            var quarter = (now.Month - 1) / 3 + 1;
            return $"{now.Year}-Q{quarter}";
        }

        public async Task<int> RunPeriodicScanAsync(string actorEmail)
        {
            if (string.IsNullOrWhiteSpace(_connectionString)) return 0;

            var cycle = GetCurrentReviewCycle();
            var nowUtc = DateTime.UtcNow;
            var thirtyDaysAgo = nowUtc.AddDays(-30);
            var ninetyDaysAgo = nowUtc.AddDays(-90);

            var privilegedUsers = await _context.Users
                .AsNoTracking()
                .Where(u => u.RoleId == 1 || u.RoleId == 4 || u.RoleId == 5 || u.RoleId == 6)
                .ToListAsync();

            var activeUserIdsLast30d = await GetActiveUserIdsSinceAsync(thirtyDaysAgo);
            var existingPending = await GetExistingPendingUserIdsAsync(cycle);
            var activeSuperAdminCount = privilegedUsers.Count(u => u.RoleId == 1 && u.Status == 1 && u.DeletedAt == null);

            var findings = new List<(User User, string Action, string Reason)>();

            foreach (var u in privilegedUsers)
            {
                if (existingPending.Contains(u.Id)) continue;

                if (u.DeletedAt != null || u.Status != 1)
                {
                    findings.Add((u, "DowngradeToUser",
                        "Tài khoản đã bị khóa/xóa mềm nhưng vẫn giữ vai trò đặc quyền (vi phạm Least Privilege)."));
                    continue;
                }

                if (!u.TwoFactorEnabled)
                {
                    findings.Add((u, "RevokePrivilege",
                        "Tài khoản đặc quyền chưa kích hoạt xác thực 2 yếu tố (2FA)."));
                    continue;
                }

                if (!u.LastPasswordChangedAt.HasValue || u.LastPasswordChangedAt.Value <= ninetyDaysAgo)
                {
                    findings.Add((u, "RevokePrivilege",
                        "Mật khẩu tài khoản đặc quyền đã quá hạn 90 ngày chưa thay đổi."));
                    continue;
                }

                if (u.CreatedAt.HasValue && u.CreatedAt.Value <= thirtyDaysAgo && !activeUserIdsLast30d.Contains(u.Id))
                {
                    findings.Add((u, "DowngradeToUser",
                        "Tài khoản đặc quyền không có hoạt động nào trong 30 ngày gần nhất (Dormant Privileged Account)."));
                    continue;
                }

                if (u.RoleId == 1 && activeSuperAdminCount > 1)
                {
                    findings.Add((u, "DowngradeToUser",
                        $"Hệ thống đang có {activeSuperAdminCount} SuperAdmin hoạt động; khuyến nghị hạ xuống vai trò tác nghiệp (staff_orders / staff_inventory) nếu không cần toàn quyền."));
                }
            }

            int createdCount = 0;
            using var conn = new SqlConnection(_connectionString);
            await conn.OpenAsync();

            foreach (var f in findings)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO dbo.access_reviews
                    (review_cycle, reviewed_user_id, reviewed_user_email, current_role_id, recommended_action, finding_reason, decision, created_at_utc)
                    VALUES
                    (@cycle, @uid, @email, @rid, @action, @reason, N'Pending', @now)";
                cmd.Parameters.AddWithValue("@cycle", cycle);
                cmd.Parameters.AddWithValue("@uid", f.User.Id);
                cmd.Parameters.AddWithValue("@email", f.User.Email ?? $"user#{f.User.Id}");
                cmd.Parameters.AddWithValue("@rid", (object?)f.User.RoleId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@action", f.Action);
                cmd.Parameters.AddWithValue("@reason", f.Reason);
                cmd.Parameters.AddWithValue("@now", nowUtc);
                await cmd.ExecuteNonQueryAsync();
                createdCount++;
            }

            await _auditService.LogAsync(
                null,
                actorEmail,
                1,
                "admin",
                "ACCESS_REVIEW_SCAN",
                "AccessControl",
                $"Cycle:{cycle}",
                "POST",
                200,
                "AdminConsole",
                "AccessReviewService",
                $"Chạy đánh giá quyền định kỳ chu kỳ {cycle}: phát hiện {createdCount} trường hợp cần xem xét.");

            return createdCount;
        }

        public async Task<List<AccessReviewItem>> GetReviewsAsync(string? decision = null)
        {
            var list = new List<AccessReviewItem>();
            if (string.IsNullOrWhiteSpace(_connectionString)) return list;

            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT TOP 200 id, review_cycle, reviewed_user_id, reviewed_user_email, current_role_id, recommended_action, finding_reason, decision, reviewer_email, reviewed_at_utc, created_at_utc
                    FROM dbo.access_reviews
                    WHERE (@decision IS NULL OR decision = @decision)
                    ORDER BY CASE WHEN decision = N'Pending' THEN 0 ELSE 1 END, id DESC";
                cmd.Parameters.AddWithValue("@decision", string.IsNullOrWhiteSpace(decision) ? (object)DBNull.Value : decision.Trim());

                using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new AccessReviewItem
                    {
                        Id = reader.GetInt32(0),
                        ReviewCycle = reader.GetString(1),
                        ReviewedUserId = reader.GetInt32(2),
                        ReviewedUserEmail = reader.GetString(3),
                        CurrentRoleId = reader.IsDBNull(4) ? null : reader.GetByte(4),
                        RecommendedAction = reader.GetString(5),
                        FindingReason = reader.GetString(6),
                        Decision = reader.GetString(7),
                        ReviewerEmail = reader.IsDBNull(8) ? null : reader.GetString(8),
                        ReviewedAtUtc = reader.IsDBNull(9) ? null : reader.GetDateTime(9),
                        CreatedAtUtc = reader.GetDateTime(10)
                    });
                }
            }
            catch
            {
                // Ignore if table not ready
            }

            return list;
        }

        public async Task<(bool Success, string Message)> ApplyDecisionAsync(
            int reviewId,
            string decision,
            int? actorUserId,
            string actorEmail,
            string clientIp)
        {
            if (string.IsNullOrWhiteSpace(_connectionString))
                return (false, "Không có kết nối CSDL.");

            var item = (await GetReviewsAsync()).FirstOrDefault(r => r.Id == reviewId);
            if (item == null)
                return (false, "Không tìm thấy bản ghi đánh giá quyền.");

            if (item.ReviewedUserId == actorUserId && decision is "Revoked" or "Locked")
                return (false, "Không thể tự thu hồi quyền hoặc tự khóa chính tài khoản đang thao tác.");

            string normalizedDecision;
            string detail;

            if (decision == "Revoked")
            {
                var target = await _context.Users.FirstOrDefaultAsync(u => u.Id == item.ReviewedUserId);
                if (target != null)
                {
                    target.RoleId = 2; // Hạ xuống Customer (User) theo nguyên tắc Least Privilege
                    await _context.SaveChangesAsync();
                }
                normalizedDecision = "Revoked";
                detail = $"Đã thu hồi quyền đặc quyền của {item.ReviewedUserEmail} (hạ về vai trò User #2).";
            }
            else if (decision == "Locked")
            {
                var target = await _context.Users.FirstOrDefaultAsync(u => u.Id == item.ReviewedUserId);
                if (target != null)
                {
                    target.Status = 0;
                    target.RoleId = 2;
                    await _context.SaveChangesAsync();
                }
                normalizedDecision = "Revoked";
                detail = $"Đã khóa tài khoản {item.ReviewedUserEmail} và thu hồi quyền đặc quyền.";
            }
            else
            {
                normalizedDecision = "Approved";
                detail = $"Đã xác nhận giữ nguyên quyền hiện tại cho {item.ReviewedUserEmail}.";
            }

            using (var conn = new SqlConnection(_connectionString))
            {
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    UPDATE dbo.access_reviews
                    SET decision = @decision,
                        reviewer_email = @reviewer,
                        reviewed_at_utc = @now
                    WHERE id = @id";
                cmd.Parameters.AddWithValue("@decision", normalizedDecision);
                cmd.Parameters.AddWithValue("@reviewer", actorEmail);
                cmd.Parameters.AddWithValue("@now", DateTime.UtcNow);
                cmd.Parameters.AddWithValue("@id", reviewId);
                await cmd.ExecuteNonQueryAsync();
            }

            await _auditService.LogAsync(
                actorUserId,
                actorEmail,
                1,
                "admin",
                normalizedDecision == "Revoked" ? "ACCESS_REVIEW_REVOKED" : "ACCESS_REVIEW_APPROVED",
                "AccessControl",
                $"User#{item.ReviewedUserId}",
                "POST",
                200,
                clientIp,
                "AdminConsole",
                detail);

            return (true, detail);
        }

        private async Task<HashSet<int>> GetActiveUserIdsSinceAsync(DateTime sinceUtc)
        {
            var ids = new HashSet<int>();
            if (string.IsNullOrWhiteSpace(_connectionString)) return ids;

            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT DISTINCT user_id FROM dbo.activity_audit_logs WHERE user_id IS NOT NULL AND timestamp_utc >= @since";
                cmd.Parameters.AddWithValue("@since", sinceUtc);
                using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    ids.Add(reader.GetInt32(0));
                }
            }
            catch
            {
                // Ignore
            }

            return ids;
        }

        private async Task<HashSet<int>> GetExistingPendingUserIdsAsync(string cycle)
        {
            var ids = new HashSet<int>();
            if (string.IsNullOrWhiteSpace(_connectionString)) return ids;

            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT reviewed_user_id FROM dbo.access_reviews WHERE review_cycle = @cycle AND decision = N'Pending'";
                cmd.Parameters.AddWithValue("@cycle", cycle);
                using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    ids.Add(reader.GetInt32(0));
                }
            }
            catch
            {
                // Ignore
            }

            return ids;
        }
    }
}
