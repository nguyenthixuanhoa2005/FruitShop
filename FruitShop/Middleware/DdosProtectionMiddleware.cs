using System;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using FruitShop.Services;
using Microsoft.AspNetCore.Http;

namespace FruitShop.Middleware
{
    /// <summary>
    /// Tầng Middleware Anti-DDoS, Geo-Blocking (Chỉ chấp nhận IP Việt Nam) và tối ưu CDN Cache (Chương 12).
    /// Đặt ở đầu pipeline trước StaticFiles & Routing để chặn lưu lượng độc hại trước khi chạm vào tài nguyên máy chủ gốc.
    /// </summary>
    public class DdosProtectionMiddleware
    {
        private readonly RequestDelegate _next;

        private static readonly string[] StaticExtensions =
        {
            ".css", ".js", ".png", ".jpg", ".jpeg", ".gif", ".svg", ".ico", ".woff", ".woff2", ".ttf", ".webp", ".map"
        };

        public DdosProtectionMiddleware(RequestDelegate next)
        {
            _next = next;
        }

        public async Task InvokeAsync(HttpContext context, DdosGeoSecurityService ddosService)
        {
            var policy = ddosService.GetPolicy();
            var path = context.Request.Path.Value ?? "/";
            var method = context.Request.Method;
            var ua = context.Request.Headers["User-Agent"].ToString();
            var clientIp = ddosService.ResolveClientIp(context);
            var isStatic = IsStaticAsset(path);

            context.Response.Headers["X-AntiDDoS-Protection"] = "FruitShop-EdgeGuard";
            context.Response.Headers["X-CDN-Edge"] = "Cloudflare-Vietnix-Ready";
            context.Response.Headers["X-Geo-Policy"] = policy.VietnamOnlyEnabled ? "VN-Only" : "All-Countries";

            // 1. Kiểm tra giới hạn kết nối đồng thời (chống Slowloris / cạn kiệt socket)
            if (!ddosService.TryEnterConcurrencySlot(clientIp, out var activeCount))
            {
                ddosService.ReleaseConcurrencySlot(clientIp);
                ddosService.RecordBlockedDdos();
                await ddosService.LogEventAsync(
                    "CONCURRENCY_LIMIT",
                    clientIp,
                    "XX",
                    "Unknown",
                    method,
                    path,
                    StatusCodes.Status429TooManyRequests,
                    $"Vượt giới hạn kết nối đồng thời ({activeCount}/{policy.MaxConcurrentRequestsPerIp}).",
                    ua);
                await WriteBlockResponseAsync(
                    context,
                    StatusCodes.Status429TooManyRequests,
                    "Quá nhiều kết nối đồng thời (Anti-DDoS)",
                    $"Địa chỉ IP {clientIp} đang mở quá nhiều kết nối đồng thời tới máy chủ. Vui lòng thử lại sau.",
                    clientIp,
                    "XX");
                return;
            }

            try
            {
                // 2. Kiểm tra Geo-Blocking (chỉ chấp nhận IP Việt Nam)
                var cfCountry = context.Request.Headers["CF-IPCountry"].ToString();
                var geo = await ddosService.EvaluateCountryAsync(clientIp, cfCountry);
                context.Response.Headers["X-Client-Country"] = geo.CountryCode;

                if (policy.Enabled && policy.VietnamOnlyEnabled && !geo.IsAllowed)
                {
                    ddosService.RecordBlockedGeo();
                    await ddosService.LogEventAsync(
                        "GEO_BLOCK_FOREIGN_IP",
                        clientIp,
                        geo.CountryCode,
                        geo.CountryName,
                        method,
                        path,
                        StatusCodes.Status403Forbidden,
                        geo.Reason,
                        ua);
                    await WriteBlockResponseAsync(
                        context,
                        StatusCodes.Status403Forbidden,
                        "Truy cập bị từ chối theo chính sách Geo-Blocking (VN-Only)",
                        $"Website FruitShop hiện chỉ phục vụ kết nối từ lãnh thổ Việt Nam. Kết nối của bạn từ {geo.CountryName} ({geo.CountryCode}) — IP {clientIp} đã bị chặn (nghi vấn VPN/Proxy nước ngoài).",
                        clientIp,
                        geo.CountryCode);
                    return;
                }

                // 3. Kiểm tra Rate Limiting & Auto-Ban Anti-DDoS (áp dụng cho request động để không chặn nhầm bundle CSS/JS hợp lệ)
                if (!isStatic)
                {
                    var (allowed, statusCode, eventType, reason) = ddosService.CheckRateAndBan(clientIp);
                    if (!allowed)
                    {
                        await ddosService.LogEventAsync(
                            eventType,
                            clientIp,
                            geo.CountryCode,
                            geo.CountryName,
                            method,
                            path,
                            statusCode,
                            reason,
                            ua);
                        await WriteBlockResponseAsync(
                            context,
                            statusCode,
                            "Hệ thống Anti-DDoS đã tạm chặn lưu lượng bất thường",
                            reason,
                            clientIp,
                            geo.CountryCode);
                        return;
                    }

                    ddosService.RecordAllowedVn();
                }

                // 4. Bổ sung CDN & Edge Cache Headers cho tài nguyên tĩnh để giảm tải máy chủ gốc
                if (isStatic)
                {
                    context.Response.OnStarting(() =>
                    {
                        if (context.Response.StatusCode == StatusCodes.Status200OK)
                        {
                            context.Response.Headers["Cache-Control"] = "public, max-age=604800";
                            context.Response.Headers["CDN-Cache-Control"] = "public, max-age=2592000";
                            context.Response.Headers["Vary"] = "Accept-Encoding";
                        }
                        return Task.CompletedTask;
                    });
                }

                await _next(context);
            }
            finally
            {
                ddosService.ReleaseConcurrencySlot(clientIp);
            }
        }

