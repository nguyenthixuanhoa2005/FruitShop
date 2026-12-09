using System;
using System.IO;
using System.Threading.Tasks;
using FruitShop.Services;
using Microsoft.AspNetCore.Http;

namespace FruitShop.Middleware
{
    /// <summary>
    /// Middleware ghi nhận nhật ký hoạt động chi tiết của người dùng & quản trị viên,
    /// đồng thời kích hoạt bộ phát hiện bất thường (Chương 10).
    /// </summary>
    public class ActivityAuditMiddleware
    {
        private readonly RequestDelegate _next;

        private static readonly string[] StaticExtensions =
        {
            ".css", ".js", ".png", ".jpg", ".jpeg", ".gif", ".svg", ".ico", ".woff", ".woff2", ".ttf", ".map"
        };

        private static readonly string[] SensitiveGetPrefixes =
        {
            "/users", "/accesscontrol", "/securityincidents", "/loginsecurity",
            "/rfisecurity", "/adminaddon", "/files/adminaudit", "/files/download",
            "/statistics", "/inventory", "/orders/details"
        };

        public ActivityAuditMiddleware(RequestDelegate next)
        {
            _next = next;
        }

        public async Task InvokeAsync(HttpContext context, ActivityAuditService auditService)
        {
            var path = context.Request.Path.Value ?? "/";
            if (IsStaticAsset(path))
            {
                await _next(context);
                return;
            }

            await _next(context);

            // Nếu filter hoặc controller đã chủ động ghi log chi tiết cho request này thì bỏ qua để tránh trùng lặp
            if (context.Items.ContainsKey("AuditLogged"))
            {
                return;
            }

            var method = context.Request.Method.ToUpperInvariant();
            var statusCode = context.Response.StatusCode;
            var isMutating = method is "POST" or "PUT" or "DELETE" or "PATCH";
            var isSecurityStatus = statusCode is 401 or 403 or 429;
            var isSensitiveGet = method == "GET" && IsSensitivePath(path);

            if (!isMutating && !isSecurityStatus && !isSensitiveGet)
            {
                return;
            }

            var userIdStr = context.Session.GetString("UserId");
            int? userId = int.TryParse(userIdStr, out var parsedId) ? parsedId : null;
            var email = context.Session.GetString("UserEmail") ?? "anonymous";
            var roleStr = context.Session.GetString("UserRole");
            byte? roleId = byte.TryParse(roleStr, out var parsedRole) ? parsedRole : null;
            var sessionIp = context.Session.GetString("SessionIp");
            var clientIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var userAgent = context.Request.Headers["User-Agent"].ToString();

            var module = ResolveModule(path);
            var action = statusCode == 403
                ? (path.StartsWith("/Home/Login", StringComparison.OrdinalIgnoreCase) ? "LOGIN_BLOCKED_403" : "ACCESS_DENIED")
                : $"{method}_{module.ToUpperInvariant()}";

            var detail = $"{method} {path} -> HTTP {statusCode}";

            await auditService.LogAsync(
                userId,
                email,
                roleId,
                RbacAuthorizationService.GetRoleDisplayName(roleId),
                action,
                module,
                path,
                method,
                statusCode,
                clientIp,
                userAgent,
                detail,
                sessionIp);
        }

        private static bool IsStaticAsset(string path)
        {
            var ext = Path.GetExtension(path);
            if (string.IsNullOrEmpty(ext)) return false;
            foreach (var s in StaticExtensions)
            {
                if (ext.Equals(s, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static bool IsSensitivePath(string path)
        {
            foreach (var prefix in SensitiveGetPrefixes)
            {
                if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static string ResolveModule(string path)
        {
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 ? parts[0] : "Home";
        }
    }
}
