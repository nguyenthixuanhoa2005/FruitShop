using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using CloudinaryDotNet;
using CloudinaryDotNet.Actions;
using FruitShop.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace FruitShop.Services
{
    public sealed record FileUploadOutcome(bool Success, string Message, UserFile? FileRecord);

    /// <summary>
    /// Quản lý lưu trữ tệp đặc thù ngoài wwwroot (PrivateStorage) kết hợp đồng bộ Cloud riêng tư (Cloudinary Private)
    /// và cấp liên kết tải có chữ ký hết hạn sau 5 phút.
    /// </summary>
    public class SecureFileStorageService
    {
        public const long MaxFileSizeBytes = 10 * 1024 * 1024; // 10 MB
        public static readonly TimeSpan DefaultSignedUrlTtl = TimeSpan.FromMinutes(5);

        private static readonly Dictionary<string, string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = "application/pdf",
            [".png"] = "image/png",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".webp"] = "image/webp",
            [".txt"] = "text/plain; charset=utf-8",
            [".csv"] = "text/csv; charset=utf-8",
            [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document"
        };

        private readonly string _storageRoot;
        private readonly IDataProtector _signedUrlProtector;
        private readonly Cloudinary? _cloudinary;
        private readonly ILogger<SecureFileStorageService> _logger;

        public string StorageRoot => _storageRoot;
        public bool IsCloudConfigured => _cloudinary != null;

        public SecureFileStorageService(
            IWebHostEnvironment env,
            IConfiguration configuration,
            IDataProtectionProvider dataProtectionProvider,
            ILogger<SecureFileStorageService> logger)
        {
            _logger = logger;
            _signedUrlProtector = dataProtectionProvider.CreateProtector("FruitShop.SignedFileUrl.v1");

            var configuredRoot = configuration["Storage:Root"];
            var resolvedRoot = string.IsNullOrWhiteSpace(configuredRoot)
                ? Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "PrivateStorage"))
                : Path.GetFullPath(Path.IsPathRooted(configuredRoot)
                    ? configuredRoot
                    : Path.Combine(env.ContentRootPath, configuredRoot));

            var webRoot = Path.GetFullPath(env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot"));
            if (resolvedRoot.StartsWith(webRoot, StringComparison.OrdinalIgnoreCase))
            {
                // Bắt buộc tách thư mục lưu trữ đặc thù ra ngoài wwwroot để tránh lộ trực tiếp qua static files
                resolvedRoot = Path.GetFullPath(Path.Combine(env.ContentRootPath, "..", "PrivateStorage"));
            }

            _storageRoot = resolvedRoot;
            Directory.CreateDirectory(_storageRoot);

            var cloudName = configuration["CloudinarySettings:CloudName"];
            var apiKey = configuration["CloudinarySettings:ApiKey"];
            var apiSecret = configuration["CloudinarySettings:ApiSecret"];
            if (!string.IsNullOrWhiteSpace(cloudName) &&
                !string.IsNullOrWhiteSpace(apiKey) &&
                !string.IsNullOrWhiteSpace(apiSecret))
            {
                _cloudinary = new Cloudinary(new Account(cloudName, apiKey, apiSecret));
                _cloudinary.Api.Secure = true;
            }
        }

        private sealed class SignedUrlPayload
        {
            public Guid FileId { get; set; }
            public int OwnerId { get; set; }
            public DateTime ExpiresUtc { get; set; }
        }

        public async Task<FileUploadOutcome> SavePrivateFileAsync(
            FruitShopContext db,
            IFormFile file,
            int ownerId,
            string category = "Document",
            int? orderId = null)
        {
            if (file == null || file.Length == 0)
            {
                return new FileUploadOutcome(false, "Vui lòng chọn tệp cần tải lên.", null);
            }

            if (file.Length > MaxFileSizeBytes)
            {
                return new FileUploadOutcome(false, "Kích thước tệp vượt quá giới hạn cho phép (tối đa 10 MB).", null);
            }

            var safeOriginalName = PathSecurityService.SanitizeDownloadFileName(file.FileName);
            var ext = Path.GetExtension(safeOriginalName).ToLowerInvariant();
            if (!AllowedExtensions.TryGetValue(ext, out var canonicalMime))
            {
                return new FileUploadOutcome(false, "Định dạng tệp không được phép. Chỉ chấp nhận: .pdf, .png, .jpg, .webp, .txt, .csv, .xlsx, .docx.", null);
            }

            byte[] buffer;
            using (var ms = new MemoryStream())
            {
                await file.CopyToAsync(ms);
                buffer = ms.ToArray();
            }

            if (!ValidateMagicBytes(ext, buffer))
            {
                return new FileUploadOutcome(false, "Nội dung tệp không khớp với định dạng mở rộng đã khai báo.", null);
            }

            var id = Guid.NewGuid();
            var storedName = $"{id:N}{ext}";

            if (!PathSecurityService.TryResolveSafePath(_storageRoot, storedName, out var fullPath))
            {
                return new FileUploadOutcome(false, "Đường dẫn lưu trữ không hợp lệ.", null);
            }

            await File.WriteAllBytesAsync(fullPath, buffer);

            var record = new UserFile
            {
                Id = id,
                OwnerId = ownerId,
                OrderId = orderId,
                Category = string.IsNullOrWhiteSpace(category) ? "Document" : category.Trim(),
                OriginalName = safeOriginalName,
                StoredName = storedName,
                ContentType = canonicalMime,
                FileSize = buffer.LongLength,
                CreatedAt = DateTime.UtcNow
            };

            await TryUploadPrivateToCloudAsync(record, buffer);

            db.UserFiles.Add(record);
            await db.SaveChangesAsync();

            return new FileUploadOutcome(true, "Đã lưu tệp an toàn ngoài wwwroot và đồng bộ bảo mật.", record);
        }

        public async Task<UserFile> EnsureOrderInvoiceAsync(FruitShopContext db, Order order, int ownerId)
        {
            var existing = await db.UserFiles
                .FirstOrDefaultAsync(f => f.OrderId == order.Id && f.OwnerId == ownerId && f.Category == "Invoice");

            if (existing != null && PathSecurityService.TryResolveSafePath(_storageRoot, existing.StoredName, out var existingPath) && File.Exists(existingPath))
            {
                return existing;
            }

            var invoiceHtml = BuildInvoiceHtml(order);
            var bytes = Encoding.UTF8.GetBytes(invoiceHtml);

            var id = existing?.Id ?? Guid.NewGuid();
            var storedName = existing?.StoredName ?? $"{id:N}.html";
            if (!PathSecurityService.TryResolveSafePath(_storageRoot, storedName, out var fullPath))
            {
                throw new InvalidOperationException("Không thể xác định đường dẫn lưu hóa đơn an toàn.");
            }

            await File.WriteAllBytesAsync(fullPath, bytes);

            if (existing != null)
            {
                existing.FileSize = bytes.LongLength;
                await TryUploadPrivateToCloudAsync(existing, bytes);
                await db.SaveChangesAsync();
                return existing;
            }

            var code = $"DH-{order.CreatedAt?.ToString("yyyyMMdd") ?? DateTime.UtcNow.ToString("yyyyMMdd")}-{order.Id:D3}";
            var record = new UserFile
            {
                Id = id,
                OwnerId = ownerId,
                OrderId = order.Id,
                Category = "Invoice",
                OriginalName = $"HoaDon_{code}.html",
                StoredName = storedName,
                ContentType = "text/html; charset=utf-8",
                FileSize = bytes.LongLength,
                CreatedAt = DateTime.UtcNow
            };

            await TryUploadPrivateToCloudAsync(record, bytes);

            db.UserFiles.Add(record);
            await db.SaveChangesAsync();
            return record;
        }

        public bool TryOpenPrivateFile(UserFile file, out string fullPath)
        {
            fullPath = string.Empty;
            if (file == null || string.IsNullOrWhiteSpace(file.StoredName))
            {
                return false;
            }

            if (!PathSecurityService.TryResolveSafePath(_storageRoot, file.StoredName, out var resolved))
            {
                _logger.LogWarning("Phát hiện đường dẫn StoredName bất thường ngoài StorageRoot: fileId={FileId}, storedName={StoredName}",
                    file.Id, file.StoredName);
                return false;
            }

            if (!File.Exists(resolved))
            {
                return false;
            }

            fullPath = resolved;
            return true;
        }

        public string GenerateLocalSignedToken(Guid fileId, int ownerId, TimeSpan? ttl = null)
        {
            var payload = new SignedUrlPayload
            {
                FileId = fileId,
                OwnerId = ownerId,
                ExpiresUtc = DateTime.UtcNow.Add(ttl ?? DefaultSignedUrlTtl)
            };
            var json = JsonSerializer.Serialize(payload);
            return _signedUrlProtector.Protect(json);
        }

        public bool ValidateLocalSignedToken(string? token, out Guid fileId, out int ownerId)
        {
            fileId = Guid.Empty;
            ownerId = 0;

            if (string.IsNullOrWhiteSpace(token))
            {
                return false;
            }

            try
            {
                var json = _signedUrlProtector.Unprotect(token);
                var payload = JsonSerializer.Deserialize<SignedUrlPayload>(json);
                if (payload == null || payload.ExpiresUtc <= DateTime.UtcNow || payload.FileId == Guid.Empty || payload.OwnerId <= 0)
                {
                    return false;
                }

                fileId = payload.FileId;
                ownerId = payload.OwnerId;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public string? GenerateCloudSignedUrl(UserFile file, TimeSpan? ttl = null)
        {
            if (_cloudinary == null || !file.IsCloudSynced || string.IsNullOrWhiteSpace(file.CloudPublicId))
            {
                return null;
            }

            try
            {
                var expiresAt = DateTimeOffset.UtcNow.Add(ttl ?? DefaultSignedUrlTtl).ToUnixTimeSeconds();
                return _cloudinary.DownloadPrivate(
                    publicId: file.CloudPublicId,
                    attachment: true,
                    format: "",
                    type: "private",
                    expiresAt: expiresAt,
                    resourceType: string.IsNullOrWhiteSpace(file.CloudResourceType) ? "raw" : file.CloudResourceType);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Không thể tạo signed URL Cloudinary cho tệp {FileId}", file.Id);
                return null;
            }
        }

        public async Task DeleteFileAsync(FruitShopContext db, UserFile file)
        {
            if (PathSecurityService.TryResolveSafePath(_storageRoot, file.StoredName, out var fullPath) && File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }

            if (_cloudinary != null && file.IsCloudSynced && !string.IsNullOrWhiteSpace(file.CloudPublicId))
            {
                try
                {
                    var delParams = new DeletionParams(file.CloudPublicId)
                    {
                        ResourceType = ResourceType.Raw,
                        Type = "private"
                    };
                    await _cloudinary.DestroyAsync(delParams);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Không thể xóa tệp private trên Cloudinary: {PublicId}", file.CloudPublicId);
                }
            }

            db.UserFiles.Remove(file);
            await db.SaveChangesAsync();
        }

        private async Task TryUploadPrivateToCloudAsync(UserFile record, byte[] data)
        {
            if (_cloudinary == null)
            {
                return;
            }

            try
            {
                using var stream = new MemoryStream(data);
                var uploadParams = new RawUploadParams
                {
                    File = new FileDescription(record.StoredName, stream),
                    PublicId = $"FruitShop/PrivateFiles/{record.Id:N}",
                    Type = "private",
                    AccessMode = "authenticated",
                    Overwrite = true
                };

                var result = await _cloudinary.UploadAsync(uploadParams, "raw");
                if (result.Error == null && !string.IsNullOrWhiteSpace(result.PublicId))
                {
                    record.CloudPublicId = result.PublicId;
                    record.CloudResourceType = "raw";
                    record.IsCloudSynced = true;
                }
                else
                {
                    _logger.LogWarning("Cloudinary upload private không thành công: {Error}", result.Error?.Message);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Lỗi đồng bộ tệp đặc thù lên Cloudinary Private (sử dụng bản lưu PrivateStorage ngoài wwwroot).");
            }
        }

        private static bool ValidateMagicBytes(string ext, byte[] bytes)
        {
            if (bytes.Length == 0) return false;

            return ext switch
            {
                ".png" => bytes.Length >= 8 &&
                          bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47,
                ".jpg" or ".jpeg" => bytes.Length >= 3 &&
                          bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF,
                ".webp" => bytes.Length >= 12 &&
                          bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
                          bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P',
                ".pdf" => bytes.Length >= 4 &&
                          bytes[0] == (byte)'%' && bytes[1] == (byte)'P' && bytes[2] == (byte)'D' && bytes[3] == (byte)'F',
                ".xlsx" or ".docx" => bytes.Length >= 4 &&
                          bytes[0] == 0x50 && bytes[1] == 0x4B && bytes[2] == 0x03 && bytes[3] == 0x04,
                ".txt" or ".csv" => !bytes.Contains((byte)0),
                _ => false
            };
        }

        private static string BuildInvoiceHtml(Order order)
        {
            var code = $"DH-{order.CreatedAt?.ToString("yyyyMMdd") ?? DateTime.UtcNow.ToString("yyyyMMdd")}-{order.Id:D3}";
            var receiverName = WebUtility.HtmlEncode(order.ReceiverName ?? "Khách hàng");
            var receiverPhone = WebUtility.HtmlEncode(order.ReceiverPhone ?? "");
            var receiverAddress = WebUtility.HtmlEncode(order.ReceiverAddress ?? "");
            var note = WebUtility.HtmlEncode(order.Note ?? "");

            var rows = new StringBuilder();
            if (order.OrderItems != null)
            {
                foreach (var item in order.OrderItems)
                {
                    var name = WebUtility.HtmlEncode(item.Product?.Name ?? $"Sản phẩm #{item.ProductId}");
                    var qty = item.Quantity ?? 0;
                    var price = item.UnitPrice ?? 0m;
                    var lineTotal = price * qty;
                    rows.AppendLine($"<tr><td>{name}</td><td style='text-align:center'>{qty}</td><td style='text-align:right'>{price:N0} đ</td><td style='text-align:right'>{lineTotal:N0} đ</td></tr>");
                }
            }

            return $@"<!DOCTYPE html>
<html lang=""vi"">
<head>
<meta charset=""utf-8"" />
<title>Hóa đơn {WebUtility.HtmlEncode(code)} - FruitShop</title>
<style>
body {{ font-family: Arial, sans-serif; margin: 32px; color: #222; }}
.header {{ border-bottom: 2px solid #198754; padding-bottom: 12px; margin-bottom: 20px; }}
.header h1 {{ color: #198754; margin: 0 0 6px 0; }}
table {{ width: 100%; border-collapse: collapse; margin-top: 16px; }}
th, td {{ border: 1px solid #ddd; padding: 8px 10px; }}
th {{ background: #f3f9f4; text-align: left; }}
.total {{ text-align: right; font-size: 1.15rem; font-weight: bold; color: #198754; margin-top: 16px; }}
</style>
</head>
<body>
<div class=""header"">
  <h1>FRUIT SHOP - HÓA ĐƠN ĐIỆN TỬ</h1>
  <div>Mã đơn hàng: <strong>{WebUtility.HtmlEncode(code)}</strong> &bull; Ngày đặt: {order.CreatedAt?.ToString("dd/MM/yyyy HH:mm")}</div>
</div>
<p><strong>Người nhận:</strong> {receiverName}<br/>
<strong>Số điện thoại:</strong> {receiverPhone}<br/>
<strong>Địa chỉ:</strong> {receiverAddress}<br/>
{(string.IsNullOrEmpty(note) ? "" : $"<strong>Ghi chú:</strong> {note}")}</p>
<table>
<thead><tr><th>Sản phẩm</th><th style='text-align:center'>Số lượng</th><th style='text-align:right'>Đơn giá</th><th style='text-align:right'>Thành tiền</th></tr></thead>
<tbody>{rows}</tbody>
</table>
<div class=""total"">Giảm giá: {(order.DiscountAmount ?? 0m):N0} đ &bull; Tổng thanh toán: {(order.TotalAmount ?? 0m):N0} đ</div>
</body>
</html>";
        }
    }
}
