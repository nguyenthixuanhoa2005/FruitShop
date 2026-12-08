using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace FruitShop.Services
{
    public sealed record XssSanitizeResult(string SanitizedValue, bool WasMalicious, IReadOnlyList<string> DetectedThreats);

    /// <summary>
    /// Dịch vụ phát hiện và lọc mã độc Cross-Site Scripting (XSS) cho đầu vào người dùng và trình soạn thảo văn bản.
    /// </summary>
    public class XssSanitizerService
    {
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

        private static readonly (string Name, Regex Pattern)[] ThreatPatterns =
        {
            ("Thẻ <script>", new Regex(@"<\s*/?\s*script\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Thẻ nhúng nguy hiểm (iframe/object/embed/svg)", new Regex(@"<\s*/?\s*(iframe|object|embed|applet|svg|math|base|meta|link|form|style)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Thuộc tính sự kiện JS (on*=)", new Regex(@"\bon(?:abort|afterprint|animation\w+|auxclick|before\w+|blur|canplay\w*|change|click|close|contextmenu|copy|cuechange|cut|dblclick|drag\w*|drop|durationchange|emptied|ended|error|focus\w*|formdata|fullscreen\w*|hashchange|input|invalid|key\w+|load\w*|lostpointercapture|message\w*|mouse\w+|offline|online|page\w+|paste|pause|play\w*|pointer\w+|popstate|progress|ratechange|reset|resize|scroll\w*|search|seek\w*|select\w*|show|stalled|storage|submit|suspend|timeupdate|toggle|touch\w+|transition\w+|unload|volumechange|waiting|wheel)\s*=", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Giao thức nguy hiểm (javascript:/vbscript:/data:)", new Regex(@"(?:javascript|vbscript)\s*:|data\s*:\s*(?:text/html|application/xhtml\+xml|image/svg\+xml)", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Hàm/biểu thức thực thi script (eval/expression/cookie)", new Regex(@"\b(?:eval|setTimeout|setInterval|Function)\s*\(|expression\s*\(|document\s*\.\s*(?:cookie|write|writeln)|window\s*\.\s*location", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout)),
            ("Thuộc tính nguy hiểm (srcdoc/formaction)", new Regex(@"\b(?:srcdoc|formaction)\s*=", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout))
        };

        private static readonly Regex DangerousBlockTagRegex = new(
            @"<\s*(script|style|iframe|object|embed|applet|svg|math)\b[^>]*>[\s\S]*?<\s*/\s*\1\s*>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex DangerousSingleTagRegex = new(
            @"<\s*/?\s*(script|style|iframe|object|embed|applet|svg|math|base|meta|link|form)\b[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex EventAttrRegex = new(
            @"\s+\bon(?:abort|afterprint|animation\w+|auxclick|before\w+|blur|canplay\w*|change|click|close|contextmenu|copy|cuechange|cut|dblclick|drag\w*|drop|durationchange|emptied|ended|error|focus\w*|formdata|fullscreen\w*|hashchange|input|invalid|key\w+|load\w*|lostpointercapture|message\w*|mouse\w+|offline|online|page\w+|paste|pause|play\w*|pointer\w+|popstate|progress|ratechange|reset|resize|scroll\w*|search|seek\w*|select\w*|show|stalled|storage|submit|suspend|timeupdate|toggle|touch\w+|transition\w+|unload|volumechange|waiting|wheel|srcdoc|formaction)\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex BareEventAttrRegex = new(
            @"\bon(?:abort|afterprint|animation\w+|auxclick|before\w+|blur|canplay\w*|change|click|close|contextmenu|copy|cuechange|cut|dblclick|drag\w*|drop|durationchange|emptied|ended|error|focus\w*|formdata|fullscreen\w*|hashchange|input|invalid|key\w+|load\w*|lostpointercapture|message\w*|mouse\w+|offline|online|page\w+|paste|pause|play\w*|pointer\w+|popstate|progress|ratechange|reset|resize|scroll\w*|search|seek\w*|select\w*|show|stalled|storage|submit|suspend|timeupdate|toggle|touch\w+|transition\w+|unload|volumechange|waiting|wheel|srcdoc|formaction)\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex DangerousSchemeRegex = new(
            @"(?:javascript|vbscript)\s*:[^\s""'<>]*|data\s*:\s*(?:text/html|application/xhtml\+xml|image/svg\+xml)[^\s""'<>]*",
            RegexOptions.IgnoreCase | RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex CssExpressionRegex = new(
            @"expression\s*\([^)]*\)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex AnyHtmlTagRegex = new(
            @"</?[a-zA-Z!][a-zA-Z0-9:-]*(?:\s+[^>]*)?>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex SafeTagAllowListRegex = new(
            @"^(?:p|br|b|strong|i|em|u|s|ul|ol|li|h[1-6]|blockquote|span|div|a|hr)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex TagNameExtractRegex = new(
            @"^<\s*/?\s*([a-zA-Z0-9:-]+)",
            RegexOptions.Compiled,
            RegexTimeout);

        public static List<string> DetectThreats(string? input)
        {
            var threats = new List<string>();
            if (string.IsNullOrWhiteSpace(input))
            {
                return threats;
            }

            foreach (var candidate in GetNormalizedCandidates(input))
            {
                foreach (var (name, pattern) in ThreatPatterns)
                {
                    if (!threats.Contains(name) && SafeIsMatch(pattern, candidate))
                    {
                        threats.Add(name);
                    }
                }
            }

            return threats;
        }

        public static bool ContainsXss(string? input)
        {
            return DetectThreats(input).Count > 0;
        }

        public static XssSanitizeResult SanitizeRichText(string? input)
        {
            if (string.IsNullOrEmpty(input))
            {
                return new XssSanitizeResult(input ?? string.Empty, false, Array.Empty<string>());
            }

            var threats = DetectThreats(input);
            var cleaned = NormalizeObfuscatedControls(input);

            // Lặp tối đa 5 lần để chống bypass dạng lồng thẻ <scr<script>ipt>
            for (int pass = 0; pass < 5; pass++)
            {
                var previous = cleaned;
                cleaned = DangerousBlockTagRegex.Replace(cleaned, string.Empty);
                cleaned = DangerousSingleTagRegex.Replace(cleaned, string.Empty);
                cleaned = EventAttrRegex.Replace(cleaned, string.Empty);
                cleaned = BareEventAttrRegex.Replace(cleaned, string.Empty);
                cleaned = DangerousSchemeRegex.Replace(cleaned, string.Empty);
                cleaned = CssExpressionRegex.Replace(cleaned, string.Empty);

                // Chỉ giữ lại các thẻ định dạng văn bản an toàn, loại bỏ thẻ lạ khác
                cleaned = AnyHtmlTagRegex.Replace(cleaned, match =>
                {
                    var nameMatch = TagNameExtractRegex.Match(match.Value);
                    if (nameMatch.Success && SafeTagAllowListRegex.IsMatch(nameMatch.Groups[1].Value))
                    {
                        return match.Value;
                    }
                    if (!threats.Contains("Thẻ HTML không an toàn"))
                    {
                        threats.Add("Thẻ HTML không an toàn");
                    }
                    return string.Empty;
                });

                if (cleaned == previous)
                {
                    break;
                }
            }

            cleaned = cleaned.Trim();
            bool wasMalicious = threats.Count > 0 || !string.Equals(cleaned, input.Trim(), StringComparison.Ordinal);

            return new XssSanitizeResult(cleaned, wasMalicious, threats);
        }

        public static XssSanitizeResult SanitizePlainText(string? input)
        {
            if (string.IsNullOrEmpty(input))
            {
                return new XssSanitizeResult(input ?? string.Empty, false, Array.Empty<string>());
            }

            var threats = DetectThreats(input);
            var cleaned = NormalizeObfuscatedControls(input);

            for (int pass = 0; pass < 5; pass++)
            {
                var previous = cleaned;
                cleaned = DangerousBlockTagRegex.Replace(cleaned, string.Empty);
                cleaned = DangerousSingleTagRegex.Replace(cleaned, string.Empty);
                cleaned = EventAttrRegex.Replace(cleaned, string.Empty);
                cleaned = BareEventAttrRegex.Replace(cleaned, string.Empty);
                cleaned = DangerousSchemeRegex.Replace(cleaned, string.Empty);
                cleaned = CssExpressionRegex.Replace(cleaned, string.Empty);

                if (AnyHtmlTagRegex.IsMatch(cleaned))
                {
                    if (!threats.Contains("Thẻ HTML nhúng"))
                    {
                        threats.Add("Thẻ HTML nhúng");
                    }
                    cleaned = AnyHtmlTagRegex.Replace(cleaned, string.Empty);
                }

                if (cleaned == previous)
                {
                    break;
                }
            }

            cleaned = cleaned.Trim();
            bool wasMalicious = threats.Count > 0;
            return new XssSanitizeResult(cleaned, wasMalicious, threats);
        }

        public static string BuildWarningMessage(IEnumerable<string> threats)
        {
            var list = threats?.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToList() ?? new List<string>();
            if (list.Count == 0)
            {
                return "Phát hiện dữ liệu chứa mã độc tiềm ẩn (XSS). Hệ thống đã tự động lọc bỏ để đảm bảo an toàn.";
            }

            return $"Cảnh báo bảo mật: Phát hiện mã độc ({string.Join(", ", list)}). Hệ thống đã tự động loại bỏ phần mã nguy hiểm.";
        }

        private static IEnumerable<string> GetNormalizedCandidates(string input)
        {
            yield return input;

            var controlStripped = NormalizeObfuscatedControls(input);
            if (!string.Equals(controlStripped, input, StringComparison.Ordinal))
            {
                yield return controlStripped;
            }

            var htmlDecoded = WebUtility.HtmlDecode(controlStripped);
            if (!string.Equals(htmlDecoded, controlStripped, StringComparison.Ordinal))
            {
                yield return htmlDecoded;
            }

            string urlDecoded;
            try
            {
                urlDecoded = Uri.UnescapeDataString(controlStripped);
            }
            catch
            {
                urlDecoded = controlStripped;
            }

            if (!string.Equals(urlDecoded, controlStripped, StringComparison.Ordinal))
            {
                yield return urlDecoded;
                var doubleDecoded = WebUtility.HtmlDecode(urlDecoded);
                if (!string.Equals(doubleDecoded, urlDecoded, StringComparison.Ordinal))
                {
                    yield return doubleDecoded;
                }
            }
        }

        private static string NormalizeObfuscatedControls(string input)
        {
            // Loại bỏ null byte và ký tự điều khiển ẩn dùng để tách từ khóa như j\0avascript:
            return Regex.Replace(input, @"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]", string.Empty, RegexOptions.None, RegexTimeout);
        }

        private static bool SafeIsMatch(Regex regex, string input)
        {
            try
            {
                return regex.IsMatch(input);
            }
            catch (RegexMatchTimeoutException)
            {
                return true;
            }
        }
    }
}
