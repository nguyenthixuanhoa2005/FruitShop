using System;
using System.Threading.Tasks;
using FruitShop.Filters;
using FruitShop.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace FruitShop.Controllers
{
    [AdminSecurityFilter(Permission = Permissions.SecurityView)]
    [Route("DdosSecurity")]
    public class DdosSecurityController : Controller
    {
        private readonly DdosGeoSecurityService _ddosService;
        private readonly ActivityAuditService _auditService;

        public DdosSecurityController(DdosGeoSecurityService ddosService, ActivityAuditService auditService)
        {
            _ddosService = ddosService;
            _auditService = auditService;
        }

        [HttpGet("")]
        public async Task<IActionResult> Index(string? eventType = null)
        {
            var policy = _ddosService.GetPolicy();
            var stats = _ddosService.GetSummaryStats();
            var events = await _ddosService.GetRecentEventsAsync(eventType, 150);
            var clientIp = _ddosService.ResolveClientIp(HttpContext);
            var cfCountry = Request.Headers["CF-IPCountry"].ToString();
            var currentGeo = await _ddosService.EvaluateCountryAsync(clientIp, cfCountry);

            ViewBag.Policy = policy;
            ViewBag.Stats = stats;
            ViewBag.Events = events;
            ViewBag.CurrentIp = clientIp;
            ViewBag.CurrentGeo = currentGeo;
            ViewBag.FilterEventType = eventType;
            ViewBag.CfRay = Request.Headers["CF-Ray"].ToString();

            return View();
        }

        [HttpPost("UpdatePolicy")]
        [ValidateAntiForgeryToken]
        [AdminSecurityFilter(Permission = Permissions.SecurityManage)]
        public async Task<IActionResult> UpdatePolicy(
            bool enabled = false,
            bool vietnamOnlyEnabled = false,
            bool allowLoopback = false,
            int rateLimitPerMinutePerIp = 120,
            int burstLimitPer10Seconds = 35,
            int autoBanMinutes = 15)
        {
            var actorEmail = HttpContext.Session.GetString("UserEmail") ?? "Admin";
            var actorIdStr = HttpContext.Session.GetString("UserId");
            int? actorId = int.TryParse(actorIdStr, out var id) ? id : null;
            var clientIp = _ddosService.ResolveClientIp(HttpContext);

            await _ddosService.UpdatePolicyAsync(
                enabled,
                vietnamOnlyEnabled,
                allowLoopback,
                rateLimitPerMinutePerIp,
                burstLimitPer10Seconds,
                autoBanMinutes,
                actorEmail);

            HttpContext.Items["AuditLogged"] = true;
            await _auditService.LogAsync(
                actorId,
                actorEmail,
                1,
                "admin",
                "DDOS_POLICY_UPDATED",
                "DdosSecurity",
                "/DdosSecurity/UpdatePolicy",
                "POST",
                200,
                clientIp,
                Request.Headers["User-Agent"].ToString(),
                $"Cập nhật chính sách Chương 12: Enabled={enabled}, VN-Only={vietnamOnlyEnabled}, Rate={rateLimitPerMinutePerIp}/phút, Burst={burstLimitPer10Seconds}/10s.",
                HttpContext.Session.GetString("SessionIp"));

            TempData["Success"] = "Đã cập nhật cấu hình Anti-DDoS & Geo-Blocking (VN-Only) thành công.";
            return RedirectToAction(nameof(Index));
        }

        [HttpPost("TestGeoIp")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> TestGeoIp(string? testIp, string? simulatedCfCountry = null)
        {
            var ip = string.IsNullOrWhiteSpace(testIp) ? "8.8.8.8" : testIp.Trim();
            var geo = await _ddosService.EvaluateCountryAsync(ip, simulatedCfCountry, bypassLoopback: true);

            if (!geo.IsAllowed)
            {
                _ddosService.RecordBlockedGeo();
                await _ddosService.LogEventAsync(
                    "GEO_BLOCK_FOREIGN_IP",
                    geo.ClientIp,
                    geo.CountryCode,
                    geo.CountryName,
                    "GET",
                    "/ (GeoIP/VPN Check)",
                    403,
                    geo.Reason,
                    Request.Headers["User-Agent"].ToString());
                TempData["GeoTestError"] = $"BỊ CHẶN (HTTP 403): IP {geo.ClientIp} thuộc {geo.CountryName} ({geo.CountryCode}) [{geo.Source}] — {geo.Reason}";
            }
            else
            {
                await _ddosService.LogEventAsync(
                    "GEO_ALLOW_VN",
                    geo.ClientIp,
                    geo.CountryCode,
                    geo.CountryName,
                    "GET",
                    "/ (GeoIP/VPN Check)",
                    200,
                    geo.Reason,
                    Request.Headers["User-Agent"].ToString());
                TempData["GeoTestSuccess"] = $"CHO PHÉP (HTTP 200): IP {geo.ClientIp} thuộc {geo.CountryName} ({geo.CountryCode}) [{geo.Source}] — {geo.Reason}";
            }

            return RedirectToAction(nameof(Index));
        }

        [HttpPost("UnbanFloodIp")]
        [ValidateAntiForgeryToken]
        [AdminSecurityFilter(Permission = Permissions.SecurityManage)]
        public IActionResult UnbanFloodIp(string? ip)
        {
            if (!string.IsNullOrWhiteSpace(ip))
            {
                _ddosService.ClearTempBan(ip);
                TempData["Success"] = $"Đã gỡ tạm khóa Anti-DDoS cho IP {ip}.";
            }
            return RedirectToAction(nameof(Index));
        }
    }
}
