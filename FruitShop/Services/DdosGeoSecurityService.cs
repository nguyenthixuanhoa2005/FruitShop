using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace FruitShop.Services
{
    public sealed class DdosPolicyConfig
    {
        public bool Enabled { get; set; } = true;
        public bool VietnamOnlyEnabled { get; set; } = true;
        public bool AllowLoopback { get; set; } = true;
        public bool TrustCloudflareHeaders { get; set; } = true;
        public bool EnableOnlineGeoLookup { get; set; } = true;
        public int RateLimitPerMinutePerIp { get; set; } = 120;
        public int BurstLimitPer10Seconds { get; set; } = 35;
        public int MaxConcurrentRequestsPerIp { get; set; } = 25;
        public int AutoBanMinutes { get; set; } = 15;
        public string CdnProvider { get; set; } = "Cloudflare CDN & Anti-DDoS + Vietnix AntiDDoS + Cloudinary Media CDN";
    }

    public sealed class DdosGeoEventRecord
    {
        public long Id { get; set; }
        public DateTime TimestampUtc { get; set; }
        public string EventType { get; set; } = "";
        public string ClientIp { get; set; } = "";
        public string CountryCode { get; set; } = "";
        public string CountryName { get; set; } = "";
        public string Method { get; set; } = "";
        public string Path { get; set; } = "";
        public int StatusCode { get; set; }
        public string Reason { get; set; } = "";
        public string UserAgent { get; set; } = "";
    }

    public sealed class GeoCheckResult
    {
        public string ClientIp { get; set; } = "";
        public string CountryCode { get; set; } = "XX";
        public string CountryName { get; set; } = "Unknown";
        public bool IsAllowed { get; set; }
        public string Source { get; set; } = "";
        public string Reason { get; set; } = "";
    }

    public sealed class DdosSummaryStats
    {
        public long TotalChecked { get; set; }
        public long AllowedVn { get; set; }
        public long BlockedGeo { get; set; }
        public long BlockedDdos { get; set; }
        public int ActiveTempBans { get; set; }
    }

    /// <summary>
    /// Dịch vụ Anti-DDoS theo thời gian thực, phân giải IP qua CDN (Cloudflare/Vietnix)
    /// và Geo-Blocking chỉ cho phép địa chỉ IP Việt Nam (Chương 12).
    /// </summary>
    public sealed class DdosGeoSecurityService
    {
        private readonly string? _connectionString;
        private readonly IMemoryCache _cache;
        private readonly IpBanService _ipBanService;
        private readonly string? _fallbackFile;
        private readonly object _fileLock = new();
        private readonly object _policyLock = new();
        private DdosPolicyConfig _policy;

        private readonly ConcurrentDictionary<string, int> _activeConcurrency = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, DateTime> _ddosTempBans = new(StringComparer.OrdinalIgnoreCase);

        private long _totalChecked;
        private long _allowedVn;
        private long _blockedGeo;
        private long _blockedDdos;

        private static readonly HttpClient GeoHttpClient = new()
        {
            Timeout = TimeSpan.FromMilliseconds(1500)
        };

        // Các dải IPv4 tiêu biểu thuộc các ISP Việt Nam (VNPT, Viettel, FPT, MobiFone, CMC, Netnam...)
        private static readonly (uint Network, uint Mask, string Isp)[] VietnamIpv4Cidrs = BuildVietnamCidrs();

        public DdosGeoSecurityService(
            IConfiguration configuration,
            IMemoryCache cache,
            IpBanService ipBanService)
        {
            _cache = cache;
            _ipBanService = ipBanService;

            var section = configuration.GetSection("DdosProtection");
            _policy = new DdosPolicyConfig
            {
                Enabled = section.GetValue("Enabled", true),
                VietnamOnlyEnabled = section.GetValue("VietnamOnlyEnabled", true),
                AllowLoopback = section.GetValue("AllowLoopback", true),
                TrustCloudflareHeaders = section.GetValue("TrustCloudflareHeaders", true),
                EnableOnlineGeoLookup = section.GetValue("EnableOnlineGeoLookup", true),
                RateLimitPerMinutePerIp = Math.Max(10, section.GetValue("RateLimitPerMinutePerIp", 120)),
                BurstLimitPer10Seconds = Math.Max(5, section.GetValue("BurstLimitPer10Seconds", 35)),
                MaxConcurrentRequestsPerIp = Math.Max(5, section.GetValue("MaxConcurrentRequestsPerIp", 25)),
                AutoBanMinutes = Math.Max(1, section.GetValue("AutoBanMinutes", 15)),
                CdnProvider = section["CdnProvider"] ?? "Cloudflare CDN & Anti-DDoS + Vietnix AntiDDoS + Cloudinary Media CDN"
            };

            var rawConn = configuration.GetConnectionString("MyProductDb");
            if (!string.IsNullOrWhiteSpace(rawConn))
            {
                var csb = new SqlConnectionStringBuilder(rawConn) { ConnectTimeout = 2 };
                _connectionString = csb.ConnectionString;
            }

            var storageRoot = configuration["Storage:Root"];
            if (!string.IsNullOrWhiteSpace(storageRoot))
            {
                var baseDir = Path.IsPathRooted(storageRoot)
                    ? storageRoot
                    : Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), storageRoot));
                var dir = Path.Combine(baseDir, "SecurityLogs");
                try
                {
                    Directory.CreateDirectory(dir);
                    _fallbackFile = Path.Combine(dir, "ddos_geo_events.jsonl");
                }
                catch
                {
                    _fallbackFile = null;
                }
            }

            LoadPolicyFromDb();
        }

        public DdosPolicyConfig GetPolicy()
        {
            lock (_policyLock)
            {
                return new DdosPolicyConfig
                {
                    Enabled = _policy.Enabled,
                    VietnamOnlyEnabled = _policy.VietnamOnlyEnabled,
                    AllowLoopback = _policy.AllowLoopback,
                    TrustCloudflareHeaders = _policy.TrustCloudflareHeaders,
                    EnableOnlineGeoLookup = _policy.EnableOnlineGeoLookup,
                    RateLimitPerMinutePerIp = _policy.RateLimitPerMinutePerIp,
                    BurstLimitPer10Seconds = _policy.BurstLimitPer10Seconds,
                    MaxConcurrentRequestsPerIp = _policy.MaxConcurrentRequestsPerIp,
                    AutoBanMinutes = _policy.AutoBanMinutes,
                    CdnProvider = _policy.CdnProvider
                };
            }
        }

        public DdosSummaryStats GetSummaryStats()
        {
            var now = DateTime.UtcNow;
            var activeBans = _ddosTempBans.Count(kv => kv.Value > now);
            return new DdosSummaryStats
            {
                TotalChecked = Interlocked.Read(ref _totalChecked),
                AllowedVn = Interlocked.Read(ref _allowedVn),
                BlockedGeo = Interlocked.Read(ref _blockedGeo),
                BlockedDdos = Interlocked.Read(ref _blockedDdos),
                ActiveTempBans = activeBans
            };
        }

        public string ResolveClientIp(HttpContext context)
        {
            var policy = GetPolicy();
            if (policy.TrustCloudflareHeaders)
            {
                var cfIp = context.Request.Headers["CF-Connecting-IP"].FirstOrDefault();
                if (TryNormalizeIp(cfIp, out var normalizedCf)) return normalizedCf;

                var trueClient = context.Request.Headers["True-Client-IP"].FirstOrDefault();
                if (TryNormalizeIp(trueClient, out var normalizedTrue)) return normalizedTrue;

                var xff = context.Request.Headers["X-Forwarded-For"].FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(xff))
                {
                    var first = xff.Split(',')[0].Trim();
                    if (TryNormalizeIp(first, out var normalizedXff)) return normalizedXff;
                }
            }

            var remote = context.Connection.RemoteIpAddress;
            if (remote != null)
            {
                if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
                return remote.ToString();
            }

            return "127.0.0.1";
        }

        public async Task<GeoCheckResult> EvaluateCountryAsync(string clientIp, string? cfIpCountryHeader = null, bool bypassLoopback = false)
        {
            var policy = GetPolicy();

            // 1. Nếu Cloudflare đã gắn header CF-IPCountry
            if (policy.TrustCloudflareHeaders && !string.IsNullOrWhiteSpace(cfIpCountryHeader))
            {
                var cc = cfIpCountryHeader.Trim().ToUpperInvariant();
                if (cc.Length == 2 && cc != "XX" && cc != "T1")
                {
                    var allowed = !policy.VietnamOnlyEnabled || cc == "VN";
                    return new GeoCheckResult
                    {
                        ClientIp = clientIp,
                        CountryCode = cc,
                        CountryName = cc == "VN" ? "Việt Nam (Cloudflare Edge)" : $"Nước ngoài / VPN ({cc})",
                        IsAllowed = allowed,
                        Source = "Cloudflare CF-IPCountry",
                        Reason = allowed
                            ? "IP thuộc Việt Nam qua Cloudflare Edge."
                            : $"Chính sách VN-Only từ chối truy cập từ quốc gia '{cc}'."
                    };
                }
            }

            if (IPAddress.TryParse(clientIp, out var ipObj))
            {
                if (ipObj.IsIPv4MappedToIPv6) ipObj = ipObj.MapToIPv4();

                // 2. Loopback / Private LAN (chỉ cho phép khi AllowLoopback = true và không ép test Geo)
                if (!bypassLoopback && policy.AllowLoopback && IsLoopbackOrPrivate(ipObj))
                {
                    return new GeoCheckResult
                    {
                        ClientIp = clientIp,
                        CountryCode = "VN",
                        CountryName = "Việt Nam (Localhost / LAN)",
                        IsAllowed = true,
                        Source = "Local Loopback",
                        Reason = "Địa chỉ nội bộ phát triển cục bộ."
                    };
                }

                // 3. Kiểm tra nhanh bảng CIDR Việt Nam nội bộ
                if (ipObj.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    var ipVal = ToUInt32(ipObj);
                    foreach (var (net, mask, isp) in VietnamIpv4Cidrs)
                    {
                        if ((ipVal & mask) == net)
                        {
                            return new GeoCheckResult
                            {
                                ClientIp = clientIp,
                                CountryCode = "VN",
                                CountryName = $"Việt Nam ({isp})",
                                IsAllowed = true,
                                Source = "Vietnam ISP CIDR Table",
                                Reason = $"Địa chỉ thuộc dải IP Việt Nam ({isp})."
                            };
                        }
                    }
                }
            }

            // 4. Tra cứu GeoIP trực tuyến (có cache 6 giờ theo IP) để nhận diện chính xác VPN / IP nước ngoài
            var (resolvedCode, resolvedName, source) = await LookupGeoIpCachedAsync(clientIp, policy.EnableOnlineGeoLookup);
            var isVn = string.Equals(resolvedCode, "VN", StringComparison.OrdinalIgnoreCase);
            var isAllowed = !policy.VietnamOnlyEnabled || isVn;

            return new GeoCheckResult
            {
                ClientIp = clientIp,
                CountryCode = resolvedCode,
                CountryName = resolvedName,
                IsAllowed = isAllowed,
                Source = source,
                Reason = isAllowed
                    ? "IP hợp lệ tại Việt Nam."
                    : $"Từ chối IP nước ngoài / VPN ({resolvedCode} - {resolvedName}) theo chính sách chỉ cho phép Việt Nam."
            };
        }

        public bool TryEnterConcurrencySlot(string clientIp, out int currentCount)
        {
            var policy = GetPolicy();
            currentCount = _activeConcurrency.AddOrUpdate(clientIp, 1, (_, c) => c + 1);
            if (policy.Enabled && currentCount > policy.MaxConcurrentRequestsPerIp)
            {
                return false;
            }
            return true;
        }

        public void ReleaseConcurrencySlot(string clientIp)
        {
            _activeConcurrency.AddOrUpdate(clientIp, 0, (_, c) => Math.Max(0, c - 1));
        }

        public (bool Allowed, int StatusCode, string EventType, string Reason) CheckRateAndBan(string clientIp)
        {
            Interlocked.Increment(ref _totalChecked);
            var policy = GetPolicy();
            if (!policy.Enabled) return (true, 200, "ALLOW", "Anti-DDoS disabled");

            var now = DateTime.UtcNow;
            if (_ddosTempBans.TryGetValue(clientIp, out var banUntil))
            {
                if (banUntil > now)
                {
                    Interlocked.Increment(ref _blockedDdos);
                    var remainMin = Math.Ceiling((banUntil - now).TotalMinutes);
                    return (false, 429, "DDOS_AUTO_BAN",
                        $"IP {clientIp} đang bị tạm chặn Anti-DDoS (còn ~{remainMin} phút) do vượt ngưỡng lưu lượng.");
                }
                _ddosTempBans.TryRemove(clientIp, out _);
            }

            // Cửa sổ bùng nổ 10 giây
            var burstKey = $"ddos_10s_{clientIp}";
            var burstCount = _cache.GetOrCreate(burstKey, e =>
            {
                e.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(10);
                return 0;
            }) + 1;
            _cache.Set(burstKey, burstCount, TimeSpan.FromSeconds(10));

            // Cửa sổ 60 giây
            var minKey = $"ddos_60s_{clientIp}";
            var minCount = _cache.GetOrCreate(minKey, e =>
            {
                e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1);
                return 0;
            }) + 1;
            _cache.Set(minKey, minCount, TimeSpan.FromMinutes(1));

            if (burstCount > policy.BurstLimitPer10Seconds)
            {
                Interlocked.Increment(ref _blockedDdos);
                if (burstCount > policy.BurstLimitPer10Seconds * 2)
                {
                    _ddosTempBans[clientIp] = now.AddMinutes(policy.AutoBanMinutes);
                    return (false, 429, "DDOS_AUTO_BAN",
                        $"Phát hiện HTTP Flood ({burstCount} req/10s > ngưỡng {policy.BurstLimitPer10Seconds}). Tự động khóa IP {policy.AutoBanMinutes} phút.");
                }
                return (false, 429, "DDOS_RATE_LIMIT",
                    $"Vượt ngưỡng bùng nổ ({burstCount} yêu cầu/10 giây). Vui lòng chậm lại.");
            }

            if (minCount > policy.RateLimitPerMinutePerIp)
            {
                Interlocked.Increment(ref _blockedDdos);
                return (false, 429, "DDOS_RATE_LIMIT",
                    $"Vượt ngưỡng lưu lượng ({minCount} yêu cầu/phút > {policy.RateLimitPerMinutePerIp}).");
            }

            return (true, 200, "ALLOW", "OK");
        }

        public void RecordAllowedVn() => Interlocked.Increment(ref _allowedVn);

        public void RecordBlockedGeo() => Interlocked.Increment(ref _blockedGeo);

        public void RecordBlockedDdos() => Interlocked.Increment(ref _blockedDdos);

        public async Task LogEventAsync(
            string eventType,
            string clientIp,
            string countryCode,
            string countryName,
            string method,
            string path,
            int statusCode,
            string reason,
            string? userAgent)
        {
            var entry = new DdosGeoEventRecord
            {
                TimestampUtc = DateTime.UtcNow,
                EventType = Truncate(eventType, 40),
                ClientIp = Truncate(clientIp, 64),
                CountryCode = Truncate(countryCode, 10),
                CountryName = Truncate(countryName, 80),
                Method = Truncate(method, 16),
                Path = Truncate(path, 260),
                StatusCode = statusCode,
                Reason = Truncate(reason, 300),
                UserAgent = Truncate(userAgent ?? "", 250)
            };

            if (!string.IsNullOrWhiteSpace(_connectionString))
            {
                try
                {
                    using var conn = new SqlConnection(_connectionString);
                    await conn.OpenAsync();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        INSERT INTO dbo.ddos_geo_events
                        (timestamp_utc, event_type, client_ip, country_code, country_name, method, path, status_code, reason, user_agent)
                        VALUES
                        (@ts, @type, @ip, @cc, @cn, @method, @path, @status, @reason, @ua)";
                    cmd.Parameters.AddWithValue("@ts", entry.TimestampUtc);
                    cmd.Parameters.AddWithValue("@type", entry.EventType);
                    cmd.Parameters.AddWithValue("@ip", entry.ClientIp);
                    cmd.Parameters.AddWithValue("@cc", entry.CountryCode);
                    cmd.Parameters.AddWithValue("@cn", entry.CountryName);
                    cmd.Parameters.AddWithValue("@method", entry.Method);
                    cmd.Parameters.AddWithValue("@path", entry.Path);
                    cmd.Parameters.AddWithValue("@status", entry.StatusCode);
                    cmd.Parameters.AddWithValue("@reason", entry.Reason);
                    cmd.Parameters.AddWithValue("@ua", entry.UserAgent);
                    await cmd.ExecuteNonQueryAsync();
                    return;
                }
                catch
                {
                    // Fallback file
                }
            }

            if (!string.IsNullOrWhiteSpace(_fallbackFile))
            {
                try
                {
                    lock (_fileLock)
                    {
                        File.AppendAllText(_fallbackFile, JsonSerializer.Serialize(entry) + Environment.NewLine, Encoding.UTF8);
                    }
                }
                catch { }
            }
        }

        public async Task<List<DdosGeoEventRecord>> GetRecentEventsAsync(string? eventType = null, int limit = 150)
        {
            var list = new List<DdosGeoEventRecord>();
            if (string.IsNullOrWhiteSpace(_connectionString)) return list;

            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT TOP (@limit) id, timestamp_utc, event_type, client_ip, country_code, country_name, method, path, status_code, reason, user_agent
                    FROM dbo.ddos_geo_events
                    WHERE (@type IS NULL OR event_type = @type)
                    ORDER BY id DESC";
                cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 10, 500));
                cmd.Parameters.AddWithValue("@type", string.IsNullOrWhiteSpace(eventType) ? (object)DBNull.Value : eventType.Trim());

                using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new DdosGeoEventRecord
                    {
                        Id = reader.GetInt64(0),
                        TimestampUtc = reader.GetDateTime(1),
                        EventType = reader.GetString(2),
                        ClientIp = reader.GetString(3),
                        CountryCode = reader.GetString(4),
                        CountryName = reader.GetString(5),
                        Method = reader.GetString(6),
                        Path = reader.GetString(7),
                        StatusCode = reader.GetInt32(8),
                        Reason = reader.GetString(9),
                        UserAgent = reader.GetString(10)
                    });
                }
            }
            catch { }

            return list;
        }

        public async Task UpdatePolicyAsync(
            bool enabled,
            bool vietnamOnlyEnabled,
            bool allowLoopback,
            int rateLimitPerMinute,
            int burstLimit10s,
            int autoBanMinutes,
            string actorEmail)
        {
            lock (_policyLock)
            {
                _policy.Enabled = enabled;
                _policy.VietnamOnlyEnabled = vietnamOnlyEnabled;
                _policy.AllowLoopback = allowLoopback;
                _policy.RateLimitPerMinutePerIp = Math.Clamp(rateLimitPerMinute, 10, 5000);
                _policy.BurstLimitPer10Seconds = Math.Clamp(burstLimit10s, 5, 1000);
                _policy.AutoBanMinutes = Math.Clamp(autoBanMinutes, 1, 1440);
            }

            if (string.IsNullOrWhiteSpace(_connectionString)) return;

            var pairs = new Dictionary<string, string>
            {
                ["Enabled"] = enabled.ToString(),
                ["VietnamOnlyEnabled"] = vietnamOnlyEnabled.ToString(),
                ["AllowLoopback"] = allowLoopback.ToString(),
                ["RateLimitPerMinutePerIp"] = Math.Clamp(rateLimitPerMinute, 10, 5000).ToString(),
                ["BurstLimitPer10Seconds"] = Math.Clamp(burstLimit10s, 5, 1000).ToString(),
                ["AutoBanMinutes"] = Math.Clamp(autoBanMinutes, 1, 1440).ToString()
            };

            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                foreach (var kv in pairs)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        MERGE dbo.ddos_policy_settings AS t
                        USING (SELECT @k AS setting_key) AS s
                        ON t.setting_key = s.setting_key
                        WHEN MATCHED THEN
                            UPDATE SET setting_value = @v, updated_at_utc = GETUTCDATE(), updated_by = @by
                        WHEN NOT MATCHED THEN
                            INSERT (setting_key, setting_value, updated_at_utc, updated_by)
                            VALUES (@k, @v, GETUTCDATE(), @by);";
                    cmd.Parameters.AddWithValue("@k", kv.Key);
                    cmd.Parameters.AddWithValue("@v", kv.Value);
                    cmd.Parameters.AddWithValue("@by", actorEmail);
                    await cmd.ExecuteNonQueryAsync();
                }
            }
            catch { }
        }

        public void ClearTempBan(string ip)
        {
            if (!string.IsNullOrWhiteSpace(ip))
            {
                _ddosTempBans.TryRemove(ip.Trim(), out _);
            }
        }

        private void LoadPolicyFromDb()
        {
            if (string.IsNullOrWhiteSpace(_connectionString)) return;
            try
            {
                using var conn = new SqlConnection(_connectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "IF OBJECT_ID('dbo.ddos_policy_settings', 'U') IS NOT NULL SELECT setting_key, setting_value FROM dbo.ddos_policy_settings";
                using var reader = cmd.ExecuteReader();
                lock (_policyLock)
                {
                    while (reader.Read())
                    {
                        var k = reader.GetString(0);
                        var v = reader.GetString(1);
                        switch (k)
                        {
                            case "Enabled" when bool.TryParse(v, out var b): _policy.Enabled = b; break;
                            case "VietnamOnlyEnabled" when bool.TryParse(v, out var b): _policy.VietnamOnlyEnabled = b; break;
                            case "AllowLoopback" when bool.TryParse(v, out var b): _policy.AllowLoopback = b; break;
                            case "RateLimitPerMinutePerIp" when int.TryParse(v, out var n): _policy.RateLimitPerMinutePerIp = n; break;
                            case "BurstLimitPer10Seconds" when int.TryParse(v, out var n): _policy.BurstLimitPer10Seconds = n; break;
                            case "AutoBanMinutes" when int.TryParse(v, out var n): _policy.AutoBanMinutes = n; break;
                        }
                    }
                }
            }
            catch { }
        }

        private async Task<(string Code, string Name, string Source)> LookupGeoIpCachedAsync(string clientIp, bool enableOnline)
        {
            var cacheKey = $"geoip_{clientIp}";
            if (_cache.TryGetValue(cacheKey, out (string Code, string Name, string Source) cached))
            {
                return cached;
            }

            if (enableOnline && IPAddress.TryParse(clientIp, out var ipObj) && !IsLoopbackOrPrivate(ipObj))
            {
                try
                {
                    var resp = await GeoHttpClient.GetStringAsync($"http://ip-api.com/json/{Uri.EscapeDataString(clientIp)}?fields=status,countryCode,country");
                    using var doc = JsonDocument.Parse(resp);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("status", out var st) && st.GetString() == "success")
                    {
                        var cc = root.TryGetProperty("countryCode", out var cce) ? (cce.GetString() ?? "XX") : "XX";
                        var cn = root.TryGetProperty("country", out var cne) ? (cne.GetString() ?? "Unknown") : "Unknown";
                        var res = (cc.ToUpperInvariant(), cn, "GeoIP (ip-api.com)");
                        _cache.Set(cacheKey, res, TimeSpan.FromHours(6));
                        return res;
                    }
                }
                catch
                {
                    // Fallback fail-closed nếu offline hoặc API timeout
                }
            }

            var fallback = ("FOREIGN", "Ngoài Việt Nam / Không xác định", "Fail-Closed Geo Policy");
            _cache.Set(cacheKey, fallback, TimeSpan.FromMinutes(10));
            return fallback;
        }

        private static bool TryNormalizeIp(string? raw, out string normalized)
        {
            normalized = "";
            if (string.IsNullOrWhiteSpace(raw)) return false;
            if (!IPAddress.TryParse(raw.Trim(), out var ip)) return false;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            normalized = ip.ToString();
            return true;
        }

        private static bool IsLoopbackOrPrivate(IPAddress ip)
        {
            if (IPAddress.IsLoopback(ip)) return true;
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                var bytes = ip.GetAddressBytes();
                if (bytes[0] == 10) return true;
                if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
                if (bytes[0] == 192 && bytes[1] == 168) return true;
            }
            return false;
        }

        private static uint ToUInt32(IPAddress ip)
        {
            var b = ip.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        private static (uint Network, uint Mask, string Isp)[] BuildVietnamCidrs()
        {
            var defs = new (string Cidr, string Isp)[]
            {
                ("14.160.0.0/11", "VNPT"),
                ("27.64.0.0/12", "Viettel"),
                ("42.112.0.0/13", "FPT Telecom"),
                ("58.186.0.0/15", "FPT Telecom"),
                ("101.96.0.0/14", "MobiFone / VNPT"),
                ("103.1.208.0/22", "VNIX / DataCenter VN"),
                ("113.160.0.0/11", "VNPT"),
                ("115.72.0.0/13", "Viettel"),
                ("116.96.0.0/12", "Viettel"),
                ("117.0.0.0/13", "Viettel"),
                ("118.68.0.0/14", "FPT Telecom"),
                ("123.16.0.0/12", "VNPT"),
                ("125.212.0.0/14", "Viettel / CMC"),
                ("125.234.0.0/15", "VNPT"),
                ("171.224.0.0/11", "Viettel"),
                ("183.80.0.0/14", "FPT / SPT"),
                ("203.113.128.0/18", "Viettel"),
                ("203.162.0.0/16", "VNPT"),
                ("210.245.0.0/16", "FPT Telecom"),
                ("222.252.0.0/14", "VNPT")
            };

            var list = new List<(uint, uint, string)>(defs.Length);
            foreach (var (cidr, isp) in defs)
            {
                var parts = cidr.Split('/');
                var ip = IPAddress.Parse(parts[0]);
                var prefix = int.Parse(parts[1]);
                uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
                uint net = ToUInt32(ip) & mask;
                list.Add((net, mask, isp));
            }
            return list.ToArray();
        }

        private static string Truncate(string s, int maxLen) => s.Length <= maxLen ? s : s.Substring(0, maxLen);
    }
}
