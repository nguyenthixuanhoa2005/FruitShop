using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using FruitShop.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace FruitShop.Middleware
{
    /// <summary>
    /// Middleware phòng chống RFI (Remote File Inclusion), nạp assembly/mã độc từ bên ngoài,
    /// SSRF và tệp tải lên nguy hiểm (Webshell/Backdoor).
    /// Chạy trước UseStaticFiles() và UseRouting() để bảo vệ toàn bộ ứng dụng.
    /// </summary>
    public class RfiProtectionMiddleware
    {
        public const string BlockedHeaderName = "X-RFI-Blocked";
        private const int MaxJsonBodyBytes = 1024 * 1024; // 1 MB

        private static readonly HashSet<string> SkipInteractiveTestRoutes = new(StringComparer.OrdinalIgnoreCase)
        {
            "/RfiSecurity/TestOutboundUrl",
            "/RfiSecurity/TestUploadScan",
            "/RfiSecurity/RunSandbox",
            "/SiemSecurity/IngestRawLogs"
        };

        private static readonly HashSet<string> PasswordAndTokenFields = new(StringComparer.OrdinalIgnoreCase)
        {
            "Password", "ConfirmPassword", "CurrentPassword", "NewPassword", "__RequestVerificationToken"
        };

        private readonly RequestDelegate _next;
        private readonly ILogger<RfiProtectionMiddleware> _logger;
        private readonly RfiProtectionService _rfiService;

        public RfiProtectionMiddleware(
            RequestDelegate next,
            ILogger<RfiProtectionMiddleware> logger,
            RfiProtectionService rfiService)
        {
            _next = next;
            _logger = logger;
            _rfiService = rfiService;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            var rawPath = context.Request.Path.Value ?? string.Empty;
            var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            // 1. Chặn truy cập trực tiếp tệp thực thi / webshell (.aspx, .ashx, .cshtml, .php, .jsp, .dll, .exe...) hoặc phần mở rộng kép
            if (RfiProtectionService.IsExecutableWebRequest(rawPath, out var execRule))
            {
                await BlockRequestAsync(
                    context,
                    StatusCodes.Status403Forbidden,
                    ip,
                    rawPath,
                    "RequestPath",
                    rawPath,
                    execRule,
                    "Webshell/Execution",
                    "Truy cập tệp thực thi hoặc webshell bị từ chối bởi chính sách chống RFI.");
                return;
            }

            if (SkipInteractiveTestRoutes.Contains(rawPath))
            {
                await _next(context);
                return;
            }

            // 2. Kiểm tra QueryString tìm URL bên ngoài trái phép, giao thức nguy hiểm hoặc dấu hiệu thực thi mã
            if (context.Request.Query.Count > 0)
            {
                foreach (var kvp in context.Request.Query)
                {
                    foreach (var val in kvp.Value)
                    {
                        if (string.IsNullOrWhiteSpace(val)) continue;
                        var check = _rfiService.InspectRequestInput(kvp.Key, val);
                        if (check.IsMalicious)
                        {
                            await BlockRequestAsync(
                                context,
                                StatusCodes.Status403Forbidden,
                                ip,
                                rawPath,
                                kvp.Key,
                                val,
                                check.MatchedRule,
                                check.Category,
                                "Yêu cầu bị từ chối: phát hiện dấu hiệu RFI hoặc thực thi mã từ bên ngoài.");
                            return;
                        }
                    }
                }
            }

            // 3. Kiểm tra Form & tệp tải lên trong multipart/form-data hoặc x-www-form-urlencoded
            if (context.Request.HasFormContentType &&
                (HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPut(context.Request.Method) || HttpMethods.IsPatch(context.Request.Method)))
            {
                var form = await context.Request.ReadFormAsync();

                // Cho phép AdminAddonController tự xử lý gói .zip để hiển thị bảng cảnh báo chi tiết AddonScanner,
                // nhưng vẫn kiểm tra tên tệp và chặn nếu không phải .zip hoặc có phần mở rộng kép giả mạo
                bool isAdminAddonUpload = rawPath.Equals("/AdminAddon/Upload", StringComparison.OrdinalIgnoreCase);

                foreach (var file in form.Files)
                {
                    var fileName = Path.GetFileName(file.FileName ?? string.Empty);
                    var ext = Path.GetExtension(fileName);

                    if (!isAdminAddonUpload &&
                        (!string.IsNullOrEmpty(ext) && RfiProtectionService.ExecutableWebExtensions.Contains(ext)))
                    {
                        await BlockRequestAsync(
                            context,
                            StatusCodes.Status400BadRequest,
                            ip,
                            rawPath,
                            $"FormFile:{file.Name}",
                            fileName,
                            $"Chặn tải lên tệp thực thi/webshell ({ext})",
                            "Webshell/Upload",
                            $"Không cho phép tải lên tệp có phần mở rộng thực thi '{ext}'.");
                        return;
                    }

                    if (RfiProtectionService.HasDisguisedExecutableDoubleExtension(fileName, out var hiddenExt))
                    {
                        await BlockRequestAsync(
                            context,
                            StatusCodes.Status400BadRequest,
                            ip,
                            rawPath,
                            $"FormFile:{file.Name}",
                            fileName,
                            $"Phần mở rộng kép giả mạo ({hiddenExt})",
                            "Webshell/Upload",
                            $"Tên tệp tải lên chứa phần mở rộng kép nguy hiểm '{hiddenExt}'.");
                        return;
                    }
                }

                foreach (var kvp in form)
                {
                    if (PasswordAndTokenFields.Contains(kvp.Key)) continue;
                    foreach (var val in kvp.Value)
                    {
                        if (string.IsNullOrWhiteSpace(val)) continue;
                        var check = _rfiService.InspectRequestInput(kvp.Key, val);
                        if (check.IsMalicious)
                        {
                            await BlockRequestAsync(
                                context,
                                StatusCodes.Status403Forbidden,
                                ip,
                                rawPath,
                                kvp.Key,
                                val,
                                check.MatchedRule,
                                check.Category,
                                "Dữ liệu gửi lên chứa nguồn tệp bên ngoài hoặc mã thực thi không hợp lệ.");
                            return;
                        }
                    }
                }
            }
            // 4. Kiểm tra JSON Body tìm RFI / RCE / Deserialization nguy hiểm
            else if (!string.IsNullOrEmpty(context.Request.ContentType) &&
                     context.Request.ContentType.Contains("application/json", StringComparison.OrdinalIgnoreCase) &&
                     (context.Request.ContentLength is null or <= MaxJsonBodyBytes))
            {
                context.Request.EnableBuffering();
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                var rawJson = await reader.ReadToEndAsync();
                context.Request.Body.Position = 0;

                if (!string.IsNullOrWhiteSpace(rawJson) && rawJson.Length <= MaxJsonBodyBytes)
                {
                    try
                    {
                        var node = JsonNode.Parse(rawJson);
                        if (node != null && TryFindMaliciousJsonField(node, string.Empty, out var fieldName, out var payload, out var result))
                        {
                            await BlockRequestAsync(
                                context,
                                StatusCodes.Status403Forbidden,
                                ip,
                                rawPath,
                                fieldName,
                                payload,
                                result.MatchedRule,
                                result.Category,
                                "Payload JSON chứa dấu hiệu RFI hoặc thực thi mã từ bên ngoài.");
                            return;
                        }
                    }
                    catch
                    {
                        // Bỏ qua nếu JSON không hợp lệ để tầng Model Binder xử lý chuẩn
                    }
                }
            }

            await _next(context);
        }

        private bool TryFindMaliciousJsonField(
            JsonNode node,
            string currentName,
            out string fieldName,
            out string payload,
            out RfiInspectionResult result)
        {
            fieldName = currentName;
            payload = string.Empty;
            result = new RfiInspectionResult(false, string.Empty, string.Empty, string.Empty);

            if (node is JsonObject obj)
            {
                foreach (var prop in obj)
                {
                    if (prop.Value == null) continue;
                    if (TryFindMaliciousJsonField(prop.Value, prop.Key, out fieldName, out payload, out result))
                    {
                        return true;
                    }
                }
            }
            else if (node is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item == null) continue;
                    if (TryFindMaliciousJsonField(item, currentName, out fieldName, out payload, out result))
                    {
                        return true;
                    }
                }
            }
            else if (node is JsonValue val && val.TryGetValue<string>(out var strVal) && !string.IsNullOrWhiteSpace(strVal))
            {
                if (PasswordAndTokenFields.Contains(currentName))
                {
                    return false;
                }

                var check = _rfiService.InspectRequestInput(currentName, strVal);
                if (check.IsMalicious)
                {
                    fieldName = string.IsNullOrWhiteSpace(currentName) ? "json" : currentName;
                    payload = strVal;
                    result = check;
                    return true;
                }
            }

            return false;
        }

        private async Task BlockRequestAsync(
            HttpContext context,
            int statusCode,
            string ip,
            string path,
            string paramName,
            string payload,
            string rule,
            string category,
            string message)
        {
            _rfiService.RecordBlockedAttempt(ip, context.Request.Method, path, paramName, payload, rule, category);
            _logger.LogWarning(
                "Chặn {Category} trên request: ip={Ip}, method={Method}, path={Path}, param={Param}, rule={Rule}",
                category, ip, context.Request.Method, path, paramName, rule);

            context.Response.StatusCode = statusCode;
            context.Response.Headers[BlockedHeaderName] = "1";

            var accept = context.Request.Headers.Accept.ToString();
            var isApiOrAjax = accept.Contains("application/json", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(context.Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);

            if (isApiOrAjax)
            {
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsJsonAsync(new
                {
                    success = false,
                    status = statusCode,
                    blockedBy = "RFI & External Code Execution Protection",
                    category,
                    rule,
                    message
                });
            }
            else
            {
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync($"{statusCode} - {message} ({rule})");
            }
        }
    }
}
