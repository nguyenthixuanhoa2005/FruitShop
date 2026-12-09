using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace FruitShop.Services
{
    public static class Permissions
    {
        public const string DashboardView = "dashboard.view";
        public const string ProductsManage = "products.manage";
        public const string CategoriesManage = "categories.manage";
        public const string SuppliersManage = "suppliers.manage";
        public const string InventoryManage = "inventory.manage";
        public const string OrdersManage = "orders.manage";
        public const string CouponsManage = "coupons.manage";
        public const string ReviewsManage = "reviews.manage";
        public const string UsersManage = "users.manage";
        public const string StatisticsView = "statistics.view";
        public const string SecurityView = "security.view";
        public const string SecurityManage = "security.manage";
        public const string AuditView = "audit.view";
        public const string AccessReviewManage = "access_review.manage";
        public const string OrderOwn = "order.own";
        public const string ProfileOwn = "profile.own";
        public const string CatalogPublic = "catalog.public";
    }

    public sealed class PermissionDefinition
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string Module { get; set; } = "";
        public string Description { get; set; } = "";
        public bool IsSensitive { get; set; }
    }

    public sealed class RoleInfo
    {
        public byte Id { get; set; }
        public string Name { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public bool IsPrivileged { get; set; }
    }

    /// <summary>
    /// Dịch vụ phân quyền theo vai trò (RBAC) và nguyên tắc Least Privilege (Chương 10).
    /// Quản lý danh mục quyền, ánh xạ vai trò -> quyền trong SQL Server (có cache & fallback an toàn).
    /// </summary>
    public sealed class RbacAuthorizationService
    {
        private readonly string? _connectionString;
        private readonly IMemoryCache _cache;
        private bool _seeded;
        private readonly object _seedLock = new();

        public static readonly IReadOnlyList<PermissionDefinition> DefaultPermissions = new List<PermissionDefinition>
        {
            new() { Code = Permissions.DashboardView, Name = "Xem tổng quan Admin", Module = "Dashboard", Description = "Truy cập trang tổng quan quản trị", IsSensitive = false },
            new() { Code = Permissions.ProductsManage, Name = "Quản lý sản phẩm", Module = "Catalog", Description = "Thêm, sửa, xóa, nhập/xuất sản phẩm", IsSensitive = false },
            new() { Code = Permissions.CategoriesManage, Name = "Quản lý danh mục", Module = "Catalog", Description = "Quản lý cây danh mục sản phẩm", IsSensitive = false },
            new() { Code = Permissions.SuppliersManage, Name = "Quản lý nhà cung cấp", Module = "Inventory", Description = "Quản lý danh sách nhà cung cấp", IsSensitive = false },
            new() { Code = Permissions.InventoryManage, Name = "Quản lý kho hàng", Module = "Inventory", Description = "Nhập kho, xuất kho, in phiếu kho", IsSensitive = true },
            new() { Code = Permissions.OrdersManage, Name = "Quản lý đơn hàng", Module = "Orders", Description = "Xem, cập nhật trạng thái đơn hàng", IsSensitive = true },
            new() { Code = Permissions.CouponsManage, Name = "Quản lý mã giảm giá", Module = "Marketing", Description = "Tạo, sửa, khóa mã giảm giá", IsSensitive = false },
            new() { Code = Permissions.ReviewsManage, Name = "Quản lý đánh giá", Module = "Catalog", Description = "Kiểm duyệt, ẩn/hiện đánh giá", IsSensitive = false },
            new() { Code = Permissions.UsersManage, Name = "Quản lý người dùng & vai trò", Module = "Users", Description = "Xem, khóa/mở khóa và phân vai trò tài khoản", IsSensitive = true },
            new() { Code = Permissions.StatisticsView, Name = "Xem thống kê doanh thu", Module = "Statistics", Description = "Truy cập báo cáo doanh thu, lợi nhuận", IsSensitive = true },
            new() { Code = Permissions.SecurityView, Name = "Xem giám sát bảo mật", Module = "Security", Description = "Xem sự cố, LFI/RFI, LoginSecurity", IsSensitive = true },
            new() { Code = Permissions.SecurityManage, Name = "Thao tác cấu hình bảo mật", Module = "Security", Description = "Ban/Unban IP, xử lý sự cố, quét Add-on", IsSensitive = true },
            new() { Code = Permissions.AuditView, Name = "Xem nhật ký hoạt động (Audit Log)", Module = "Audit", Description = "Theo dõi log user/admin & phát hiện bất thường", IsSensitive = true },
            new() { Code = Permissions.AccessReviewManage, Name = "Đánh giá & thu hồi quyền định kỳ", Module = "Audit", Description = "Chạy Access Review, thu hồi quyền dư thừa", IsSensitive = true },
            new() { Code = Permissions.OrderOwn, Name = "Đặt hàng & xem đơn cá nhân", Module = "Customer", Description = "Tạo đơn, tải hóa đơn của chính mình", IsSensitive = false },
            new() { Code = Permissions.ProfileOwn, Name = "Quản lý hồ sơ cá nhân", Module = "Customer", Description = "Cập nhật thông tin, mật khẩu, 2FA cá nhân", IsSensitive = false },
            new() { Code = Permissions.CatalogPublic, Name = "Xem sản phẩm & giỏ hàng", Module = "Public", Description = "Quyền tối thiểu cho khách vãng lai", IsSensitive = false }
        };

        private static readonly Dictionary<byte, string[]> DefaultRolePermissionMap = new()
        {
            // 1: admin (SuperAdmin - toàn quyền)
            [1] = DefaultPermissions.Select(p => p.Code).ToArray(),
            // 2: user (Khách hàng - chỉ thao tác trên tài nguyên của chính mình)
            [2] = new[] { Permissions.CatalogPublic, Permissions.OrderOwn, Permissions.ProfileOwn },
            // 3: guest (Khách vãng lai - tối thiểu chỉ xem & giỏ hàng)
            [3] = new[] { Permissions.CatalogPublic },
            // 4: staff_orders (Nhân viên đơn hàng - Least Privilege)
            [4] = new[] { Permissions.DashboardView, Permissions.OrdersManage, Permissions.CouponsManage, Permissions.ReviewsManage },
            // 5: staff_inventory (Nhân viên kho & sản phẩm - Least Privilege)
            [5] = new[] { Permissions.DashboardView, Permissions.ProductsManage, Permissions.CategoriesManage, Permissions.SuppliersManage, Permissions.InventoryManage },
            // 6: security_auditor (Kiểm toán viên bảo mật - chỉ xem/kiểm toán, không sửa đơn/sản phẩm/mật khẩu)
            [6] = new[] { Permissions.DashboardView, Permissions.SecurityView, Permissions.AuditView, Permissions.AccessReviewManage, Permissions.StatisticsView }
        };

        public static readonly IReadOnlyList<RoleInfo> KnownRoles = new List<RoleInfo>
        {
            new() { Id = 1, Name = "admin", DisplayName = "Quản trị viên hệ thống (SuperAdmin)", IsPrivileged = true },
            new() { Id = 2, Name = "user", DisplayName = "Khách hàng (User)", IsPrivileged = false },
            new() { Id = 3, Name = "guest", DisplayName = "Khách vãng lai (Guest)", IsPrivileged = false },
            new() { Id = 4, Name = "staff_orders", DisplayName = "Nhân viên Đơn hàng (Least Privilege)", IsPrivileged = true },
            new() { Id = 5, Name = "staff_inventory", DisplayName = "Nhân viên Kho & Sản phẩm (Least Privilege)", IsPrivileged = true },
            new() { Id = 6, Name = "security_auditor", DisplayName = "Kiểm toán viên Bảo mật (Auditor)", IsPrivileged = true }
        };

        public RbacAuthorizationService(IConfiguration configuration, IMemoryCache cache)
        {
            _cache = cache;
            var rawConn = configuration.GetConnectionString("MyProductDb");
            if (!string.IsNullOrWhiteSpace(rawConn))
            {
                var csb = new SqlConnectionStringBuilder(rawConn) { ConnectTimeout = 2 };
                _connectionString = csb.ConnectionString;
            }
        }

        public static bool IsPrivilegedRole(byte? roleId)
            => roleId is 1 or 4 or 5 or 6;

        public static string GetRoleDisplayName(byte? roleId)
            => KnownRoles.FirstOrDefault(r => r.Id == roleId)?.DisplayName ?? $"Vai trò #{roleId?.ToString() ?? "N/A"}";

        public void EnsureSeeded()
        {
            if (_seeded || string.IsNullOrWhiteSpace(_connectionString)) return;

            lock (_seedLock)
            {
                if (_seeded) return;
                try
                {
                    using var conn = new SqlConnection(_connectionString);
                    conn.Open();

                    foreach (var p in DefaultPermissions)
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = @"
                            IF NOT EXISTS (SELECT 1 FROM dbo.permissions WHERE code = @code)
                            BEGIN
                                INSERT INTO dbo.permissions (code, name, module, description, is_sensitive)
                                VALUES (@code, @name, @module, @description, @sensitive);
                            END";
                        cmd.Parameters.AddWithValue("@code", p.Code);
                        cmd.Parameters.AddWithValue("@name", p.Name);
                        cmd.Parameters.AddWithValue("@module", p.Module);
                        cmd.Parameters.AddWithValue("@description", p.Description);
                        cmd.Parameters.AddWithValue("@sensitive", p.IsSensitive);
                        cmd.ExecuteNonQuery();
                    }

                    // Nếu role_permissions còn trống, seed mặc định theo nguyên tắc Least Privilege
                    using (var countCmd = conn.CreateCommand())
                    {
                        countCmd.CommandText = "SELECT COUNT(1) FROM dbo.role_permissions";
                        var count = Convert.ToInt32(countCmd.ExecuteScalar());
                        if (count == 0)
                        {
                            foreach (var kv in DefaultRolePermissionMap)
                            {
                                foreach (var permCode in kv.Value)
                                {
                                    using var mapCmd = conn.CreateCommand();
                                    mapCmd.CommandText = @"
                                        INSERT INTO dbo.role_permissions (role_id, permission_id, granted_by)
                                        SELECT @roleId, p.id, N'SystemSeed'
                                        FROM dbo.permissions p
                                        WHERE p.code = @code
                                          AND EXISTS (SELECT 1 FROM dbo.roles r WHERE r.id = @roleId)
                                          AND NOT EXISTS (
                                              SELECT 1 FROM dbo.role_permissions rp
                                              WHERE rp.role_id = @roleId AND rp.permission_id = p.id
                                          )";
                                    mapCmd.Parameters.AddWithValue("@roleId", kv.Key);
                                    mapCmd.Parameters.AddWithValue("@code", permCode);
                                    mapCmd.ExecuteNonQuery();
                                }
                            }
                        }
                    }

                    _seeded = true;
                }
                catch
                {
                    // Fallback dùng DefaultRolePermissionMap nếu DB chưa sẵn sàng
                }
            }
        }

        public HashSet<string> GetPermissionsForRole(byte? roleId)
        {
            if (!roleId.HasValue) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // SuperAdmin (RoleId = 1) luôn có toàn quyền để đảm bảo tính liên tục quản trị
            if (roleId.Value == 1)
            {
                return new HashSet<string>(DefaultPermissions.Select(p => p.Code), StringComparer.OrdinalIgnoreCase);
            }

            var cacheKey = $"rbac_perms_{roleId.Value}";
            if (_cache.TryGetValue(cacheKey, out HashSet<string>? cached) && cached != null)
            {
                return cached;
            }

            EnsureSeeded();

            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(_connectionString))
            {
                try
                {
                    using var conn = new SqlConnection(_connectionString);
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"
                        SELECT p.code
                        FROM dbo.role_permissions rp
                        INNER JOIN dbo.permissions p ON p.id = rp.permission_id
                        WHERE rp.role_id = @roleId";
                    cmd.Parameters.AddWithValue("@roleId", roleId.Value);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        result.Add(reader.GetString(0));
                    }
                }
                catch
                {
                    result.Clear();
                }
            }

            if (result.Count == 0 && DefaultRolePermissionMap.TryGetValue(roleId.Value, out var fallback))
            {
                foreach (var code in fallback) result.Add(code);
            }

            // Chỉ giữ các quyền hợp lệ với vai trò theo Least Privilege
            result.RemoveWhere(code => !IsPermissionAllowedForRole(roleId.Value, code));

            _cache.Set(cacheKey, result, TimeSpan.FromMinutes(2));
            return result;
        }

        public static bool IsPermissionAllowedForRole(byte roleId, string permissionCode)
        {
            if (roleId == 1) return true;
            if (roleId == 3)
            {
                return string.Equals(permissionCode, Permissions.CatalogPublic, StringComparison.OrdinalIgnoreCase);
            }
            if (roleId == 2)
            {
                return string.Equals(permissionCode, Permissions.CatalogPublic, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(permissionCode, Permissions.OrderOwn, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(permissionCode, Permissions.ProfileOwn, StringComparison.OrdinalIgnoreCase);
            }
            return IsPrivilegedRole(roleId);
        }

        public bool HasPermission(byte? roleId, string? permissionCode)
        {
            if (!roleId.HasValue) return false;
            if (roleId.Value == 1) return true;
            if (string.IsNullOrWhiteSpace(permissionCode)) return IsPrivilegedRole(roleId);
            return GetPermissionsForRole(roleId).Contains(permissionCode);
        }

        public async Task<List<PermissionDefinition>> GetAllPermissionsAsync()
        {
            EnsureSeeded();
            if (string.IsNullOrWhiteSpace(_connectionString))
                return DefaultPermissions.ToList();

            var list = new List<PermissionDefinition>();
            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT id, code, name, module, ISNULL(description, N''), is_sensitive FROM dbo.permissions ORDER BY module, code";
                using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    list.Add(new PermissionDefinition
                    {
                        Id = reader.GetInt32(0),
                        Code = reader.GetString(1),
                        Name = reader.GetString(2),
                        Module = reader.GetString(3),
                        Description = reader.GetString(4),
                        IsSensitive = reader.GetBoolean(5)
                    });
                }
            }
            catch
            {
                return DefaultPermissions.ToList();
            }

            return list.Count > 0 ? list : DefaultPermissions.ToList();
        }

        public async Task<Dictionary<byte, HashSet<string>>> GetRolePermissionMatrixAsync()
        {
            EnsureSeeded();
            var matrix = new Dictionary<byte, HashSet<string>>();
            foreach (var role in KnownRoles)
            {
                matrix[role.Id] = GetPermissionsForRole(role.Id);
            }
            return await Task.FromResult(matrix);
        }

        public async Task<(bool Success, string Message)> ToggleRolePermissionAsync(byte roleId, string permissionCode, bool grant, string actorEmail)
        {
            if (roleId == 1)
                return (false, "Không thể thu hồi quyền của SuperAdmin (RoleId = 1) để tránh khóa quản trị.");

            if (grant && !IsPermissionAllowedForRole(roleId, permissionCode))
                return (false, $"Không thể cấp quyền '{permissionCode}' cho vai trò '{GetRoleDisplayName(roleId)}' theo nguyên tắc Least Privilege.");

            if (string.IsNullOrWhiteSpace(_connectionString))
                return (false, "Không có kết nối CSDL.");

            EnsureSeeded();

            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();

                int permId = 0;
                using (var findCmd = conn.CreateCommand())
                {
                    findCmd.CommandText = "SELECT id FROM dbo.permissions WHERE code = @code";
                    findCmd.Parameters.AddWithValue("@code", permissionCode);
                    var scalar = await findCmd.ExecuteScalarAsync();
                    if (scalar == null || scalar == DBNull.Value)
                        return (false, $"Không tìm thấy quyền '{permissionCode}'.");
                    permId = Convert.ToInt32(scalar);
                }

                using var cmd = conn.CreateCommand();
                if (grant)
                {
                    cmd.CommandText = @"
                        IF NOT EXISTS (SELECT 1 FROM dbo.role_permissions WHERE role_id = @roleId AND permission_id = @permId)
                        INSERT INTO dbo.role_permissions (role_id, permission_id, granted_by)
                        VALUES (@roleId, @permId, @actor)";
                    cmd.Parameters.AddWithValue("@actor", actorEmail);
                }
                else
                {
                    cmd.CommandText = "DELETE FROM dbo.role_permissions WHERE role_id = @roleId AND permission_id = @permId";
                }
                cmd.Parameters.AddWithValue("@roleId", roleId);
                cmd.Parameters.AddWithValue("@permId", permId);
                await cmd.ExecuteNonQueryAsync();

                _cache.Remove($"rbac_perms_{roleId}");
                return (true, grant
                    ? $"Đã cấp quyền '{permissionCode}' cho vai trò #{roleId}."
                    : $"Đã thu hồi quyền '{permissionCode}' khỏi vai trò #{roleId}.");
            }
            catch (Exception ex)
            {
                return (false, $"Lỗi cập nhật phân quyền: {ex.Message}");
            }
        }
    }
}
