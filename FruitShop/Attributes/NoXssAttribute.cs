using System;
using System.ComponentModel.DataAnnotations;
using FruitShop.Services;

namespace FruitShop.Attributes
{
    /// <summary>
    /// Kiểm tra ràng buộc dữ liệu đầu vào: từ chối chuỗi chứa thẻ script, sự kiện JS hoặc mã độc XSS.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter)]
    public sealed class NoXssAttribute : ValidationAttribute
    {
        public NoXssAttribute()
            : base("Dữ liệu đầu vào chứa thẻ hoặc mã kịch bản không hợp lệ (nguy cơ XSS).")
        {
        }

        protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
        {
            if (value is not string strValue || string.IsNullOrWhiteSpace(strValue))
            {
                return ValidationResult.Success;
            }

            var threats = XssSanitizerService.DetectThreats(strValue);
            if (threats.Count > 0)
            {
                var fieldName = validationContext.DisplayName ?? validationContext.MemberName ?? "Dữ liệu";
                return new ValidationResult($"{fieldName}: {ErrorMessage} ({string.Join(", ", threats)})");
            }

            return ValidationResult.Success;
        }
    }
}
