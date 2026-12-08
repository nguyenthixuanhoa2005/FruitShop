using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using FruitShop.Filters;
using FruitShop.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace FruitShop.AddonSecurity
{
    [AdminSecurityFilter]
    [Route("AdminAddon")]
    public class AdminAddonController : Controller
    {
        private readonly ILogger<AdminAddonController> _logger;
        private readonly AddonScanner _scanner;

        public AdminAddonController(ILogger<AdminAddonController> logger)
        {
            _logger = logger;
            _scanner = new AddonScanner();
        }

        [HttpGet("")]
        public IActionResult Index()
        {
            return View();
        }

        [HttpPost("Upload")]
        [ValidateAntiForgeryToken]
        public IActionResult Upload(IFormFile addonFile)
        {
            if (addonFile == null || addonFile.Length == 0)
            {
                ViewBag.Error = "Vui lòng chọn tệp .zip của gói Add-on cần cài đặt!";
                return View("Index");
            }

            var safeFileName = PathSecurityService.SanitizeDownloadFileName(addonFile.FileName, "addon.zip");
            var extension = Path.GetExtension(safeFileName).ToLowerInvariant();
            if (extension != ".zip")
            {
                ViewBag.Error = "Chỉ chấp nhận tệp nén định dạng .zip!";
                return View("Index");
            }

            var tempDir = Path.Combine(Path.GetTempPath(), "FruitShop_Addon_" + Guid.NewGuid().ToString("N"));
            if (!PathSecurityService.TryResolveSafePath(tempDir, safeFileName, out var zipPath))
            {
                ViewBag.Error = "Tên tệp Add-on không hợp lệ (nghi ngờ Path Traversal).";
                return View("Index");
            }

            try
            {
                Directory.CreateDirectory(tempDir);
                using (var stream = new FileStream(zipPath, FileMode.Create))
                {
                    addonFile.CopyTo(stream);
                }

                var extractDir = Path.Combine(tempDir, "extracted");
                Directory.CreateDirectory(extractDir);

                // Giải nén an toàn từng entry và kiểm tra Zip Slip (chặn ../ thoát khỏi thư mục tạm)
                using (var archive = ZipFile.OpenRead(zipPath))
                {
                    foreach (var entry in archive.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name))
                        {
                            continue;
                        }

                        if (!PathSecurityService.TryResolveSafePath(extractDir, entry.FullName, out var destinationPath))
                        {
                            _logger.LogWarning("Phát hiện Zip Slip trong gói Add-on {Name}: entry={Entry}", safeFileName, entry.FullName);
                            ViewBag.Error = $"Phát hiện đường dẫn độc hại (Zip Slip) bên trong tệp nén: '{entry.FullName}'.";
                            return View("Index");
                        }

                        var destParent = Path.GetDirectoryName(destinationPath);
                        if (!string.IsNullOrEmpty(destParent))
                        {
                            Directory.CreateDirectory(destParent);
                        }

                        entry.ExtractToFile(destinationPath, overwrite: true);
                    }
                }

                // Quét bảo mật add-on
                var findings = _scanner.ScanDirectory(extractDir);

                if (findings.Any())
                {
                    _logger.LogWarning("Add-on {Name} có {Count} dấu hiệu đáng ngờ", safeFileName, findings.Count);
                    ViewBag.AddonName = safeFileName;
                    ViewBag.FindingsCount = findings.Count;
                    ViewBag.ExtractDir = extractDir;
                    return View("AddonWarning", findings);
                }

                ViewBag.Success = $"Gói Add-on '{safeFileName}' đã được quét bảo mật thành công: KHÔNG phát hiện mã độc hại!";
                return View("Index");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi giải nén hoặc quét Add-on");
                ViewBag.Error = "Lỗi khi xử lý gói Add-on: " + ex.Message;
                return View("Index");
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, recursive: true);
                    }
                }
                catch
                {
                    // Bỏ qua lỗi dọn dẹp thư mục tạm
                }
            }
        }
    }
}
