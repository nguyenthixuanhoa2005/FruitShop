using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Net.Mail;
using FruitShop.Middleware;
using FruitShop.Models;
using FruitShop.Services;
using FruitShop.ViewModels;

namespace FruitShop.Controllers
{
    public class HomeController : Controller
    {
        private readonly FruitShopContext _context;
        private readonly IConfiguration _configuration;
        private readonly PasswordPolicyService _passwordPolicy;
        private readonly IpBanService _ipBanService;
        private readonly TotpService _totpService;
        private readonly SensitiveDataService _sensitiveData;
        private readonly AuthTokenService _authTokenService;
        private readonly TurnstileService _turnstileService;
        private readonly ILogger<HomeController> _logger;

        public HomeController(
            FruitShopContext context,
            IConfiguration configuration,
            PasswordPolicyService passwordPolicy,
            IpBanService ipBanService,
            TotpService totpService,
            SensitiveDataService sensitiveData,
            AuthTokenService authTokenService,
            TurnstileService turnstileService,
            ILogger<HomeController> logger)
        {
            _context = context;
            _configuration = configuration;
            _passwordPolicy = passwordPolicy;
            _ipBanService = ipBanService;
            _totpService = totpService;
            _sensitiveData = sensitiveData;
            _authTokenService = authTokenService;
            _turnstileService = turnstileService;
            _logger = logger;
        }

        public async Task<IActionResult> Index()
        {
            // 1. Lấy tất cả danh mục để xử lý phân cấp trong bộ nhớ
            var categories = await _context.Categories.ToListAsync();
            
            // 2. Xác định danh sách ID con cho từng loại
            var importedCategoryIds = categories.Where(c => c.Id == 1 || c.ParentId == 1).Select(c => c.Id).ToList();
            var localCategoryIds = categories.Where(c => c.Id == 2 || c.ParentId == 2).Select(c => c.Id).ToList();
            var giftCategoryIds = categories.Where(c => c.Id == 3 || c.ParentId == 3 || (c.ParentId != null && categories.Any(p => p.Id == c.ParentId && p.ParentId == 3))).Select(c => c.Id).ToList();

            // 3. Lấy tất cả sản phẩm đang kinh doanh
            var allProducts = await _context.Products
                .Include(p => p.Reviews)
                .Include(p => p.ProductImages)
                .Where(p => p.Status == 1)
                .ToListAsync();

            // 4. Lấy danh sách sản phẩm bán chạy nhất dựa trên số lượng đã bán (OrderItems)
            var bestSellingProductIds = await _context.OrderItems
                .Include(oi => oi.Order)
                .Where(oi => oi.Order.Status != 5) // Không tính đơn đã hủy
                .GroupBy(oi => oi.ProductId)
                .Select(g => new { ProductId = g.Key, TotalSold = g.Sum(oi => oi.Quantity ?? 0) })
                .OrderByDescending(x => x.TotalSold)
                .Take(12)
                .Select(x => x.ProductId)
                .ToListAsync();

            var featuredProducts = allProducts
                .Where(p => bestSellingProductIds.Contains(p.Id))
                .OrderBy(p => bestSellingProductIds.IndexOf(p.Id))
                .ToList();

            // Nếu không đủ sản phẩm bán chạy, lấy thêm sản phẩm mới nhất
            if (featuredProducts.Count < 12)
            {
                var additionalProducts = allProducts
                    .Where(p => !bestSellingProductIds.Contains(p.Id))
                    .OrderByDescending(p => p.CreatedAt)
                    .Take(12 - featuredProducts.Count)
                    .ToList();
                featuredProducts.AddRange(additionalProducts);
            }

            var viewModel = new HomeViewModel
            {
                Categories = categories.Where(c => c.Status == 1 && c.ParentId == null).ToList(),
                
                // Hiển thị sản phẩm bán chạy thực tế
                FeaturedProducts = featuredProducts,
                
                // Lấy đầy đủ sản phẩm nhập khẩu (bao gồm táo, nho, cherry...)
                ImportedFruits = allProducts
                    .Where(p => importedCategoryIds.Contains(p.CategoryId ?? 0))
                    .Take(8)
                    .ToList(),

                // Lấy đầy đủ sản phẩm nội địa
                LocalFruits = allProducts
                    .Where(p => localCategoryIds.Contains(p.CategoryId ?? 0))
                    .Take(8)
                    .ToList(),

                // Lấy đầy đủ quà tặng (bao gồm giỏ và hộp)
                GiftFruits = allProducts
                    .Where(p => giftCategoryIds.Contains(p.CategoryId ?? 0))
                    .Take(8)
                    .ToList()
            };
            return View(viewModel);
        }

