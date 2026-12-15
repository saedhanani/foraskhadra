using System.Net;
using Xunit;

namespace Foras_Khadra.Tests.Integration
{
    /// <summary>صفحة حالة قناة واتساب: للإدارة فقط، وتعمل دون إعدادات Whapi (الناشر معطَّل).</summary>
    public class WhatsAppChannelPageTests : IClassFixture<SiteFactory>
    {
        private readonly SiteFactory _site;
        public WhatsAppChannelPageTests(SiteFactory site) => _site = site;

        [Fact]
        public async Task AdminSeesTheStatusPageAndOthersAreSentToLogin()
        {
            var anonymous = await _site.Client().GetAsync("/Admin/WhatsAppChannel");
            Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
            Assert.Contains("/Account/Login", anonymous.Headers.Location!.ToString());

            var client = _site.Client();
            var admin = await _site.CreateUserAsync($"wa-admin-{Guid.NewGuid():N}@test.local", "Admin");
            await SiteFactory.LoginAsync(client, admin.Email!, SiteFactory.Password);

            var page = await client.GetAsync("/Admin/WhatsAppChannel");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var html = await page.Content.ReadAsStringAsync();
            Assert.Contains("WhatsApp:Whapi:Token", html); // معطَّل: يشرح الإعداد المطلوب
            Assert.Contains("badge bg-secondary", html);
        }
    }
}
