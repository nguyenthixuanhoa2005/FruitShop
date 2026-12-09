using System;
using System.Threading.Tasks;
using FruitShop.Models;
using FruitShop.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FruitShop.Filters
{
    /// <summary>
    /// Bảo vệ khu vực Admin theo nguyên tắc Least Privilege (RBAC):
    /// yêu cầu đăng nhập vai trò đặc quyền (1: admin, 4: staff_orders, 5: staff_inventory, 6: security_auditor),
    /// kiểm tra quyền chi tiết (Permission), bật 2FA, mật khẩu chưa quá hạn 90 ngày và ghi log vi phạm.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    public class AdminSecurityFilter : Attribute, IAsyncActionFilter
    {
        public const int PasswordExpiryDays = 90;

        /// <summary>
        /// Mã quyền tối thiểu bắt buộc để thực thi Controller/Action (VD: "orders.manage").
        /// </summary>
        public string? Permission { get; set; }

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var httpContext = context.HttpContext;
            var userIdStr = httpContext.Session.GetString("UserId");
            if (string.IsNullOrEmpty(userIdStr) || !int.TryParse(userIdStr, out var userId) || userId <= 0)
            {
                context.Result = new RedirectToActionResult("Login", "Home", null);
                return;
            }

            var db = httpContext.RequestServices.GetRequiredService<FruitShopContext>();
            var user = await db.Users
                .Include(u => u.Role)
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == userId && u.DeletedAt == null && u.Status == 1);

            if (user == null)
            {
                httpContext.Session.Clear();
                context.Result = new RedirectToActionResult("Login", "Home", null);
                return;
            }

            var audit = httpContext.RequestServices.GetService<ActivityAuditService>();
            var rbac = httpContext.RequestServices.GetService<RbacAuthorizationService>();
            var clientIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var path = httpContext.Request.Path.Value ?? "/";
            var method = httpContext.Request.Method;
            var ua = httpContext.Request.Headers["User-Agent"].ToString();
            var sessionIp = httpContext.Session.GetString("SessionIp");

            if (!RbacAuthorizationService.IsPrivilegedRole(user.RoleId))
            {
                if (audit != null)
                {
                    httpContext.Items["AuditLogged"] = true;
                    await audit.LogAsync(
                        user.Id,
                        user.Email,
                        user.RoleId,
                        user.Role?.Name ?? "user",
                        "ACCESS_DENIED",
                        "AdminArea",
                        path,
                        method,
                        403,
                        clientIp,
                        ua,
                        $"Tài khoản không có đặc quyền quản trị cố gắng truy cập {path}.",
                        sessionIp);
                }

                context.Result = new RedirectToActionResult("Index", "Home", null);
                return;
            }

            if (!user.TwoFactorEnabled)
            {
                if (context.Controller is Controller ctrl)
                {
                    ctrl.TempData["SecurityWarning"] = "Tài khoản quản trị/nhân viên đặc quyền bắt buộc phải kích hoạt xác thực 2 yếu tố (2FA) trước khi vào khu vực Admin.";
                }
                context.Result = new RedirectToActionResult("EnableTwoFactor", "Account", null);
                return;
            }

            if (!user.LastPasswordChangedAt.HasValue || user.LastPasswordChangedAt.Value.AddDays(PasswordExpiryDays) <= DateTime.UtcNow)
            {
                if (context.Controller is Controller ctrl)
                {
                    ctrl.TempData["SecurityWarning"] = $"Mật khẩu quản trị đã quá {PasswordExpiryDays} ngày chưa đổi. Vui lòng cập nhật mật khẩu mới trước khi tiếp tục.";
                }
                context.Result = new RedirectToActionResult("ChangePassword", "Account", null);
                return;
            }

            // Kiểm tra quyền chi tiết theo RBAC & Least Privilege
            if (!string.IsNullOrWhiteSpace(Permission) && rbac != null && !rbac.HasPermission(user.RoleId, Permission))
            {
                if (audit != null)
                {
                    httpContext.Items["AuditLogged"] = true;
                    await audit.LogAsync(
                        user.Id,
                        user.Email,
                        user.RoleId,
                        user.Role?.Name ?? RbacAuthorizationService.GetRoleDisplayName(user.RoleId),
                        "ACCESS_DENIED",
                        "RBAC",
                        path,
                        method,
                        403,
                        clientIp,
                        ua,
                        $"Từ chối truy cập theo Least Privilege: vai trò #{user.RoleId} thiếu quyền '{Permission}' tại {path}.",
                        sessionIp);
                }

                var isAjax = string.Equals(httpContext.Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase)
                             || httpContext.Request.Headers["Accept"].ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase);

                if (isAjax)
                {
                    context.Result = new JsonResult(new
                    {
                        success = false,
                        message = $"Truy cập bị từ chối (403): Vai trò của bạn không có quyền '{Permission}'."
                    })
                    {
                        StatusCode = StatusCodes.Status403Forbidden
                    };
                    return;
                }

                if (context.Controller is Controller ctrl)
                {
                    ctrl.TempData["SecurityWarning"] = $"Truy cập bị từ chối theo nguyên tắc Least Privilege: tài khoản của bạn không được cấp quyền '{Permission}'.";
                }
                context.Result = new RedirectToActionResult("Index", "Dashboard", null);
                return;
            }

            await next();
        }
    }
}
