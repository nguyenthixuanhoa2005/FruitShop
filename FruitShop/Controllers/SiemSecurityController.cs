using System;
using System.Linq;
using System.Threading.Tasks;
using FruitShop.Filters;
using FruitShop.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace FruitShop.Controllers
{
    [AdminSecurityFilter(Permission = Permissions.SecurityView)]
    [Route("SiemSecurity")]
    public class SiemSecurityController : Controller
    {
        private readonly SiemCorrelationService _siem;
        private readonly IpBanService _ipBanService;
        private readonly ActivityAuditService _auditService;

        public SiemSecurityController(
            SiemCorrelationService siem,
            IpBanService ipBanService,
            ActivityAuditService auditService)
        {
            _siem = siem;
            _ipBanService = ipBanService;
            _auditService = auditService;
        }

        [HttpGet("")]
        public async Task<IActionResult> Index(string tab = "siem")
        {
            var unifiedLogs = await _siem.GetUnifiedLogsAsync(40);
            var alerts = await _siem.GetSiemAlertsAsync(100);
            var audits = await _siem.GetAuditsAsync();
            var trainings = await _siem.GetTrainingsAsync();
            var postureChecks = _siem.RunLiveSecurityAssessment();
            var activeBans = _ipBanService.GetActiveBans();

            ViewBag.ActiveTab = tab;
            ViewBag.UnifiedLogs = unifiedLogs;
            ViewBag.Alerts = alerts;
            ViewBag.Audits = audits;
            ViewBag.Trainings = trainings;
            ViewBag.PostureChecks = postureChecks;
            ViewBag.ActiveBans = activeBans;
            ViewBag.PostureScore = postureChecks.Count == 0
                ? 100
                : (int)Math.Round(postureChecks.Count(c => c.Passed) * 100.0 / postureChecks.Count);

            return View();
        }

        [HttpPost("RunSiemScan")]
        [ValidateAntiForgeryToken]
        [AdminSecurityFilter(Permission = Permissions.SecurityManage)]
        public async Task<IActionResult> RunSiemScan(bool autoBlock = true)
        {
            var actorEmail = HttpContext.Session.GetString("UserEmail") ?? "Admin";
            var res = await _siem.RunCorrelationScanAsync(autoBlock, actorEmail);
            TempData["Success"] = res.Summary;
            return RedirectToAction(nameof(Index), new { tab = "siem" });
        }

        [HttpPost("IngestRawLogs")]
        [ValidateAntiForgeryToken]
        [AdminSecurityFilter(Permission = Permissions.SecurityManage)]
        public async Task<IActionResult> IngestRawLogs(string? rawLogs, string? rawLogsBase64, bool autoBlock = true)
        {
            var actorEmail = HttpContext.Session.GetString("UserEmail") ?? "Admin";
            var actorIdStr = HttpContext.Session.GetString("UserId");
            int? actorId = int.TryParse(actorIdStr, out var id) ? id : null;
            var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            if (string.IsNullOrWhiteSpace(rawLogs) && !string.IsNullOrWhiteSpace(rawLogsBase64))
            {
                try
                {
                    rawLogs = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(rawLogsBase64));
                }
                catch
                {
                    rawLogs = null;
                }
            }

            if (string.IsNullOrWhiteSpace(rawLogs))
            {
                TempData["Error"] = "Vui lòng nhập nội dung log cần phân tích.";
                return RedirectToAction(nameof(Index), new { tab = "siem" });
            }

            var alert = await _siem.IngestAndEvaluateRawLogsAsync(rawLogs, autoBlock, actorEmail);

            HttpContext.Items["AuditLogged"] = true;
            await _auditService.LogAsync(
                actorId,
                actorEmail,
                1,
                "admin",
                "SIEM_RAW_LOG_EVALUATED",
                "SiemSecurity",
                $"IP:{alert.ClientIp}",
                "POST",
                200,
                clientIp,
                Request.Headers["User-Agent"].ToString(),
                alert.Summary,
                HttpContext.Session.GetString("SessionIp"));

            TempData[alert.IsConfirmedAttack ? "DangerAlert" : "Success"] = alert.Summary;
            return RedirectToAction(nameof(Index), new { tab = "siem" });
        }

        [HttpPost("AddAuditReport")]
        [ValidateAntiForgeryToken]
        [AdminSecurityFilter(Permission = Permissions.SecurityManage)]
        public async Task<IActionResult> AddAuditReport(
            string auditType,
            string auditorOrg,
            string scope,
            int findingsCritical = 0,
            int findingsHigh = 0,
            int findingsMedium = 0,
            int findingsLow = 0,
            int overallScore = 95,
            string summaryReport = "")
        {
            await _siem.AddAuditAsync(
                string.IsNullOrWhiteSpace(auditType) ? "Penetration Testing (Bên thứ 3)" : auditType,
                string.IsNullOrWhiteSpace(auditorOrg) ? "External Pentest Partner" : auditorOrg,
                string.IsNullOrWhiteSpace(scope) ? "Full Web Application & API" : scope,
                findingsCritical, findingsHigh, findingsMedium, findingsLow, overallScore,
                string.IsNullOrWhiteSpace(summaryReport) ? "Đã hoàn tất kiểm thử và xác nhận an toàn." : summaryReport);

            TempData["Success"] = "Đã ghi nhận báo cáo Audit / Pentest định kỳ mới.";
            return RedirectToAction(nameof(Index), new { tab = "audit" });
        }

        [HttpPost("AddTraining")]
        [ValidateAntiForgeryToken]
        [AdminSecurityFilter(Permission = Permissions.SecurityManage)]
        public async Task<IActionResult> AddTraining(
            string title,
            string targetAudience,
            string topic,
            int participantsCount = 20,
            int completionRate = 100,
            string materialSummary = "")
        {
            await _siem.AddTrainingAsync(
                string.IsNullOrWhiteSpace(title) ? "Đào tạo An toàn Thông tin định kỳ" : title,
                string.IsNullOrWhiteSpace(targetAudience) ? "Đội ngũ IT & Nhân viên" : targetAudience,
                string.IsNullOrWhiteSpace(topic) ? "Security Awareness" : topic,
                participantsCount,
                completionRate,
                string.IsNullOrWhiteSpace(materialSummary) ? "Tài liệu nội bộ và hướng dẫn thực hành." : materialSummary);

            TempData["Success"] = "Đã thêm chương trình đào tạo & nâng cao văn hóa bảo mật mới.";
            return RedirectToAction(nameof(Index), new { tab = "culture" });
        }
    }
}