        public IActionResult Login(string? returnUrl = null)
        {
            var model = new LoginViewModel { ReturnUrl = returnUrl };
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (_ipBanService.GetBanInfo(ip) is { } banInfo)
            {
                model.ErrorMessage = BuildIpBanMessage(banInfo);
            }
            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Login(LoginViewModel model)
        {
            if (XssProtectionMiddleware.TryGetXssWarning(HttpContext, out var xssWarning))
            {
                model.ErrorMessage = xssWarning;
                return View(model);
            }

            if (!model.AcceptPolicy)
            {
                model.ErrorMessage = "Vui lòng đọc và đồng ý với chính sách bảo mật của website để đăng nhập.";
                return View(model);
            }

            if (!ModelState.IsValid)
            {
                return View(model);
            }

            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var ua = Request.Headers.UserAgent.ToString();
            if (_ipBanService.GetBanInfo(ip) is { } activeBan)
            {
                _logger.LogWarning("Từ chối đăng nhập từ IP đang bị chặn: ip={Ip}, user={User}", ip, model.Email);
                _ipBanService.RecordLoginEvent("IpBannedAttempt", model.Email, ip, ua, $"Từ chối đăng nhập vì IP đang bị chặn ({activeBan.Reason}).");
                Response.StatusCode = 403;
                model.ErrorMessage = BuildIpBanMessage(activeBan);
                return View(model);
            }

            var (captchaOk, captchaError) = await _turnstileService.VerifyAsync(
                Request.Form["cf-turnstile-response"].ToString(), ip);
            if (!captchaOk)
            {
                model.ErrorMessage = captchaError;
                return View(model);
            }

            var user = await _context.Users
                .FirstOrDefaultAsync(u => u.Email == model.Email && u.DeletedAt == null);

            if (user == null)
            {
                var ipFails = RegisterIpFailure(ip, model.Email, ua);
                _logger.LogWarning("Đăng nhập thất bại (email không tồn tại): user={User}, ip={Ip}, ipFailCount={Count}", model.Email, ip, ipFails);
                _ipBanService.RecordLoginEvent("UnknownEmail", model.Email, ip, ua, $"Thử đăng nhập với email không tồn tại (IP sai lần thứ {ipFails}/{IpBanService.MaxFailures}).");

                if (_ipBanService.GetBanInfo(ip) is { } newBan)
                {
                    Response.StatusCode = 403;
                    model.ErrorMessage = BuildIpBanMessage(newBan);
                }
                else
                {
                    model.ErrorMessage = "Email hoặc mật khẩu không chính xác";
                }
                return View(model);
            }

            if (user.Status != 1 || (user.LockoutEnd.HasValue && user.LockoutEnd.Value > DateTime.UtcNow))
            {
                var ipFails = RegisterIpFailure(ip, model.Email, ua);
                _logger.LogWarning("Cố gắng đăng nhập vào tài khoản đang bị khóa: user={User}, ip={Ip}, ipFailCount={IpFails}", model.Email, ip, ipFails);
                _ipBanService.RecordLoginEvent("LockedAccountAttempt", model.Email, ip, ua, $"Cố đăng nhập vào tài khoản đang bị khóa (IP sai lần thứ {ipFails}/{IpBanService.MaxFailures}).");
                if (_ipBanService.GetBanInfo(ip) is { } newBan)
                {
                    Response.StatusCode = 403;
                    model.ErrorMessage = BuildIpBanMessage(newBan);
                }
                else if (user.Status != 1 || user.LockoutEnd == DateTime.MaxValue)
                {
                    model.ErrorMessage = "Tài khoản của bạn đã bị khóa. Vui lòng liên hệ quản trị viên.";
                }
                else
                {
                    var remainingMinutes = Math.Max(1, (int)Math.Ceiling((user.LockoutEnd!.Value - DateTime.UtcNow).TotalMinutes));
                    model.ErrorMessage = $"Tài khoản tạm thời bị khóa do đăng nhập sai nhiều lần. Vui lòng thử lại sau {remainingMinutes} phút.";
                }
                return View(model);
            }

            bool isPasswordValid = false;
            bool needsRehash = false;

            if (!string.IsNullOrEmpty(user.PasswordHash))
            {
                try
                {
                    // 1. Thử xác thực với BCrypt
                    isPasswordValid = BCrypt.Net.BCrypt.Verify(model.Password, user.PasswordHash);
                }
                catch (BCrypt.Net.SaltParseException)
                {
                    // 2. Nếu chuỗi trong DB không phải BCrypt, kiểm tra trực tiếp dạng chưa hash
                    if (user.PasswordHash == model.Password)
                    {
                        isPasswordValid = true;
                        needsRehash = true; // Đánh dấu để băm lại
                    }
                }
            }

            if (!isPasswordValid)
            {
                user.FailedLoginCount += 1;
                if (user.FailedLoginCount >= 5)
                {
                    user.LockoutEnd = DateTime.UtcNow.AddMinutes(15);
                    _logger.LogWarning("Tài khoản bị tạm khóa 15 phút do đăng nhập sai {Count} lần: user={User}, ip={Ip}", user.FailedLoginCount, model.Email, ip);
                    _ipBanService.RecordLoginEvent("AccountLocked15m", model.Email, ip, ua, $"Khóa tài khoản 15 phút sau {user.FailedLoginCount} lần nhập sai mật khẩu.");
                }
                else
                {
                    _ipBanService.RecordLoginEvent("WrongPassword", model.Email, ip, ua, $"Sai mật khẩu lần {user.FailedLoginCount}/5.");
                }
                _context.Users.Update(user);
                await _context.SaveChangesAsync();

                var ipFails = RegisterIpFailure(ip, model.Email, ua);
                _logger.LogWarning("Đăng nhập sai mật khẩu: user={User}, ip={Ip}, userFailCount={UserFails}, ipFailCount={IpFails}", model.Email, ip, user.FailedLoginCount, ipFails);

                if (_ipBanService.GetBanInfo(ip) is { } newBan)
                {
                    Response.StatusCode = 403;
                    model.ErrorMessage = BuildIpBanMessage(newBan);
                }
                else
                {
                    model.ErrorMessage = user.LockoutEnd.HasValue && user.LockoutEnd.Value > DateTime.UtcNow
                        ? "Tài khoản đã bị tạm khóa 15 phút do đăng nhập sai quá 5 lần."
                        : "Email hoặc mật khẩu không chính xác";
                }
                return View(model);
            }

            _ipBanService.ResetFailures(ip);

            // 3. Reset bộ đếm sai & tự động băm lại nếu là mật khẩu cũ chưa hash
            if (needsRehash || user.FailedLoginCount > 0 || user.LockoutEnd != null)
            {
                user.FailedLoginCount = 0;
                user.LockoutEnd = null;
                if (needsRehash)
                {
                    user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(model.Password);
                }
                _context.Users.Update(user);
                await _context.SaveChangesAsync();
            }

            if (user.TwoFactorEnabled)
            {
                HttpContext.Session.SetInt32("Pending2FAUserId", user.Id);
                HttpContext.Session.SetString("Pending2FARememberMe", model.RememberMe ? "1" : "0");
                if (!string.IsNullOrEmpty(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
                {
                    HttpContext.Session.SetString("Pending2FAReturnUrl", model.ReturnUrl);
                }
                return RedirectToAction("VerifyTwoFactor");
            }

            return await CompleteLoginAsync(user, model.ReturnUrl, model.RememberMe);
        }

        [HttpGet]
        public IActionResult VerifyTwoFactor()
        {
            if (HttpContext.Session.GetInt32("Pending2FAUserId") == null)
            {
                return RedirectToAction("Login");
            }
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> VerifyTwoFactor(string code)
        {
            var pendingUserId = HttpContext.Session.GetInt32("Pending2FAUserId");
            if (pendingUserId == null)
            {
                return RedirectToAction("Login");
            }

            var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == pendingUserId.Value && u.DeletedAt == null && u.Status == 1);
            if (user == null)
            {
                HttpContext.Session.Remove("Pending2FAUserId");
                return RedirectToAction("Login");
            }

            if (!_totpService.VerifyCode(user.TwoFactorSecret, code))
            {
                var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                _ipBanService.RecordLoginEvent("Invalid2FA", user.Email, ip, Request.Headers.UserAgent.ToString(), "Nhập sai mã xác thực 2 yếu tố (2FA/TOTP).");
                ViewBag.Error = "Mã xác thực 6 số không chính xác hoặc đã hết hạn.";
                return View();
            }

            var returnUrl = HttpContext.Session.GetString("Pending2FAReturnUrl");
            var rememberMe = HttpContext.Session.GetString("Pending2FARememberMe") == "1";
            HttpContext.Session.Remove("Pending2FAUserId");
            HttpContext.Session.Remove("Pending2FAReturnUrl");
            HttpContext.Session.Remove("Pending2FARememberMe");

            return await CompleteLoginAsync(user, returnUrl, rememberMe);
        }

        private async Task<IActionResult> CompleteLoginAsync(User user, string? returnUrl, bool rememberMe = false)
        {
            // Xóa các khóa tạm trước đăng nhập và cấp nonce + auth token cookie mới (chống Session Fixation)
            HttpContext.Session.Remove("Pending2FAUserId");
            HttpContext.Session.Remove("Pending2FAReturnUrl");
            HttpContext.Session.Remove("Pending2FARememberMe");
            HttpContext.Session.Remove("ResetEmail");

            // Lưu thông tin người dùng vào Session
            HttpContext.Session.SetString("UserId", user.Id.ToString());
            HttpContext.Session.SetString("UserEmail", user.Email ?? "");
            HttpContext.Session.SetString("UserName", user.FullName ?? "");
            HttpContext.Session.SetString("UserRole", user.RoleId?.ToString() ?? "2");
            HttpContext.Session.SetString("SessionIp", HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            _authTokenService.IssueSessionAuthCookie(HttpContext, user.Id, rememberMe);

            // Load giỏ hàng từ database vào Session
            var cartItems = await _context.CartItems
                .Where(c => c.UserId == user.Id && c.Status == 1)
                .ToListAsync();

            if (cartItems.Count > 0)
            {
                var cart = new Dictionary<int, int>();
                foreach (var item in cartItems)
                {
                    cart[item.ProductId ?? 0] = item.Quantity ?? 0;
                }
                HttpContext.Session.SetString("Cart", JsonSerializer.Serialize(cart));
            }

            // Bắt buộc tài khoản đặc quyền (Admin/Staff) bật 2FA và đổi mật khẩu định kỳ 90 ngày
            if (RbacAuthorizationService.IsPrivilegedRole(user.RoleId))
            {
                if (!user.TwoFactorEnabled)
                {
                    TempData["SecurityWarning"] = "Tài khoản quản trị bắt buộc phải kích hoạt xác thực 2 yếu tố (2FA) trước khi vào khu vực Admin.";
                    return RedirectToAction("EnableTwoFactor", "Account");
                }

                if (!user.LastPasswordChangedAt.HasValue || user.LastPasswordChangedAt.Value.AddDays(FruitShop.Filters.AdminSecurityFilter.PasswordExpiryDays) <= DateTime.UtcNow)
                {
                    TempData["SecurityWarning"] = $"Mật khẩu quản trị đã quá {FruitShop.Filters.AdminSecurityFilter.PasswordExpiryDays} ngày chưa đổi. Vui lòng cập nhật mật khẩu mới.";
                    return RedirectToAction("ChangePassword", "Account");
                }

                return RedirectToAction("Index", "AdminHome");
            }

            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
            {
                return Redirect(returnUrl);
            }

            return RedirectToAction("Index", "Products");
        }

        [HttpGet]
        public IActionResult Register()
        {
            return View(new RegisterViewModel());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Register(RegisterViewModel model)
        {
            if (model == null)
            {
                return View(new RegisterViewModel { ErrorMessage = "Dữ liệu không hợp lệ. Vui lòng thử lại." });
            }

            if (XssProtectionMiddleware.TryGetXssWarning(HttpContext, out var xssWarning))
            {
                model.ErrorMessage = xssWarning;
                return View(model);
            }

            if (!model.AcceptPolicy)
            {
                model.ErrorMessage = "Vui lòng đọc và đồng ý với chính sách bảo mật của website để đăng ký.";
                return View(model);
            }

            if (!ModelState.IsValid)
            {
                var errors = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage);
                model.ErrorMessage = "Vui lòng kiểm tra lại thông tin: " + string.Join(", ", errors);
                return View(model);
            }

            var regIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var (regCaptchaOk, regCaptchaError) = await _turnstileService.VerifyAsync(
                Request.Form["cf-turnstile-response"].ToString(), regIp);
            if (!regCaptchaOk)
            {
                model.ErrorMessage = regCaptchaError;
                return View(model);
            }

            if (!_passwordPolicy.ValidateStrength(model.Password, out var passwordError))
            {
                ModelState.AddModelError(nameof(model.Password), passwordError);
                model.ErrorMessage = passwordError;
                return View(model);
            }

            try
            {
                var existingUser = await _context.Users
                    .FirstOrDefaultAsync(u => u.Email == model.Email);

                if (existingUser != null)
                {
                    model.ErrorMessage = "Email này đã được sử dụng";
                    return View(model);
                }

                var hashedPassword = BCrypt.Net.BCrypt.HashPassword(model.Password);
                var newUser = new User
                {
                    FullName = model.FullName,
                    Email = model.Email,
                    Phone = _sensitiveData.Protect(model.Phone),
                    PasswordHash = hashedPassword,
                    RoleId = 2, // User role
                    Status = 1,
                    CreatedAt = DateTime.Now,
                    LastPasswordChangedAt = DateTime.UtcNow
                };

                _context.Users.Add(newUser);
                await _context.SaveChangesAsync();

                await _passwordPolicy.RecordPasswordAsync(newUser.Id, hashedPassword);
                await _context.SaveChangesAsync();

                TempData["SuccessMessage"] = "Đăng ký tài khoản thành công! Vui lòng đăng nhập.";
                return RedirectToAction("Login");
            }
            catch (Exception ex)
            {
                string error = ex.Message;
                if (ex.InnerException != null) error += " - " + ex.InnerException.Message;
                model.ErrorMessage = "Lỗi hệ thống: " + error;
                return View(model);
            }
        }

        public IActionResult ForgotPassword()
        {
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ForgotPassword(string Email)
        {
            ViewBag.Email = Email;
            
            if (string.IsNullOrEmpty(Email))
            {
                ViewBag.Error = "Vui lòng nhập Email";
                return View();
            }

            var forgotIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var (forgotCaptchaOk, forgotCaptchaError) = await _turnstileService.VerifyAsync(
                Request.Form["cf-turnstile-response"].ToString(), forgotIp);
            if (!forgotCaptchaOk)
            {
                ViewBag.Error = forgotCaptchaError;
                return View();
            }

            var user = await _context.Users.FirstOrDefaultAsync(u => u.Email == Email);
            if (user == null)
            {
                ViewBag.Error = "Email không tồn tại trong hệ thống";
                return View();
            }

            // Sinh mã OTP 6 số an toàn bằng bộ sinh số ngẫu nhiên mật mã học
            string otp = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
            
            user.ResetToken = otp;
            user.ResetTokenExpiry = DateTime.Now.AddMinutes(5);
            
            await _context.SaveChangesAsync();

            // Lưu Email vào Session để dùng cho bước xác thực tiếp theo
            HttpContext.Session.SetString("ResetEmail", Email);

            try
            {
                var smtpHost = _configuration["EmailSettings:SmtpHost"];
                var smtpPort = int.TryParse(_configuration["EmailSettings:SmtpPort"], out var port) ? port : 587;
                var smtpUser = _configuration["EmailSettings:Username"];
                var smtpPassword = _configuration["EmailSettings:Password"];
                var smtpFrom = string.IsNullOrWhiteSpace(_configuration["EmailSettings:FromEmail"])
                    ? smtpUser
                    : _configuration["EmailSettings:FromEmail"];
                var smtpFromName = _configuration["EmailSettings:FromName"] ?? "Fruit Shop";

                if (string.IsNullOrEmpty(smtpHost) || string.IsNullOrEmpty(smtpUser) || string.IsNullOrEmpty(smtpPassword) || string.IsNullOrEmpty(smtpFrom))
                {
                    ViewBag.Error = "Thiếu cấu hình email SMTP. Hãy cấu hình EmailSettings trong appsettings.json.";
                    return View();
                }

                using var message = new MailMessage();
                message.From = new MailAddress(smtpFrom, smtpFromName);
                message.To.Add(Email);
                message.Subject = "Mã OTP khôi phục mật khẩu";
                message.Body = $"Xin chào,\n\nMã OTP của bạn là: {otp}\nMã này có hiệu lực trong 5 phút.\n\nNếu bạn không yêu cầu đặt lại mật khẩu, hãy bỏ qua email này.";

                using var client = new SmtpClient(smtpHost, smtpPort)
                {
                    Credentials = new System.Net.NetworkCredential(smtpUser, smtpPassword),
                    EnableSsl = bool.TryParse(_configuration["EmailSettings:EnableSsl"], out var enableSsl) && enableSsl,
                };

                await client.SendMailAsync(message);
                TempData["SuccessMessage"] = "Đã gửi mã OTP đến email của bạn.";
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Send OTP email failed: {ex.Message}");
                ViewBag.Error = "Không gửi được email OTP. Kiểm tra lại cấu hình SMTP Gmail hoặc app password.";
                return View();
            }

            return RedirectToAction("VerifyOTP");
        }

        public IActionResult VerifyOTP()
        {
            if (string.IsNullOrEmpty(HttpContext.Session.GetString("ResetEmail")))
            {
                return RedirectToAction("ForgotPassword");
            }
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> VerifyOTP(string OTP)
        {
            var email = HttpContext.Session.GetString("ResetEmail");
            if (string.IsNullOrEmpty(email))
            {
                return RedirectToAction("ForgotPassword");
            }

            var user = await _context.Users.FirstOrDefaultAsync(u => u.Email == email);
            if (user != null && user.ResetToken == OTP && user.ResetTokenExpiry > DateTime.Now)
            {
                // OTP hợp lệ
                return RedirectToAction("ResetPassword");
            }

            // OTP không hợp lệ hoặc hết hạn
            ViewBag.Error = "Mã OTP không chính xác hoặc đã hết hạn";
            return View();
        }

        public IActionResult ResetPassword()
        {
            if (string.IsNullOrEmpty(HttpContext.Session.GetString("ResetEmail")))
            {
                return RedirectToAction("ForgotPassword");
            }
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResetPassword(string NewPassword, string ConfirmPassword)
        {
            var email = HttpContext.Session.GetString("ResetEmail");
            if (string.IsNullOrEmpty(email))
            {
                return RedirectToAction("ForgotPassword");
            }

            if (NewPassword != ConfirmPassword)
            {
                ViewBag.Error = "Mật khẩu xác nhận không khớp";
                return View();
            }

            var user = await _context.Users.FirstOrDefaultAsync(u => u.Email == email);
            if (user == null)
            {
                ViewBag.Error = "Có lỗi xảy ra, vui lòng thử lại.";
                return View();
            }

            if (!_passwordPolicy.ValidateStrength(NewPassword, out var passwordError, isAdmin: user.RoleId == 1))
            {
                ViewBag.Error = passwordError;
                return View();
            }

            if (await _passwordPolicy.WasUsedBeforeAsync(user.Id, NewPassword, user.PasswordHash))
            {
                ViewBag.Error = $"Không được sử dụng lại {PasswordPolicyService.HistoryLimit} mật khẩu gần nhất.";
                return View();
            }

            var newHash = BCrypt.Net.BCrypt.HashPassword(NewPassword);
            user.PasswordHash = newHash;
            user.LastPasswordChangedAt = DateTime.UtcNow;

            // Xóa mã OTP sau khi dùng xong
            user.ResetToken = null;
            user.ResetTokenExpiry = null;

            await _passwordPolicy.RecordPasswordAsync(user.Id, newHash);
            await _context.SaveChangesAsync();

            // Xóa email khỏi session
            HttpContext.Session.Remove("ResetEmail");

            TempData["SuccessMessage"] = "Mật khẩu của bạn đã được cập nhật thành công.";
            return RedirectToAction("Login");
        }

        public IActionResult Logout()
        {
            _authTokenService.ClearAuthCookies(HttpContext);
            return RedirectToAction("Index", "Products");
        }

        public IActionResult Privacy()
        {
            return View();
        }

        public IActionResult SecurityPolicy()
        {
            return View();
        }

        public IActionResult ReturnPolicy()
        {
            return View();
        }

        public IActionResult ShippingPolicy()
        {
            return View();
        }

        public IActionResult ShoppingGuide()
        {
            return View();
        }

        public IActionResult About()
        {
            return View();
        }

        [HttpGet]
        public async Task<IActionResult> ReportIncident()
        {
            var userEmail = HttpContext.Session.GetString("UserEmail")
                ?? HttpContext.Session.GetString("LastIncidentEmail")
                ?? "";
            var model = new SecurityIncident
            {
                ReportedBy = userEmail
            };
            ViewBag.MyIncidents = await LoadMyIncidentsAsync(userEmail);
            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ReportIncident(SecurityIncident model)
        {
            var allowedSeverities = new[] { "Thấp", "Trung bình", "Cao" };
            if (!allowedSeverities.Contains(model.Severity))
            {
                model.Severity = "Thấp";
            }

            var descSanitize = XssSanitizerService.SanitizeRichText(model.Description);
            model.Description = descSanitize.SanitizedValue;

            string? xssWarning = null;
            if (descSanitize.WasMalicious)
            {
                xssWarning = XssSanitizerService.BuildWarningMessage(descSanitize.DetectedThreats);
            }
            else if (XssProtectionMiddleware.TryGetXssWarning(HttpContext, out var middlewareWarning))
            {
                xssWarning = middlewareWarning;
            }

            if (string.IsNullOrWhiteSpace(model.Description))
            {
                ModelState.AddModelError(nameof(model.Description), "Nội dung mô tả không hợp lệ hoặc đã bị lọc do chứa mã độc.");
            }

            if (!ModelState.IsValid)
            {
                if (!string.IsNullOrEmpty(xssWarning))
                {
                    TempData["XssWarning"] = xssWarning;
                }
                ViewBag.MyIncidents = await LoadMyIncidentsAsync(model.ReportedBy);
                return View(model);
            }

            model.Status = "Mới";
            model.CreatedAt = DateTime.UtcNow;
            model.ResolvedAt = null;
            model.AssignedTo = null;
            model.ResolutionNote = null;

            _context.SecurityIncidents.Add(model);
            await _context.SaveChangesAsync();

            HttpContext.Session.SetString("LastIncidentEmail", model.ReportedBy.Trim());
            _logger.LogWarning("Nhận báo cáo sự cố bảo mật mới: id={Id}, severity={Severity}, by={By}, title={Title}",
                model.Id, model.Severity, model.ReportedBy, model.Title);

            if (!string.IsNullOrEmpty(xssWarning))
            {
                TempData["XssWarning"] = xssWarning;
            }
            TempData["SuccessMessage"] = "Đã gửi báo cáo sự cố bảo mật thành công. Đầu mối ATTT sẽ tiếp nhận và phản hồi hướng dẫn xử lý ngay bên dưới.";
            return RedirectToAction("ReportIncident");
        }

        private async Task<List<SecurityIncident>> LoadMyIncidentsAsync(string? email)
        {
            if (string.IsNullOrWhiteSpace(email))
            {
                return new List<SecurityIncident>();
            }

            var trimmed = email.Trim();
            return await _context.SecurityIncidents
                .AsNoTracking()
                .Where(i => i.ReportedBy == trimmed)
                .OrderByDescending(i => i.CreatedAt)
                .ToListAsync();
        }

        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Error()
        {
            return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
        }

        private static string BuildIpBanMessage(IpBanRecord ban)
        {
            if (ban.IsPermanent)
            {
                return $"Địa chỉ IP của bạn ({ban.Ip}) đã bị quản trị viên khóa VĨNH VIỄN ({ban.Reason}). Vui lòng liên hệ quản trị viên để được mở khóa.";
            }

            var remaining = (ban.ExpiresAtUtc ?? DateTime.UtcNow) - DateTime.UtcNow;
            var remainingMinutes = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
            var unlockLocalTime = (ban.ExpiresAtUtc ?? DateTime.UtcNow).ToLocalTime().ToString("HH:mm");
            return $"Địa chỉ IP của bạn ({ban.Ip}) đang bị tạm khóa đến {unlockLocalTime} (còn khoảng {remainingMinutes} phút) do đăng nhập sai nhiều lần. Vui lòng thử lại sau.";
        }

        private int RegisterIpFailure(string ip, string? email = null, string? userAgent = null)
        {
            var ipFails = _ipBanService.RegisterFailure(ip, IpBanService.FailureWindow);
            if (ipFails >= IpBanService.MaxFailures)
            {
                _ipBanService.Ban(ip, IpBanService.BanDuration, $"Đăng nhập sai {ipFails} lần liên tiếp", "Hệ thống (Auto-Ban)");
                _ipBanService.RecordLoginEvent("IpAutoBanned60m", email, ip, userAgent, $"Tự động chặn IP {ip} trong {(int)IpBanService.BanDuration.TotalMinutes} phút do sai liên tiếp {ipFails} lần.");
                _logger.LogWarning("Đã chặn IP {Ip} trong {Minutes} phút do đăng nhập sai liên tiếp.", ip, IpBanService.BanDuration.TotalMinutes);
            }
            return ipFails;
        }
    }
}
