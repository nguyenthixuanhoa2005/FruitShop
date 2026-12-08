using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;

namespace FruitShop.Services
{
    /// <summary>
    /// Bảo vệ cookie và token phiên đăng nhập/đăng ký bằng mã hóa Data Protection, nonce chống Session Fixation và gắn cờ bảo mật nghiêm ngặt.
    /// </summary>
    public class AuthTokenService
    {
        public const string AuthCookieName = "FruitShop.AuthToken";
        public const string SessionCookieName = "FruitShop.Session";
        public const string AntiforgeryCookieName = "FruitShop.Antiforgery";
        public const string TempDataCookieName = "FruitShop.TempData";
        public const string SessionNonceKey = "SessionNonce";

        private readonly IDataProtector _protector;

        public AuthTokenService(IDataProtectionProvider provider)
        {
            _protector = provider.CreateProtector("FruitShop.AuthToken.v1");
        }

        private sealed class AuthTokenPayload
        {
            public int UserId { get; set; }
            public string Nonce { get; set; } = string.Empty;
            public string UserAgentHash { get; set; } = string.Empty;
            public DateTime ExpiresUtc { get; set; }
        }

        public string IssueSessionAuthCookie(HttpContext httpContext, int userId, bool rememberMe)
        {
            var nonceBytes = RandomNumberGenerator.GetBytes(32);
            var nonce = Convert.ToBase64String(nonceBytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');

            var lifetime = rememberMe ? TimeSpan.FromDays(7) : TimeSpan.FromHours(12);
            var expiresUtc = DateTime.UtcNow.Add(lifetime);

            var payload = new AuthTokenPayload
            {
                UserId = userId,
                Nonce = nonce,
                UserAgentHash = ComputeUserAgentHash(httpContext),
                ExpiresUtc = expiresUtc
            };

            var serialized = JsonSerializer.Serialize(payload);
            var protectedToken = _protector.Protect(serialized);

            var cookieOptions = new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Lax,
                IsEssential = true,
                Path = "/"
            };

            if (rememberMe)
            {
                cookieOptions.Expires = new DateTimeOffset(expiresUtc);
            }

            httpContext.Response.Cookies.Append(AuthCookieName, protectedToken, cookieOptions);
            httpContext.Session.SetString(SessionNonceKey, nonce);

            return nonce;
        }

        public bool ValidateSessionAuthCookie(HttpContext httpContext)
        {
            var userIdStr = httpContext.Session.GetString("UserId");
            var sessionNonce = httpContext.Session.GetString(SessionNonceKey);

            if (string.IsNullOrEmpty(userIdStr) || string.IsNullOrEmpty(sessionNonce))
            {
                return true;
            }

            if (!int.TryParse(userIdStr, out var sessionUserId))
            {
                return false;
            }

            if (!httpContext.Request.Cookies.TryGetValue(AuthCookieName, out var token) || string.IsNullOrWhiteSpace(token))
            {
                return false;
            }

            try
            {
                var json = _protector.Unprotect(token);
                var payload = JsonSerializer.Deserialize<AuthTokenPayload>(json);
                if (payload == null)
                {
                    return false;
                }

                if (payload.ExpiresUtc <= DateTime.UtcNow)
                {
                    return false;
                }

                if (payload.UserId != sessionUserId)
                {
                    return false;
                }

                if (!CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(payload.Nonce),
                        Encoding.UTF8.GetBytes(sessionNonce)))
                {
                    return false;
                }

                var currentUaHash = ComputeUserAgentHash(httpContext);
                if (!string.Equals(payload.UserAgentHash, currentUaHash, StringComparison.Ordinal))
                {
                    return false;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        public void ClearAuthCookies(HttpContext httpContext)
        {
            httpContext.Session.Clear();

            var expiredOptions = new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Lax,
                Path = "/"
            };

            httpContext.Response.Cookies.Delete(AuthCookieName, expiredOptions);
            httpContext.Response.Cookies.Delete(SessionCookieName, expiredOptions);
            httpContext.Response.Cookies.Delete(AntiforgeryCookieName, new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Strict,
                Path = "/"
            });
        }

        private static string ComputeUserAgentHash(HttpContext httpContext)
        {
            var ua = httpContext.Request.Headers.UserAgent.ToString();
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(ua));
            return Convert.ToHexString(bytes.AsSpan(0, 16));
        }
    }
}
