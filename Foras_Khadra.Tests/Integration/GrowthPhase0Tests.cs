using System.Net;
using System.Net.Http;
using Foras_Khadra.Data;
using Foras_Khadra.Helpers;
using Foras_Khadra.Models;
using Foras_Khadra.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Foras_Khadra.Tests.Integration
{
    /// <summary>
    /// خطة النمو، المرحلة 0 عبر HTTP: صفحة الفرصة (H1، مسار التنقل، المشاركة، المغلقة والمشابهة)، الرابط القصير،
    /// خريطة الموقع، IndexNow، عدّاد أحداث المتصفح، التسجيل بخطوة واحدة، البحث مع الفلاتر، والحروف العربية بلا ترميز.
    /// </summary>
    public class GrowthPhase0Tests : IClassFixture<SiteFactory>
    {
        private readonly SiteFactory _site;
        private static int _seq;

        public GrowthPhase0Tests(SiteFactory site) => _site = site;

        private static string Email(string prefix) => $"{prefix}-{Interlocked.Increment(ref _seq)}-{Guid.NewGuid():N}@test.local";

        private async Task<string> AdminIdAsync() => (await _site.CreateUserAsync(Email("growth-admin"), "Admin")).Id;

        private void Update(int id, Action<Opportunity> change)
        {
            using var scope = _site.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var opp = db.Opportunities.Single(o => o.Id == id);
            change(opp);
            db.SaveChanges();
        }

        // ---------------------------------------------------------------- صفحة الفرصة

        [Fact]
        public async Task OpportunityPage_HasOneH1_Breadcrumb_ShareBar_AndFactsInTheDescription()
        {
            var id = await _site.SeedOpportunityAsync(await AdminIdAsync(), OpportunityType.Scholarships);
            Update(id, o =>
            {
                o.FundingType = FundingType.FullyFunded;
                o.DeadlineType = DeadlineType.SpecificDate;
                o.EndDate = DateTime.Today.AddDays(40);
            });

            var res = await _site.Client().GetAsync($"/o/{id}");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var html = await res.Content.ReadAsStringAsync();

            Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "<h1[ >]"));
            Assert.Contains("<h1 class=\"opp-title\"", html);
            Assert.Contains("class=\"opp-breadcrumb\"", html);
            Assert.Contains("\"@type\":\"BreadcrumbList\"", html);
            Assert.Contains("/opportunities/scholarships", html);
            // الوصف يبدأ بالحقائق: النوع · التمويل · الموعد
            Assert.Contains($"<meta name=\"description\" content=\"{OpportunityType.Scholarships.GetDisplayName("ar")} · ممولة بالكامل · آخر موعد", html);
            // المشاركة برابط قصير لكل شبكة
            Assert.Contains("data-share=\"whatsapp\"", html);
            Assert.Contains("data-share=\"telegram\"", html);
            Assert.Contains($"data-url=\"https://localhost/o/{id}?utm_source=share-copy\"", html);
            Assert.Contains(Uri.EscapeDataString($"https://localhost/o/{id}?utm_source=share-whatsapp"), html);
            Assert.DoesNotContain("class=\"opp-closed\"", html);
        }

        [Fact]
        public async Task ClosedOpportunity_SaysSo_AndOffersSimilarOpenOnes()
        {
            var admin = await AdminIdAsync();
            var closed = await _site.SeedOpportunityAsync(admin, OpportunityType.Internships);
            var open = await _site.SeedOpportunityAsync(admin, OpportunityType.Internships);
            var alsoClosed = await _site.SeedOpportunityAsync(admin, OpportunityType.Internships);
            var draft = await _site.SeedOpportunityAsync(admin, OpportunityType.Internships, OpportunityStatus.Draft);
            foreach (var id in new[] { closed, alsoClosed })
                Update(id, o => { o.DeadlineType = DeadlineType.SpecificDate; o.EndDate = DateTime.Today.AddDays(-3); });
            Update(open, o => o.TitleAr = "تدريب مفتوح مشابه");

            var client = _site.Client();
            var html = await (await client.GetAsync($"/o/{closed}")).Content.ReadAsStringAsync();
            Assert.Contains("class=\"opp-closed\"", html);
            Assert.Contains("انتهى التقديم على هذه الفرصة", html);
            Assert.Contains("id=\"similar\"", html);
            Assert.Contains("تدريب مفتوح مشابه", html);
            Assert.Contains($"href=\"/o/{open}\"", html);
            Assert.DoesNotContain($"href=\"/o/{alsoClosed}\"", html); // المغلقة لا تُقترح
            Assert.DoesNotContain($"href=\"/o/{draft}\"", html);      // ولا غير المنشورة
            // الزائر يُدعى إلى الدخول ليُنبَّه بالدورة القادمة، ويعود إلى الصفحة نفسها
            Assert.Contains("/Account/Login?returnUrl=", html);

            // الفرصة المفتوحة: بلا شريط «مغلقة»، وفيها دعوة المشاركة
            var openHtml = await (await client.GetAsync($"/o/{open}")).Content.ReadAsStringAsync();
            Assert.DoesNotContain("class=\"opp-closed\"", openHtml);
            Assert.Contains("fk-share--prompt", openHtml);
            Assert.DoesNotContain("fk-share--prompt", html); // لا ندعو إلى مشاركة فرصة مغلقة
        }

        // ---------------------------------------------------------------- الرابط القصير

        [Theory]
        [InlineData("", "")]
        [InlineData("/en", "/en")]
        [InlineData("/fr", "/fr")]
        public async Task ShortLink_IsTheCanonicalPage_AndTheOldLongLinkRedirectsToIt(string prefix, string expectedPrefix)
        {
            var id = await _site.SeedOpportunityAsync(await AdminIdAsync(), OpportunityType.Jobs);
            Update(id, o => { o.TitleAr = "وظيفة برابط قصير"; o.TitleEn = "Short link job"; o.TitleFr = "Emploi lien court"; });

            // الرابط القصير هو الصفحة نفسها (لا تحويل) وهو رابطها الرسمي بلغتها
            var page = await _site.Client().GetAsync($"{prefix}/o/{id}?utm_source=share-whatsapp");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var html = await page.Content.ReadAsStringAsync();
            Assert.Contains($"<link rel=\"canonical\" href=\"https://localhost{expectedPrefix}/o/{id}\" />", html);
            Assert.Contains($"hreflang=\"en\" href=\"https://localhost/en/o/{id}\"", html);
            Assert.DoesNotContain("Opportunity/Details", html);

            // الرابط الطويل القديم (بالعنوان أو بدونه) → 301 إلى القصير، والاستعلام يبقى
            foreach (var old in new[] { $"{prefix}/Opportunity/Details/{id}/%D9%88%D8%B8%D9%8A%D9%81%D8%A9-old-title", $"{prefix}/Opportunity/Details/{id}" })
            {
                var res = await _site.Client().GetAsync(old + "?utm_source=rss");
                Assert.Equal(HttpStatusCode.MovedPermanently, res.StatusCode);
                Assert.Equal($"{expectedPrefix}/o/{id}?utm_source=rss", res.Headers.Location!.ToString());
            }
        }

        [Fact]
        public async Task ArticlesAndActivities_HaveShortLinksToo()
        {
            var (article, activity) = _site.InDb(db =>
            {
                var a = new Article { TitleAr = "مقال بعنوان عربي طويل", TitleEn = "Article", TitleFr = "Article", ContentAr = "نص", ContentEn = "text", ContentFr = "texte", ImagePath = "/images/default.jpg", Author = "x", PublishDate = DateTime.Today };
                var e = new Activity { TitleAr = "نشاط بعنوان عربي طويل", TitleEn = "Activity", TitleFr = "Activité", DescriptionAr = "وصف", DescriptionEn = "desc", DescriptionFr = "desc" };
                db.Articles.Add(a);
                db.Activities.Add(e);
                db.SaveChanges();
                return (a.Id, e.Id);
            });
            var client = _site.Client();

            foreach (var (segment, old, id) in new[] { ("a", "Articles", article), ("e", "Activities", activity) })
            {
                var page = await client.GetAsync($"/{segment}/{id}");
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
                Assert.Contains($"<link rel=\"canonical\" href=\"https://localhost/{segment}/{id}\" />", await page.Content.ReadAsStringAsync());

                var res = await client.GetAsync($"/fr/{old}/Details/{id}/some-old-title");
                Assert.Equal(HttpStatusCode.MovedPermanently, res.StatusCode);
                Assert.Equal($"/fr/{segment}/{id}", res.Headers.Location!.ToString());
            }

            // القوائم وخريطة الموقع تخرج بالرابط القصير مباشرة (لا تحويلات داخل الموقع)
            var sitemap = await (await client.GetAsync("/sitemap.xml")).Content.ReadAsStringAsync();
            Assert.Contains($"https://localhost/a/{article}</loc>", sitemap);
            Assert.Contains($"https://localhost/e/{activity}</loc>", sitemap);
            Assert.DoesNotContain("/Details/", sitemap);
        }

        [Fact]
        public async Task ShortLink_ToAMissingOrUnpublishedOpportunity_IsNotFound()
        {
            var draft = await _site.SeedOpportunityAsync(await AdminIdAsync(), OpportunityType.Jobs, OpportunityStatus.Draft);
            Assert.Equal(HttpStatusCode.NotFound, (await _site.Client().GetAsync("/o/987654")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await _site.Client().GetAsync($"/o/{draft}")).StatusCode);
        }

        // ---------------------------------------------------------------- خريطة الموقع وIndexNow والرئيسية

        [Fact]
        public async Task Sitemap_ListsGuidesImpactAndClosingSoon()
        {
            using (var scope = _site.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                db.ApplicationGuides.Add(new ApplicationGuide { Slug = "sitemap-guide", ProgramKey = "sitemap-guide", TitleAr = "دليل", TitleEn = "Guide", TitleFr = "Guide", IsPublished = true });
                db.ApplicationGuides.Add(new ApplicationGuide { Slug = "hidden-guide", ProgramKey = "hidden-guide", TitleAr = "مخفي", TitleEn = "Hidden", TitleFr = "Caché", IsPublished = false });
                db.SaveChanges();
            }
            var xml = await (await _site.Client().GetAsync("/sitemap.xml")).Content.ReadAsStringAsync();
            Assert.Contains("<loc>https://localhost/guides</loc>", xml);
            Assert.Contains("<loc>https://localhost/guides/sitemap-guide</loc>", xml);
            Assert.Contains("<loc>https://localhost/en/guides/sitemap-guide</loc>", xml);
            Assert.DoesNotContain("hidden-guide", xml);
            Assert.Contains("<loc>https://localhost/impact</loc>", xml);
            Assert.Contains("<loc>https://localhost/opportunities/closing-soon</loc>", xml);
        }

        [Fact]
        public async Task IndexNowKeyFile_ServesAStableKey_AndSubmitsNothingOutsideProduction()
        {
            var first = await _site.Client().GetAsync("/indexnow-key.txt");
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.StartsWith("text/plain", first.Content.Headers.ContentType!.ToString());
            var key = await first.Content.ReadAsStringAsync();
            Assert.True(IndexNowSubmitter.IsValidKey(key));
            Assert.Equal(key, await (await _site.Client().GetAsync("/indexnow-key.txt")).Content.ReadAsStringAsync());

            using var scope = _site.Services.CreateScope();
            var submitter = scope.ServiceProvider.GetRequiredService<IIndexNowSubmitter>();
            Assert.False(submitter.Enabled);
            Assert.Equal(0, await submitter.SubmitNewAsync());
        }

        [Fact]
        public async Task HomePage_DescribesTheSiteToSearchEngines_AndWritesArabicAsIs()
        {
            var html = await (await _site.Client().GetAsync("/")).Content.ReadAsStringAsync();
            Assert.Contains("\"@type\":\"WebSite\"", html);
            Assert.Contains("\"@type\":\"Organization\"", html);
            // خطة النمو 0.5: الحروف العربية كما هي، لا &#x641;&#x631;&#x635;
            Assert.Contains("فرص خضراء", html);
            Assert.DoesNotContain("&#x641;&#x631;&#x635;", html);
            Assert.DoesNotContain("&#x627;", html);
        }

        [Fact]
        public async Task DangerousCharactersAreStillEncoded()
        {
            var id = await _site.SeedOpportunityAsync(await AdminIdAsync(), OpportunityType.Jobs);
            Update(id, o => o.TitleAr = "وظيفة <script>alert(1)</script> \"مهمة\"");
            var html = await (await _site.Client().GetAsync($"/o/{id}")).Content.ReadAsStringAsync();
            Assert.DoesNotContain("<script>alert(1)</script>", html);
            Assert.Contains("وظيفة &lt;script&gt;alert(1)&lt;/script&gt; &quot;مهمة&quot;", html);
        }

        // ---------------------------------------------------------------- عدّاد أحداث المتصفح

        [Fact]
        public async Task Signal_CountsKnownBrowserEvents_WithoutACsrfToken()
        {
            var analytics = (Analytics)_site.Services.GetRequiredService<IAnalytics>();
            analytics.Drain();

            HttpRequestMessage Post(string name, string label, string? language = "ar", string agent = "Mozilla/5.0 (Windows NT 10.0) Chrome/131")
            {
                var req = new HttpRequestMessage(HttpMethod.Post, "/api/site/signal")
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = name, ["label"] = label })
                };
                req.Headers.TryAddWithoutValidation("User-Agent", agent);
                if (language != null) req.Headers.TryAddWithoutValidation("Accept-Language", language);
                return req;
            }

            var client = _site.Client();
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Post("share.click", "WhatsApp"))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Post("compass.step", "2"))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Post("register.done", "x"))).StatusCode);          // اسم غير مسموح
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Post("share.click", "copy", language: null))).StatusCode); // بلا لغة متصفح
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Post("share.click", "copy", agent: "Googlebot/2.1"))).StatusCode);

            var events = analytics.Drain().Events;
            var today = DateOnly.FromDateTime(DateTime.Now);
            Assert.Equal(1, events[(today, "share.click", "whatsapp")]);
            Assert.Equal(1, events[(today, "compass.step", "2")]);
            Assert.DoesNotContain(events.Keys, k => k.Event == "register.done");
            Assert.DoesNotContain(events.Keys, k => k.Label == "copy");
        }

        // ---------------------------------------------------------------- التسجيل بخطوة واحدة

        [Fact]
        public async Task SignUp_NeedsOnlyEmailAndPassword()
        {
            var client = _site.Client();
            var page = await (await client.GetAsync("/Account/RegisterUser")).Content.ReadAsStringAsync();
            Assert.Contains("name=\"Email\"", page);
            Assert.Contains("name=\"Password\"", page);
            foreach (var gone in new[] { "ConfirmPassword", "name=\"FirstName\"", "name=\"Country\"", "name=\"Nationality\"", "name=\"Interests\"", "reg-step" })
                Assert.DoesNotContain(gone, page);

            var email = Email("quick.signup");
            var token = await SiteFactory.AntiforgeryAsync(client, "/Account/RegisterUser");
            var res = await client.PostAsync("/Account/RegisterUser", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Email"] = email, ["Password"] = "simple-pass1", ["__RequestVerificationToken"] = token
            }));
            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Contains("/Account/RegisterConfirmation", res.Headers.Location!.ToString());

            var user = _site.InDb(db => db.Users.Single(u => u.Email == email));
            Assert.Equal("Quick", user.FirstName);          // من البريد، يعدّله لاحقًا
            Assert.Equal(string.Empty, user.Country);
            Assert.Empty(user.Interests);
            Assert.False(user.EmailConfirmed);
            Assert.Equal("ar", user.Language);

            // مسجَّل الدخول فورًا، والخطوة التالية هي البوصلة
            var welcome = await (await client.GetAsync("/Account/RegisterConfirmation")).Content.ReadAsStringAsync();
            Assert.Contains(email, welcome);
            Assert.Contains("/compass/me", welcome);
        }

        [Theory]
        [InlineData("no-digits-here", "أضف رقمًا واحدًا على الأقل")]
        [InlineData("short1", "")]
        public async Task SignUp_RejectsAWeakPassword_InThePageLanguage(string password, string expectedMessage)
        {
            var client = _site.Client();
            var email = Email("weak");
            var token = await SiteFactory.AntiforgeryAsync(client, "/Account/RegisterUser");
            var res = await client.PostAsync("/Account/RegisterUser", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Email"] = email, ["Password"] = password, ["__RequestVerificationToken"] = token
            }));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode); // الصفحة نفسها مع الخطأ
            var html = await res.Content.ReadAsStringAsync();
            Assert.Contains("qreg-err", html);
            if (expectedMessage.Length > 0) Assert.Contains(expectedMessage, html);
            Assert.False(_site.InDb(db => db.Users.Any(u => u.Email == email)));
        }

        [Fact]
        public async Task SignUp_StillAcceptsTheOldFullForm()
        {
            var client = _site.Client();
            var email = Email("old.form");
            var token = await SiteFactory.AntiforgeryAsync(client, "/Account/RegisterUser");
            var res = await client.PostAsync("/Account/RegisterUser", new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("FirstName", "سلمى"), new KeyValuePair<string, string>("LastName", "العلي"),
                new KeyValuePair<string, string>("Email", email), new KeyValuePair<string, string>("Password", "Old#Form123"),
                new KeyValuePair<string, string>("ConfirmPassword", "Old#Form123"),
                new KeyValuePair<string, string>("Country", "JO"), new KeyValuePair<string, string>("Nationality", "JO"),
                new KeyValuePair<string, string>("Interests", "grants"), new KeyValuePair<string, string>("Interests", "jobs"),
                new KeyValuePair<string, string>("__RequestVerificationToken", token)
            }));
            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            var user = _site.InDb(db => db.Users.Single(u => u.Email == email));
            Assert.Equal("سلمى", user.FirstName);
            Assert.Equal("سلمى العلي", user.FullName);
            Assert.False(string.IsNullOrEmpty(user.Country));
            Assert.Equal(new[] { "grants", "jobs" }, user.Interests);
        }

        // ---------------------------------------------------------------- البحث مع الفلاتر

        [Fact]
        public async Task SearchThatOnlyFailsBecauseOfFilters_OffersTheSameSearchWithoutThem()
        {
            var id = await _site.SeedOpportunityAsync(await AdminIdAsync(), OpportunityType.Volunteering);
            Update(id, o =>
            {
                o.TitleAr = "تطوع زعفرانخضر في المحميات";
                o.SearchText = SearchIndexer.Build(o);
            });
            var analytics = (Analytics)_site.Services.GetRequiredService<IAnalytics>();
            analytics.Drain();
            var client = _site.Client();
            var q = Uri.EscapeDataString("زعفرانخضر");

            // العبارة موجودة لكن الفلتر (نوع آخر) يخفيها
            var filtered = await (await client.GetAsync($"/Home/AllOpportunities?search={q}&type=Jobs")).Content.ReadAsStringAsync();
            Assert.Contains("بلا فلاتر", filtered);
            Assert.Contains($"/Home/AllOpportunities?search={q}", filtered.Replace("%D8%B2%D8%B9%D9%81%D8%B1%D8%A7%D9%86%D8%AE%D8%B6%D8%B1", q));

            // العبارة غير موجودة أصلًا: لا رابط
            var missing = await (await client.GetAsync("/Home/AllOpportunities?search=qqzzxxnothing&type=Jobs")).Content.ReadAsStringAsync();
            Assert.DoesNotContain("بلا فلاتر", missing);

            // بلا فلتر: نتيجة
            var plain = await (await client.GetAsync($"/Home/AllOpportunities?search={q}")).Content.ReadAsStringAsync();
            Assert.Contains("تطوع زعفرانخضر في المحميات", plain);

            var events = analytics.Drain().Events;
            var today = DateOnly.FromDateTime(DateTime.Now);
            Assert.Equal(3, events[(today, "search", null)]);
            Assert.Equal(1, events[(today, "search.zero.filtered", "زعفرانخضر")]);   // لا يظهر في قائمة «ما لا نملكه»
            Assert.Equal(1, events[(today, "search.zero", "qqzzxxnothing")]);
            Assert.False(events.ContainsKey((today, "search.zero", "زعفرانخضر")));
        }

        // ---------------------------------------------------------------- لوحة الإحصاءات

        [Fact]
        public async Task AdminAnalytics_ShowsVisitsUniqueVisitorsEntriesAndShareClicks()
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            using (var scope = _site.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var key = new VisitorKey(new byte[32]);
                var sketch = HyperLogLog.Empty();
                for (var i = 0; i < 300; i++) HyperLogLog.Add(sketch, key.For("10.1.0." + i, "t")!.Value);
                db.VisitorDailyStats.Add(new VisitorDailyStat { Day = today, Visits = 4321, Visitors = HyperLogLog.Estimate(sketch), Sketch = sketch });
                db.PageViewDailyStats.Add(new PageViewDailyStat { Day = today, Path = "/entry-page-test", Culture = "ar", Views = 9000, Entries = 2222 });
                db.TrafficSourceDailyStats.Add(new TrafficSourceDailyStat { Day = today, Source = "utm:share-whatsapp", Views = 700, Visits = 555 });
                db.SiteEventDailyStats.Add(new SiteEventDailyStat { Day = today, Event = "share.click", Label = "telegram", Count = 77 });
                db.SaveChanges();
            }
            var admin = await _site.CreateUserAsync(Email("analytics-admin"), "Admin");
            var client = _site.Client();
            await SiteFactory.LoginAsync(client, admin.Email!, SiteFactory.Password);

            var res = await client.GetAsync("/Admin/Analytics?days=7");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var html = await res.Content.ReadAsStringAsync();
            Assert.Contains("500,000", html);            // الهدف
            Assert.Contains("4,321", html);              // زيارات
            Assert.Contains("/entry-page-test", html);
            Assert.Contains("2,222", html);              // صفحات الدخول
            Assert.Contains("utm:share-whatsapp", html);
            Assert.Contains("555", html);                // زيارات المصدر
            Assert.Contains("telegram", html);
            Assert.Contains("77", html);
            // يوم القياس الأول: التقدير من الموجود (4,321 × 30)، والمدة السابقة غير مقيسة فلا مقارنة بها
            Assert.Contains("129,630", html);
            Assert.Contains("القياس منذ يوم واحد", System.Net.WebUtility.HtmlDecode(html));
        }
    }
}
