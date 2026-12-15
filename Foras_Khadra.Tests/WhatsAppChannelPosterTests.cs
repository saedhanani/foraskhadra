using System.Net;
using System.Text.Json;
using Foras_Khadra.Data;
using Foras_Khadra.Models;
using Foras_Khadra.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Foras_Khadra.Tests
{
    /// <summary>
    /// ناشر قناة واتساب (Whapi): يبدأ من لحظة التفعيل، منشور واحد في الدورة، فاصل أدنى، سقف يومي، هدوء ليلي،
    /// ولا يتقدّم إلا إذا قبلت Whapi الرسالة.
    /// </summary>
    public class WhatsAppChannelPosterTests : IDisposable
    {
        private readonly SqliteConnection _connection = new("DataSource=:memory:");
        private readonly ApplicationDbContext _db;
        private readonly string _root = Path.Combine(Path.GetTempPath(), "wa-poster-" + Guid.NewGuid().ToString("N"));
        private readonly FakeHandler _handler = new();
        private readonly Dictionary<string, string?> _settings = new()
        {
            ["WhatsApp:Whapi:Token"] = "test-token",
            ["WhatsApp:ChannelId"] = "120363000000000001@newsletter",
            ["Site:BaseUrl"] = "https://x.test",
        };

        // 10:00 بتوقيت مكة = 07:00 UTC
        private DateTime _now = new(2026, 12, 16, 7, 0, 0, DateTimeKind.Utc);

        public WhatsAppChannelPosterTests()
        {
            _connection.Open();
            _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
            _db.Database.EnsureCreated();
            _db.Users.Add(new ApplicationUser { Id = "u1", UserName = "u1", Email = "u1@test.local" });
            _db.SaveChanges();
            Directory.CreateDirectory(_root);
        }

        private WhatsAppChannelPoster Poster()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(_settings).Build();
            return new WhatsAppChannelPoster(_db, new FakeFactory(_handler), config, new FakeEnv(_root), NullLogger<WhatsAppChannelPoster>.Instance)
            {
                UtcNow = () => _now
            };
        }

        private Opportunity Add(int id, DateTime publishedUtc, string title = "عنوان", FundingType funding = FundingType.PartiallyFunded,
            DateTime? endDate = null, OpportunityStatus status = OpportunityStatus.Published)
        {
            var o = new Opportunity
            {
                Id = id,
                TitleAr = title, TitleEn = "t", TitleFr = "t",
                DescriptionAr = "<p>وصف <strong>الفرصة</strong></p>", DescriptionEn = "x", DescriptionFr = "x",
                DetailsAr = "x", DetailsEn = "x", DetailsFr = "x",
                EligibilityCriteriaAr = "x", EligibilityCriteriaEn = "x", EligibilityCriteriaFr = "x",
                BenefitsAr = "x", BenefitsEn = "x", BenefitsFr = "x",
                ApplyLink = "https://example.test", ImagePath = "x", PublishedBy = "x",
                CreatedByUserId = "u1", AvailableCountries = new List<Country>(),
                PublishDate = publishedUtc.ToLocalTime(),
                FundingType = funding,
                Status = status,
                DeadlineType = endDate.HasValue ? DeadlineType.SpecificDate : DeadlineType.NotSpecified,
                EndDate = endDate,
            };
            _db.Opportunities.Add(o);
            _db.SaveChanges();
            return o;
        }

        private async Task StartAsync()
        {
            Assert.Equal(0, await Poster().PostNextAsync()); // أول تشغيل يسجّل نقطة البداية فقط
            Assert.Empty(_handler.Requests);
        }

        [Fact]
        public async Task DisabledWithoutTokenOrChannel()
        {
            _settings["WhatsApp:Whapi:Token"] = "";
            Assert.False(Poster().Enabled);
            Assert.Equal(0, await Poster().PostNextAsync());
            Assert.Empty(_handler.Requests);
        }

        [Fact]
        public async Task FirstRunPostsNothingFromTheArchive()
        {
            Add(1, _now.AddHours(-2));
            await StartAsync();
            _now = _now.AddHours(2);
            Assert.Equal(0, await Poster().PostNextAsync());
            Assert.Empty(_handler.Requests);
        }

        [Fact]
        public async Task PostsOneNewOpportunityPerRunWithTheGapBetween()
        {
            await StartAsync();
            Add(1, _now.AddMinutes(5), "الأولى");
            Add(2, _now.AddMinutes(6), "الثانية");
            _now = _now.AddMinutes(10);

            Assert.Equal(1, await Poster().PostNextAsync());
            Assert.Single(_handler.Requests);
            var sent = _handler.Requests[0];
            Assert.Equal("https://gate.whapi.cloud/messages/text", sent.Url);
            Assert.Equal("Bearer test-token", sent.Auth);
            using (var doc = JsonDocument.Parse(sent.Body))
            {
                Assert.Equal("120363000000000001@newsletter", doc.RootElement.GetProperty("to").GetString());
                var body = doc.RootElement.GetProperty("body").GetString()!;
                Assert.Contains("*الأولى*", body);
                Assert.Contains("https://x.test/o/1?utm_source=whatsapp", body);
                Assert.DoesNotContain("<p>", body);
            }

            // خلال الفاصل الأدنى (60 دقيقة افتراضيًا) لا يُنشر شيء
            _now = _now.AddMinutes(30);
            Assert.Equal(0, await Poster().PostNextAsync());
            Assert.Single(_handler.Requests);

            _now = _now.AddMinutes(31);
            Assert.Equal(1, await Poster().PostNextAsync());
            using (var second = JsonDocument.Parse(_handler.Requests[1].Body))
                Assert.Contains("*الثانية*", second.RootElement.GetProperty("body").GetString());

            // لا تكرار
            _now = _now.AddHours(2);
            Assert.Equal(0, await Poster().PostNextAsync());
            Assert.Equal(2, _handler.Requests.Count);
        }

        [Fact]
        public async Task StopsAtTheDailyCap()
        {
            _settings["WhatsApp:MaxPerDay"] = "2";
            _settings["WhatsApp:MinGapMinutes"] = "15";
            await StartAsync();
            for (var i = 1; i <= 4; i++) Add(i, _now.AddMinutes(i));
            _now = _now.AddMinutes(10);

            var posted = 0;
            for (var k = 0; k < 6; k++) { posted += await Poster().PostNextAsync(); _now = _now.AddMinutes(20); }
            Assert.Equal(2, posted);

            // اليوم التالي (بتوقيت مكة) يُفتح السقف من جديد
            _now = new DateTime(2026, 12, 17, 7, 0, 0, DateTimeKind.Utc);
            Assert.Equal(1, await Poster().PostNextAsync());
        }

        [Fact]
        public async Task QuietAtNightInTheArabWorld()
        {
            await StartAsync();
            Add(1, _now.AddMinutes(1));
            _now = new DateTime(2026, 12, 16, 22, 0, 0, DateTimeKind.Utc); // 1 فجرًا بتوقيت مكة
            Assert.True(Poster().IsQuietHour(_now));
            Assert.Equal(0, await Poster().PostNextAsync());
            Assert.Empty(_handler.Requests);

            _now = new DateTime(2026, 12, 17, 6, 30, 0, DateTimeKind.Utc); // 9:30 صباحًا: ما زال هدوءًا (حتى 10)
            Assert.True(Poster().IsQuietHour(_now));
            Assert.Equal(0, await Poster().PostNextAsync());

            _now = new DateTime(2026, 12, 17, 7, 5, 0, DateTimeKind.Utc); // 10:05 صباحًا بتوقيت مكة
            Assert.False(Poster().IsQuietHour(_now));
            Assert.Equal(1, await Poster().PostNextAsync());
        }

        [Fact]
        public async Task QuietHoursCanBeTurnedOffForATest()
        {
            await StartAsync();
            Add(1, _now.AddMinutes(1));
            _settings["WhatsApp:QuietFromHour"] = "0";
            _settings["WhatsApp:QuietUntilHour"] = "0";
            _now = new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc).AddHours(24); // 3 فجرًا بتوقيت مكة
            Assert.False(Poster().IsQuietHour(_now));
            Assert.Equal(1, await Poster().PostNextAsync());
            Assert.Equal(0, Poster().Status().QuietUntilHour);

            Assert.True(WhatsAppChannelPoster.IsQuietHour(_now, 23, 10));
            Assert.False(WhatsAppChannelPoster.IsQuietHour(_now, 0, 0));
            Assert.True(WhatsAppChannelPoster.IsQuietHour(_now, 1, 5));   // مدى داخل اليوم
            Assert.False(WhatsAppChannelPoster.IsQuietHour(_now, 4, 6));
        }

        [Fact]
        public async Task DigestHourZeroSendsAtOnceWhenQuietHoursAreOff()
        {
            _settings["WhatsApp:Groups"] = "111@g.us";
            _settings["WhatsApp:QuietFromHour"] = "0";
            _settings["WhatsApp:QuietUntilHour"] = "0";
            _settings["WhatsApp:DigestHour"] = "0";
            _now = new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc); // 3 فجرًا بتوقيت مكة
            Add(1, _now.AddHours(-1));
            Assert.Equal(0, Poster().DigestHour);
            Assert.Equal(1, await Poster().PostDigestAsync());
        }

        [Fact]
        public async Task FailedSendIsRetriedAndRecorded()
        {
            await StartAsync();
            Add(1, _now.AddMinutes(1));
            _now = _now.AddMinutes(5);
            _handler.Status = HttpStatusCode.TooManyRequests;

            Assert.Equal(0, await Poster().PostNextAsync());
            var status = Poster().Status();
            Assert.StartsWith("429", status.LastError);
            Assert.Null(status.LastPostedAt);

            _handler.Status = HttpStatusCode.OK;
            _now = _now.AddMinutes(20);
            Assert.Equal(1, await Poster().PostNextAsync());
            Assert.Null(Poster().Status().LastError);
            Assert.Equal(1, Poster().Status().PostedToday);
        }

        [Fact]
        public async Task PrefersClosingDeadlinesThenFullyFundedAndSkipsExpiredOrUnpublished()
        {
            await StartAsync();
            var today = _now.ToLocalTime().Date;
            Add(1, _now.AddMinutes(1), "عادية");
            Add(2, _now.AddMinutes(2), "ممولة", FundingType.FullyFunded);
            Add(3, _now.AddMinutes(3), "تغلق قريبًا", endDate: today.AddDays(4));
            Add(4, _now.AddMinutes(4), "منتهية", endDate: today.AddDays(-1));
            Add(5, _now.AddMinutes(5), "مسودة", status: OpportunityStatus.Draft);
            _settings["WhatsApp:MinGapMinutes"] = "15";

            var order = new List<string>();
            for (var k = 0; k < 5; k++)
            {
                _now = _now.AddMinutes(20);
                if (await Poster().PostNextAsync() == 1)
                {
                    using var doc = JsonDocument.Parse(_handler.Requests[^1].Body);
                    var body = doc.RootElement.GetProperty("body").GetString()!;
                    order.Add(body.Split('\n')[1].Trim('*'));
                }
            }
            Assert.Equal(new[] { "تغلق قريبًا", "ممولة", "عادية" }, order);
        }

        [Fact]
        public async Task LeavesOpportunitiesOlderThanTwoDays()
        {
            await StartAsync();
            Add(1, _now.AddMinutes(1));
            _now = _now.AddDays(3);
            Assert.Equal(0, await Poster().PostNextAsync());
            Assert.Empty(_handler.Requests);
        }

        [Fact]
        public void ParsesChannelListShapes()
        {
            var plain = WhatsAppChannelPoster.ParseChannels("[{\"id\":\"1@newsletter\",\"name\":\"فرص\",\"role\":\"admin\",\"subscribers_count\":1200}]");
            Assert.Single(plain);
            Assert.Equal("1@newsletter", plain[0].Id);
            Assert.Equal(1200, plain[0].Subscribers);

            var wrapped = WhatsAppChannelPoster.ParseChannels("{\"newsletters\":[{\"id\":\"2@newsletter\",\"name\":\"x\"}],\"count\":1}");
            Assert.Equal("2@newsletter", Assert.Single(wrapped).Id);

            Assert.Empty(WhatsAppChannelPoster.ParseChannels("{\"error\":\"nope\"}"));
        }

        // ===== النشرة اليومية للجروبات =====

        private static string BodyOf(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("body").GetString()!;
        }

        private static string ToOf(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("to").GetString()!;
        }

        [Fact]
        public async Task DigestIsOffWithoutGroups()
        {
            Assert.False(Poster().GroupsEnabled);
            _now = new DateTime(2026, 12, 16, 16, 0, 0, DateTimeKind.Utc); // 7 مساءً بتوقيت مكة
            Add(1, _now.AddHours(-1));
            Assert.Equal(0, await Poster().PostDigestAsync());
            Assert.Empty(_handler.Requests);
        }

        [Fact]
        public async Task DigestWaitsForItsHourThenReachesOneGroupPerRunWithTheSameList()
        {
            _settings["WhatsApp:Groups"] = "111@g.us, 222@g.us";
            _settings["WhatsApp:ChannelUrl"] = "https://whatsapp.com/channel/abc";
            Add(1, _now.AddHours(-3), "منحة ألمانيا", FundingType.FullyFunded);
            Add(2, _now.AddHours(-2), "تدريب عن بعد");

            // 10 صباحًا بتوقيت مكة: قبل موعد النشرة (7 مساءً)
            Assert.True(Poster().GroupsEnabled);
            Assert.Equal(0, await Poster().PostDigestAsync());
            Assert.Empty(_handler.Requests);

            _now = new DateTime(2026, 12, 16, 16, 0, 0, DateTimeKind.Utc);
            Assert.Equal(1, await Poster().PostDigestAsync());
            Assert.Equal("111@g.us", ToOf(_handler.Requests[0].Body));
            var body = BodyOf(_handler.Requests[0].Body);
            Assert.Contains("*منحة ألمانيا*", body);
            Assert.Contains("*تدريب عن بعد*", body);
            Assert.Contains("https://x.test/o/1?utm_source=whatsapp-group", body);
            Assert.Contains("https://whatsapp.com/channel/abc", body);
            Assert.True(body.IndexOf("منحة ألمانيا", StringComparison.Ordinal) < body.IndexOf("تدريب عن بعد", StringComparison.Ordinal)); // الممولة أولًا

            // فرصة جديدة بعد تجهيز النشرة لا تغيّرها: الجروب الثاني يصله النص نفسه
            Add(3, _now.AddMinutes(1), "جديدة متأخرة");
            _now = _now.AddMinutes(20);
            Assert.Equal(1, await Poster().PostDigestAsync());
            Assert.Equal("222@g.us", ToOf(_handler.Requests[1].Body));
            Assert.Equal(body, BodyOf(_handler.Requests[1].Body));

            // مرة واحدة في اليوم
            _now = _now.AddMinutes(20);
            Assert.Equal(0, await Poster().PostDigestAsync());
            Assert.Equal(2, _handler.Requests.Count);
            var status = Poster().DigestStatus();
            Assert.Equal(2, status.SentToday.Count);
            Assert.Equal(new[] { 1, 2 }, status.OpportunityIds);

            // اليوم التالي: نشرة جديدة بفرص آخر 24 ساعة فقط
            _now = new DateTime(2026, 12, 17, 16, 0, 0, DateTimeKind.Utc);
            Assert.Equal(1, await Poster().PostDigestAsync());
            var next = BodyOf(_handler.Requests[2].Body);
            Assert.Contains("جديدة متأخرة", next);
            Assert.DoesNotContain("منحة ألمانيا", next);
        }

        [Fact]
        public async Task NoDigestOnADayWithNothingNew()
        {
            _settings["WhatsApp:Groups"] = "111@g.us";
            Add(1, _now.AddDays(-3));
            _now = new DateTime(2026, 12, 16, 16, 0, 0, DateTimeKind.Utc);
            Assert.Equal(0, await Poster().PostDigestAsync());
            Assert.Empty(_handler.Requests);
            Assert.NotNull(Poster().DigestStatus().Note);
        }

        [Fact]
        public async Task DigestKeepsTheSizeAndSkipsExpiredOrDrafts()
        {
            _settings["WhatsApp:Groups:0"] = "111@g.us"; // صيغة المصفوفة في JSON
            _settings["WhatsApp:DigestSize"] = "2";
            var today = _now.ToLocalTime().Date;
            Add(1, _now.AddHours(-5), "عادية");
            Add(2, _now.AddHours(-4), "ممولة", FundingType.FullyFunded);
            Add(3, _now.AddHours(-3), "تغلق قريبًا", endDate: today.AddDays(3));
            Add(4, _now.AddHours(-2), "منتهية", endDate: today.AddDays(-1));
            Add(5, _now.AddHours(-1), "مسودة", status: OpportunityStatus.Draft);

            _now = new DateTime(2026, 12, 16, 16, 0, 0, DateTimeKind.Utc);
            Assert.Equal(1, await Poster().PostDigestAsync());
            var body = BodyOf(_handler.Requests[0].Body);
            Assert.Contains("تغلق قريبًا", body);
            Assert.Contains("ممولة", body);
            Assert.DoesNotContain("عادية", body);
            Assert.DoesNotContain("منتهية", body);
            Assert.DoesNotContain("مسودة", body);
        }

        [Fact]
        public async Task FailedDigestIsRetriedForTheSameGroup()
        {
            _settings["WhatsApp:Groups"] = "111@g.us";
            Add(1, _now.AddHours(-1));
            _now = new DateTime(2026, 12, 16, 16, 0, 0, DateTimeKind.Utc);
            _handler.Status = HttpStatusCode.Forbidden;
            Assert.Equal(0, await Poster().PostDigestAsync());
            Assert.StartsWith("403", Poster().DigestStatus().LastError);

            _handler.Status = HttpStatusCode.OK;
            _now = _now.AddMinutes(20);
            Assert.Equal(1, await Poster().PostDigestAsync());
            Assert.Equal("111@g.us", ToOf(_handler.Requests[^1].Body));
            Assert.Null(Poster().DigestStatus().LastError);
        }

        [Fact]
        public async Task ChannelAndDigestShareTheStateWithoutLosingEachOther()
        {
            _settings["WhatsApp:Groups"] = "111@g.us";
            await StartAsync();
            Add(1, _now.AddMinutes(1));
            _now = new DateTime(2026, 12, 16, 16, 0, 0, DateTimeKind.Utc);
            Assert.Equal(1, await Poster().PostNextAsync());
            Assert.Equal(1, await Poster().PostDigestAsync());
            Assert.Equal(1, Poster().Status().PostedToday);
            Assert.Single(Poster().DigestStatus().SentToday);
        }

        [Fact]
        public void ParsesGroupListShapes()
        {
            var wrapped = WhatsAppChannelPoster.ParseGroups("{\"groups\":[{\"id\":\"1@g.us\",\"name\":\"منح\",\"participants\":[{},{},{}]}],\"count\":1}");
            var g = Assert.Single(wrapped);
            Assert.Equal("1@g.us", g.Id);
            Assert.Equal("منح", g.Name);
            Assert.Equal(3, g.Participants);

            var plain = WhatsAppChannelPoster.ParseGroups("[{\"id\":\"2@g.us\",\"subject\":\"x\",\"size\":40}]");
            Assert.Equal(40, Assert.Single(plain).Participants);
            Assert.Empty(WhatsAppChannelPoster.ParseGroups("{\"error\":\"nope\"}"));
        }

        public void Dispose()
        {
            _db.Dispose();
            _connection.Dispose();
            try { Directory.Delete(_root, true); } catch { }
        }

        private sealed record Sent(string Url, string? Auth, string Body);

        private sealed class FakeHandler : HttpMessageHandler
        {
            public List<Sent> Requests { get; } = new();
            public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
                Requests.Add(new Sent(request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), body));
                return new HttpResponseMessage(Status) { Content = new StringContent("{\"sent\":true}") };
            }
        }

        private sealed class FakeFactory : IHttpClientFactory
        {
            private readonly HttpMessageHandler _handler;
            public FakeFactory(HttpMessageHandler handler) => _handler = handler;
            public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
        }

        private sealed class FakeEnv : Microsoft.AspNetCore.Hosting.IWebHostEnvironment
        {
            public FakeEnv(string root) { ContentRootPath = root; WebRootPath = Path.Combine(root, "wwwroot"); }
            public string WebRootPath { get; set; }
            public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
            public string ApplicationName { get; set; } = "tests";
            public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
            public string ContentRootPath { get; set; }
            public string EnvironmentName { get; set; } = "Development";
        }
    }
}
