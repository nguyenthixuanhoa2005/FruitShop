using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace FruitShop.Services
{
    public sealed class TurnstileService
    {
        private const string VerifyUrl = "https://challenges.cloudflare.com/turnstile/v0/siteverify";
        private static readonly HttpClient SharedHttpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        private readonly IConfiguration _configuration;
        private readonly ILogger<TurnstileService> _logger;

        public TurnstileService(IConfiguration configuration, ILogger<TurnstileService> logger)
        {
            _configuration = configuration;
            _logger = logger;
        }

        public string SiteKey => _configuration["Turnstile:SiteKey"] ?? string.Empty;

        public bool IsEnabled =>
            !string.IsNullOrWhiteSpace(_configuration["Turnstile:SiteKey"]) &&
            !string.IsNullOrWhiteSpace(_configuration["Turnstile:SecretKey"]);

        public async Task<(bool Success, string ErrorMessage)> VerifyAsync(string? token, string? remoteIp)
        {
            if (!IsEnabled)
            {
                return (true, string.Empty);
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                return (false, "Vui lòng xác minh CAPTCHA trước khi tiếp tục.");
            }

            try
            {
                var form = new Dictionary<string, string>
                {
                    ["secret"] = _configuration["Turnstile:SecretKey"]!,
                    ["response"] = token.Trim()
                };

                if (!string.IsNullOrWhiteSpace(remoteIp) && remoteIp != "unknown")
                {
                    form["remoteip"] = remoteIp;
                }

                using var content = new FormUrlEncodedContent(form);
                using var response = await SharedHttpClient.PostAsync(VerifyUrl, content);
                var json = await response.Content.ReadAsStringAsync();

                var result = JsonSerializer.Deserialize<TurnstileVerifyResponse>(json);
                if (result?.Success == true)
                {
                    return (true, string.Empty);
                }

                var codes = result?.ErrorCodes != null ? string.Join(", ", result.ErrorCodes) : "unknown";
                _logger.LogWarning("Xác minh Cloudflare Turnstile thất bại: ip={Ip}, errors={Errors}", remoteIp, codes);
                return (false, "Xác minh CAPTCHA không hợp lệ hoặc đã hết hạn. Vui lòng thử lại.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi khi gọi API xác minh Cloudflare Turnstile.");
                return (false, "Không thể xác minh CAPTCHA lúc này. Vui lòng thử lại.");
            }
        }

        private sealed class TurnstileVerifyResponse
        {
            [JsonPropertyName("success")]
            public bool Success { get; set; }

            [JsonPropertyName("error-codes")]
            public List<string>? ErrorCodes { get; set; }
        }
    }
}
