using System;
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
    [AdminSecurityFilter(Permission = FruitShop.Services.Permissions.SecurityView)]
    [Route("LoginSecurity")]
    public class LoginSecurityController : Controller
    {
        private readonly FruitShopContext _context;
        private readonly IpBanService _ipBanService;

        public LoginSecurityController(FruitShopContext context, IpBanService ipBanService)
        {
            _context = context;
            _ipBanService = ipBanService;
        }

        [HttpGet("")]
        public async Task<IActionResult> Index()
        {
            var nowUtc = DateTime.UtcNow;
            var lockedUsers = await _context.Users
                .Include(u => u.Role)
                .AsNoTracking()
                .Where(u => u.DeletedAt == null &&
                            (u.Status != 1 || (u.LockoutEnd.HasValue && u.LockoutEnd.Value > nowUtc)))
                .OrderByDescending(u => u.LockoutEnd)
                .ThenBy(u => u.Id)
                .ToListAsync();

            ViewBag.ActiveBans = _ipBanService.GetActiveBans();
            ViewBag.LoginEvents = _ipBanService.GetRecentLoginEvents();
            ViewBag.CurrentIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            ViewBag.CfConnectingIp = Request.Headers["CF-Connecting-IP"].FirstOrDefault();
            ViewBag.XForwardedFor = Request.Headers["X-Forwarded-For"].FirstOrDefault();
            return View(lockedUsers);
        }

        [HttpPost("BanIp")]
        [ValidateAntiForgeryToken]
        public IActionResult BanIp(string? ip, string durationMode = "permanent", string? reason = null)
        {
            var adminEmail = HttpContext.Session.GetString("UserEmail") ?? "Admin";
            TimeSpan? duration = durationMode switch
            {
                "15m" => TimeSpan.FromMinutes(15),
                "60m" => TimeSpan.FromHours(1),
                "24h" => TimeSpan.FromHours(24),
                _ => null // Vĩnh viễn
            };

            var (success, message) = _ipBanService.BanCustom(ip, duration, reason, adminEmail);
            TempData[success ? "Success" : "Error"] = message;
            return RedirectToAction(nameof(Index));
        }

        [HttpPost("UnbanIp")]
        [ValidateAntiForgeryToken]
        public IActionResult UnbanIp(string? ip)
        {
            var adminEmail = HttpContext.Session.GetString("UserEmail") ?? "Admin";
            if (_ipBanService.Unban(ip, adminEmail))
            {
                TempData["Success"] = $"Đã mở khóa thành công địa chỉ IP '{ip}'.";
            }
            else
            {
                TempData["Error"] = $"Không tìm thấy địa chỉ IP '{ip}' trong danh sách đang bị chặn.";
            }
            return RedirectToAction(nameof(Index));
        }

        [HttpPost("UnlockUser")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UnlockUser(int userId)
        {
            var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == userId && u.DeletedAt == null);
            if (user == null)
            {
                TempData["Error"] = "Không tìm thấy tài khoản cần mở khóa.";
                return RedirectToAction(nameof(Index));
            }

            user.Status = 1;
            user.LockoutEnd = null;
            user.FailedLoginCount = 0;
            _context.Users.Update(user);
            await _context.SaveChangesAsync();

            var adminEmail = HttpContext.Session.GetString("UserEmail") ?? "Admin";
            var adminIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            _ipBanService.RecordLoginEvent(
                "AdminUnlockUser",
                user.Email,
                adminIp,
                "AdminConsole",
                $"Admin ({adminEmail}) đã mở khóa tài khoản #{user.Id} ({user.Email}).");

            TempData["Success"] = $"Đã mở khóa tài khoản '{user.Email}' thành công.";
            return RedirectToAction(nameof(Index));
        }
    }
}
