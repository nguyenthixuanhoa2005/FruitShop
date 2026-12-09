using System;
using System.Threading.Tasks;
using FruitShop.Filters;
using FruitShop.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace FruitShop.Controllers
{
    [AdminSecurityFilter(Permission = Permissions.SecurityView)]
    [Route("BackupRecovery")]
    public class BackupRecoveryController : Controller
    {
        private readonly BackupRecoveryService _backupService;
        private readonly ActivityAuditService _auditService;

        public BackupRecoveryController(BackupRecoveryService backupService, ActivityAuditService auditService)
        {
            _backupService = backupService;
            _auditService = auditService;
        }

        [HttpGet("")]
        public async Task<IActionResult> Index()
        {
            var stats = await _backupService.GetSummaryStatsAsync();
            var schedules = await _backupService.GetSchedulesAsync();
            var jobs = await _backupService.GetBackupJobsAsync(100);

            ViewBag.Stats = stats;
            ViewBag.Schedules = schedules;
            ViewBag.Jobs = jobs;
            return View();
        }

        [HttpPost("RunBackup")]
        [ValidateAntiForgeryToken]
        [AdminSecurityFilter(Permission = Permissions.SecurityManage)]
        public async Task<IActionResult> RunBackup(string tier = "Manual", bool pushToCloud = true, bool verifyRestore = true)
        {
            var actorEmail = HttpContext.Session.GetString("UserEmail") ?? "Admin";
            var actorIdStr = HttpContext.Session.GetString("UserId");
            int? actorId = int.TryParse(actorIdStr, out var id) ? id : null;
            var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            var job = await _backupService.CreateBackupAsync(tier, actorEmail, pushToCloud, verifyRestore);

            HttpContext.Items["AuditLogged"] = true;
            await _auditService.LogAsync(
                actorId,
                actorEmail,
                1,
                "admin",
                "BACKUP_CREATED",
                "BackupRecovery",
                job.BackupCode,
                "POST",
                200,
                clientIp,
                Request.Headers["User-Agent"].ToString(),
                $"Tạo bản sao lưu {job.BackupCode} ({job.ScheduleTier}, {job.FileSizeBytes} bytes), SHA256={job.Sha256Hash}, Cloud={job.CloudStatus}, RestoreTest={job.RestoreTestStatus}.",
                HttpContext.Session.GetString("SessionIp"));

            TempData["Success"] = $"Đã tạo bản sao lưu '{job.CompressedFileName}' ({job.FileSizeBytes:N0} bytes) — Đã lưu Local + Offline Read-Only Vault + {job.CloudStatus}. Kết quả kiểm tra phục hồi: {job.RestoreTestStatus}.";
            return RedirectToAction(nameof(Index));
        }

        [HttpPost("VerifyRestore")]
        [ValidateAntiForgeryToken]
        [AdminSecurityFilter(Permission = Permissions.SecurityManage)]
        public async Task<IActionResult> VerifyRestore(long jobId)
        {
            var actorEmail = HttpContext.Session.GetString("UserEmail") ?? "Admin";
            var actorIdStr = HttpContext.Session.GetString("UserId");
            int? actorId = int.TryParse(actorIdStr, out var id) ? id : null;
            var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            var (success, message) = await _backupService.VerifyIntegrityAndRestoreDrillAsync(jobId, actorEmail);

            HttpContext.Items["AuditLogged"] = true;
            await _auditService.LogAsync(
                actorId,
                actorEmail,
                1,
                "admin",
                "BACKUP_RESTORE_DRILL",
                "BackupRecovery",
                $"Job#{jobId}",
                "POST",
                success ? 200 : 500,
                clientIp,
                Request.Headers["User-Agent"].ToString(),
                message,
                HttpContext.Session.GetString("SessionIp"));

            TempData[success ? "Success" : "Error"] = message;
            return RedirectToAction(nameof(Index));
        }

        [HttpPost("UpdateSchedule")]
        [ValidateAntiForgeryToken]
        [AdminSecurityFilter(Permission = Permissions.SecurityManage)]
        public async Task<IActionResult> UpdateSchedule(
            string tier,
            int retentionDays = 7,
            bool pushToCloud = false,
            bool autoVerifyRestore = false,
            bool isEnabled = false)
        {
            await _backupService.UpdateScheduleAsync(tier, retentionDays, pushToCloud, autoVerifyRestore, isEnabled);
            TempData["Success"] = $"Đã cập nhật quy tắc lịch sao lưu '{tier}'.";
            return RedirectToAction(nameof(Index));
        }
    }
}
