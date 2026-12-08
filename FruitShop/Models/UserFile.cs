using System;

namespace FruitShop.Models
{
    /// <summary>
    /// Metadata tệp đặc thù của người dùng/quản trị viên (hóa đơn, hồ sơ, chứng từ) lưu ngoài wwwroot và đồng bộ Cloud riêng tư.
    /// </summary>
    public class UserFile
    {
        public Guid Id { get; set; }

        public int OwnerId { get; set; }

        public int? OrderId { get; set; }

        public string Category { get; set; } = "Document";

        public string OriginalName { get; set; } = string.Empty;

        public string StoredName { get; set; } = string.Empty;

        public string ContentType { get; set; } = "application/octet-stream";

        public long FileSize { get; set; }

        public string? CloudPublicId { get; set; }

        public string? CloudResourceType { get; set; }

        public bool IsCloudSynced { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public virtual User? Owner { get; set; }

        public virtual Order? Order { get; set; }
    }
}
