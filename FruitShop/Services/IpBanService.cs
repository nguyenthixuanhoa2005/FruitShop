using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace FruitShop.Services
{
    public sealed record IpBanRecord(
        string Ip,
        bool IsPermanent,
        DateTime BannedAtUtc,
        DateTime? ExpiresAtUtc,
        string Reason,
        string BannedBy);

    public sealed record LoginSecurityEvent(
        DateTime TimestampUtc,
        string EventType,
        string Email,
        string ClientIp,
        string UserAgent,
        string Detail);

    /// <summary>
    /// Quản lý chống dò quét mật khẩu theo IP, chặn IP tạm thời/vĩnh viễn, mở khóa IP
    /// và lưu bền vững nhật ký đăng nhập bất thường.
    /// </summary>
    public class IpBanService
    {
        private const int MaxLoginEvents = 200;
        private readonly IMemoryCache _cache;
        private readonly SecurityAuditStore _auditStore;
        private readonly ConcurrentDictionary<string, IpBanRecord> _activeBans = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentQueue<LoginSecurityEvent> _loginEvents = new();
        private readonly object _banSync = new();

        public const int MaxFailures = 10;
        public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(10);
        public static readonly TimeSpan BanDuration = TimeSpan.FromHours(1);

        public IpBanService(
            IMemoryCache cache,
            IConfiguration? configuration = null,
            IHostEnvironment? env = null)
        {
            _cache = cache;
            _auditStore = new SecurityAuditStore(configuration, env?.ContentRootPath);

            var now = DateTime.UtcNow;
            foreach (var ban in _auditStore.LoadIpBans())
            {
                if (ban.IsPermanent || (ban.ExpiresAtUtc.HasValue && ban.ExpiresAtUtc.Value > now))
                {
                    _activeBans[ban.Ip] = ban;
                }
            }

            foreach (var ev in _auditStore.LoadLoginEvents(MaxLoginEvents))
            {
                _loginEvents.Enqueue(ev);
            }
        }

        public bool IsBanned(string ip) => GetBanInfo(ip) != null;

        public IpBanRecord? GetBanInfo(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip)) return null;
            var key = ip.Trim();

            if (_activeBans.TryGetValue(key, out var record))
            {
                if (record.IsPermanent)
                {
                    return record;
                }

                if (record.ExpiresAtUtc.HasValue && record.ExpiresAtUtc.Value > DateTime.UtcNow)
                {
                    return record;
                }

                // Hết hạn tạm khóa -> tự dọn khỏi danh sách
                UnbanInternal(key, persist: true);
                return null;
            }

            return null;
        }

        public TimeSpan? GetBanRemaining(string ip)
        {
            var info = GetBanInfo(ip);
            if (info == null) return null;
            if (info.IsPermanent) return TimeSpan.MaxValue;
            if (!info.ExpiresAtUtc.HasValue) return null;

            var remaining = info.ExpiresAtUtc.Value - DateTime.UtcNow;
            return remaining > TimeSpan.Zero ? remaining : null;
        }

        public void Ban(string ip, TimeSpan duration, string reason = "Đăng nhập sai liên tiếp vượt ngưỡng", string bannedBy = "Hệ thống")
        {
            if (string.IsNullOrWhiteSpace(ip)) return;
            var normalizedIp = ip.Trim();
            var now = DateTime.UtcNow;
            var record = new IpBanRecord(
                normalizedIp,
                IsPermanent: false,
                BannedAtUtc: now,
                ExpiresAtUtc: now.Add(duration),
                Reason: string.IsNullOrWhiteSpace(reason) ? "Tạm khóa IP" : reason.Trim(),
                BannedBy: string.IsNullOrWhiteSpace(bannedBy) ? "Hệ thống" : bannedBy.Trim());

            lock (_banSync)
            {
                _activeBans[normalizedIp] = record;
                _auditStore.SaveAllIpBans(_activeBans.Values);
            }
        }

        public (bool Success, string Message) BanPermanent(string? rawIp, string? reason, string bannedBy)
        {
            return BanCustom(rawIp, duration: null, reason, bannedBy);
        }

        public (bool Success, string Message) BanCustom(string? rawIp, TimeSpan? duration, string? reason, string bannedBy)
        {
            if (string.IsNullOrWhiteSpace(rawIp))
            {
                return (false, "Vui lòng nhập địa chỉ IP cần chặn.");
            }

            var candidate = rawIp.Trim();
            if (!IPAddress.TryParse(candidate, out var parsedIp))
            {
                return (false, $"Địa chỉ IP '{candidate}' không đúng định dạng IPv4/IPv6 hợp lệ.");
            }

            var normalizedIp = parsedIp.ToString();
            bool isPermanent = !duration.HasValue || duration.Value <= TimeSpan.Zero;
            var now = DateTime.UtcNow;
            var cleanReason = string.IsNullOrWhiteSpace(reason)
                ? (isPermanent ? "Quản trị viên chặn vĩnh viễn" : "Quản trị viên tạm khóa IP")
                : reason.Trim();

            var record = new IpBanRecord(
                normalizedIp,
                IsPermanent: isPermanent,
                BannedAtUtc: now,
                ExpiresAtUtc: isPermanent ? null : now.Add(duration!.Value),
                Reason: cleanReason,
                BannedBy: string.IsNullOrWhiteSpace(bannedBy) ? "Admin" : bannedBy.Trim());

            lock (_banSync)
            {
                _activeBans[normalizedIp] = record;
                _auditStore.SaveAllIpBans(_activeBans.Values);
            }

            RecordLoginEvent(
                isPermanent ? "AdminBanIpPermanent" : "AdminBanIpTemp",
                bannedBy,
                normalizedIp,
                "AdminConsole",
                isPermanent
                    ? $"Admin khóa VĨNH VIỄN IP {normalizedIp}: {cleanReason}"
                    : $"Admin tạm khóa IP {normalizedIp} trong {(int)duration!.Value.TotalMinutes} phút: {cleanReason}");

            return (true, isPermanent
                ? $"Đã chặn VĨNH VIỄN địa chỉ IP {normalizedIp}."
                : $"Đã tạm khóa địa chỉ IP {normalizedIp} trong {(int)duration!.Value.TotalMinutes} phút.");
        }

        public bool Unban(string? ip, string? unbannedBy = null)
        {
            if (string.IsNullOrWhiteSpace(ip)) return false;
            var key = ip.Trim();
            bool removed = UnbanInternal(key, persist: true);
            ResetFailures(key);

            if (removed && !string.IsNullOrWhiteSpace(unbannedBy))
            {
                RecordLoginEvent("AdminUnbanIp", unbannedBy, key, "AdminConsole", $"Admin đã mở khóa cho địa chỉ IP {key}.");
            }
            return removed;
        }

        public IReadOnlyList<IpBanRecord> GetActiveBans()
        {
            var now = DateTime.UtcNow;
            var expired = _activeBans.Values
                .Where(b => !b.IsPermanent && (!b.ExpiresAtUtc.HasValue || b.ExpiresAtUtc.Value <= now))
                .Select(b => b.Ip)
                .ToList();

            if (expired.Count > 0)
            {
                lock (_banSync)
                {
                    foreach (var ip in expired)
                    {
                        _activeBans.TryRemove(ip, out _);
                    }
                    _auditStore.SaveAllIpBans(_activeBans.Values);
                }
            }

            return _activeBans.Values
                .OrderByDescending(b => b.IsPermanent)
                .ThenByDescending(b => b.BannedAtUtc)
                .ToList();
        }

        public int RegisterFailure(string ip, TimeSpan window)
        {
            var count = _cache.Get<int>("fail:" + ip) + 1;
            _cache.Set("fail:" + ip, count, window);
            return count;
        }

        public void ResetFailures(string ip) => _cache.Remove("fail:" + ip);

        public void RecordLoginEvent(string eventType, string? email, string? ip, string? userAgent, string detail)
        {
            var ev = new LoginSecurityEvent(
                DateTime.UtcNow,
                string.IsNullOrWhiteSpace(eventType) ? "SuspiciousLogin" : eventType.Trim(),
                string.IsNullOrWhiteSpace(email) ? "(trống)" : email.Trim(),
                string.IsNullOrWhiteSpace(ip) ? "unknown" : ip.Trim(),
                Truncate(userAgent, 200),
                Truncate(detail, 450));

            _loginEvents.Enqueue(ev);
            while (_loginEvents.Count > MaxLoginEvents && _loginEvents.TryDequeue(out _))
            {
            }

            _auditStore.SaveLoginEvent(ev);
        }

        public IReadOnlyList<LoginSecurityEvent> GetRecentLoginEvents()
        {
            return _loginEvents.Reverse().ToList();
        }

        private bool UnbanInternal(string ip, bool persist)
        {
            lock (_banSync)
            {
                bool removed = _activeBans.TryRemove(ip, out _);
                if (removed && persist)
                {
                    _auditStore.SaveAllIpBans(_activeBans.Values);
                }
                return removed;
            }
        }

        private static string Truncate(string? value, int maxLen)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Length <= maxLen ? value : value[..maxLen] + "...";
        }
    }
}