        private static bool IsStaticAsset(string path)
        {
            var ext = Path.GetExtension(path);
            if (string.IsNullOrEmpty(ext)) return false;
            foreach (var s in StaticExtensions)
            {
                if (ext.Equals(s, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static async Task WriteBlockResponseAsync(
            HttpContext context,
            int statusCode,
            string title,
            string detail,
            string clientIp,
            string countryCode)
        {
            if (context.Response.HasStarted) return;

            context.Response.StatusCode = statusCode;
            if (statusCode == StatusCodes.Status429TooManyRequests)
            {
                context.Response.Headers["Retry-After"] = "60";
            }

            var accept = context.Request.Headers["Accept"].ToString();
            var isApi = accept.Contains("application/json", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(context.Request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);

            if (isApi)
            {
                context.Response.ContentType = "application/json; charset=utf-8";
                var json = JsonSerializer.Serialize(new
                {
                    success = false,
                    status = statusCode,
                    title,
                    message = detail,
                    clientIp,
                    countryCode
                });
                await context.Response.WriteAsync(json);
                return;
            }

            context.Response.ContentType = "text/html; charset=utf-8";
            var safeTitle = WebUtility.HtmlEncode(title);
            var safeDetail = WebUtility.HtmlEncode(detail);
            var safeIp = WebUtility.HtmlEncode(clientIp);
            var safeCc = WebUtility.HtmlEncode(countryCode);

            var html = $@"<!DOCTYPE html>
<html lang=""vi"">
<head>
    <meta charset=""utf-8"" />
    <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"" />
    <title>{statusCode} - {safeTitle}</title>
    <style>
        body {{ font-family: 'Segoe UI', system-ui, sans-serif; background: #0f172a; color: #e2e8f0; display: flex; align-items: center; justify-content: center; min-height: 100vh; margin: 0; padding: 20px; }}
        .card {{ max-width: 620px; background: #1e293b; border: 1px solid #ef4444; border-radius: 16px; padding: 32px; box-shadow: 0 20px 50px rgba(0,0,0,.45); }}
        .badge {{ display: inline-block; background: #dc2626; color: #fff; font-weight: 700; padding: 4px 12px; border-radius: 999px; font-size: 13px; margin-bottom: 12px; }}
        h1 {{ margin: 0 0 12px; font-size: 24px; color: #f8fafc; }}
        p {{ line-height: 1.6; color: #cbd5e1; margin: 0 0 18px; }}
        .meta {{ background: #0f172a; border-radius: 10px; padding: 14px 16px; font-family: Consolas, monospace; font-size: 13px; color: #94a3b8; }}
        .meta div {{ margin: 4px 0; }}
    </style>
</head>
<body>
    <div class=""card"">
        <span class=""badge"">HTTP {statusCode} • FruitShop EdgeGuard Anti-DDoS &amp; Geo-Block</span>
        <h1>{safeTitle}</h1>
        <p>{safeDetail}</p>
        <div class=""meta"">
            <div>Client IP: <strong>{safeIp}</strong></div>
            <div>Detected Country: <strong>{safeCc}</strong> (Policy: VN-Only)</div>
            <div>Edge Protection: Cloudflare / Vietnix Anti-DDoS Layer</div>
        </div>
    </div>
</body>
</html>";
            await context.Response.WriteAsync(html);
        }
    }
}
