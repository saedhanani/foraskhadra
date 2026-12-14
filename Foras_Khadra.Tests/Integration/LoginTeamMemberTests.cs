using System.Net;
using System.Net.Http;
using Foras_Khadra.Helpers;
using Xunit;

namespace Foras_Khadra.Tests.Integration
{
    /// <summary>
    /// 2026-12-15: شكاوى الفريق «من الهاتف تعمل ومن اللابتوب يقول كلمة السر أو البريد غلط». الصور كانت صفحة دخول هذا الموقع
    /// والبريد لعضو في منصة الفريق (موقع آخر بالاسم نفسه). هنا: التلميح بعد الرفض، وصفحة «نسيت كلمة السر» للعضو،
    /// وكلمة المرور نفسها من لوحة مفاتيح أخرى (أرقام عربية، Caps Lock…).
    /// </summary>
    public class LoginTeamMemberTests : IClassFixture<SiteFactory>
    {
        private readonly SiteFactory _site;
        public LoginTeamMemberTests(SiteFactory site) => _site = site;

        private static string Email(string prefix) => $"{prefix}-{Guid.NewGuid():N}@test.local";

        [Fact]
        public async Task TeamMemberWithoutSiteAccountIsPointedToThePlatform()
        {
            var email = Email("volunteer");
            _site.TeamPlatform.Members.Add(email);
            var res = await SiteFactory.LoginAsync(_site.Client(), email, "whatever-1234");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var html = await res.Content.ReadAsStringAsync();
            Assert.Contains("class=\"auth-hint\"", html);
            Assert.Contains("https://team.foraskhadra.com/", html);
            Assert.Contains("/Account/RegisterUser", html);
        }

        [Fact]
        public async Task UnknownEmailThatIsNotATeamMemberGetsNoHint()
        {
            var res = await SiteFactory.LoginAsync(_site.Client(), Email("stranger"), "whatever-1234");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var html = await res.Content.ReadAsStringAsync();
            Assert.DoesNotContain("class=\"auth-hint\"", html);
            Assert.DoesNotContain("team.foraskhadra.com", html);
        }

        [Fact]
        public async Task PlatformDownMeansNoHintAndNoError()
        {
            var email = Email("volunteer");
            _site.TeamPlatform.Members.Add(email);
            _site.TeamPlatform.Unavailable = true;
            try
            {
                var res = await SiteFactory.LoginAsync(_site.Client(), email, "whatever-1234");
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                Assert.DoesNotContain("class=\"auth-hint\"", await res.Content.ReadAsStringAsync());
            }
            finally { _site.TeamPlatform.Unavailable = false; }
        }

        [Fact]
        public async Task SiteAccountOfATeamMemberWithWrongPasswordIsToldBothExist()
        {
            var email = Email("both");
            await _site.CreateUserAsync(email, "User");
            _site.TeamPlatform.Members.Add(email);
            var res = await SiteFactory.LoginAsync(_site.Client(), email, "not-the-site-pass-1");
            var html = await res.Content.ReadAsStringAsync();
            Assert.Contains("class=\"auth-hint\"", html);
            Assert.Contains("https://team.foraskhadra.com/", html);
            Assert.DoesNotContain("/Account/RegisterUser\"", html.Substring(html.IndexOf("class=\"auth-hint\"", StringComparison.Ordinal)).Split("</div>")[0]);
        }

        [Fact]
        public async Task ForgotPasswordForATeamMemberShowsThePlatformLink()
        {
            var email = Email("volunteer");
            _site.TeamPlatform.Members.Add(email);
            var client = _site.Client();
            var token = await SiteFactory.AntiforgeryAsync(client, "/Account/ForgotPassword");
            var res = await client.PostAsync("/Account/ForgotPassword", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Email"] = " " + email + " ", ["__RequestVerificationToken"] = token
            }));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var html = await res.Content.ReadAsStringAsync();
            Assert.Contains("https://team.foraskhadra.com/?lost=1", html);
        }

        [Fact]
        public async Task ForgotPasswordForAStrangerStaysNeutral()
        {
            var client = _site.Client();
            var token = await SiteFactory.AntiforgeryAsync(client, "/Account/ForgotPassword");
            var res = await client.PostAsync("/Account/ForgotPassword", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Email"] = Email("stranger"), ["__RequestVerificationToken"] = token
            }));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.DoesNotContain("team.foraskhadra.com", await res.Content.ReadAsStringAsync());
        }

        [Theory]
        [InlineData("Test#Pass123", "tEST#pASS123")]        // Caps Lock
        [InlineData("Test#Pass123", "Test#Pass١٢٣")]        // أرقام لوحة الهاتف العربية
        [InlineData("Test#Pass123", "test#Pass123")]        // حرف أول
        [InlineData("Test#Pass123", "Test#Pass123 ")]       // مسافة من لوحة الهاتف
        public async Task TheSamePasswordFromAnotherKeyboardSignsIn(string saved, string typed)
        {
            Assert.Equal(SiteFactory.Password, saved);
            var email = Email("kbd");
            await _site.CreateUserAsync(email, "User");
            var res = await SiteFactory.LoginAsync(_site.Client(), email, typed);
            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Contains("/User/Dashboard", res.Headers.Location!.ToString());
        }

        [Fact]
        public async Task ADifferentPasswordIsStillRefused()
        {
            var email = Email("kbd");
            await _site.CreateUserAsync(email, "User");
            var res = await SiteFactory.LoginAsync(_site.Client(), email, "Test#Pass124");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        [Fact]
        public void VariantsAreFewAndNeverTheOriginal()
        {
            var v = PasswordVariants.Of("Ab1شس");
            Assert.True(v.Count <= PasswordVariants.Max);
            Assert.DoesNotContain("Ab1شس", v);
            Assert.Contains("12345678", PasswordVariants.Of("١٢٣٤٥٦٧٨"));
            Assert.Contains("sara2024", PasswordVariants.Of("سشقش2024"));
            Assert.Contains("blue2024", PasswordVariants.Of("لاlue2024"));
            Assert.Empty(PasswordVariants.Of(""));
        }
    }
}
