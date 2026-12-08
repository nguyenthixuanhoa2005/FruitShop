using System.ComponentModel.DataAnnotations;
using FruitShop.Attributes;

namespace FruitShop.ViewModels;

public class LoginViewModel
{
    [Required(ErrorMessage = "Tên đăng nhập không được để trống")]
    [StringLength(150, ErrorMessage = "Tên đăng nhập tối đa 150 ký tự")]
    [NoXss]
    [Display(Name = "Tên đăng nhập")]
    public string Email { get; set; }

    [Required(ErrorMessage = "Mật khẩu không được để trống")]
    [StringLength(100, ErrorMessage = "Mật khẩu tối đa 100 ký tự")]
    [DataType(DataType.Password)]
    [Display(Name = "Mật khẩu")]
    public string Password { get; set; }

    [Display(Name = "Nhớ tôi")]
    public bool RememberMe { get; set; }

    [Display(Name = "Đồng ý chính sách bảo mật")]
    public bool AcceptPolicy { get; set; }

    public string? ErrorMessage { get; set; }

    [NoXss]
    public string? ReturnUrl { get; set; }
}
