using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace FruitShop.Services
{
    public sealed record LfiBlockedEvent(
        DateTime TimestampUtc,
        string ClientIp,
        string Method,
        string Path,
        string ParameterName,
        string RawPayload,
        string MatchedRule);

    public sealed record PathInspectionResult(
        bool IsMalicious,
        string MatchedRule,
        string NormalizedSample);

    /// <summary>
    /// Dịch vụ phát hiện tấn công LFI / LFD / Path Traversal, chuẩn hóa đường dẫn và giới hạn truy cập trong thư mục gốc cho phép.
    /// </summary>
    public class PathSecurityService
    {
        private const int MaxAuditEntries = 100;
        private readonly ConcurrentQueue<LfiBlockedEvent> _recentEvents = new();
        private readonly SecurityAuditStore _auditStore;

        public PathSecurityService(IConfiguration? configuration = null, IHostEnvironment? env = null)
        {
            _auditStore = new SecurityAuditStore(configuration, env?.ContentRootPath);
            foreach (var ev in _auditStore.LoadLfiEvents(MaxAuditEntries))
            {
                _recentEvents.Enqueue(ev);
            }
        }

        public static readonly HashSet<string> BlockedStaticExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".bak", ".sql", ".log", ".pdb", ".config", ".json", ".cs", ".csproj",
            ".sln", ".env", ".xml", ".yml", ".yaml", ".ps1", ".sh", ".bat", ".cmd",
            ".mdf", ".ldf", ".ndf", ".db", ".sqlite", ".tmp", ".swp", ".old",
            ".aspx", ".ascx", ".ashx", ".asmx", ".axd", ".cshtml", ".vbhtml",
            ".php", ".phtml", ".jsp", ".dll", ".exe", ".vbs", ".hta", ".py", ".jar", ".wasm"
        };

        public static readonly string[] HiddenPathSegments =
        {
            "logs", "log", "app_data", "keys", "database", "privatestorage",
            "addonsecurity", "bin", "obj", ".git", ".github", ".vs", "properties"
        };

        public static readonly HashSet<string> FileLikeParameterNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "file", "filename", "filepath", "path", "doc", "document",
            "template", "include", "download", "dir", "folder", "attachment"
        };

        private static readonly (string Rule, Regex Pattern)[] TraversalRules =
        {
            ("Null-byte injection", new Regex(@"\x00|%00", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
            ("Path traversal (../ hoặc ..\\)", new Regex(@"(^|[\\/])\.\.([\\/]|$)|\.\.[\\/]|[\\/]\.\.", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
            ("Biến thể bypass traversal (....//)", new Regex(@"\.{3,}[\\/]|;\.\.[\\/]", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
            ("Đường dẫn ổ đĩa / UNC tuyệt đối", new Regex(@"^[a-zA-Z]:[\\/]|^\\\\[^\\]", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
            ("Tệp nhạy cảm hệ điều hành (passwd/win.ini)", new Regex(@"(/etc/(passwd|shadow|hosts|group)|/proc/self|win\.ini|boot\.ini|system32|web\.config|appsettings(\.[a-z0-9_-]+)?\.json)", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
            ("Phần mở rộng nhạy cảm (.bak/.sql/.log/.pdb)", new Regex(@"\.(bak|sql|log|pdb|config|csproj|env)(\s|$|\?|#)", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
            ("Thư mục nội bộ bị cấm", new Regex(@"(^|[\\/])(App_Data|Keys|PrivateStorage|AddonSecurity|Database|logs)([\\/]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled))
        };

        public static PathInspectionResult InspectInput(string? rawInput, bool strictFileParam = false)
        {
            if (string.IsNullOrWhiteSpace(rawInput))
            {
                return new PathInspectionResult(false, string.Empty, string.Empty);
            }

            // Giải mã URL nhiều vòng (tối đa 3 lần) để phát hiện mã hóa đơn/kép như %2e%2e%2f hoặc %252e%252e%252f
            var current = rawInput.Trim();
            for (int pass = 0; pass < 3; pass++)
            {
                if (current.IndexOf('\0') >= 0 || current.Contains("%00", StringComparison.OrdinalIgnoreCase))
                {
                    return new PathInspectionResult(true, "Null-byte injection", Truncate(rawInput, 160));
                }

                foreach (var (rule, pattern) in TraversalRules)
                {
                    if (pattern.IsMatch(current))
                    {
                        return new PathInspectionResult(true, rule, Truncate(current, 160));
                    }
                }

                var decoded = WebUtility.UrlDecode(current);
                if (string.Equals(decoded, current, StringComparison.Ordinal))
                {
                    break;
                }
                current = decoded;
            }

            // Kiểm tra thêm một lượt sau khi chuẩn hóa dấu gạch
            var slashNormalized = current.Replace('\\', '/');
            if (slashNormalized.Contains("../", StringComparison.Ordinal) ||
                slashNormalized.Contains("/..", StringComparison.Ordinal) ||
                slashNormalized.Equals("..", StringComparison.Ordinal))
            {
                return new PathInspectionResult(true, "Path traversal sau giải mã", Truncate(current, 160));
            }

            // Nếu là tham số tên tệp/đường dẫn chuyên biệt, kiểm tra thêm các ký tự thoát thư mục
            if (strictFileParam && (slashNormalized.Contains('/') || slashNormalized.Contains(':')))
            {
                return new PathInspectionResult(true, "Đường dẫn phân cấp trong tham số tệp", Truncate(current, 160));
            }

            return new PathInspectionResult(false, string.Empty, current);
        }

        public static bool IsSensitiveStaticRequest(string? requestPath)
        {
            if (string.IsNullOrWhiteSpace(requestPath))
            {
                return false;
            }

            var decodedPath = requestPath;
            for (int i = 0; i < 3; i++)
            {
                if (decodedPath.IndexOf('\0') >= 0 ||
                    decodedPath.Contains("..", StringComparison.Ordinal) ||
                    decodedPath.Contains('\\'))
                {
                    return true;
                }

                var next = WebUtility.UrlDecode(decodedPath);
                if (string.Equals(next, decodedPath, StringComparison.Ordinal))
                {
                    break;
                }
                decodedPath = next;
            }

            var segments = decodedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(seg => HiddenPathSegments.Contains(seg, StringComparer.OrdinalIgnoreCase)))
            {
                return true;
            }

            // Cho phép endpoint tài liệu Swagger mặc định ở môi trường Development
            if (decodedPath.Equals("/swagger/v1/swagger.json", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var lastSegment = segments.LastOrDefault();
            if (!string.IsNullOrEmpty(lastSegment))
            {
                if (lastSegment.Equals("web.config", StringComparison.OrdinalIgnoreCase) ||
                    lastSegment.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) ||
                    lastSegment.StartsWith(".", StringComparison.Ordinal))
                {
                    return true;
                }

                var ext = Path.GetExtension(lastSegment);
                if (!string.IsNullOrEmpty(ext) && BlockedStaticExtensions.Contains(ext))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Chuẩn hóa đường dẫn và đảm bảo kết quả luôn nằm bên trong thư mục gốc cho phép.
        /// </summary>
        public static bool TryResolveSafePath(string rootDirectory, string relativeOrFileName, out string fullPath)
        {
            fullPath = string.Empty;
            if (string.IsNullOrWhiteSpace(rootDirectory) || string.IsNullOrWhiteSpace(relativeOrFileName))
            {
                return false;
            }

            if (relativeOrFileName.IndexOf('\0') >= 0 || Path.IsPathRooted(relativeOrFileName))
            {
                return false;
            }

            var rootFull = Path.GetFullPath(rootDirectory);
            var rootWithSeparator = rootFull.EndsWith(Path.DirectorySeparatorChar)
                ? rootFull
                : rootFull + Path.DirectorySeparatorChar;

            var combined = Path.GetFullPath(Path.Combine(rootFull, relativeOrFileName));
            if (!combined.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            fullPath = combined;
            return true;
        }

        public static string SanitizeDownloadFileName(string? fileName, string fallback = "document.bin")
        {
            var justName = Path.GetFileName(fileName ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(justName))
            {
                return fallback;
            }

            var invalid = Path.GetInvalidFileNameChars();
            var cleaned = new string(justName.Where(ch => !invalid.Contains(ch) && ch != '\r' && ch != '\n').ToArray());
            return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
        }

        public void RecordBlockedAttempt(string ip, string method, string path, string parameterName, string rawPayload, string rule)
        {
            var ev = new LfiBlockedEvent(
                DateTime.UtcNow,
                ip,
                method,
                Truncate(path, 160),
                Truncate(parameterName, 60),
                Truncate(rawPayload, 160),
                rule);

            _recentEvents.Enqueue(ev);
            while (_recentEvents.Count > MaxAuditEntries && _recentEvents.TryDequeue(out _))
            {
            }

            _auditStore.SaveLfiEvent(ev);
        }

        public IReadOnlyList<LfiBlockedEvent> GetRecentBlockedEvents()
        {
            return _recentEvents.Reverse().ToList();
        }

        private static string Truncate(string? value, int maxLen)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Length <= maxLen ? value : value[..maxLen] + "...";
        }
    }
}
