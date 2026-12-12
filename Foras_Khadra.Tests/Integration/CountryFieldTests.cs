using System.Net;
using System.Net.Http;
using Foras_Khadra.Data;
using Foras_Khadra.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Foras_Khadra.Tests.Integration
{
    /// <summary>الدولة والجنسية في إنشاء الحساب وإعداداته: النموذج يرسل رمز ISO، ويُخزَّن الاسم العربي، والقيم القديمة تُعرَّف.</summary>
    public class CountryFieldTests : IClassFixture<SiteFactory>
    {
        private readonly SiteFactory _site;
        public CountryFieldTests(SiteFactory site) => _site = site;

        private static string Email(string prefix) => $"{prefix}-{Guid.NewGuid():N}@test.local";

        private async Task<HttpResponseMessage> RegisterAsync(HttpClient client, string email, string country, string nationality)
        {
            var token = await SiteFactory.AntiforgeryAsync(client, "/Account/RegisterUser");
            return await client.PostAsync("/Account/RegisterUser", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["FirstName"] = "Sara", ["LastName"] = "Ahmad", ["Email"] = email,
                ["Password"] = SiteFactory.Password, ["ConfirmPassword"] = SiteFactory.Password,
                ["Country"] = country, ["Nationality"] = nationality, ["Interests"] = "training_opportunities",
                ["__RequestVerificationToken"] = token
            }));
        }

        private async Task<ApplicationUser?> FindAsync(string email)
        {
            using var scope = _site.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email == email);
        }

        /// <summary>
        /// قائمة الدول في إعدادات الحساب. صفحة التسجيل صارت بريدًا وكلمة مرور فقط (خطة النمو 0.8)، فلم تعد تعرض القائمة؛
        /// النموذج القديم بدولته وجنسيته ما زال مقبولًا (الاختباران التاليان).
        /// </summary>
        [Fact]
        public async Task CountryList_ListsPalestineAsPalestine_AndCountryCodesAsValues()
        {
            var email = Email("countrylist");
            await _site.CreateUserAsync(email, "User");
            var client = _site.Client();
            await SiteFactory.LoginAsync(client, email, SiteFactory.Password);
            var html = WebUtility.HtmlDecode(await (await client.GetAsync("/Account/ProfileSettings")).Content.ReadAsStringAsync());

            Assert.Contains("<option value=\"PS\">فلسطين</option>", html);
            Assert.Contains("<option value=\"DE\">ألمانيا</option>", html);
            Assert.DoesNotContain("السلطة الفلسطينية", html);
            Assert.DoesNotContain("Deutschland", html);
        }

        [Fact]
        public async Task SignUp_StoresTheArabicNameOfTheChosenCodes()
        {
            var email = Email("country");
            var res = await RegisterAsync(_site.Client(), email, "PS", "DE");

            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            var user = await FindAsync(email);
            Assert.NotNull(user);
            Assert.Equal("فلسطين", user!.Country);
            Assert.Equal("ألمانيا", user.Nationality);
        }

        [Fact]
        public async Task SignUp_WithAValueOutsideTheList_IsRefused()
        {
            var email = Email("badcountry");
            var res = await RegisterAsync(_site.Client(), email, "Deutschland", "IL");

            Assert.Equal(HttpStatusCode.OK, res.StatusCode); // الصفحة نفسها مع الخطأ
            Assert.Null(await FindAsync(email));
        }

        [Fact]
        public async Task ProfileSettings_RecognisesAnOldStoredName_AndSavesTheNewChoice()
        {
            var email = Email("profile");
            var created = await _site.CreateUserAsync(email, "User");
            using (var scope = _site.Services.CreateScope())
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var user = await users.FindByIdAsync(created.Id);
                user!.Country = "السلطة الفلسطينية";   // كما خزّنته القائمة القديمة
                user.Nationality = "Deutschland";
                await users.UpdateAsync(user);
            }

            var client = _site.Client();
            await SiteFactory.LoginAsync(client, email, SiteFactory.Password);
            var html = WebUtility.HtmlDecode(await (await client.GetAsync("/Account/ProfileSettings")).Content.ReadAsStringAsync());
            Assert.Contains("<option value=\"PS\" selected=\"selected\">فلسطين</option>", html);
            Assert.Contains("<option value=\"DE\" selected=\"selected\">ألمانيا</option>", html);

            var token = await SiteFactory.AntiforgeryAsync(client, "/Account/ProfileSettings");
            var res = await client.PostAsync("/Account/ProfileSettings", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["FirstName"] = "Test", ["LastName"] = "User", ["Email"] = email,
                ["Country"] = "JO", ["Nationality"] = "PS", ["Interests"] = "training_opportunities",
                ["__RequestVerificationToken"] = token
            }));
            Assert.True(res.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.OK);

            var saved = await FindAsync(email);
            Assert.Equal("الأردن", saved!.Country);
            Assert.Equal("فلسطين", saved.Nationality);
        }
    }
}
