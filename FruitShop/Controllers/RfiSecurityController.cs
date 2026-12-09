using System;
using System.Linq;
using System.Threading.Tasks;
using FruitShop.Filters;
using FruitShop.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace FruitShop.Controllers
{
    [AdminSecurityFilter(Permission = FruitShop.Services.Permissions.SecurityView)]
    [Route("RfiSecurity")]
    public class RfiSecurityController : Controller
    {
        private readonly RfiProtectionService _rfiService;
        private readonly UploadSecurityService _uploadSecurity;
        private readonly SandboxedExecutionService _sandboxService;

        public RfiSecurityController(
            RfiProtectionService rfiService,
            UploadSecurityService uploadSecurity,
            SandboxedExecutionService sandboxService)
        {
            _rfiService = rfiService;
            _uploadSecurity = uploadSecurity;
            _sandboxService = sandboxService;
        }

        [HttpGet("")]
        public IActionResult Index()
        {
            ViewBag.BlockedEvents = _rfiService.GetRecentBlockedEvents();
            ViewBag.SandboxAudits = _sandboxService.GetRecentAudits();
            ViewBag.TrustedDomains = _rfiService.TrustedOutboundDomains;
            return View();
        }

        [HttpPost("TestOutboundUrl")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> TestOutboundUrl(string? url)
        {
            var result = await _rfiService.ValidateOutboundUrlAsync(url);
            if (!result.IsAllowed)
            {
                var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                _rfiService.RecordBlockedAttempt(
                    ip,
                    "POST",
                    "/RfiSecurity/TestOutboundUrl",
                    "url",
                    url ?? string.Empty,
                    result.Reason,
                    "SSRF/RFI");
            }

            var blockedEvents = _rfiService.GetRecentBlockedEvents();
            return Json(new
            {
                allowed = result.IsAllowed,
                reason = result.Reason,
                normalizedUrl = result.NormalizedUrl,
                resolvedIps = result.ResolvedIps,
                blockedEventsCount = blockedEvents.Count,
                latestBlockedEvent = !result.IsAllowed ? ToBlockedDto(blockedEvents.FirstOrDefault()) : null
            });
        }

        [HttpPost("TestUploadScan")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> TestUploadScan(IFormFile? testFile, string profile = "ProductImage")
        {
            var uploadProfile = profile switch
            {
                "SpreadsheetImport" => UploadProfile.SpreadsheetImport,
                "PrivateDocument" => UploadProfile.PrivateDocument,
                _ => UploadProfile.ProductImage
            };

            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var outcome = await _uploadSecurity.InspectUploadAsync(testFile, uploadProfile, ip, "/RfiSecurity/TestUploadScan");

            var blockedEvents = _rfiService.GetRecentBlockedEvents();
            return Json(new
            {
                allowed = outcome.IsAllowed,
                message = outcome.Message,
                detectedRule = outcome.DetectedRule,
                fileName = outcome.SafeFileName,
                extension = outcome.Extension,
                fileSizeBytes = outcome.FileSizeBytes,
                blockedEventsCount = blockedEvents.Count,
                latestBlockedEvent = !outcome.IsAllowed ? ToBlockedDto(blockedEvents.FirstOrDefault()) : null
            });
        }

        [HttpPost("RunSandbox")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RunSandbox(
            string taskMode = "formula",
            string? expression = "(price * qty) * (1 - discount / 100) + shipping",
            decimal price = 120000,
            int qty = 3,
            decimal discount = 10,
            decimal shipping = 30000,
            bool preferDocker = false,
            IFormFile? sandboxFile = null)
        {
            SandboxExecutionAudit audit;
            if (string.Equals(taskMode, "file", StringComparison.OrdinalIgnoreCase) && sandboxFile != null)
            {
                audit = await _sandboxService.InspectFileInSandboxAsync(sandboxFile, preferDocker);
            }
            else
            {
                audit = await _sandboxService.ExecuteSafeFormulaAsync(
                    expression ?? string.Empty,
                    price,
                    qty,
                    discount,
                    shipping,
                    preferDocker);
            }

            var blockedEvents = _rfiService.GetRecentBlockedEvents();
            var audits = _sandboxService.GetRecentAudits();
            var latestBlocked = blockedEvents.FirstOrDefault();

            return Json(new
            {
                success = audit.Status == "Success",
                blockedEventsCount = blockedEvents.Count,
                sandboxTotalCount = audits.Count,
                sandboxReleasedCount = audits.Count(a => a.IsReleased),
                latestBlockedEvent = audit.Status == "Blocked" ? ToBlockedDto(latestBlocked) : null,
                audit = new
                {
                    audit.ExecutionId,
                    startedAtLocal = audit.StartedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss"),
                    audit.TaskType,
                    audit.IsolationMode,
                    audit.Status,
                    audit.Summary,
                    audit.AllocationMs,
                    audit.ExecutionMs,
                    audit.TeardownMs,
                    audit.TotalLifetimeMs,
                    audit.IsReleased,
                    audit.ResidualFilesCount,
                    audit.WorkspacePath
                }
            });
        }

        [HttpPost("AddTrustedDomain")]
        [ValidateAntiForgeryToken]
        public IActionResult AddTrustedDomain(string? domain)
        {
            var (success, message) = _rfiService.AddTrustedDomain(domain);
            return Json(new
            {
                success,
                message,
                domains = _rfiService.TrustedOutboundDomains
            });
        }

        [HttpPost("RemoveTrustedDomain")]
        [ValidateAntiForgeryToken]
        public IActionResult RemoveTrustedDomain(string? domain)
        {
            var (success, message) = _rfiService.RemoveTrustedDomain(domain);
            return Json(new
            {
                success,
                message,
                domains = _rfiService.TrustedOutboundDomains
            });
        }

        private static object? ToBlockedDto(RfiBlockedEvent? ev)
        {
            if (ev == null) return null;
            return new
            {
                timestampLocal = ev.TimestampUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss"),
                ev.Category,
                ev.ClientIp,
                ev.Method,
                ev.Path,
                ev.ParameterName,
                ev.RawPayload,
                ev.MatchedRule
            };
        }
    }
}
