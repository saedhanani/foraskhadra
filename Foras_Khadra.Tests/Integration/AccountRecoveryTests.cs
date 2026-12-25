using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Foras_Khadra.Models;
using Xunit;

namespace Foras_Khadra.Tests.Integration
{
    /// <summary>الموقع مع مرسِل بريد يلتقط الرسائل (بدل الوهمي الذي يرميها) لاختبار الروابط داخل البريد.</summary>
    public class MailCaptureSiteFactory : SiteFactory
    {
        public CapturingEmailSender Mail { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IEmailSender>();
                services.AddSingleton<IEmailSender>(Mail);
            });
        }
    }

    public sealed class CapturingEmailSender : IEmailSender
    {
        private readonly ConcurrentQueue<(string To, string Subject, string Html)> _sent = new();

        public IReadOnlyCollection<(string To, string Subject, string Html)> All => _sent.ToArray();

        public Task SendEmailAsync(string email, string subject, string htmlMessage)
        {
            _sent.Enqueue((email, subject, htmlMessage));
            return Task.CompletedTask;
        }

        /// <summary>الطابور يرسل في الخلفية: ننتظر حتى 10 ثوانٍ رسالةً إلى هذا العنوان.</summary>
        public async Task<(string To, string Subject, string Html)> WaitForAsync(string to)
        {
            for (var i = 0; i < 100; i++)
            {
                var hit = _sent.FirstOrDefault(m => string.Equals(m.To, to, StringComparison.OrdinalIgnoreCase));
                if (hit.To != null) return hit;
                await Task.Delay(100);
            }
            throw new TimeoutException("no email to " + to);
        }
    }

    /// <summary>كالموقع الحي: رقم الموقع عند Google فقط، بلا مفتاح سري. الزر الرسمي يرسل الرمز إلى /Account/GoogleOneTap.</summary>
    public class GoogleNoSecretSiteFactory : GoogleSiteFactory
    {
        protected override string Secret => "";
    }

    /// <summary>الموقع ومفاتيح Google مضبوطة (قيم اختبار): يظهر الزر ويتحوّل الطلب إلى Google.</summary>
    public class GoogleSiteFactory : SiteFactory
    {
        protected virtual string Secret => "integration-test-secret";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Authentication:Google:ClientId", "integration-test.apps.googleusercontent.com");
            builder.UseSetting("Authentication:Google:ClientSecret", Secret);
            // مفاتيح توقيع الاختبار بدل مفاتيح Google: لا اتصال بالشبكة
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<Microsoft.IdentityModel.Protocols.IConfigurationManager<Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration>>();
                services.AddSingleton(Foras_Khadra.Tests.GoogleTestTokens.Manager());
            });
        }
    }

    public class AccountRecoveryTests : IClassFixture<MailCaptureSiteFactory>
    {
        private readonly MailCaptureSiteFactory _site;
        public AccountRecoveryTests(MailCaptureSiteFactory site) => _site = site;

        private static string Email(string prefix) => $"{prefix}-{Guid.NewGuid():N}@test.local";

        private static string HiddenValue(string html, string name)
        {
            var m = Regex.Match(html, $"name=\"{name}\"[^>]*value=\"([^\"]*)\"|value=\"([^\"]*)\"[^>]*name=\"{name}\"");
            Assert.True(m.Success, name + " not found");
            return WebUtility.HtmlDecode(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        }

        /// <summary>
        /// الشكوى الأصلية: «نسيت كلمة المرور» لا يصل رمزها. هنا الرحلة كاملة: الطلب ← البريد ← الرابط ← كلمة مرور جديدة ← الدخول بها.
        /// الرابط يحمل رمزًا base64url (لا + ولا / ولا =)، والاستعادة تؤكّد البريد غير المؤكَّد.
        /// </summary>
        [Fact]
        public async Task ForgotPasswordEmailsAWorkingResetLinkThatAlsoConfirmsTheEmail()
        {
            var email = Email("reset");
            var user = await _site.CreateUserAsync(email, "User", confirmed: false);
            var client = _site.Client();

            var formToken = await SiteFactory.AntiforgeryAsync(client, "/Account/ForgotPassword");
            var request = await client.PostAsync("/Account/ForgotPassword", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Email"] = email, ["__RequestVerificationToken"] = formToken
            }));
            Assert.Equal(HttpStatusCode.OK, request.StatusCode);

            var mail = await _site.Mail.WaitForAsync(email);
            var href = Regex.Match(mail.Html, "href='([^']*ResetPassword[^']*)'");
            Assert.True(href.Success, "reset link missing from the email");
            var link = new Uri(WebUtility.HtmlDecode(href.Groups[1].Value));
            var tokenInLink = Uri.UnescapeDataString(Regex.Match(link.Query, "token=([^&]+)").Groups[1].Value);
            Assert.DoesNotContain('+', tokenInLink);
            Assert.DoesNotContain('/', tokenInLink);

            var page = await client.GetAsync(link.PathAndQuery);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var html = await page.Content.ReadAsStringAsync();

            const string newPassword = "New#Pass2026";
            var reset = await client.PostAsync("/Account/ResetPassword", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Email"] = HiddenValue(html, "Email"),
                ["Token"] = HiddenValue(html, "Token"),
                ["Password"] = newPassword,
                ["ConfirmPassword"] = newPassword,
                ["__RequestVerificationToken"] = HiddenValue(html, "__RequestVerificationToken")
            }));
            Assert.Equal(HttpStatusCode.Redirect, reset.StatusCode);
            Assert.Contains("ResetPasswordConfirmation", reset.Headers.Location!.ToString());

            Assert.True(_site.InDb(db => db.Users.Single(u => u.Id == user.Id).EmailConfirmed));
            var login = await SiteFactory.LoginAsync(_site.Client(), email, newPassword);
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.DoesNotContain("/Account/Login", login.Headers.Location!.ToString());
        }

        [Fact]
        public async Task ResetWithATamperedTokenFailsWithAMessage()
        {
            var email = Email("reset-bad");
            await _site.CreateUserAsync(email, "User");
            var client = _site.Client();
            var formToken = await SiteFactory.AntiforgeryAsync(client, "/Account/ResetPassword?email=" + Uri.EscapeDataString(email) + "&token=abc");
            var reset = await client.PostAsync("/Account/ResetPassword", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Email"] = email, ["Token"] = "%%%", ["Password"] = "New#Pass2026", ["ConfirmPassword"] = "New#Pass2026",
                ["__RequestVerificationToken"] = formToken
            }));
            Assert.Equal(HttpStatusCode.OK, reset.StatusCode); // الصفحة نفسها برسالة، لا تحويل إلى «تم»
        }

        /// <summary>بلا رقم الموقع عند Google (نسخ التطوير): لا زر، وطلب الدخول بـ Google يعود إلى صفحة الدخول.</summary>
        [Fact]
        public async Task GoogleButtonIsHiddenAndExternalLoginIsRefusedWithoutKeys()
        {
            var client = _site.Client();
            var html = await (await client.GetAsync("/Account/Login")).Content.ReadAsStringAsync();
            Assert.DoesNotContain("gsi-btn", html);
            Assert.DoesNotContain("gsi-slot", html);

            var token = await SiteFactory.AntiforgeryAsync(client, "/Account/Login");
            var res = await client.PostAsync("/Account/ExternalLogin", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["provider"] = "Google", ["__RequestVerificationToken"] = token
            }));
            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Contains("/Account/Login", res.Headers.Location!.ToString());
        }
    }

    /// <summary>
    /// نموذج «تواصل معنا» كما ترسله الصفحة: الهاتف بصيغة E.164 مع ‎+‎ وبلا حقل CountryCode.
    /// كان هذا يُرفض دائمًا (CountryCode إلزامي، والهاتف يمنع ‎+‎) فلا تصل أي رسالة، والصفحة تعرض «تم الإرسال».
    /// </summary>
    public class ContactFormTests : IClassFixture<SiteFactory>
    {
        private readonly SiteFactory _site;
        public ContactFormTests(SiteFactory site) => _site = site;

        private async Task<string> PostAsync(IDictionary<string, string> fields)
        {
            var client = _site.Client();
            var token = await SiteFactory.AntiforgeryAsync(client, "/contact");
            fields["__RequestVerificationToken"] = token;
            var res = await client.PostAsync("/contact", new FormUrlEncodedContent(fields));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return await res.Content.ReadAsStringAsync();
        }

        [Theory]
        [InlineData("+962790000000")] // ما ترسله الصفحة فعلًا
        [InlineData("")]              // بلا هاتف: الحقل اختياري
        public async Task MessageFromThePageReachesTheMailService(string phone)
        {
            var before = _site.Contacts.Sent.Count;
            var body = await PostAsync(new Dictionary<string, string>
            {
                ["FirstName"] = "Sara", ["LastName"] = "Ahmad", ["Email"] = "sara@test.local",
                ["Phone"] = phone, ["MessageContent"] = "رسالة اختبار"
            });
            Assert.Contains("\"success\":true", body);
            Assert.Equal(before + 1, _site.Contacts.Sent.Count);
            var sent = _site.Contacts.Sent[^1];
            Assert.Equal("sara@test.local", sent.Email);
            if (phone.Length > 0) Assert.Equal("+962790000000", sent.Phone);
        }

        [Fact]
        public async Task MissingNameOrMessageIsRefusedAndNothingIsSent()
        {
            var before = _site.Contacts.Sent.Count;
            var body = await PostAsync(new Dictionary<string, string> { ["Email"] = "sara@test.local" });
            Assert.Contains("\"success\":false", body);
            Assert.Equal(before, _site.Contacts.Sent.Count);
        }

        [Fact]
        public async Task HoneypotSubmissionIsRefused()
        {
            var before = _site.Contacts.Sent.Count;
            var body = await PostAsync(new Dictionary<string, string>
            {
                ["FirstName"] = "Bot", ["LastName"] = "Bot", ["Email"] = "bot@test.local",
                ["MessageContent"] = "spam", ["Honeypot"] = "filled"
            });
            Assert.Contains("\"success\":false", body);
            Assert.Equal(before, _site.Contacts.Sent.Count);
        }
    }

    /// <summary>زر Google الرسمي بلا مفتاح سري (الموقع الحي).</summary>
    public class GoogleButtonWithoutSecretTests : IClassFixture<GoogleNoSecretSiteFactory>
    {
        private readonly GoogleNoSecretSiteFactory _site;
        public GoogleButtonWithoutSecretTests(GoogleNoSecretSiteFactory site) => _site = site;

        private static string NewEmail(string name) => $"{name}-{Guid.NewGuid():N}@example.test";

        private static async Task<string> PressAsync(HttpClient client, string email, string? returnUrl = null, bool verified = true)
        {
            var form = new MultipartFormDataContent
            {
                { new StringContent(GoogleTestTokens.Create(sub: "g-" + email, email: email, verified: verified)), "credential" },
                { new StringContent("true"), "button" }
            };
            if (returnUrl != null) form.Add(new StringContent(returnUrl), "returnUrl");
            var request = new HttpRequestMessage(HttpMethod.Post, "/Account/GoogleOneTap") { Content = form };
            request.Headers.Add("X-Requested-With", "fetch");
            var json = await (await client.SendAsync(request)).Content.ReadAsStringAsync();
            return System.Text.Json.JsonDocument.Parse(json).RootElement.TryGetProperty("redirect", out var to) ? to.GetString()! : json;
        }

        [Theory]
        [InlineData("/Account/Login")]
        [InlineData("/en/Account/Login")]
        [InlineData("/Account/RegisterUser")]
        public async Task OfficialButtonShows_AndTheRedirectFlowIsOff(string path)
        {
            var client = _site.Client();
            var response = await client.GetAsync(path);
            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains("id=\"gsi-slot\"", html);
            Assert.Contains("data-client=\"integration-test.apps.googleusercontent.com\"", html);
            Assert.DoesNotContain("class=\"gsi-btn\"", html);
            Assert.Contains("https://accounts.google.com/gsi/client", response.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/signin-google")).StatusCode);
        }

        [Fact]
        public async Task InsideInstagram_TheOfficialButtonIsHiddenToo()
        {
            var instagram = _site.Client();
            instagram.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) Mobile/15E148 Instagram 350.0.0.0");
            Assert.DoesNotContain("id=\"gsi-slot\"", await instagram.GetStringAsync("/Account/Login"));
        }

        [Fact]
        public async Task NewMember_GoesToTheCompass_AndNextTimeToTheirPage()
        {
            var email = NewEmail("sara");
            Assert.Equal("/compass/me", await PressAsync(_site.Client(), email), ignoreCase: true);
            Assert.True(_site.InDb(db => db.Users.Single(u => u.Email == email)).EmailConfirmed);

            var client = _site.Client();
            Assert.Equal("/User/Dashboard", await PressAsync(client, email), ignoreCase: true);
            // ضغطة ثانية من تبويب قديم وهو داخل: الوجهة نفسها لا صفحة خطأ
            Assert.Equal("/User/Dashboard", await PressAsync(client, email), ignoreCase: true);
        }

        [Fact]
        public async Task ReturnsToWhatTheyWereDoing_ButNeverToAnotherSite()
        {
            var email = NewEmail("omar");
            Assert.Equal("/o/12", await PressAsync(_site.Client(), email, "/o/12"));
            Assert.Equal("/o/12", await PressAsync(_site.Client(), email, "/o/12"));
            foreach (var bad in new[] { "https://evil.example/", "//evil.example", "javascript:alert(1)" })
                Assert.Equal("/User/Dashboard", await PressAsync(_site.Client(), email, bad), ignoreCase: true);
        }

        [Fact]
        public async Task AdminsGoToTheirDashboard_AndRefusalsToTheLoginPage()
        {
            var admin = await _site.CreateUserAsync(NewEmail("admin"), "Admin");
            Assert.Equal("/Admin/Dashboard", await PressAsync(_site.Client(), admin.Email!), ignoreCase: true);

            var org = await _site.CreateUserAsync(NewEmail("org"), "Organization");
            Assert.StartsWith("/Account/Login", await PressAsync(_site.Client(), org.Email!));
            var client = _site.Client();
            Assert.StartsWith("/Account/Login", await PressAsync(client, NewEmail("unverified"), verified: false));
            Assert.Contains("role=\"alert\"", await client.GetStringAsync("/Account/Login"));
        }
    }

    public class GoogleSignInTests : IClassFixture<GoogleSiteFactory>
    {
        private readonly GoogleSiteFactory _site;
        public GoogleSignInTests(GoogleSiteFactory site) => _site = site;

        [Theory]
        [InlineData("/Account/Login")]
        [InlineData("/en/Account/Login")]
        [InlineData("/Account/RegisterUser")]
        public async Task GoogleButtonShowsOnSignInPages(string path)
        {
            var html = await (await _site.Client().GetAsync(path)).Content.ReadAsStringAsync();
            Assert.Contains("gsi-btn", html);
            Assert.Contains("ExternalLogin", html);
        }

        [Fact]
        public async Task GoogleButtonOnCompassRegisterReturnsToMyCompass()
        {
            var client = _site.Client();
            var token = await SiteFactory.AntiforgeryAsync(client, "/compass");
            await client.PostAsync("/compass", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["A.Residence"] = "JO", ["A.Nationality"] = "JO", ["A.Goals"] = "Scholarships", ["A.Gender"] = "f", ["__RequestVerificationToken"] = token
            }));
            var html = await (await client.GetAsync("/compass/register")).Content.ReadAsStringAsync();
            Assert.Contains("gsi-btn", html);
            Assert.Matches("name=\"returnUrl\" value=\"/compass/me\"", html);
        }

        [Fact]
        public async Task ExternalLoginRedirectsToGoogleWithTheSignInCallback()
        {
            var client = _site.Client();
            var token = await SiteFactory.AntiforgeryAsync(client, "/Account/Login");
            var res = await client.PostAsync("/Account/ExternalLogin", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["provider"] = "Google", ["returnUrl"] = "/compass/me", ["__RequestVerificationToken"] = token
            }));
            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            var location = res.Headers.Location!.ToString();
            Assert.StartsWith("https://accounts.google.com/o/oauth2/v2/auth", location);
            Assert.Contains("client_id=integration-test.apps.googleusercontent.com", location);
            Assert.Contains(Uri.EscapeDataString("https://localhost/signin-google"), location);
        }

        // ===== بطاقة Google بضغطة واحدة =====
        private static string NewEmail(string name) => $"{name}-{Guid.NewGuid():N}@example.test";

        private static Task<HttpResponseMessage> TapAsync(HttpClient client, string credential, string? requestedWith = "fetch", string? site = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/Account/GoogleOneTap")
            {
                Content = new MultipartFormDataContent { { new StringContent(credential), "credential" } }
            };
            if (requestedWith != null) request.Headers.Add("X-Requested-With", requestedWith);
            if (site != null) request.Headers.Add("Sec-Fetch-Site", site);
            return client.SendAsync(request);
        }

        private async Task<bool> IsMemberAsync(HttpClient client) =>
            (await client.GetAsync("/compass/me")).Headers.Location?.ToString().Contains("/Account/Login") != true;

        private async Task<int> OpportunityAsync()
        {
            var admin = await _site.CreateUserAsync(NewEmail("admin"), "Admin");
            return await _site.SeedOpportunityAsync(admin.Id, OpportunityType.Scholarships);
        }

        [Fact]
        public async Task OneTap_CreatesAConfirmedMemberInOneStep_AndRecognisesThemNextTime()
        {
            var email = NewEmail("sara");
            var token = GoogleTestTokens.Create(sub: "g-" + email, email: email, first: "سارة", last: "أحمد");
            var client = _site.Client();
            Assert.False(await IsMemberAsync(client));

            var first = await TapAsync(client, token, site: "same-origin");
            Assert.Equal("{\"ok\":true}", await first.Content.ReadAsStringAsync());
            Assert.True(await IsMemberAsync(client));
            var user = _site.InDb(db => db.Users.Single(u => u.Email == email));
            Assert.True(user.EmailConfirmed);
            Assert.Null(user.PasswordHash);
            Assert.Equal("سارة أحمد", user.FullName);
            Assert.Contains("أهلًا سارة، حسابك جاهز.", System.Net.WebUtility.HtmlDecode(await client.GetStringAsync("/")));

            var phone = _site.Client();
            await TapAsync(phone, token);
            Assert.True(await IsMemberAsync(phone));
            Assert.Equal(1, _site.InDb(db => db.Users.Count(u => u.Email == email)));
        }

        [Fact]
        public async Task OneTap_RefusesOtherSitesAndFakeTokens()
        {
            var email = NewEmail("victim");
            var good = GoogleTestTokens.Create(sub: "g-" + email, email: email);
            var client = _site.Client();
            Assert.Equal(HttpStatusCode.BadRequest, (await TapAsync(client, good, requestedWith: null)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await TapAsync(client, good, site: "cross-site")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await TapAsync(client, GoogleTestTokens.Create(email: email, audience: "another-site"))).StatusCode);
            Assert.False(await IsMemberAsync(client));
            Assert.False(_site.InDb(db => db.Users.Any(u => u.Email == email)));
        }

        [Fact]
        public async Task OneTap_OnAnUnconfirmedAccount_TakesItBackFromWhoeverOpenedIt()
        {
            // شخص آخر سجّل ببريد ليس له ووضع كلمة مرور، ثم جاء صاحب البريد بحساب Google
            var user = await _site.CreateUserAsync(NewEmail("owner"), "User", confirmed: false);
            await TapAsync(_site.Client(), GoogleTestTokens.Create(sub: "g-" + user.Email, email: user.Email));
            var after = _site.InDb(db => db.Users.Single(u => u.Id == user.Id));
            Assert.True(after.EmailConfirmed);
            Assert.Null(after.PasswordHash);
            Assert.NotEqual(user.SecurityStamp, after.SecurityStamp);

            // أما الحساب المؤكَّد فتبقى كلمة مروره
            var confirmed = await _site.CreateUserAsync(NewEmail("member"), "User");
            await TapAsync(_site.Client(), GoogleTestTokens.Create(sub: "g-" + confirmed.Email, email: confirmed.Email));
            Assert.NotNull(_site.InDb(db => db.Users.Single(u => u.Id == confirmed.Id)).PasswordHash);
        }

        [Fact]
        public async Task OneTap_OrganizationsAndUnverifiedEmails_GoToTheLoginPageWithAReason()
        {
            var org = await _site.CreateUserAsync(NewEmail("org"), "Organization");
            foreach (var token in new[]
                     {
                         GoogleTestTokens.Create(sub: "g-" + org.Email, email: org.Email),
                         GoogleTestTokens.Create(sub: "g-unverified", email: NewEmail("unverified"), verified: false)
                     })
            {
                var client = _site.Client();
                Assert.Contains("\"redirect\":\"/Account/Login\"", await (await TapAsync(client, token)).Content.ReadAsStringAsync());
                Assert.False(await IsMemberAsync(client));
            }
        }

        [Fact]
        public async Task OneTapCard_ShowsToGuestsOnContentPagesOnly()
        {
            const string card = "google-one-tap.js";
            var page = $"/o/{await OpportunityAsync()}";
            var guest = _site.Client();
            var response = await guest.GetAsync(page);
            Assert.Contains(card, await response.Content.ReadAsStringAsync());
            var csp = response.Headers.GetValues("Content-Security-Policy").Single();
            Assert.Contains("script-src 'self' https://accounts.google.com/gsi/client", csp);
            Assert.Contains("frame-src 'self' https://accounts.google.com/gsi/", csp);
            Assert.DoesNotContain(card, await guest.GetStringAsync("/Account/Login"));
            Assert.DoesNotContain(card, await guest.GetStringAsync("/compass"));

            var member = await _site.CreateUserAsync(NewEmail("member"), "User");
            var signedIn = _site.Client();
            await SiteFactory.LoginAsync(signedIn, member.Email!, SiteFactory.Password);
            Assert.DoesNotContain(card, await signedIn.GetStringAsync(page));
        }

        [Fact]
        public async Task NewMemberOnTheCompass_CanSkipToOpportunities_GuestsSeeTheOldText()
        {
            var email = NewEmail("skip");
            var member = _site.Client();
            await TapAsync(member, GoogleTestTokens.Create(sub: "g-" + email, email: email));
            Assert.Contains("data-compass-skip", await member.GetStringAsync("/compass"));
            Assert.DoesNotContain("data-compass-skip", await _site.Client().GetStringAsync("/compass"));
        }

        [Fact]
        public async Task InsideInstagram_GoogleIsHidden_BecauseGoogleRefusesIt()
        {
            var instagram = _site.Client();
            instagram.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148 Instagram 350.0.0.0");
            var login = await instagram.GetStringAsync("/Account/Login");
            Assert.DoesNotContain("class=\"gsi-btn\"", login);
            Assert.Contains("name=\"Password\"", login);
            Assert.DoesNotContain("google-one-tap.js", await instagram.GetStringAsync($"/o/{await OpportunityAsync()}"));
        }

        [Fact]
        public async Task CallbackWithoutAGoogleSessionReturnsToLoginWithAMessage()
        {
            var client = _site.Client();
            var res = await client.GetAsync("/Account/ExternalLoginCallback?remoteError=1");
            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            var login = await client.GetAsync(res.Headers.Location!.ToString());
            Assert.Contains("gsi-error", await login.Content.ReadAsStringAsync());
        }
    }
}
