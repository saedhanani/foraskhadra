using Foras_Khadra.Models;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Foras_Khadra.Resources.Views.Account;

namespace Foras_Khadra.ViewModels
{
    /// <summary>
    /// تسجيل الأفراد بخطوة واحدة (خطة النمو 0.8): المطلوب بريد وكلمة مرور فقط.
    /// الاسم والدولة والجنسية والاهتمامات اختيارية هنا (تُقبل إن أُرسلت) وتُجمع بعد الدخول من البوصلة والملف الشخصي.
    /// قواعد كلمة المرور من Identity (Program.cs): 8 أحرف ورقم — كما في تسجيل البوصلة.
    /// </summary>
    public class RegisterViewModel
    {
        [StringLength(100)]
        public string? FirstName { get; set; }

        [StringLength(100)]
        public string? LastName { get; set; }

        [Required(
            ErrorMessageResourceType = typeof(RegisterOrgResources),
            ErrorMessageResourceName = nameof(RegisterOrgResources.EmailRequired)
        )]
        [EmailAddress(
            ErrorMessageResourceType = typeof(RegisterOrgResources),
            ErrorMessageResourceName = nameof(RegisterOrgResources.EmailInvalid)
        )]
        [StringLength(256)]
        public string Email { get; set; } = string.Empty;

        public string? Country { get; set; }

        public string? Nationality { get; set; }

        [Required(
            ErrorMessageResourceType = typeof(RegisterOrgResources),
            ErrorMessageResourceName = nameof(RegisterOrgResources.PasswordRequired)
        )]
        [DataType(DataType.Password)]
        [StringLength(100, MinimumLength = 8,
            ErrorMessageResourceType = typeof(RegisterOrgResources),
            ErrorMessageResourceName = nameof(RegisterOrgResources.PasswordLength)
        )]
        public string Password { get; set; } = string.Empty;

        public List<string> Interests { get; set; } = new List<string>();
    }
}
