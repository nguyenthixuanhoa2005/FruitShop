using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FruitShop.Filters;
using FruitShop.Models;
using FruitShop.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FruitShop.Controllers
{
    [AdminSecurityFilter(Permission = Permissions.AuditView)]
    [Route("AccessControl")]
    public class AccessControlController : Controller
    {
        private readonly FruitShopContext _context;
        private readonly RbacAuthorizationService _rbac;
        private readonly ActivityAuditService _audit;
        private readonly AccessReviewService _accessReview;

        public AccessControlController(
            FruitShopContext context,
            RbacAuthorizationService rbac,
            ActivityAuditService audit,
            AccessReviewService accessReview)
        {
            _context = context;
            _rbac = rbac;
            _audit = audit;
            _accessReview = accessReview;
        }

        [HttpGet("")]
        public async Task<IActionResult> Index(
            string tab = "rbac",
            string? actorType = null,
            string? riskLevel = null,
            bool anomaliesOnly = false,
            string? search = null)
        {
            var permissions = await _rbac.GetAllPermissionsAsync();
            var matrix = await _rbac.GetRolePermissionMatrixAsync();
            var auditLogs = await _audit.GetLogsAsync(actorType, riskLevel, anomaliesOnly, search, 150);
            var summary = await _audit.GetSummaryAsync();
            var reviews = await _accessReview.GetReviewsAsync();
            var privilegedUsers = await _context.Users
                .Include(u => u.Role)
                .AsNoTracking()
                .Where(u => u.DeletedAt == null && (u.RoleId == 1 || u.RoleId == 4 || u.RoleId == 5 || u.RoleId == 6))
                .OrderBy(u => u.RoleId)
                .ThenBy(u => u.Id)
                .ToListAsync();

            ViewBag.ActiveTab = tab;
            ViewBag.Roles = RbacAuthorizationService.KnownRoles;
            ViewBag.Permissions = permissions;
            ViewBag.Matrix = matrix;
            ViewBag.AuditLogs = auditLogs;
            ViewBag.Summary = summary;
            ViewBag.Reviews = reviews;
            ViewBag.PrivilegedUsers = privilegedUsers;
            ViewBag.ReviewCycle = AccessReviewService.GetCurrentReviewCycle();
            ViewBag.FilterActorType = actorType;
            ViewBag.FilterRiskLevel = riskLevel;
            ViewBag.FilterAnomaliesOnly = anomaliesOnly;
            ViewBag.FilterSearch = search;

            var roleStr = HttpContext.Session.GetString("UserRole");
            byte.TryParse(roleStr, out var currentRoleId);
            ViewBag.IsSuperAdmin = currentRoleId == 1;

            return View();
        }

        [HttpPost("TogglePermission")]
        [ValidateAntiForgeryToken]
        [AdminSecurityFilter(Permission = Permissions.UsersManage)]
        public async Task<IActionResult> TogglePermission(byte roleId, string permissionCode, bool grant)
        {
            var actorEmail = HttpContext.Session.GetString("UserEmail") ?? "Admin";
            var actorIdStr = HttpContext.Session.GetString("UserId");
            int? actorId = int.TryParse(actorIdStr, out var id) ? id : null;
            var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            var (success, message) = await _rbac.ToggleRolePermissionAsync(roleId, permissionCode, grant, actorEmail);

            HttpContext.Items["AuditLogged"] = true;
            await _audit.LogAsync(
                actorId,
                actorEmail,
                1,
                "admin",
                "PERMISSION_TOGGLED",
                "AccessControl",
                $"Role#{roleId}:{permissionCode}",
                "POST",
                success ? 200 : 400,
                clientIp,
                Request.Headers["User-Agent"].ToString(),
                message,
                HttpContext.Session.GetString("SessionIp"));

            TempData[success ? "Success" : "Error"] = message;
            return RedirectToAction(nameof(Index), new { tab = "rbac" });
        }

        [HttpPost("AssignRole")]
        [ValidateAntiForgeryToken]
        [AdminSecurityFilter(Permission = Permissions.UsersManage)]
        public async Task<IActionResult> AssignRole(int userId, byte roleId)
        {
            var actorIdStr = HttpContext.Session.GetString("UserId");
            int.TryParse(actorIdStr, out var actorId);
            var actorEmail = HttpContext.Session.GetString("UserEmail") ?? "Admin";
            var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            if (userId == actorId)
            {
                TempData["Error"] = "Không thể tự thay đổi vai trò của chính tài khoản đang đăng nhập.";
                return RedirectToAction(nameof(Index), new { tab = "rbac" });
            }

            var target = await _context.Users.FirstOrDefaultAsync(u => u.Id == userId && u.DeletedAt == null);
            if (target == null)
            {
                TempData["Error"] = "Không tìm thấy người dùng.";
                return RedirectToAction(nameof(Index), new { tab = "rbac" });
            }

            var oldRole = target.RoleId;
            target.RoleId = roleId;
            await _context.SaveChangesAsync();

            HttpContext.Items["AuditLogged"] = true;
            await _audit.LogAsync(
                actorId,
                actorEmail,
                1,
                "admin",
                "ROLE_CHANGED",
                "AccessControl",
                $"User#{target.Id}",
                "POST",
                200,
                clientIp,
                Request.Headers["User-Agent"].ToString(),
                $"Gán vai trò cho {target.Email}: Role#{oldRole} -> Role#{roleId} ({RbacAuthorizationService.GetRoleDisplayName(roleId)}).",
                HttpContext.Session.GetString("SessionIp"));

            TempData["Success"] = $"Đã cập nhật vai trò cho {target.Email} thành {RbacAuthorizationService.GetRoleDisplayName(roleId)}.";
            return RedirectToAction(nameof(Index), new { tab = "rbac" });
        }

        [HttpPost("RunAccessReview")]
        [ValidateAntiForgeryToken]
        [AdminSecurityFilter(Permission = Permissions.AccessReviewManage)]
        public async Task<IActionResult> RunAccessReview()
        {
            var actorEmail = HttpContext.Session.GetString("UserEmail") ?? "Admin";
            var count = await _accessReview.RunPeriodicScanAsync(actorEmail);
            TempData["Success"] = $"Đã hoàn tất quét đánh giá quyền định kỳ ({AccessReviewService.GetCurrentReviewCycle()}): phát hiện {count} mục mới cần xử lý.";
            return RedirectToAction(nameof(Index), new { tab = "review" });
        }

        [HttpPost("ReviewDecision")]
        [ValidateAntiForgeryToken]
        [AdminSecurityFilter(Permission = Permissions.AccessReviewManage)]
        public async Task<IActionResult> ReviewDecision(int reviewId, string decision)
        {
            var actorIdStr = HttpContext.Session.GetString("UserId");
            int? actorId = int.TryParse(actorIdStr, out var id) ? id : null;
            var actorEmail = HttpContext.Session.GetString("UserEmail") ?? "Admin";
            var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            var (success, message) = await _accessReview.ApplyDecisionAsync(reviewId, decision, actorId, actorEmail, clientIp);
            TempData[success ? "Success" : "Error"] = message;
            return RedirectToAction(nameof(Index), new { tab = "review" });
        }
    }
}
