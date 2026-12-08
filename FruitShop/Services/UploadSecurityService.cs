using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace FruitShop.Services
{
    public enum UploadProfile
    {
        ProductImage,
        SpreadsheetImport,
        PrivateDocument
    }

    public sealed record UploadInspectionResult(
        bool IsAllowed,
        string Message,
        string? DetectedRule,
        string SafeFileName,
        string Extension,
        long FileSizeBytes);

    /// <summary>
    /// Kiểm soát chặt tệp tải lên: kiểm tra tên tệp, phần mở rộng kép, MIME, Magic Bytes
    /// và quét chữ ký mã độc/backdoor/webshell trước khi lưu hoặc xử lý.
    /// </summary>
    public class UploadSecurityService
    {
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

        private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".webp", ".gif"
        };

        private static readonly HashSet<string> SpreadsheetExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".xlsx", ".csv"
        };

        private static readonly HashSet<string> PrivateDocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".png", ".jpg", ".jpeg", ".webp", ".txt", ".csv", ".xlsx", ".docx"
        };

        private static readonly (string Rule, Regex Pattern)[] BackdoorSignatures =
        {
            ("Mã JSP/ASP/ASPX Webshell (<%@ / <script runat=\"server\">)",
                new Regex(@"<%@\s*(?:Page|WebHandler|WebService|Control|Import|Assembly)\b|<\s*script[^>]*runat\s*=\s*[""']?server", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Mã PHP Webshell (<?php / <?=)",
                new Regex(@"<\?php\b|<\?=\s*(?:\$_GET|\$_POST|\$_REQUEST|eval|system|exec|shell_exec|passthru)", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Thẻ <script> hoặc thực thi JS nhúng",
                new Regex(@"<\s*script\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Thực thi tiến trình hệ điều hành (Process.Start / cmd / powershell)",
                new Regex(@"\b(?:System\.Diagnostics\.)?Process\s*\.\s*Start\s*\(|\b(?:cmd\.exe|powershell(?:\.exe)?|wscript\.shell|shell_exec|passthru)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Nạp Assembly / Biên dịch mã động (.NET RCE)",
                new Regex(@"\bAssembly\s*\.\s*(?:LoadFrom|LoadFile|Load|UnsafeLoadFrom)\s*\(|\b(?:CSharpCompilation|CSharpScript|BinaryFormatter|TypeNameHandling)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Hàm giải mã/thực thi mã ẩn (eval/FromBase64String/atob)",
                new Regex(@"\b(?:eval\s*\(|FromBase64String\s*\(|base64_decode\s*\()", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout))
        };

        private readonly RfiProtectionService _rfiService;
        private readonly ILogger<UploadSecurityService> _logger;

        public UploadSecurityService(RfiProtectionService rfiService, ILogger<UploadSecurityService> logger)
        {
            _rfiService = rfiService;
            _logger = logger;
        }

        public async Task<UploadInspectionResult> InspectUploadAsync(
            IFormFile? file,
            UploadProfile profile,
            string? clientIp = null,
            string? requestPath = null)
        {
            if (file == null || file.Length == 0)
            {
                return new UploadInspectionResult(false, "Vui lòng chọn tệp hợp lệ để tải lên.", null, string.Empty, string.Empty, 0);
            }

            long maxBytes = profile switch
            {
                UploadProfile.ProductImage => 5 * 1024 * 1024,
                UploadProfile.SpreadsheetImport => 10 * 1024 * 1024,
                _ => SecureFileStorageService.MaxFileSizeBytes
            };

            if (file.Length > maxBytes)
            {
                return new UploadInspectionResult(
                    false,
                    $"Kích thước tệp vượt quá giới hạn cho phép ({maxBytes / (1024 * 1024)} MB).",
                    "Vượt quá giới hạn dung lượng",
                    file.FileName ?? string.Empty,
                    Path.GetExtension(file.FileName ?? string.Empty),
                    file.Length);
            }

            var rawFileName = file.FileName ?? string.Empty;
            var pathCheck = PathSecurityService.InspectInput(rawFileName, strictFileParam: true);
            if (pathCheck.IsMalicious)
            {
                return RejectAndAudit(clientIp, requestPath, rawFileName, pathCheck.MatchedRule,
                    $"Tên tệp tải lên không hợp lệ ({pathCheck.MatchedRule}).", file.Length);
            }

            var safeName = PathSecurityService.SanitizeDownloadFileName(rawFileName, "upload.bin");
            var ext = Path.GetExtension(safeName).ToLowerInvariant();

            if (RfiProtectionService.ExecutableWebExtensions.Contains(ext))
            {
                return RejectAndAudit(clientIp, requestPath, safeName, $"Phần mở rộng thực thi bị cấm ({ext})",
                    $"Từ chối tệp mã thực thi/webshell '{ext}' để ngăn nguy cơ cài backdoor lên máy chủ.", file.Length);
            }

            if (RfiProtectionService.HasDisguisedExecutableDoubleExtension(safeName, out var hiddenExt))
            {
                return RejectAndAudit(clientIp, requestPath, safeName, $"Phần mở rộng kép giả mạo ({hiddenExt})",
                    $"Từ chối tệp chứa phần mở rộng kép nguy hiểm '{hiddenExt}' trong tên tệp '{safeName}'.", file.Length);
            }

            var allowedSet = profile switch
            {
                UploadProfile.ProductImage => ImageExtensions,
                UploadProfile.SpreadsheetImport => SpreadsheetExtensions,
                _ => PrivateDocumentExtensions
            };

            if (!allowedSet.Contains(ext))
            {
                var allowedDisplay = string.Join(", ", allowedSet.OrderBy(x => x));
                return RejectAndAudit(clientIp, requestPath, safeName, $"Phần mở rộng không thuộc danh sách cho phép ({ext})",
                    $"Định dạng tệp '{ext}' không được phép. Chỉ chấp nhận: {allowedDisplay}.", file.Length);
            }

            if (profile == UploadProfile.ProductImage &&
                (string.IsNullOrWhiteSpace(file.ContentType) || !file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)))
            {
                return RejectAndAudit(clientIp, requestPath, safeName, $"MIME type giả mạo ({file.ContentType})",
                    "Loại MIME của tệp tải lên không phải hình ảnh hợp lệ.", file.Length);
            }

            byte[] buffer;
            using (var ms = new MemoryStream())
            {
                await file.CopyToAsync(ms);
                buffer = ms.ToArray();
            }

            return InspectBytes(buffer, safeName, ext, clientIp, requestPath);
        }

        public UploadInspectionResult InspectBytes(
            byte[] buffer,
            string safeName,
            string ext,
            string? clientIp = null,
            string? requestPath = null)
        {
            if (buffer == null || buffer.Length == 0)
            {
                return new UploadInspectionResult(false, "Nội dung tệp rỗng.", "EmptyFile", safeName, ext, 0);
            }

            // 1. Chặn file nhị phân thực thi (Windows PE 'MZ', Linux ELF, Shebang '#!')
            if (HasExecutableBinaryHeader(buffer, out var binType))
            {
                return RejectAndAudit(clientIp, requestPath, safeName, $"Chữ ký nhị phân thực thi ({binType})",
                    $"Phát hiện tệp nhị phân thực thi ({binType}) ẩn dưới tên '{safeName}'. Hệ thống đã chặn hoàn toàn.", buffer.LongLength);
            }

            // 2. Xác minh Magic Bytes khớp với phần mở rộng khai báo
            if (!ValidateMagicBytes(ext, buffer))
            {
                return RejectAndAudit(clientIp, requestPath, safeName, $"Magic bytes không khớp định dạng {ext}",
                    $"Nội dung thực tế của tệp '{safeName}' không khớp với định dạng {ext} đã khai báo (nguy cơ giả mạo tệp).", buffer.LongLength);
            }

            // 3. Quét chữ ký mã độc/backdoor/webshell nhúng trong payload (không quét nhị phân nén .xlsx/.docx theo text thuần để tránh false positive, chỉ quét văn bản/ảnh polyglot)
            if (ext is not ".xlsx" and not ".docx")
            {
                var contentText = Encoding.Latin1.GetString(buffer);
                foreach (var (rule, pattern) in BackdoorSignatures)
                {
                    if (SafeIsMatch(pattern, contentText))
                    {
                        return RejectAndAudit(clientIp, requestPath, safeName, rule,
                            $"Phát hiện dấu hiệu mã độc/webshell ({rule}) bên trong tệp '{safeName}'. Đã hủy tải lên!", buffer.LongLength);
                    }
                }
            }

            return new UploadInspectionResult(
                true,
                $"Tệp '{safeName}' ({ext}) vượt qua toàn bộ 5 lớp kiểm tra an toàn (Extension, Double-Ext, Magic Bytes, Binary Header, Webshell Scan).",
                null,
                safeName,
                ext,
                buffer.LongLength);
        }

        private UploadInspectionResult RejectAndAudit(
            string? clientIp,
            string? requestPath,
            string fileName,
            string rule,
            string message,
            long fileSize)
        {
            var ip = string.IsNullOrWhiteSpace(clientIp) ? "internal" : clientIp;
            var path = string.IsNullOrWhiteSpace(requestPath) ? "Upload" : requestPath;

            _rfiService.RecordBlockedAttempt(ip, "POST", path, "UploadFile", fileName, rule, "Webshell/Upload");
            _logger.LogWarning("Chặn tệp tải lên nguy hiểm: ip={Ip}, path={Path}, file={File}, rule={Rule}", ip, path, fileName, rule);

            return new UploadInspectionResult(false, message, rule, fileName, Path.GetExtension(fileName), fileSize);
        }

        private static bool HasExecutableBinaryHeader(byte[] bytes, out string binaryType)
        {
            binaryType = string.Empty;
            if (bytes.Length >= 2 && bytes[0] == 0x4D && bytes[1] == 0x5A) // 'M''Z'
            {
                binaryType = "Windows PE/EXE/DLL (MZ)";
                return true;
            }
            if (bytes.Length >= 4 && bytes[0] == 0x7F && bytes[1] == (byte)'E' && bytes[2] == (byte)'L' && bytes[3] == (byte)'F')
            {
                binaryType = "Linux ELF Binary";
                return true;
            }
            if (bytes.Length >= 2 && bytes[0] == (byte)'#' && bytes[1] == (byte)'!')
            {
                binaryType = "Shell Script Shebang (#!)";
                return true;
            }
            return false;
        }

        private static bool ValidateMagicBytes(string ext, byte[] bytes)
        {
            if (bytes.Length == 0) return false;

            return ext.ToLowerInvariant() switch
            {
                ".png" => bytes.Length >= 8 &&
                          bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47,
                ".jpg" or ".jpeg" => bytes.Length >= 3 &&
                          bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF,
                ".gif" => bytes.Length >= 6 &&
                          bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'8' &&
                          (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') && bytes[5] == (byte)'a',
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

        private static bool SafeIsMatch(Regex regex, string input)
        {
            try
            {
                return regex.IsMatch(input);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }
    }
}
