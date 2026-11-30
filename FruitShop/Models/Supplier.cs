using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace FruitShop.Models;

public partial class Supplier
{
    public int Id { get; set; }

    [Required(ErrorMessage = "Tên nhà cung cấp không được để trống")]
    [StringLength(150, ErrorMessage = "Tên nhà cung cấp tối đa 150 ký tự")]
    public string Name { get; set; } = null!;

    [Phone(ErrorMessage = "Số điện thoại không đúng định dạng")]
    [StringLength(20, ErrorMessage = "Số điện thoại tối đa 20 ký tự")]
    [RegularExpression(@"^(\+84|0)[0-9]{8,10}$", ErrorMessage = "Số điện thoại phải bắt đầu bằng 0 hoặc +84 và gồm 9-11 chữ số")]
    public string? Phone { get; set; }

    [EmailAddress(ErrorMessage = "Email không đúng định dạng")]
    [StringLength(150, ErrorMessage = "Email tối đa 150 ký tự")]
    public string? Email { get; set; }

    [StringLength(255, ErrorMessage = "Địa chỉ tối đa 255 ký tự")]
    public string? Address { get; set; }

    public byte? Status { get; set; }

    public DateTime? CreatedAt { get; set; }

    public virtual ICollection<Product> Products { get; set; } = new List<Product>();
}
