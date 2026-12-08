using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);


// Cấu hình HSTS
builder.Services.AddHsts(options =>
{
    options.MaxAge = TimeSpan.FromDays(365);
    options.IncludeSubDomains = true;
    options.Preload = false;

    //Thêm cái này để chạy test hsts trên localhost
    options.ExcludedHosts.Clear();
});

// Add services to the container.
builder.Services.AddControllersWithViews()
    .AddJsonOptions(options =>
    {
        // Tránh lỗi vòng lặp khi trả về dữ liệu có quan hệ (như Category -> Parent -> Children)
        options.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
        options.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
        // Chấp nhận cả camelCase và PascalCase từ Client
        options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
    });

// Cấu hình Session cho Shop

builder.Services.AddSession(options =>
{
    options.IdleTimeout = TimeSpan.FromMinutes(30);

    // Bảo vệ cookie Session
    options.Cookie.Name = FruitShop.Services.AuthTokenService.SessionCookieName;
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Lax;
});


builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(); // Hỗ trợ tài liệu API UI

builder.Services.AddMemoryCache();
builder.Services.AddSingleton<FruitShop.Services.IpBanService>();
builder.Services.AddSingleton<FruitShop.Services.TotpService>();

var keysDirectory = new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, "..", "Keys"));
if (!keysDirectory.Exists) keysDirectory.Create();
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(keysDirectory)
    .SetApplicationName("FruitShop");
builder.Services.AddSingleton<FruitShop.Services.SensitiveDataService>();
builder.Services.AddSingleton<FruitShop.Services.XssSanitizerService>();
builder.Services.AddSingleton<FruitShop.Services.AuthTokenService>();
builder.Services.AddSingleton<FruitShop.Interfaces.ISearchService, FruitShop.Services.MeiliSearchService>();
builder.Services.AddScoped<FruitShop.Services.MeiliSearchSyncService>();
builder.Services.AddScoped<FruitShop.Services.PasswordPolicyService>();

// Cho fetch + multipart (FormData): nhận token từ header RequestVerificationToken (khớp với JS trên Products/Index).
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "RequestVerificationToken";
    options.Cookie.Name = FruitShop.Services.AuthTokenService.AntiforgeryCookieName;
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.Cookie.SameSite = SameSiteMode.Strict;
});

builder.Services.Configure<Microsoft.AspNetCore.Mvc.CookieTempDataProviderOptions>(options =>
{
    options.Cookie.Name = FruitShop.Services.AuthTokenService.TempDataCookieName;
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.Cookie.SameSite = SameSiteMode.Lax;
});

builder.Services.AddDbContext<FruitShop.Models.FruitShopContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("MyProductDb")));

var app = builder.Build();


// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
else
{
    app.UseExceptionHandler("/Home/Error");
}

// HSTS chỉ bật ngoài môi trường Development
//if (!app.Environment.IsDevelopment())
//{
 app.UseHsts();
//}

// Chuyển hướng HTTP sang HTTPS
app.UseHttpsRedirection();

// Thiết lập các HTTP Security Headers cho toàn bộ website (bao gồm hosting nguyenthixuanhoa.id.vn)
app.Use(async (ctx, next) =>
{
    var headers = ctx.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "SAMEORIGIN";
    headers["X-XSS-Protection"] = "1; mode=block";
    headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    headers["Permissions-Policy"] = "geolocation=(), microphone=(), camera=()";
    headers["Content-Security-Policy"] =
        "default-src 'self'; " +
        "script-src 'self' 'unsafe-inline' 'unsafe-eval' https://cdn.jsdelivr.net https://cdnjs.cloudflare.com https://static.cloudflareinsights.com; " +
        "style-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net https://cdnjs.cloudflare.com https://fonts.googleapis.com; " +
        "font-src 'self' data: https://cdn.jsdelivr.net https://cdnjs.cloudflare.com https://fonts.gstatic.com; " +
        "img-src 'self' data: blob: https://res.cloudinary.com https://qr.sepay.vn https://images.unsplash.com https://placehold.co https://ui-avatars.com https://via.placeholder.com; " +
        "frame-src 'self' https://www.google.com https://maps.google.com; " +
        "connect-src 'self' http://127.0.0.1:8000 https://nguyenthixuanhoa.id.vn https://cdn.jsdelivr.net https://cloudflareinsights.com; " +
        "object-src 'none'; " +
        "base-uri 'self'; " +
        "form-action 'self'; " +
        "frame-ancestors 'self';";
    await next();
});

app.UseCookiePolicy(new CookiePolicyOptions
{
    HttpOnly = Microsoft.AspNetCore.CookiePolicy.HttpOnlyPolicy.Always,
    Secure = CookieSecurePolicy.None,
    MinimumSameSitePolicy = SameSiteMode.Lax
});

app.UseStaticFiles();
app.UseRouting();

// Tầng middleware lọc dữ liệu độc hại (XSS) trên Query, Form và JSON trước khi vào Controller
app.UseMiddleware<FruitShop.Middleware.XssProtectionMiddleware>();

// Sử dụng Session trước Authorization
app.UseSession();

// Kiểm tra tính toàn vẹn của AuthToken cookie gắn với phiên đăng nhập
app.Use(async (ctx, next) =>
{
    var authTokenService = ctx.RequestServices.GetRequiredService<FruitShop.Services.AuthTokenService>();
    if (!authTokenService.ValidateSessionAuthCookie(ctx))
    {
        authTokenService.ClearAuthCookies(ctx);
    }
    await next();
});

app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

// AdminSeed: đọc từ User Secrets hoặc biến môi trường (không hard-code mật khẩu)
using (var scope = app.Services.CreateScope())
{
    var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
    var adminEmail = config["AdminSeed:Email"];
    var adminPassword = config["AdminSeed:Password"];

    if (!string.IsNullOrWhiteSpace(adminEmail) && !string.IsNullOrWhiteSpace(adminPassword))
    {
        var db = scope.ServiceProvider.GetRequiredService<FruitShop.Models.FruitShopContext>();
        var exists = db.Users.Any(u => u.Email == adminEmail && u.DeletedAt == null);
        if (!exists)
        {
            var passwordHash = BCrypt.Net.BCrypt.HashPassword(adminPassword);
            var adminUser = new FruitShop.Models.User
            {
                Email = adminEmail.Trim(),
                FullName = "Administrator",
                PasswordHash = passwordHash,
                RoleId = 1,
                Status = 1,
                IsVerified = 1,
                CreatedAt = DateTime.UtcNow,
                LastPasswordChangedAt = DateTime.UtcNow
            };
            db.Users.Add(adminUser);
            db.SaveChanges();

            db.PasswordHistories.Add(new FruitShop.Models.PasswordHistory
            {
                UserId = adminUser.Id,
                PasswordHash = passwordHash,
                CreatedAt = DateTime.UtcNow
            });
            db.SaveChanges();
        }
    }
}

app.Run();
