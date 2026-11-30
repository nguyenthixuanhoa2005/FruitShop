using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace FruitShop.Models;

public partial class Category
{
    public int Id { get; set; }

    public int? ParentId { get; set; }

    [Required(ErrorMessage = "Tên danh mục không được để trống")]
    [StringLength(100, ErrorMessage = "Tên danh mục tối đa 100 ký tự")]
    public string? Name { get; set; }

    public byte? Status { get; set; }

    public virtual ICollection<Category> InverseParent { get; set; } = new List<Category>();

    public virtual Category? Parent { get; set; }

    public virtual ICollection<Product> Products { get; set; } = new List<Product>();
}
