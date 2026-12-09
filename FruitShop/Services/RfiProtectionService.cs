using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace FruitShop.Services
{
    public sealed record RfiBlockedEvent(
        DateTime TimestampUtc,
        string ClientIp,
        string Method,
        string Path,
        string ParameterName,
        string RawPayload,
        string MatchedRule,
        string Category);

    public sealed record RfiInspectionResult(
        bool IsMalicious,
        string MatchedRule,
        string Category,
        string NormalizedSample);

    public sealed record OutboundUrlCheckResult(
        bool IsAllowed,
        string Reason,
        string? NormalizedUrl,
        string? ResolvedIps);

    /// <summary>
    /// Dịch vụ phòng chống RFI (Remote File Inclusion), nạp/thực thi mã từ bên ngoài,
    /// SSRF (Server-Side Request Forgery) và kiểm soát danh sách tên miền tin cậy.
    /// </summary>
    public class RfiProtectionService
    {
        private const int MaxAuditEntries = 150;
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);
        private readonly ConcurrentQueue<RfiBlockedEvent> _recentEvents = new();
        private readonly HashSet<string> _trustedOutboundDomains;
        private readonly object _domainLock = new();
        private readonly SecurityAuditStore _auditStore;

        private static readonly Regex ValidDomainRegex = new(
            @"^(?=.{3,253}$)[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled,
            RegexTimeout);

        public RfiProtectionService(IConfiguration configuration, IHostEnvironment? env = null)
        {
            _auditStore = new SecurityAuditStore(configuration, env?.ContentRootPath);
            foreach (var ev in _auditStore.LoadRfiEvents(MaxAuditEntries))
            {
                _recentEvents.Enqueue(ev);
            }
            var configured = configuration.GetSection("RfiProtection:TrustedOutboundDomains").Get<string[]>();
            var defaults = new[]
            {
                "res.cloudinary.com",
                "api.cloudinary.com",
                "qr.sepay.vn",
                "nguyenthixuanhoa.id.vn",
                "images.unsplash.com",
                "placehold.co"
            };

            var savedDomains = _auditStore.LoadTrustedDomains();
            if (savedDomains != null)
            {
                _trustedOutboundDomains = new HashSet<string>(
                    savedDomains.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d.Trim().ToLowerInvariant()),
                    StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                _trustedOutboundDomains = new HashSet<string>(
                    (configured != null && configured.Length > 0 ? configured : defaults)
                        .Where(d => !string.IsNullOrWhiteSpace(d))
                        .Select(d => d.Trim().ToLowerInvariant()),
                    StringComparer.OrdinalIgnoreCase);

                var meiliUrl = configuration["Meilisearch:Url"];
                if (Uri.TryCreate(meiliUrl, UriKind.Absolute, out var meiliUri) && !string.IsNullOrWhiteSpace(meiliUri.Host))
                {
                    _trustedOutboundDomains.Add(meiliUri.Host.ToLowerInvariant());
                }
            }
        }

        public IReadOnlyCollection<string> TrustedOutboundDomains
        {
            get
            {
                lock (_domainLock)
                {
                    return _trustedOutboundDomains.OrderBy(x => x).ToArray();
                }
            }
        }

        public static readonly HashSet<string> ExecutableWebExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".aspx", ".ascx", ".ashx", ".asmx", ".axd", ".cshtml", ".vbhtml",
            ".php", ".php3", ".php4", ".php5", ".phtml", ".phar",
            ".jsp", ".jspx", ".asp", ".asa", ".cer",
            ".dll", ".exe", ".com", ".msi", ".scr",
            ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".hta",
            ".py", ".rb", ".pl", ".cgi", ".sh", ".jar", ".war", ".wasm"
        };

        /// <summary>
        /// Danh sách đuôi tệp thực thi bị cấm tuyệt đối trên endpoint tĩnh / URL trực tiếp (không chặn .js hợp lệ trong wwwroot/js hoặc lib).
        /// </summary>
        public static readonly HashSet<string> BlockedDirectHttpExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".aspx", ".ascx", ".ashx", ".asmx", ".axd", ".cshtml", ".vbhtml",
            ".php", ".php3", ".php4", ".php5", ".phtml", ".phar",
            ".jsp", ".jspx", ".asp", ".asa", ".cer",
            ".dll", ".exe", ".com", ".msi", ".scr",
            ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".wsf", ".hta",
            ".py", ".rb", ".pl", ".cgi", ".sh", ".jar", ".war", ".wasm"
        };

        public static readonly HashSet<string> RemoteInclusionParameterNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "file", "filepath", "path", "include", "inc", "require", "page", "view",
            "template", "layout", "module", "plugin", "addon", "extension", "assembly",
            "script", "code", "source", "src", "url", "uri", "endpoint", "webhook",
            "fetch", "download", "load", "remote", "target", "link", "redirect_uri", "imageurl"
        };

        private static readonly (string Rule, string Category, Regex Pattern)[] ExecutionAndWrapperRules =
        {
            ("Giao thức nguy hiểm (php://, file://, expect://, gopher://, phar://)", "RFI",
                new Regex(@"(?:php|file|expect|gopher|phar|zip|dict|ldap|ldaps|ftp|ftps)\s*://", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Đường dẫn chia sẻ mạng từ xa (UNC \\\\host\\share)", "RFI",
                new Regex(@"^\\\\[a-zA-Z0-9\.\-_]+\\[^\\]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Nạp Assembly động (Assembly.Load / LoadFrom)", "RCE",
                new Regex(@"\bAssembly\s*\.\s*(?:LoadFrom|LoadFile|Load|UnsafeLoadFrom|ReflectionOnlyLoad)\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Biên dịch / thực thi mã động (Roslyn / CSharpCompilation / CodeDom)", "RCE",
                new Regex(@"\b(?:CSharpCompilation|CSharpScript|Microsoft\.CodeAnalysis|CSharpCodeProvider|CompileAssemblyFromSource|CompileAssemblyFromFile)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Giải tuần tự hóa không an toàn (BinaryFormatter / TypeNameHandling)", "RCE",
                new Regex(@"\b(?:BinaryFormatter|SoapFormatter|NetDataContractSerializer|ObjectStateFormatter|LosFormatter)\b|TypeNameHandling\s*=\s*TypeNameHandling\.(?:All|Auto|Objects|Arrays)", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Thực thi lệnh hệ điều hành (Process.Start / cmd / powershell)", "RCE",
                new Regex(@"\b(?:System\.Diagnostics\.)?Process\s*\.\s*Start\s*\(|\b(?:cmd\.exe|powershell(?:\.exe)?|pwsh(?:\.exe)?|wscript\.shell|bash\s+-c|/bin/(?:sh|bash))\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Truy cập hệ thống tệp / Reflection / Mạng trái phép (.NET RCE)", "RCE",
                new Regex(@"\b(?:System\.IO\.(?:File|Directory|Path)|System\.Reflection|System\.Net\.(?:Http|WebClient)|Environment\.(?:Exit|GetEnvironmentVariable)|Type\.GetType|Activator\.CreateInstance)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Thực thi mã kịch bản động (eval / Function / <script>)", "RCE",
                new Regex(@"\b(?:eval|Function)\s*\(|<\s*script\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Dấu hiệu mã Webshell (.NET / PHP / ASP)", "Webshell",
                new Regex(@"<%@\s*(?:Page|WebHandler|WebService|Control|Import|Assembly)\b|<\?php\b|eval\s*\(\s*(?:base64_decode|gzinflate|str_rot13)|FromBase64String\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout))
        };

        private static readonly Regex HttpUrlExtractRegex = new(
            @"https?://[^\s""'<>]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled,
            RegexTimeout);

        public static bool IsExecutableWebRequest(string? requestPath, out string matchedRule)
        {
            matchedRule = string.Empty;
            if (string.IsNullOrWhiteSpace(requestPath))
            {
                return false;
            }

            var decoded = MultiDecode(requestPath);
            if (decoded.IndexOf('\0') >= 0)
            {
                matchedRule = "Null-byte trong đường dẫn yêu cầu";
                return true;
            }

            var segments = decoded.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var lastSegment = segments.LastOrDefault();
            if (string.IsNullOrWhiteSpace(lastSegment))
            {
                return false;
            }

            var ext = Path.GetExtension(lastSegment);
            if (!string.IsNullOrEmpty(ext) && BlockedDirectHttpExtensions.Contains(ext))
            {
                matchedRule = $"Chặn truy cập trực tiếp tệp thực thi/webshell ({ext})";
                return true;
            }

            // Cho phép source-map hợp lệ của trình duyệt (.js.map, .css.map)
            if (lastSegment.EndsWith(".js.map", StringComparison.OrdinalIgnoreCase) ||
                lastSegment.EndsWith(".css.map", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Chặn tệp có phần mở rộng kép giả mạo trong thư mục Upload hoặc static (ví dụ: shell.aspx.jpg)
            if (HasDisguisedExecutableDoubleExtension(lastSegment, out var hiddenExt))
            {
                matchedRule = $"Chặn tệp có phần mở rộng kép nguy hiểm ({hiddenExt})";
                return true;
            }

            return false;
        }

        public static bool HasDisguisedExecutableDoubleExtension(string? fileName, out string dangerousExt)
        {
            dangerousExt = string.Empty;
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return false;
            }

            var justName = Path.GetFileName(fileName.Trim());
            var parts = justName.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
            {
                return false;
            }

            // Kiểm tra mọi phần mở rộng trung gian (trừ tên gốc đầu tiên và phần mở rộng cuối cùng)
            for (int i = 1; i < parts.Length - 1; i++)
            {
                var candidate = "." + parts[i];
                if (ExecutableWebExtensions.Contains(candidate))
                {
                    dangerousExt = candidate;
                    return true;
                }
            }

            return false;
        }

        public RfiInspectionResult InspectRequestInput(string? parameterName, string? rawValue)
        {
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                return new RfiInspectionResult(false, string.Empty, string.Empty, string.Empty);
            }

            var decoded = MultiDecode(rawValue.Trim());

            // 1. Luôn kiểm tra dấu hiệu thực thi mã động, nạp assembly, deserialization, wrapper nguy hiểm
            foreach (var (rule, category, pattern) in ExecutionAndWrapperRules)
            {
                if (SafeIsMatch(pattern, rawValue) || SafeIsMatch(pattern, decoded))
                {
                    return new RfiInspectionResult(true, rule, category, Truncate(decoded, 160));
                }
            }

            // 2. Nếu là tham số mang tính nạp tệp / include / URL / module / webhook, kiểm tra URL từ nguồn không tin cậy
            bool isIncludeOrUrlParam = !string.IsNullOrWhiteSpace(parameterName) &&
                                       RemoteInclusionParameterNames.Contains(parameterName);

            if (isIncludeOrUrlParam)
            {
                var urlMatch = HttpUrlExtractRegex.Match(decoded);
                if (urlMatch.Success)
                {
                    if (Uri.TryCreate(urlMatch.Value, UriKind.Absolute, out var uri))
                    {
                        if (IsInternalOrMetadataHost(uri.Host))
                        {
                            return new RfiInspectionResult(
                                true,
                                $"Chặn SSRF/RFI tới địa chỉ nội bộ hoặc Metadata ({uri.Host})",
                                "SSRF",
                                Truncate(decoded, 160));
                        }

                        if (!IsHostInTrustedAllowlist(uri.Host))
                        {
                            return new RfiInspectionResult(
                                true,
                                $"Chặn nạp tài nguyên từ URL bên ngoài không thuộc danh sách tin cậy ({uri.Host})",
                                "RFI",
                                Truncate(decoded, 160));
                        }
                    }
                    else
                    {
                        return new RfiInspectionResult(
                            true,
                            "URL từ bên ngoài không hợp lệ trong tham số tệp/include",
                            "RFI",
                            Truncate(decoded, 160));
                    }
                }
            }

            return new RfiInspectionResult(false, string.Empty, string.Empty, decoded);
        }

        public async Task<OutboundUrlCheckResult> ValidateOutboundUrlAsync(string? rawUrl, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(rawUrl))
            {
                return new OutboundUrlCheckResult(false, "URL không được để trống.", null, null);
            }

            var trimmed = rawUrl.Trim();
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            {
                return new OutboundUrlCheckResult(false, "Định dạng URL không hợp lệ.", null, null);
            }

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return new OutboundUrlCheckResult(false, $"Chỉ cho phép giao thức HTTPS (từ chối '{uri.Scheme}://').", uri.ToString(), null);
            }

            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                return new OutboundUrlCheckResult(false, "Từ chối URL chứa thông tin xác thực nhúng (user:pass@host).", uri.ToString(), null);
            }

            if (IsInternalOrMetadataHost(uri.Host))
            {
                return new OutboundUrlCheckResult(false, $"Chặn SSRF: host '{uri.Host}' thuộc dải nội bộ/loopback/metadata.", uri.ToString(), null);
            }

            if (!IsHostInTrustedAllowlist(uri.Host))
            {
                return new OutboundUrlCheckResult(false, $"Tên miền '{uri.Host}' không nằm trong danh sách tin cậy (Allowlist).", uri.ToString(), null);
            }

            // Kiểm tra DNS phân giải IP để chống DNS Rebinding trỏ về IP nội bộ
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, cancellationToken);
                if (addresses.Length == 0)
                {
                    return new OutboundUrlCheckResult(false, $"Không thể phân giải DNS cho tên miền '{uri.Host}'.", uri.ToString(), null);
                }

                foreach (var addr in addresses)
                {
                    if (IsPrivateOrReservedIp(addr))
                    {
                        return new OutboundUrlCheckResult(
                            false,
                            $"Chặn SSRF/DNS Rebinding: '{uri.Host}' phân giải về IP nội bộ ({addr}).",
                            uri.ToString(),
                            addr.ToString());
                    }
                }

                var ipList = string.Join(", ", addresses.Select(a => a.ToString()).Distinct());
                return new OutboundUrlCheckResult(true, "URL hợp lệ, thuộc Allowlist và phân giải ra IP công cộng an toàn.", uri.ToString(), ipList);
            }
            catch (Exception ex)
            {
                return new OutboundUrlCheckResult(false, $"Không thể xác minh DNS cho '{uri.Host}': {ex.Message}", uri.ToString(), null);
            }
        }

        public async Task<(bool Success, string Message, string? BodyPreview)> SafeFetchMetadataAsync(
            string rawUrl,
            CancellationToken cancellationToken = default)
        {
            var check = await ValidateOutboundUrlAsync(rawUrl, cancellationToken);
            if (!check.IsAllowed || check.NormalizedUrl == null)
            {
                return (false, check.Reason, null);
            }

            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false // Không tự động redirect sang địa chỉ nội bộ
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(3)
            };

            try
            {
                using var response = await client.GetAsync(check.NormalizedUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                return (true, $"Kết nối an toàn thành công tới Allowlist ({(int)response.StatusCode} {response.StatusCode}), IP: {check.ResolvedIps}.", $"HTTP {(int)response.StatusCode} - Content-Type: {response.Content.Headers.ContentType}");
            }
            catch (Exception ex)
            {
                return (false, $"Lỗi khi kết nối tới URL tin cậy: {ex.Message}", null);
            }
        }

        public bool IsHostInTrustedAllowlist(string? host)
        {
            if (string.IsNullOrWhiteSpace(host)) return false;
            var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
            lock (_domainLock)
            {
                if (_trustedOutboundDomains.Contains(normalized))
                {
                    return true;
                }

                return _trustedOutboundDomains.Any(allowed =>
                    normalized.EndsWith("." + allowed, StringComparison.OrdinalIgnoreCase));
            }
        }

        public (bool Success, string Message) AddTrustedDomain(string? rawDomain)
        {
            var domain = NormalizeDomainInput(rawDomain);
            if (string.IsNullOrWhiteSpace(domain))
            {
                return (false, "Vui lòng nhập tên miền hợp lệ (ví dụ: cdn.example.com).");
            }

            if (IPAddress.TryParse(domain, out _) || IsInternalOrMetadataHost(domain))
            {
                return (false, $"Từ chối thêm '{domain}': không cho phép đưa IP nội bộ, localhost hoặc địa chỉ metadata vào Allowlist.");
            }

            if (!ValidDomainRegex.IsMatch(domain))
            {
                return (false, $"Tên miền '{domain}' không đúng định dạng hợp lệ.");
            }

            List<string> snapshot;
            lock (_domainLock)
            {
                if (!_trustedOutboundDomains.Add(domain))
                {
                    return (false, $"Tên miền '{domain}' đã có trong danh sách tin cậy.");
                }
                snapshot = _trustedOutboundDomains.OrderBy(x => x).ToList();
            }

            _auditStore.SaveTrustedDomains(snapshot);
            return (true, $"Đã thêm tên miền '{domain}' vào Allowlist.");
        }

        public (bool Success, string Message) RemoveTrustedDomain(string? rawDomain)
        {
            var domain = NormalizeDomainInput(rawDomain);
            if (string.IsNullOrWhiteSpace(domain))
            {
                return (false, "Tên miền cần xóa không hợp lệ.");
            }

            List<string> snapshot;
            lock (_domainLock)
            {
                if (!_trustedOutboundDomains.Remove(domain))
                {
                    return (false, $"Tên miền '{domain}' không tồn tại trong danh sách.");
                }
                snapshot = _trustedOutboundDomains.OrderBy(x => x).ToList();
            }

            _auditStore.SaveTrustedDomains(snapshot);
            return (true, $"Đã xóa tên miền '{domain}' khỏi Allowlist.");
        }

        private static string NormalizeDomainInput(string? rawDomain)
        {
            if (string.IsNullOrWhiteSpace(rawDomain)) return string.Empty;
            var trimmed = rawDomain.Trim();
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            {
                trimmed = uri.Host;
            }
            return trimmed.Trim().TrimEnd('.').ToLowerInvariant();
        }

        public static bool IsInternalOrMetadataHost(string? host)
        {
            if (string.IsNullOrWhiteSpace(host)) return true;
            var h = host.Trim().Trim('[', ']').ToLowerInvariant();

            if (h is "localhost" or "localhost.localdomain" or "ip6-localhost" or "metadata.google.internal" or "metadata" ||
                h.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
                h.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (IPAddress.TryParse(h, out var ip))
            {
                return IsPrivateOrReservedIp(ip);
            }

            return false;
        }

        public static bool IsPrivateOrReservedIp(IPAddress address)
        {
            if (IPAddress.IsLoopback(address)) return true;
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = address.GetAddressBytes();
                return b[0] == 0 ||                                     // 0.0.0.0/8
                       b[0] == 10 ||                                    // 10.0.0.0/8
                       b[0] == 127 ||                                   // 127.0.0.0/8
                       (b[0] == 169 && b[1] == 254) ||                  // 169.254.0.0/16 (Link-local / Cloud Metadata)
                       (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||     // 172.16.0.0/12
                       (b[0] == 192 && b[1] == 168) ||                  // 192.168.0.0/16
                       (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||    // 100.64.0.0/10 (CGNAT)
                       b[0] >= 224;                                     // Multicast / Reserved
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback)) return true;
                if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return true;
                var b = address.GetAddressBytes();
                if ((b[0] & 0xFE) == 0xFC) return true; // fc00::/7 Unique Local Address
            }

            return false;
        }

        public void RecordBlockedAttempt(
            string ip,
            string method,
            string path,
            string parameterName,
            string rawPayload,
            string matchedRule,
            string category = "RFI")
        {
            var ev = new RfiBlockedEvent(
                DateTime.UtcNow,
                string.IsNullOrWhiteSpace(ip) ? "unknown" : ip,
                method,
                Truncate(path, 160),
                Truncate(parameterName, 60),
                Truncate(rawPayload, 160),
                matchedRule,
                category);

            _recentEvents.Enqueue(ev);
            while (_recentEvents.Count > MaxAuditEntries && _recentEvents.TryDequeue(out _))
            {
            }

            _auditStore.SaveRfiEvent(ev);
        }

        public IReadOnlyList<RfiBlockedEvent> GetRecentBlockedEvents()
        {
            return _recentEvents.Reverse().ToList();
        }

        private static string MultiDecode(string input)
        {
            var current = input;
            for (int i = 0; i < 3; i++)
            {
                var next = WebUtility.UrlDecode(current);
                if (string.Equals(next, current, StringComparison.Ordinal))
                {
                    break;
                }
                current = next;
            }
            return current;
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

        private static string Truncate(string? value, int maxLen)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Length <= maxLen ? value : value[..maxLen] + "...";
        }
    }
}
