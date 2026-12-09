using System.ComponentModel.DataAnnotations;
using FruitShop.Attributes;

namespace FruitShop.ViewModels
{
    public class RegisterViewModel
    {
        [Required(ErrorMessage = "Họ và tên không được để trống")]
        [StringLength(100, MinimumLength = 2, ErrorMessage = "Họ và tên phải từ 2 đến 100 ký tự")]
        [RegularExpression(@"^[a-zA-Z0-9\u00C0-\u024F\u1E00-\u1EFF\u0300-\u036F\s.'-]+$", ErrorMessage = "Họ và tên không được chứa ký tự đặc biệt hoặc mã HTML")]
        [NoXss]
        public string FullName { get; set; }

        [Required(ErrorMessage = "Email không được để trống")]
        [EmailAddress(ErrorMessage = "Email không đúng định dạng")]
        [StringLength(150, ErrorMessage = "Email tối đa 150 ký tự")]
        [NoXss]
        public string Email { get; set; }

        [Required(ErrorMessage = "Mật khẩu không được để trống")]
        [StringLength(100, MinimumLength = 12, ErrorMessage = "Mật khẩu phải từ 12 đến 100 ký tự")]
        public string Password { get; set; }

        [Required(ErrorMessage = "Xác nhận mật khẩu không được để trống")]
        [StringLength(100, ErrorMessage = "Mật khẩu xác nhận tối đa 100 ký tự")]
        [Compare("Password", ErrorMessage = "Mật khẩu xác nhận không khớp")]
        public string ConfirmPassword { get; set; }

        [Phone(ErrorMessage = "Số điện thoại không đúng định dạng")]
        [StringLength(20, ErrorMessage = "Số điện thoại tối đa 20 ký tự")]
        [RegularExpression(@"^(\+84|0)[0-9]{8,10}$", ErrorMessage = "Số điện thoại phải bắt đầu bằng 0 hoặc +84 và gồm 9-11 chữ số")]
        [NoXss]
        public string? Phone { get; set; }

        [Display(Name = "Đồng ý chính sách bảo mật")]
        public bool AcceptPolicy { get; set; }

        public string? ErrorMessage { get; set; }
    }
}
