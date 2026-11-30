using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace FruitShop.Models;

public partial class Coupon
{
    public int Id { get; set; }

    [Required(ErrorMessage = "Mã giảm giá không được để trống")]
    [StringLength(50, ErrorMessage = "Mã giảm giá tối đa 50 ký tự")]
    [RegularExpression(@"^[A-Za-z0-9_-]+$", ErrorMessage = "Mã giảm giá chỉ được chứa chữ cái, số, dấu gạch ngang và gạch dưới")]
    public string? Code { get; set; }

    [StringLength(30, ErrorMessage = "Loại giảm giá tối đa 30 ký tự")]
    public string? DiscountType { get; set; }

    [Range(0, 100000000, ErrorMessage = "Giá trị giảm phải lớn hơn hoặc bằng 0")]
    public decimal? DiscountValue { get; set; }

    [Range(0, 1000000000, ErrorMessage = "Giá trị đơn tối thiểu phải lớn hơn hoặc bằng 0")]
    public decimal? MinOrderValue { get; set; }

    [Range(0, 1000000000, ErrorMessage = "Giảm tối đa phải lớn hơn hoặc bằng 0")]
    public decimal? MaxDiscount { get; set; }

    [Range(1, 1000000, ErrorMessage = "Giới hạn lượt dùng phải từ 1 trở lên")]
    public int? UsageLimit { get; set; }

    public int? UsedCount { get; set; }

    public DateTime? StartDate { get; set; }

    public DateTime? EndDate { get; set; }

    public byte? Status { get; set; }

    public DateTime? CreatedAt { get; set; }

    public virtual ICollection<CouponUsage> CouponUsages { get; set; } = new List<CouponUsage>();

    public virtual ICollection<Order> Orders { get; set; } = new List<Order>();
}
