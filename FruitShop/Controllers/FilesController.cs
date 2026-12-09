using System;
using System.Linq;
using System.Threading.Tasks;
using FruitShop.Filters;
using FruitShop.Middleware;
using FruitShop.Models;
using FruitShop.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FruitShop.Controllers
{
    public class FilesController : Controller
    {
        private readonly FruitShopContext _context;
        private readonly SecureFileStorageService _storage;
        private readonly PathSecurityService _pathSecurity;
        private readonly ILogger<FilesController> _logger;

        public FilesController(
            FruitShopContext context,
            SecureFileStorageService storage,
            PathSecurityService pathSecurity,
            ILogger<FilesController> logger)
        {
            _context = context;
            _storage = storage;
            _pathSecurity = pathSecurity;
            _logger = logger;
        }

        private int GetCurrentUserId()
        {
            var idStr = HttpContext.Session.GetString("UserId");
            if (!string.IsNullOrEmpty(idStr) && int.TryParse(idStr, out var id))
            {
                return id;
            }
            return HttpContext.Session.GetInt32("UserId") ?? 0;
        }

        private async Task<bool> IsCurrentUserAdminAsync(int userId)
        {
            if (userId <= 0) return false;
            return await _context.Users
                .AsNoTracking()
                .AnyAsync(u => u.Id == userId && u.RoleId == 1 && u.DeletedAt == null && u.Status == 1);
        }

        [HttpGet("Files")]
        public async Task<IActionResult> Index()
        {
            var userId = GetCurrentUserId();
            if (userId <= 0)
            {
                return RedirectToAction("Login", "Home", new { returnUrl = "/Files" });
            }

            var files = await _context.UserFiles
                .AsNoTracking()
                .Where(f => f.OwnerId == userId)
                .OrderByDescending(f => f.CreatedAt)
                .ToListAsync();

            ViewBag.StorageOutsideWebRoot = true;
            ViewBag.IsCloudConfigured = _storage.IsCloudConfigured;
            return View(files);
        }

        [HttpPost("Files/Upload")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Upload(IFormFile file, string category = "Document")
        {
            var userId = GetCurrentUserId();
            if (userId <= 0)
            {
                return RedirectToAction("Login", "Home", new { returnUrl = "/Files" });
            }

            var allowedCategories = new[] { "Document", "Invoice", "Receipt", "Other" };
            if (!allowedCategories.Contains(category))
            {
                category = "Document";
            }

            var outcome = await _storage.SavePrivateFileAsync(_context, file, userId, category);
            if (!outcome.Success)
            {
                TempData["Error"] = outcome.Message;
            }
            else
            {
                TempData["Success"] = outcome.Message;
            }

            return RedirectToAction(nameof(Index));
        }

        /// <summary>
        /// Tải tệp đặc thù theo ID (GUID) — không bao giờ nhận tên file hay đường dẫn từ người dùng.
        /// Kiểm tra quyền sở hữu và chuẩn hóa đường dẫn trong PrivateStorage.
        /// </summary>
        [HttpGet("Files/Download/{id:guid}")]
        public async Task<IActionResult> Download(Guid id)
        {
            var userId = GetCurrentUserId();
            if (userId <= 0)
            {
                return RedirectToAction("Login", "Home");
            }

            var isAdmin = await IsCurrentUserAdminAsync(userId);
            var fileRecord = await _context.UserFiles
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == id && (x.OwnerId == userId || isAdmin));

            if (fileRecord == null)
            {
                _logger.LogWarning("Từ chối tải tệp không tồn tại hoặc không thuộc sở hữu: fileId={FileId}, userId={UserId}", id, userId);
                return NotFound();
            }

            if (!_storage.TryOpenPrivateFile(fileRecord, out var fullPath))
            {
                return NotFound();
            }

            var safeName = PathSecurityService.SanitizeDownloadFileName(fileRecord.OriginalName);
            return PhysicalFile(fullPath, fileRecord.ContentType, safeName);
        }

        /// <summary>
        /// Chặn mọi yêu cầu tải tệp theo tên/đường dẫn chuỗi (ví dụ: /Files/Download?name=..\..\appsettings.json).
        /// </summary>
        [HttpGet("Files/Download")]
        [HttpGet("Files/Download/{**rawName}")]
        public IActionResult RejectPathBasedDownload(string? name = null, string? rawName = null)
        {
            var payload = rawName ?? name ?? string.Empty;
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            _pathSecurity.RecordBlockedAttempt(ip, Request.Method, Request.Path, "name/rawName", payload, "Từ chối tải tệp theo đường dẫn thô (chỉ hỗ trợ GUID)");
            _logger.LogWarning("Chặn yêu cầu tải tệp không hợp lệ bằng đường dẫn chuỗi: ip={Ip}, payload={Payload}", ip, payload);

            Response.Headers[LfiLfdProtectionMiddleware.BlockedHeaderName] = "1";
            return NotFound("Chỉ cho phép truy cập tệp bằng mã định danh GUID hợp lệ.");
        }

        [HttpPost("Files/GenerateSignedUrl/{id:guid}")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> GenerateSignedUrl(Guid id)
        {
            var userId = GetCurrentUserId();
            if (userId <= 0)
            {
                return Unauthorized(new { success = false, message = "Vui lòng đăng nhập." });
            }

            var isAdmin = await IsCurrentUserAdminAsync(userId);
            var fileRecord = await _context.UserFiles
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == id && (x.OwnerId == userId || isAdmin));

            if (fileRecord == null)
            {
                return NotFound(new { success = false, message = "Không tìm thấy tệp hoặc bạn không có quyền truy cập." });
            }

            var ttl = SecureFileStorageService.DefaultSignedUrlTtl;
            var token = _storage.GenerateLocalSignedToken(fileRecord.Id, fileRecord.OwnerId, ttl);
            var localSignedUrl = Url.Action(nameof(SignedDownload), "Files", new { token }, Request.Scheme);
            var cloudSignedUrl = _storage.GenerateCloudSignedUrl(fileRecord, ttl);
            var expiresAt = DateTime.UtcNow.Add(ttl);

            return Json(new
            {
                success = true,
                fileId = fileRecord.Id,
                fileName = fileRecord.OriginalName,
                localSignedUrl,
                cloudSignedUrl,
                isCloudSynced = fileRecord.IsCloudSynced,
                expiresInMinutes = (int)ttl.TotalMinutes,
                expiresAtLocal = expiresAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss")
            });
        }

        [HttpGet("Files/SignedDownload")]
        public async Task<IActionResult> SignedDownload(string? token)
        {
            if (!_storage.ValidateLocalSignedToken(token, out var fileId, out var ownerId))
            {
                Response.Headers[LfiLfdProtectionMiddleware.BlockedHeaderName] = "1";
                return NotFound("Liên kết tải tệp không hợp lệ hoặc đã hết hạn (5 phút).");
            }

            var fileRecord = await _context.UserFiles
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == fileId && x.OwnerId == ownerId);

            if (fileRecord == null || !_storage.TryOpenPrivateFile(fileRecord, out var fullPath))
            {
                return NotFound();
            }

            var safeName = PathSecurityService.SanitizeDownloadFileName(fileRecord.OriginalName);
            return PhysicalFile(fullPath, fileRecord.ContentType, safeName);
        }

        [HttpPost("Files/Delete/{id:guid}")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Delete(Guid id)
        {
            var userId = GetCurrentUserId();
            if (userId <= 0)
            {
                return RedirectToAction("Login", "Home");
            }

            var isAdmin = await IsCurrentUserAdminAsync(userId);
            var fileRecord = await _context.UserFiles
                .FirstOrDefaultAsync(x => x.Id == id && (x.OwnerId == userId || isAdmin));

            if (fileRecord == null)
            {
                TempData["Error"] = "Không tìm thấy tệp hoặc bạn không có quyền xóa.";
                return RedirectToAction(nameof(Index));
            }

            await _storage.DeleteFileAsync(_context, fileRecord);
            TempData["Success"] = $"Đã xóa an toàn tệp '{fileRecord.OriginalName}'.";
            return RedirectToAction(nameof(Index));
        }

        [AdminSecurityFilter(Permission = FruitShop.Services.Permissions.SecurityView)]
        [HttpGet("Files/AdminAudit")]
        public async Task<IActionResult> AdminAudit()
        {
            var allFiles = await _context.UserFiles
                .Include(f => f.Owner)
                .AsNoTracking()
                .OrderByDescending(f => f.CreatedAt)
                .Take(100)
                .ToListAsync();

            ViewBag.BlockedEvents = _pathSecurity.GetRecentBlockedEvents();
            ViewBag.StorageRoot = _storage.StorageRoot;
            ViewBag.IsCloudConfigured = _storage.IsCloudConfigured;
            return View(allFiles);
        }
    }
}
