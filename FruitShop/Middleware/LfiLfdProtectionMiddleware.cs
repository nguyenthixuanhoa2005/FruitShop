using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FruitShop.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace FruitShop.Middleware
{
    /// <summary>
    /// Middleware phòng chống Local File Inclusion (LFI), Local File Disclosure (LFD) và Path Traversal.
    /// Chạy trước UseStaticFiles() để chặn truy cập tệp nhạy cảm và các payload thoát thư mục trên URL, Query và Form.
    /// </summary>
    public class LfiLfdProtectionMiddleware
    {
        public const string BlockedHeaderName = "X-LFI-LFD-Blocked";

        private readonly RequestDelegate _next;
        private readonly ILogger<LfiLfdProtectionMiddleware> _logger;
        private readonly PathSecurityService _pathSecurity;

        public LfiLfdProtectionMiddleware(
            RequestDelegate next,
            ILogger<LfiLfdProtectionMiddleware> logger,
            PathSecurityService pathSecurity)
        {
            _next = next;
            _logger = logger;
            _pathSecurity = pathSecurity;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            var rawTarget = context.Request.Path.Value ?? string.Empty;
            var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            // 1. Chặn truy cập trực tiếp tệp cấu hình, backup, log, mã nguồn và thư mục nội bộ
            if (PathSecurityService.IsSensitiveStaticRequest(rawTarget))
            {
                _pathSecurity.RecordBlockedAttempt(ip, context.Request.Method, rawTarget, "RequestPath", rawTarget, "Truy cập tệp/thư mục nhạy cảm bị từ chối");
                _logger.LogWarning("Chặn LFD/Path Traversal trên đường dẫn: ip={Ip}, method={Method}, path={Path}", ip, context.Request.Method, rawTarget);

                context.Response.StatusCode = StatusCodes.Status404NotFound;
                context.Response.Headers[BlockedHeaderName] = "1";
                await WriteBlockedResponseAsync(context, 404, "Tài nguyên không tồn tại hoặc không được phép truy cập.");
                return;
            }

            var pathCheck = PathSecurityService.InspectInput(rawTarget);
            if (pathCheck.IsMalicious)
            {
                _pathSecurity.RecordBlockedAttempt(ip, context.Request.Method, rawTarget, "RequestPath", rawTarget, pathCheck.MatchedRule);
                _logger.LogWarning("Chặn LFI/Path Traversal trên URL: ip={Ip}, path={Path}, rule={Rule}", ip, rawTarget, pathCheck.MatchedRule);

                context.Response.StatusCode = StatusCodes.Status404NotFound;
                context.Response.Headers[BlockedHeaderName] = "1";
                await WriteBlockedResponseAsync(context, 404, "Đường dẫn không hợp lệ.");
                return;
            }

            // 2. Quét QueryString tìm payload Path Traversal / LFI / LFD
            if (context.Request.Query.Count > 0)
            {
                foreach (var kvp in context.Request.Query)
                {
                    bool strictFileParam = PathSecurityService.FileLikeParameterNames.Contains(kvp.Key);
                    foreach (var val in kvp.Value)
                    {
                        if (string.IsNullOrWhiteSpace(val)) continue;

                        var result = PathSecurityService.InspectInput(val, strictFileParam);
                        if (result.IsMalicious)
                        {
                            _pathSecurity.RecordBlockedAttempt(ip, context.Request.Method, rawTarget, kvp.Key, val, result.MatchedRule);
                            _logger.LogWarning("Chặn LFI/LFD trên QueryString: ip={Ip}, path={Path}, param={Param}, rule={Rule}",
                                ip, rawTarget, kvp.Key, result.MatchedRule);

                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            context.Response.Headers[BlockedHeaderName] = "1";
                            await WriteBlockedResponseAsync(context, 404, "Yêu cầu chứa tham số đường dẫn không hợp lệ.");
                            return;
                        }
                    }
                }
            }

            // 3. Quét tên file upload trong multipart/form-data (chống path traversal qua filename)
            if (context.Request.HasFormContentType &&
                (HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPut(context.Request.Method)))
            {
                var form = await context.Request.ReadFormAsync();
                foreach (var file in form.Files)
                {
                    var fileNameCheck = PathSecurityService.InspectInput(file.FileName, strictFileParam: true);
                    if (fileNameCheck.IsMalicious)
                    {
                        _pathSecurity.RecordBlockedAttempt(ip, context.Request.Method, rawTarget, $"FormFile:{file.Name}", file.FileName, fileNameCheck.MatchedRule);
                        _logger.LogWarning("Chặn tên tệp tải lên chứa Path Traversal: ip={Ip}, path={Path}, file={File}",
                            ip, rawTarget, file.FileName);

                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        context.Response.Headers[BlockedHeaderName] = "1";
                        await WriteBlockedResponseAsync(context, 400, "Tên tệp tải lên chứa ký tự đường dẫn không hợp lệ.");
                        return;
                    }
                }

                foreach (var kvp in form)
                {
                    if (!PathSecurityService.FileLikeParameterNames.Contains(kvp.Key)) continue;
                    foreach (var val in kvp.Value)
                    {
                        var fieldCheck = PathSecurityService.InspectInput(val, strictFileParam: true);
                        if (fieldCheck.IsMalicious)
                        {
                            _pathSecurity.RecordBlockedAttempt(ip, context.Request.Method, rawTarget, kvp.Key, val ?? string.Empty, fieldCheck.MatchedRule);
                            _logger.LogWarning("Chặn LFI/LFD trong Form field: ip={Ip}, path={Path}, field={Field}", ip, rawTarget, kvp.Key);

                            context.Response.StatusCode = StatusCodes.Status400BadRequest;
                            context.Response.Headers[BlockedHeaderName] = "1";
                            await WriteBlockedResponseAsync(context, 400, "Tham số tệp không hợp lệ.");
                            return;
                        }
                    }
                }
            }

            await _next(context);
        }

        private static async Task WriteBlockedResponseAsync(HttpContext context, int statusCode, string message)
        {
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
                    blockedBy = "LFI/LFD Protection",
                    message
                });
            }
            else
            {
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync($"{statusCode} - {message}");
            }
        }
    }
}
