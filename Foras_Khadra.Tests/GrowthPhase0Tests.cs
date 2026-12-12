using System.Text.Json;
using Foras_Khadra.Controllers.Api;
using Foras_Khadra.Data;
using Foras_Khadra.Helpers;
using Foras_Khadra.Models;
using Foras_Khadra.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Foras_Khadra.Tests
{
    /// <summary>خطة النمو، المرحلة 0: ما تقرؤه محركات البحث، روابط المشاركة، الفرص المشابهة، وعدّ الزيارات والزوار الفريدين.</summary>
    public class OpportunitySeoTests
    {
        private static readonly DateTime Today = new(2026, 12, 12);

        private static Opportunity Opp(Action<Opportunity>? set = null)
        {
            var o = new Opportunity
            {
                Id = 5, TitleAr = "منحة", TitleEn = "Grant", TitleFr = "Bourse", Type = OpportunityType.Scholarships,
                DeadlineType = DeadlineType.SpecificDate, EndDate = new DateTime(2027, 1, 3), FundingType = FundingType.FullyFunded
            };
            set?.Invoke(o);
            return o;
        }

        [Fact]
        public void Description_StartsWithTypeFundingDeadline_AndStaysWithin160()
        {
            var text = OpportunitySeo.MetaDescription(Opp(), "ar", "<p>برنامج  يغطي&nbsp;الرسوم " + new string('ب', 300) + "</p>", Today);
            Assert.StartsWith(OpportunityType.Scholarships.GetDisplayName("ar") + " · ممولة بالكامل · آخر موعد 3 يناير 2027 — برنامج يغطي الرسوم", text);
            Assert.True(text.Length <= OpportunitySeo.MaxDescription);
            Assert.EndsWith("…", text);
        }

        [Theory]
        [InlineData("en", "Deadline 3 January 2027")]
        [InlineData("fr", "Date limite : 3 janvier 2027")]
        [InlineData("ar", "آخر موعد 3 يناير 2027")]
        public void DeadlineLabel_IsLocalizedWithFixedMonthNames(string lang, string expected) =>
            Assert.Equal(expected, OpportunitySeo.DeadlineLabel(Opp(), lang, Today));

        [Fact]
        public void ClosedOpportunity_SaysClosed_AndOpenEndedHasNoDeadline()
        {
            Assert.Equal("انتهى التقديم", OpportunitySeo.DeadlineLabel(Opp(o => o.EndDate = new DateTime(2026, 12, 11)), "ar", Today));
            Assert.Equal("Closed", OpportunitySeo.DeadlineLabel(Opp(o => o.EndDate = new DateTime(2026, 12, 11)), "en", Today));
            Assert.NotEqual("انتهى التقديم", OpportunitySeo.DeadlineLabel(Opp(o => o.EndDate = Today), "ar", Today)); // يوم الموعد ما زال مفتوحًا
            Assert.Null(OpportunitySeo.DeadlineLabel(Opp(o => o.DeadlineType = DeadlineType.NotSpecified), "ar", Today));
        }

        [Fact]
        public void Title_AddsFullyFunded_OnlyWhenMissingAndShort()
        {
            Assert.Equal("منحة تشيفنينغ 2027 (ممولة بالكامل)", OpportunitySeo.PageTitle(Opp(), "منحة تشيفنينغ 2027", "ar"));
            Assert.Equal("منحة ممولة بالكامل في ألمانيا", OpportunitySeo.PageTitle(Opp(), "منحة ممولة بالكامل في ألمانيا", "ar"));
            Assert.Equal("Fully Funded DAAD scholarship", OpportunitySeo.PageTitle(Opp(), "Fully Funded DAAD scholarship", "en"));
            var longTitle = new string('ا', 55);
            Assert.Equal(longTitle, OpportunitySeo.PageTitle(Opp(), longTitle, "ar"));
            Assert.Equal("منحة", OpportunitySeo.PageTitle(Opp(o => o.FundingType = FundingType.PartiallyFunded), "منحة", "ar"));
        }

        [Fact]
        public void Breadcrumb_ListsItemsInOrder()
        {
            var json = JsonDocument.Parse(OpportunitySeo.BreadcrumbJson(new[] { ("الرئيسية", "https://x.test/"), ("المنح", "https://x.test/opportunities/scholarships") }));
            Assert.Equal("BreadcrumbList", json.RootElement.GetProperty("@type").GetString());
            var items = json.RootElement.GetProperty("itemListElement");
            Assert.Equal(2, items.GetArrayLength());
            Assert.Equal(2, items[1].GetProperty("position").GetInt32());
            Assert.Equal("المنح", items[1].GetProperty("name").GetString());
            Assert.Equal("https://x.test/opportunities/scholarships", items[1].GetProperty("item").GetString());
        }

        [Fact]
        public void Event_OnlyForUpcomingConferencesAndCompetitionsWithAPlace()
        {
            Opportunity Conf(Action<Opportunity>? set = null) => Opp(o =>
            {
                o.Type = OpportunityType.Conferences; o.StartDate = new DateTime(2027, 3, 1); o.HostCountryIso = "jo";
                set?.Invoke(o);
            });
            string? Json(Opportunity o) => OpportunitySeo.EventJson(o, "مؤتمر", "وصف", "https://x.test/o", "https://x.test/i.png", Today);

            var offline = JsonDocument.Parse(Json(Conf())!).RootElement;
            Assert.Equal("Event", offline.GetProperty("@type").GetString());
            Assert.Equal("2027-03-01", offline.GetProperty("startDate").GetString());
            Assert.EndsWith("OfflineEventAttendanceMode", offline.GetProperty("eventAttendanceMode").GetString());
            Assert.Equal("JO", offline.GetProperty("location").GetProperty("address").GetProperty("addressCountry").GetString());

            var online = JsonDocument.Parse(Json(Conf(o => { o.HostCountryIso = null; o.IsOnline = true; }))!).RootElement;
            Assert.EndsWith("OnlineEventAttendanceMode", online.GetProperty("eventAttendanceMode").GetString());
            Assert.Equal("VirtualLocation", online.GetProperty("location").GetProperty("@type").GetString());

            Assert.Null(Json(Opp(o => { o.StartDate = new DateTime(2027, 3, 1); o.HostCountryIso = "JO"; }))); // منحة
            Assert.Null(Json(Conf(o => o.StartDate = null)));
            Assert.Null(Json(Conf(o => o.StartDate = new DateTime(2026, 12, 1)))); // ماضية
            Assert.Null(Json(Conf(o => o.HostCountryIso = null))); // بلا مكان ولا عن بُعد
        }

        [Fact]
        public void SiteJson_HasOrganizationAndWebSitePerLanguage()
        {
            var graph = JsonDocument.Parse(OpportunitySeo.SiteJson("https://x.test", "en")).RootElement.GetProperty("@graph");
            Assert.Equal("Organization", graph[0].GetProperty("@type").GetString());
            Assert.Equal("https://x.test/images/logo.png", graph[0].GetProperty("logo").GetString());
            Assert.Equal("WebSite", graph[1].GetProperty("@type").GetString());
            Assert.Equal("Foras Khadra", graph[1].GetProperty("name").GetString());
            Assert.StartsWith("https://x.test/en", graph[1].GetProperty("url").GetString());
        }
    }

    public class ShareAndSignalTests
    {
        [Theory]
        [InlineData("ar", "https://x.test/o/12")]
        [InlineData("en", "https://x.test/en/o/12")]
        [InlineData("fr", "https://x.test/fr/o/12")]
        public void ShortUrl_FollowsThePageLanguage(string lang, string expected)
        {
            Assert.Equal(expected, ShareLinkBuilder.ShortUrl("https://x.test/", lang, 12));
            Assert.Equal(expected + "?utm_source=telegram", ShareLinkBuilder.ShortUrl("https://x.test", lang, 12, "telegram"));
        }

        [Fact]
        public void ShareLinks_CarryTheShortLinkAndASourcePerNetwork()
        {
            var links = ShareLinkBuilder.For("https://x.test", "ar", 12, " منحة تشيفنينغ ", "ممولة بالكامل · آخر موعد 3 يناير 2027");
            var whatsapp = Uri.UnescapeDataString(links.WhatsApp);
            Assert.StartsWith("https://wa.me/?text=منحة تشيفنينغ\nممولة بالكامل", whatsapp);
            Assert.EndsWith("https://x.test/o/12?utm_source=share-whatsapp", whatsapp);
            Assert.Contains(Uri.EscapeDataString("https://x.test/o/12?utm_source=share-telegram"), links.Telegram);
            Assert.Contains(Uri.EscapeDataString("https://x.test/o/12?utm_source=share-facebook"), links.Facebook);
            Assert.Contains(Uri.EscapeDataString("https://x.test/o/12?utm_source=share-linkedin"), links.LinkedIn);
            Assert.Equal("https://x.test/o/12?utm_source=share-copy", links.Copy);
            Assert.DoesNotContain("%D9", links.Copy); // لا عنوان عربي مرمَّز في الرابط المنسوخ
            Assert.Equal("منحة تشيفنينغ", ShareLinkBuilder.For("https://x.test", "ar", 12, "منحة تشيفنينغ", null).Text);
        }

        [Theory]
        [InlineData("share.click", "whatsapp", true)]
        [InlineData("share.click", "copy", true)]
        [InlineData("compass.step", "2", true)]
        [InlineData("share.click", "myspace", false)]
        [InlineData("compass.step", "4", false)]
        [InlineData("register.done", "x", false)] // أحداث الخادم لا تُقبل من المتصفح
        [InlineData("share.click", null, false)]
        [InlineData(null, "whatsapp", false)]
        public void Signal_AcceptsOnlyKnownEventsAndLabels(string? name, string? label, bool expected) =>
            Assert.Equal(expected, SiteSignalController.IsAllowed(name, label));

        [Fact]
        public void IndexNow_KeyAndUrls()
        {
            var key = IndexNowSubmitter.NewKey();
            Assert.Equal(32, key.Length);
            Assert.True(IndexNowSubmitter.IsValidKey(key));
            Assert.False(IndexNowSubmitter.IsValidKey("short"));
            Assert.False(IndexNowSubmitter.IsValidKey("has space in the key"));
            Assert.False(IndexNowSubmitter.IsValidKey(null));

            var urls = IndexNowSubmitter.UrlsFor("https://x.test", 7, "منحة 2027").ToList();
            Assert.Equal(3, urls.Count);
            Assert.StartsWith("https://x.test/Opportunity/Details/7/", urls[0]);
            Assert.StartsWith("https://x.test/en/Opportunity/Details/7/", urls[1]);
            Assert.StartsWith("https://x.test/fr/Opportunity/Details/7/", urls[2]);
        }
    }

    public class SimilarOpportunitiesTests
    {
        private static SimilarOpportunity Candidate(int id, int daysAgo, Action<SimilarOpportunity>? set = null)
        {
            var c = new SimilarOpportunity { Id = id, TitleAr = "ع" + id, TitleEn = "e" + id, TitleFr = "f" + id, PublishDate = new DateTime(2026, 12, 12).AddDays(-daysAgo) };
            set?.Invoke(c);
            return c;
        }

        [Fact]
        public void Rank_PrefersSharedProgramFieldsAndCountry_ThenNewest()
        {
            var current = new Opportunity
            {
                Id = 1, ProgramKey = "chevening", HostCountryIso = "GB", FundingType = FundingType.FullyFunded,
                DegreeLevels = DegreeLevels.Master, GreenThemes = GreenThemes.Climate,
                Fields = new List<Field> { new() { Id = 10, Key = "environment" }, new() { Id = 99, Key = Field.AnyKey } }
            };
            var ranked = SimilarOpportunities.Rank(current, new[]
            {
                Candidate(2, 1),                                                    // لا شيء مشترك، الأحدث
                Candidate(3, 9, c => c.FieldIds = new List<int> { 10 }),            // مجال مشترك
                Candidate(4, 30, c => c.ProgramKey = "Chevening"),                  // البرنامج نفسه
                Candidate(5, 5, c => c.HostCountryIso = "gb"),                      // بلد الاستضافة
                Candidate(6, 2, c => c.FieldIds = new List<int> { 99 }),            // «أي تخصص» لا يدل على تشابه
                Candidate(7, 3),
            }, take: 4);

            Assert.Equal(new[] { 4, 3, 5, 2 }, ranked.Select(r => r.Id).ToArray());
        }

        [Fact]
        public void Title_FollowsLanguage()
        {
            var c = Candidate(2, 0);
            Assert.Equal("ع2", c.Title("ar"));
            Assert.Equal("e2", c.Title("en"));
            Assert.Equal("f2", c.Title("fr"));
        }
    }

    public class HyperLogLogTests
    {
        private static ulong Hash(int i) => BitConverter.ToUInt64(System.Security.Cryptography.SHA256.HashData(BitConverter.GetBytes(i)), 0);

        [Theory]
        [InlineData(1, 0)]
        [InlineData(10, 0)]
        [InlineData(500, 0.03)]
        [InlineData(20_000, 0.05)]
        [InlineData(300_000, 0.05)]
        public void Estimate_IsCloseToTheTrueCount(int count, double tolerance)
        {
            var sketch = HyperLogLog.Empty();
            for (var i = 0; i < count; i++) HyperLogLog.Add(sketch, Hash(i));
            for (var i = 0; i < count; i++) HyperLogLog.Add(sketch, Hash(i)); // التكرار لا يزيد العدد
            Assert.InRange(HyperLogLog.Estimate(sketch), count * (1 - tolerance) - 0.5, count * (1 + tolerance) + 0.5);
        }

        [Fact]
        public void Merge_CountsReturningVisitorsOnce()
        {
            var monday = HyperLogLog.Empty();
            var tuesday = HyperLogLog.Empty();
            for (var i = 0; i < 3000; i++) HyperLogLog.Add(monday, Hash(i));
            for (var i = 2000; i < 5000; i++) HyperLogLog.Add(tuesday, Hash(i)); // 1000 منهم زاروا الإثنين أيضًا

            var both = HyperLogLog.Merge(monday, tuesday);
            Assert.NotSame(monday, both);
            Assert.InRange(HyperLogLog.Estimate(both), 4750, 5250);
            Assert.Equal(HyperLogLog.Estimate(monday), HyperLogLog.Estimate(HyperLogLog.Merge(monday, monday)));
            Assert.Equal(HyperLogLog.Estimate(monday), HyperLogLog.Estimate(HyperLogLog.Merge(monday, null)));
            Assert.Equal(HyperLogLog.Estimate(monday), HyperLogLog.Estimate(HyperLogLog.Merge(Array.Empty<byte>(), monday)));
            Assert.Equal(0, HyperLogLog.Estimate(null));
            Assert.Equal(0, HyperLogLog.Estimate(new byte[7])); // حجم غير صحيح
        }

        [Fact]
        public void VisitorKey_IsStablePerVisitor_AndNeedsAnAddress()
        {
            var key = new VisitorKey(new byte[32]);
            Assert.Equal(key.For("10.0.0.1", "Firefox"), key.For("10.0.0.1", "Firefox"));
            Assert.NotEqual(key.For("10.0.0.1", "Firefox"), key.For("10.0.0.2", "Firefox"));
            Assert.NotEqual(key.For("10.0.0.1", "Firefox"), key.For("10.0.0.1", "Chrome"));
            Assert.NotEqual(key.For("10.0.0.1", "Firefox"), new VisitorKey(Enumerable.Repeat((byte)1, 32).ToArray()).For("10.0.0.1", "Firefox"));
            Assert.Null(key.For(null, "Firefox"));
            Assert.Null(key.For("", "Firefox"));
        }
    }

    public class AnalyticsVisitTests : IDisposable
    {
        private readonly SqliteConnection _connection = new("DataSource=:memory:");
        private readonly ApplicationDbContext _db;
        private static readonly DateTime Noon = DateTime.Today.AddHours(12);
        private static readonly DateOnly Day = DateOnly.FromDateTime(Noon);
        /// <summary>بصمة كالتي ينتجها VisitorKey: 64 بت موزعة بانتظام.</summary>
        private static ulong V(int i) => new VisitorKey(new byte[32]).For("10.0.0." + i, "test")!.Value;

        public AnalyticsVisitTests()
        {
            _connection.Open();
            _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
            _db.Database.EnsureCreated();
        }

        [Fact]
        public void Visit_IsOnePerVisitorUntilThirtyMinutesOfSilence()
        {
            var a = new Analytics();
            a.PageView("/opportunity/details/7", "ar", "google.com", 7, V(1), Noon);
            a.PageView("/", "ar", "internal", null, V(1), Noon.AddMinutes(5));
            a.PageView("/guides", "ar", "internal", null, V(1), Noon.AddMinutes(34));      // 29 دقيقة بعد آخر صفحة: الزيارة نفسها
            a.PageView("/", "en", "internal", null, V(1), Noon.AddMinutes(70));            // 36 دقيقة صمت: زيارة جديدة تبدأ بنقرة داخلية
            a.PageView("/", "ar", "utm:share-whatsapp", null, V(2), Noon.AddMinutes(1));   // زائر آخر
            a.PageView("/", "ar", "direct", null, null, Noon);                              // بلا بصمة: مشاهدة فقط

            var snap = a.Drain();
            Assert.Equal(3, snap.Visits[Day]);
            Assert.Equal(6, snap.Views.Values.Sum());
            Assert.Equal(1, snap.SourceVisits[(Day, "google.com")]);
            Assert.Equal(1, snap.SourceVisits[(Day, "direct")]);                 // الزيارة التي بدأت داخليًا
            Assert.Equal(1, snap.SourceVisits[(Day, "utm:share-whatsapp")]);
            Assert.False(snap.SourceVisits.ContainsKey((Day, "internal")));
            Assert.Equal(1, snap.Entries[(Day, "/opportunity/details/7", "ar")]);
            Assert.Equal(1, snap.Entries[(Day, "/", "en")]);
            Assert.Equal(1, snap.Entries[(Day, "/", "ar")]);
            Assert.False(snap.Entries.ContainsKey((Day, "/guides", "ar")));
            Assert.Equal(2, HyperLogLog.Estimate(snap.Sketches[Day]));
            Assert.True(a.Drain().IsEmpty);
        }

        [Fact]
        public void IdleVisitorsAreForgotten_AndTheirReturnIsANewVisit()
        {
            var a = new Analytics();
            a.PageView("/", "ar", "direct", null, V(1), Noon);
            a.PageView("/", "ar", "direct", null, V(2), Noon.AddMinutes(25));
            Assert.Equal(2, a.LiveVisitors);
            a.ForgetIdleVisitors(Noon.AddMinutes(40));
            Assert.Equal(1, a.LiveVisitors);
            a.PageView("/", "ar", "direct", null, V(1), Noon.AddMinutes(41));
            Assert.Equal(3, a.Drain().Visits[Day]);
        }

        [Fact]
        public async Task Flush_AddsVisitsAndMergesVisitorsAcrossFlushes()
        {
            var a = new Analytics();
            for (var v = 1; v <= 40; v++) a.PageView("/", "ar", "google.com", null, V(v), Noon);
            await AnalyticsFlusher.FlushAsync(_db, a.Drain());

            // بعد إعادة تشغيل: 10 من الزوار أنفسهم (زيارة جديدة بعد ساعة) + 20 جديدًا
            var b = new Analytics();
            for (var v = 31; v <= 60; v++) b.PageView("/guides", "ar", "direct", null, V(v), Noon.AddHours(1));
            await AnalyticsFlusher.FlushAsync(_db, b.Drain());

            var row = _db.VisitorDailyStats.Single();
            Assert.Equal(Day, row.Day);
            Assert.Equal(70, row.Visits);
            Assert.InRange(row.Visitors, 58, 62); // 60 زائرًا مختلفًا لا 70 — تقدير (±2%)، والعائدون يُعدّون مرة
            Assert.Equal(HyperLogLog.Size, row.Sketch.Length);
            Assert.Equal(40, _db.TrafficSourceDailyStats.Single(r => r.Source == "google.com").Visits);
            Assert.Equal(40, _db.TrafficSourceDailyStats.Single(r => r.Source == "google.com").Views);
            Assert.Equal(30, _db.TrafficSourceDailyStats.Single(r => r.Source == "direct").Visits);
            Assert.Equal(40, _db.PageViewDailyStats.Single(r => r.Path == "/").Entries);
            Assert.Equal(30, _db.PageViewDailyStats.Single(r => r.Path == "/guides").Entries);
            Assert.Equal(30, _db.PageViewDailyStats.Single(r => r.Path == "/guides").Views);
        }

        [Fact]
        public async Task Flush_EntryWithoutAViewInTheSameSnapshot_StillWritesTheRow()
        {
            var snap = new AnalyticsSnapshot(new(), new(), new(), new())
            {
                Entries = new() { [(Day, "/x", "ar")] = 2 },
                SourceVisits = new() { [(Day, "bing.com")] = 2 },
                Visits = new() { [Day] = 2 }
            };
            await AnalyticsFlusher.FlushAsync(_db, snap);
            await AnalyticsFlusher.FlushAsync(_db, snap);

            Assert.Equal(4, _db.PageViewDailyStats.Single().Entries);
            Assert.Equal(0, _db.PageViewDailyStats.Single().Views);
            Assert.Equal(4, _db.TrafficSourceDailyStats.Single().Visits);
            Assert.Equal(4, _db.VisitorDailyStats.Single().Visits);
        }

        public void Dispose()
        {
            _db.Dispose();
            _connection.Dispose();
        }
    }

    /// <summary>تقدير زيارات الشهر في لوحة الإحصاءات: لا يُضلَّل بيوم بدء القياس ولا باليوم الجاري، فكلاهما ناقص.</summary>
    public class MonthlyVisitProjectionTests
    {
        private static readonly DateOnly Today = new(2026, 12, 20);
        private static (DateOnly, int)[] Days(params (int DaysAgo, int Visits)[] rows) =>
            rows.Select(r => (Today.AddDays(-r.DaysAgo), r.Visits)).ToArray();

        [Fact]
        public void NoMeasurementYet_IsZero()
        {
            Assert.Equal(0, AnalyticsVM.ProjectMonthlyVisits(Array.Empty<(DateOnly, int)>(), Today, null));
        }

        [Fact]
        public void UsesFullDaysOnly_SkippingTheStartDayAndToday()
        {
            // بدأ القياس قبل 3 أيام مساءً (300 زيارة فقط)، يومان كاملان بألفين، واليوم لم ينتهِ (400)
            var rows = Days((3, 300), (2, 2000), (1, 2000), (0, 400));
            Assert.Equal(60_000, AnalyticsVM.ProjectMonthlyVisits(rows, Today, Today.AddDays(-3)));
        }

        [Fact]
        public void WithoutAFullDay_FallsBackToWhatExists()
        {
            // يوم النشر نفسه: لا يوم كامل بعد
            Assert.Equal(9_000, AnalyticsVM.ProjectMonthlyVisits(Days((0, 300)), Today, Today));
            Assert.Equal(10_500, AnalyticsVM.ProjectMonthlyVisits(Days((1, 300), (0, 400)), Today, Today.AddDays(-1)));
        }

        [Fact]
        public void WhenThirtyDaysAreMeasured_ReturnsTheActualTotal()
        {
            var rows = Enumerable.Range(0, 30).Select(i => (Today.AddDays(-i), 1000)).ToArray();
            Assert.Equal(30_000, AnalyticsVM.ProjectMonthlyVisits(rows, Today, Today.AddDays(-45)));
        }
    }
}
