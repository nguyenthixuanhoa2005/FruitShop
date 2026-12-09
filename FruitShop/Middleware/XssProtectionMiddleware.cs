using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using FruitShop.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace FruitShop.Middleware
{
    /// <summary>
    /// Tầng Middleware chủ động phát hiện và lọc dữ liệu độc hại (XSS) từ Query, Form và JSON body trước khi vào Controller.
    /// </summary>
    public class XssProtectionMiddleware
    {
        public const string XssDetectedItemKey = "XssDetected";
        public const string XssWarningItemKey = "XssWarningMessage";
        public const string XssFieldsItemKey = "XssDetectedFields";
        public const string XssThreatsItemKey = "XssDetectedThreats";

        private const int MaxJsonBodyBytes = 1024 * 1024; // 1 MB

        private static readonly string[] SkipPrefixes =
        {
            "/css/", "/js/", "/lib/", "/upload/", "/favicon", "/shop_favicon", "/swagger",
            "/RfiSecurity/TestOutboundUrl", "/RfiSecurity/TestUploadScan", "/RfiSecurity/RunSandbox"
        };

        private static readonly HashSet<string> PasswordAndTokenFields = new(StringComparer.OrdinalIgnoreCase)
        {
            "password", "confirmpassword", "currentpassword", "newpassword",
            "__requestverificationtoken", "twofactorsecret", "existingimagesjson"
        };

        private static readonly HashSet<string> RichTextEditorFields = new(StringComparer.OrdinalIgnoreCase)
        {
            "description", "comment", "note", "resolutionnote"
        };

        private readonly RequestDelegate _next;
        private readonly ILogger<XssProtectionMiddleware> _logger;

        public XssProtectionMiddleware(RequestDelegate next, ILogger<XssProtectionMiddleware> logger)
        {
            _next = next;
            _logger = logger;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            var path = context.Request.Path.Value ?? string.Empty;
            if (SkipPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                await _next(context);
                return;
            }

            var detectedFields = new List<string>();
            var detectedThreats = new List<string>();

            // 1. Lọc QueryString
            if (context.Request.Query.Count > 0)
            {
                bool queryModified = false;
                var sanitizedQuery = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);

                foreach (var kvp in context.Request.Query)
                {
                    var sanitizedValues = new List<string>();
                    foreach (var val in kvp.Value)
                    {
                        var result = XssSanitizerService.SanitizePlainText(val);
                        if (result.WasMalicious)
                        {
                            queryModified = true;
                            AddDetections(detectedFields, detectedThreats, kvp.Key, result.DetectedThreats);
                        }
                        sanitizedValues.Add(result.SanitizedValue);
                    }

                    sanitizedQuery[kvp.Key] = new StringValues(sanitizedValues.ToArray());
                }

                if (queryModified)
                {
                    context.Request.Query = new QueryCollection(sanitizedQuery);
                }
            }

            // 2. Lọc Form Body (application/x-www-form-urlencoded hoặc multipart/form-data)
            if (context.Request.HasFormContentType &&
                (HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPut(context.Request.Method) || HttpMethods.IsPatch(context.Request.Method)))
            {
                var form = await context.Request.ReadFormAsync();
                bool formModified = false;
                var sanitizedForm = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);

                foreach (var kvp in form)
                {
                    if (PasswordAndTokenFields.Contains(kvp.Key))
                    {
                        sanitizedForm[kvp.Key] = kvp.Value;
                        continue;
                    }

                    bool isRichText = RichTextEditorFields.Contains(kvp.Key);
                    var sanitizedValues = new List<string>();

                    foreach (var val in kvp.Value)
                    {
                        var result = isRichText
                            ? XssSanitizerService.SanitizeRichText(val)
                            : XssSanitizerService.SanitizePlainText(val);

                        if (result.WasMalicious)
                        {
                            formModified = true;
                            AddDetections(detectedFields, detectedThreats, kvp.Key, result.DetectedThreats);
                        }
                        sanitizedValues.Add(result.SanitizedValue);
                    }

                    sanitizedForm[kvp.Key] = new StringValues(sanitizedValues.ToArray());
                }

                if (formModified)
                {
                    context.Request.Form = new FormCollection(sanitizedForm, form.Files);
                }
            }
            // 3. Lọc JSON Body (application/json)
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
                        if (node != null)
                        {
                            bool jsonModified = SanitizeJsonNode(node, string.Empty, detectedFields, detectedThreats);
                            if (jsonModified)
                            {
                                var cleanBytes = Encoding.UTF8.GetBytes(node.ToJsonString());
                                context.Request.Body = new MemoryStream(cleanBytes);
                                context.Request.ContentLength = cleanBytes.Length;
                                context.Request.Body.Position = 0;
                            }
                        }
                    }
                    catch (JsonException)
                    {
                        // Bỏ qua nếu payload không phải JSON hợp lệ, để model binder xử lý lỗi chuẩn
                    }
                }
            }

            if (detectedFields.Count > 0)
            {
                var warning = XssSanitizerService.BuildWarningMessage(detectedThreats);
                var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

                _logger.LogWarning(
                    "XSS Middleware đã lọc mã độc: Ip={Ip}, Method={Method}, Path={Path}, Fields={Fields}, Threats={Threats}",
                    ip,
                    context.Request.Method,
                    path,
                    string.Join(",", detectedFields.Distinct()),
                    string.Join(",", detectedThreats.Distinct()));

                context.Items[XssDetectedItemKey] = true;
                context.Items[XssFieldsItemKey] = detectedFields.Distinct().ToList();
                context.Items[XssThreatsItemKey] = detectedThreats.Distinct().ToList();
                context.Items[XssWarningItemKey] = warning;

                context.Response.OnStarting(() =>
                {
                    context.Response.Headers["X-XSS-Filtered"] = "1";
                    return Task.CompletedTask;
                });
            }

            await _next(context);
        }

        public static bool TryGetXssWarning(HttpContext context, out string warning)
        {
            if (context.Items.TryGetValue(XssDetectedItemKey, out var detected) &&
                detected is true &&
                context.Items.TryGetValue(XssWarningItemKey, out var msgObj) &&
                msgObj is string msg &&
                !string.IsNullOrWhiteSpace(msg))
            {
                warning = msg;
                return true;
            }

            warning = string.Empty;
            return false;
        }

        private static bool SanitizeJsonNode(JsonNode node, string currentKey, List<string> detectedFields, List<string> detectedThreats)
        {
            bool modified = false;

            if (node is JsonObject obj)
            {
                foreach (var key in obj.Select(k => k.Key).ToList())
                {
                    var child = obj[key];
                    if (child == null || PasswordAndTokenFields.Contains(key))
                    {
                        continue;
                    }

                    if (child is JsonValue val && val.TryGetValue<string>(out var strVal))
                    {
                        var result = RichTextEditorFields.Contains(key)
                            ? XssSanitizerService.SanitizeRichText(strVal)
                            : XssSanitizerService.SanitizePlainText(strVal);

                        if (result.WasMalicious)
                        {
                            obj[key] = result.SanitizedValue;
                            modified = true;
                            AddDetections(detectedFields, detectedThreats, key, result.DetectedThreats);
                        }
                    }
                    else
                    {
                        if (SanitizeJsonNode(child, key, detectedFields, detectedThreats))
                        {
                            modified = true;
                        }
                    }
                }
            }
            else if (node is JsonArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    var item = arr[i];
                    if (item == null)
                    {
                        continue;
                    }

                    if (item is JsonValue val && val.TryGetValue<string>(out var strVal))
                    {
                        var result = RichTextEditorFields.Contains(currentKey)
                            ? XssSanitizerService.SanitizeRichText(strVal)
                            : XssSanitizerService.SanitizePlainText(strVal);

                        if (result.WasMalicious)
                        {
                            arr[i] = result.SanitizedValue;
                            modified = true;
                            AddDetections(detectedFields, detectedThreats, currentKey, result.DetectedThreats);
                        }
                    }
                    else
                    {
                        if (SanitizeJsonNode(item, currentKey, detectedFields, detectedThreats))
                        {
                            modified = true;
                        }
                    }
                }
            }

            return modified;
        }

        private static void AddDetections(List<string> fields, List<string> threats, string fieldName, IReadOnlyList<string> itemThreats)
        {
            if (!string.IsNullOrWhiteSpace(fieldName))
            {
                fields.Add(fieldName);
            }

            foreach (var t in itemThreats)
            {
                if (!threats.Contains(t))
                {
                    threats.Add(t);
                }
            }
        }
    }
}
