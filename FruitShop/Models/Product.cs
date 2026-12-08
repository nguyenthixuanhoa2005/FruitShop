using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using FruitShop.Attributes;

namespace FruitShop.Models;

public partial class Product
{
    public int Id { get; set; }

    public int? CategoryId { get; set; }

    public int? SupplierId { get; set; }

    [StringLength(50, ErrorMessage = "Mã SKU tối đa 50 ký tự")]
    [RegularExpression(@"^[A-Za-z0-9_-]+$", ErrorMessage = "Mã SKU chỉ được chứa chữ cái, số, dấu gạch ngang và gạch dưới")]
    [NoXss]
    public string? Sku { get; set; }

    [Required(ErrorMessage = "Tên sản phẩm không được để trống")]
    [StringLength(200, ErrorMessage = "Tên sản phẩm tối đa 200 ký tự")]
    [NoXss]
    public string? Name { get; set; }

    [Range(0, 1000000000, ErrorMessage = "Giá sản phẩm phải từ 0 đến 1.000.000.000")]
    public decimal? Price { get; set; }

    [Range(0, 1000000, ErrorMessage = "Số lượng tồn kho phải từ 0 đến 1.000.000")]
    public int? StockQuantity { get; set; }

    [StringLength(100, ErrorMessage = "Xuất xứ tối đa 100 ký tự")]
    [NoXss]
    public string? Origin { get; set; }

    [StringLength(50, ErrorMessage = "Đơn vị tính tối đa 50 ký tự")]
    [NoXss]
    public string? Unit { get; set; }

    [Range(0, 100, ErrorMessage = "Phần trăm giảm giá phải từ 0 đến 100")]
    public decimal? DiscountPercent { get; set; }

    public byte? IsFeatured { get; set; }

    [StringLength(2000, ErrorMessage = "Mô tả tối đa 2000 ký tự")]
    public string? Description { get; set; }

    public byte? Status { get; set; }

    public DateTime? CreatedAt { get; set; }

    public decimal? FinalPrice { get; set; }

    public virtual ICollection<CartItem> CartItems { get; set; } = new List<CartItem>();

    public virtual Category? Category { get; set; }

    public virtual ICollection<InventoryLog> InventoryLogs { get; set; } = new List<InventoryLog>();

    public virtual ICollection<OrderItem> OrderItems { get; set; } = new List<OrderItem>();

    public virtual ICollection<ProductImage> ProductImages { get; set; } = new List<ProductImage>();

    public virtual ICollection<Review> Reviews { get; set; } = new List<Review>();

    public virtual Supplier? Supplier { get; set; }
}
