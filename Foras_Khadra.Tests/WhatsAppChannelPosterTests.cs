using System.Net;
using System.Text.Json;
using Foras_Khadra.Data;
using Foras_Khadra.Models;
using Foras_Khadra.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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

        private readonly FakeEmailQueue _emails = new();
        private readonly MemoryCache _cache = new(new MemoryCacheOptions());

        private WhatsAppChannelPoster Poster()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(_settings).Build();
            return new WhatsAppChannelPoster(_db, new FakeFactory(_handler), config, new FakeEnv(_root), NullLogger<WhatsAppChannelPoster>.Instance,
                _emails, Options.Create(new MailSettings { ContactTo = "team@test.local" }), _cache)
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
            _settings["WhatsApp:ChannelUrl"] = "https://whatsapp.com/channel/abc123";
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
            Assert.Contains("https://whatsapp.com/channel/abc123", body);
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

        // ===== تقوية النشر حين يفشل الإرسال =====

        private const string FourGroups = "111@g.us, 222@g.us, 333@g.us, 444@g.us";

        // 7 مساءً بتوقيت مكة: موعد النشرة
        private static readonly DateTime DigestTime = new(2026, 12, 16, 16, 0, 0, DateTimeKind.Utc);

        [Fact]
        public async Task FailingFirstGroupDoesNotBlockTheOthersAndIsLeftAfterThreeAttempts()
        {
            _settings["WhatsApp:Groups"] = FourGroups;
            Add(1, _now.AddHours(-1));
            _handler.StatusFor = (_, body) => ToOf(body) == "111@g.us" ? HttpStatusCode.Forbidden : HttpStatusCode.OK;
            _now = DigestTime;

            var sentTo = new List<string>();
            for (var k = 0; k < 8; k++)
            {
                var before = _handler.Requests.Count;
                await Poster().PostDigestAsync();
                if (_handler.Requests.Count > before) sentTo.Add(ToOf(_handler.Requests[^1].Body));
                _now = _now.AddMinutes(20);
            }

            // الأول يفشل فيُؤجَّل، فتصل النشرة 222 ثم 333 ثم 444، ثم يُعاد 111 مرتين ويُترك
            Assert.Equal(new[] { "111@g.us", "222@g.us", "333@g.us", "444@g.us", "111@g.us", "111@g.us" }, sentTo);

            var status = Poster().DigestStatus();
            Assert.Equal(new[] { "222@g.us", "333@g.us", "444@g.us" }, status.SentToday);
            var results = status.GroupResults!.ToDictionary(r => r.GroupId);
            Assert.Equal(WhatsAppGroupDigestState.GaveUp, results["111@g.us"].State);
            Assert.Equal(3, results["111@g.us"].Attempts);
            Assert.StartsWith("403", results["111@g.us"].Error);
            Assert.Equal(WhatsAppGroupDigestState.Sent, results["222@g.us"].State);
            Assert.Null(results["222@g.us"].Error);
            // 1 ثم نجاح ثم 2 متتاليان: لم يدخل الانتظار
            Assert.Null(status.RetryAfter);

            // ترك الجروب يرسل تنبيهًا واحدًا
            var alert = Assert.Single(_emails.Sent);
            Assert.Equal("team@test.local", alert.To);
            Assert.Contains("111@g.us", alert.Html);

            // اليوم التالي يبدأ من جديد للجروب المتروك
            Add(2, new DateTime(2026, 12, 17, 15, 0, 0, DateTimeKind.Utc));
            _now = DigestTime.AddDays(1);
            _handler.StatusFor = null;
            Assert.Equal(1, await Poster().PostDigestAsync());
            Assert.Equal("111@g.us", ToOf(_handler.Requests[^1].Body));
            Assert.All(Poster().DigestStatus().GroupResults!, r => Assert.NotEqual(WhatsAppGroupDigestState.GaveUp, r.State));
        }

        [Fact]
        public async Task AGroupThatAlwaysFailsNeverBlocksTheOthersOnLaterDays()
        {
            _settings["WhatsApp:Groups"] = FourGroups;
            _handler.StatusFor = (_, body) => ToOf(body) == "111@g.us" ? HttpStatusCode.Forbidden : HttpStatusCode.OK;

            // ثلاثة أيام متتالية: الجروب الأول يفشل كل مرة، والثلاثة الباقية تأخذ نشرتها كل يوم
            for (var d = 0; d < 3; d++)
            {
                Add(10 + d, DigestTime.AddDays(d).AddHours(-1));
                _now = DigestTime.AddDays(d);
                for (var k = 0; k < 8; k++) { await Poster().PostDigestAsync(); _now = _now.AddMinutes(20); }

                var status = Poster().DigestStatus();
                Assert.Equal(new[] { "222@g.us", "333@g.us", "444@g.us" }, status.SentToday);
                Assert.Null(status.RetryAfter);
            }
        }

        [Fact]
        public async Task DigestStatusShowsPendingAndFailedGroups()
        {
            _settings["WhatsApp:Groups"] = "111@g.us, 222@g.us";
            Add(1, _now.AddHours(-1));
            _handler.StatusFor = (_, body) => ToOf(body) == "111@g.us" ? HttpStatusCode.InternalServerError : HttpStatusCode.OK;
            _now = DigestTime;
            Assert.Equal(0, await Poster().PostDigestAsync());

            var results = Poster().DigestStatus().GroupResults!;
            Assert.Equal(WhatsAppGroupDigestState.Failed, results[0].State);
            Assert.Equal(1, results[0].Attempts);
            Assert.Equal(WhatsAppGroupDigestState.Pending, results[1].State);
            Assert.Equal(0, results[1].Attempts);
        }

        [Fact]
        public async Task ChannelBacksOffAfterThreeFailuresAndRecoversOnSuccess()
        {
            // المهلات تتجاوز 11 ليلًا بتوقيت مكة؛ نوقف الهدوء الليلي كي لا يختلط بالانتظار
            _settings["WhatsApp:QuietFromHour"] = "0";
            _settings["WhatsApp:QuietUntilHour"] = "0";
            await StartAsync();
            Add(1, _now.AddMinutes(1));
            _handler.Status = HttpStatusCode.InternalServerError;

            for (var k = 0; k < 3; k++) { _now = _now.AddMinutes(20); Assert.Equal(0, await Poster().PostNextAsync()); }
            Assert.Equal(3, _handler.Requests.Count);
            var lastFailure = _now;
            var status = Poster().Status();
            Assert.Equal(3, status.ConsecutiveFailures);
            Assert.Equal(lastFailure + WhatsAppChannelPoster.BackoffDelay, status.RetryAfter);

            // داخل مهلة الست ساعات: لا طلبات
            for (var k = 0; k < 10; k++) { _now = _now.AddMinutes(20); await Poster().PostNextAsync(); }
            Assert.Equal(3, _handler.Requests.Count);

            // بعد المهلة: محاولة واحدة، تفشل فتعود المهلة
            _now = lastFailure + WhatsAppChannelPoster.BackoffDelay;
            Assert.Equal(0, await Poster().PostNextAsync());
            Assert.Equal(4, _handler.Requests.Count);
            _now = _now.AddMinutes(20);
            await Poster().PostNextAsync();
            Assert.Equal(4, _handler.Requests.Count);

            // أول نجاح يعيد الوضع العادي
            _handler.Status = HttpStatusCode.OK;
            _now = _now.AddHours(6);
            Assert.Equal(1, await Poster().PostNextAsync());
            status = Poster().Status();
            Assert.Equal(0, status.ConsecutiveFailures);
            Assert.Null(status.RetryAfter);
            Assert.Null(status.LastError);
        }

        [Fact]
        public async Task DigestBacksOffAcrossGroupsAndRecoversOnSuccess()
        {
            _settings["WhatsApp:Groups"] = FourGroups;
            Add(1, _now.AddHours(-1));
            _handler.Status = HttpStatusCode.Unauthorized;
            _now = DigestTime;

            for (var k = 0; k < 8; k++) { await Poster().PostDigestAsync(); _now = _now.AddMinutes(20); }
            // الإخفاقات تُعدّ عبر الجروبات: يتوقف بعد 3 طلبات لا بعد 4×3
            Assert.Equal(3, _handler.Requests.Count);
            var status = Poster().DigestStatus();
            Assert.Equal(3, status.ConsecutiveFailures);
            Assert.Equal(DigestTime.AddMinutes(40) + WhatsAppChannelPoster.BackoffDelay, status.RetryAfter);
            Assert.Single(_emails.Sent); // تنبيه واحد عند دخول الانتظار

            // اليوم التالي بعد انتهاء المهلة: ينجح فيصفَر العدّاد ويتابع الجروبات
            Add(2, new DateTime(2026, 12, 17, 15, 0, 0, DateTimeKind.Utc));
            _handler.Status = HttpStatusCode.OK;
            _now = DigestTime.AddDays(1);
            Assert.Equal(1, await Poster().PostDigestAsync());
            status = Poster().DigestStatus();
            Assert.Equal(0, status.ConsecutiveFailures);
            Assert.Null(status.RetryAfter);
            _now = _now.AddMinutes(20);
            Assert.Equal(1, await Poster().PostDigestAsync());
            Assert.Equal(2, Poster().DigestStatus().SentToday.Count);
        }

        [Fact]
        public async Task ChannelAlertIsQueuedOncePerDayWithoutTheToken()
        {
            await StartAsync();
            Add(1, _now.AddMinutes(1));
            _handler.Status = HttpStatusCode.Unauthorized;
            _handler.ResponseBody = "{\"error\":\"invalid token test-token\"}";

            for (var k = 0; k < 3; k++) { _now = _now.AddMinutes(20); await Poster().PostNextAsync(); }
            var alert = Assert.Single(_emails.Sent);
            Assert.Equal("team@test.local", alert.To);
            Assert.Contains("واتساب", alert.Subject);
            Assert.Contains("https://x.test/Admin/WhatsAppChannel", alert.Html);
            Assert.Contains("401", alert.Html);
            Assert.DoesNotContain("test-token", alert.Html);
            Assert.DoesNotContain("test-token", Poster().Status().LastError);
            Assert.DoesNotContain("test-token", File.ReadAllText(Path.Combine(_root, "App_Data", "whatsapp-state.json")));

            // فشل آخر في اليوم نفسه بعد المهلة: لا بريد ثانٍ
            _now = _now.Add(WhatsAppChannelPoster.BackoffDelay);
            await Poster().PostNextAsync();
            Assert.Equal(4, _handler.Requests.Count);
            Assert.Single(_emails.Sent);

            // اليوم التالي وما زال يفشل: بريد واحد جديد
            _now = new DateTime(2026, 12, 17, 7, 30, 0, DateTimeKind.Utc);
            await Poster().PostNextAsync();
            Assert.Equal(5, _handler.Requests.Count);
            Assert.Equal(2, _emails.Sent.Count);
        }

        [Fact]
        public async Task AMailFailureDoesNotStopPosting()
        {
            _emails.Throw = true;
            await StartAsync();
            Add(1, _now.AddMinutes(1));
            _handler.Status = HttpStatusCode.InternalServerError;
            for (var k = 0; k < 3; k++) { _now = _now.AddMinutes(20); Assert.Equal(0, await Poster().PostNextAsync()); }
            Assert.Equal(3, Poster().Status().ConsecutiveFailures);

            _handler.Status = HttpStatusCode.OK;
            _now = _now.Add(WhatsAppChannelPoster.BackoffDelay);
            Assert.Equal(1, await Poster().PostNextAsync());
        }

        [Fact]
        public async Task OldStateFileWithoutTheNewFieldsStillLoads()
        {
            _settings["WhatsApp:Groups"] = "111@g.us, 222@g.us";
            Add(1, _now.AddHours(-1));
            Add(2, DigestTime.AddMinutes(-10));
            Directory.CreateDirectory(Path.Combine(_root, "App_Data"));
            // الشكل كما كتبته النسخة الحية c64d998
            File.WriteAllText(Path.Combine(_root, "App_Data", "whatsapp-state.json"),
                "{\"StartedAt\":\"2026-12-16T06:00:00Z\",\"LastPostedAt\":\"2026-12-16T07:00:00Z\",\"Day\":\"2026-12-16\",\"PostedToday\":1," +
                "\"PostedIds\":[1],\"LastError\":\"500: old\",\"LastErrorAt\":\"2026-12-16T07:30:00Z\"," +
                "\"DigestDay\":\"2026-12-16\",\"DigestIds\":[1],\"DigestSentTo\":[\"111@g.us\"],\"DigestNote\":null," +
                "\"DigestError\":null,\"DigestErrorAt\":null}");
            _now = DigestTime;

            var status = Poster().Status();
            Assert.Equal(1, status.PostedToday);
            Assert.Equal(0, status.ConsecutiveFailures);
            Assert.Null(status.RetryAfter);
            var digest = Poster().DigestStatus();
            Assert.Equal(new[] { "111@g.us" }, digest.SentToday);
            Assert.Equal(WhatsAppGroupDigestState.Sent, digest.GroupResults![0].State);
            Assert.Equal(WhatsAppGroupDigestState.Pending, digest.GroupResults[1].State);

            Assert.Equal(1, await Poster().PostDigestAsync());
            Assert.Equal("222@g.us", ToOf(_handler.Requests[^1].Body));
            Assert.Equal(1, await Poster().PostNextAsync());
            Assert.Equal(2, Poster().Status().PostedToday);
        }

        [Fact]
        public void ParsesTheHealthStatusDefensively()
        {
            Assert.Equal("AUTH", WhatsAppChannelPoster.ParseHealthStatus("{\"status\":{\"code\":4,\"text\":\"AUTH\"},\"uptime\":100}"));
            Assert.True(WhatsAppChannelPoster.IsLinkedStatus("AUTH"));
            Assert.Equal("QR", WhatsAppChannelPoster.ParseHealthStatus("{\"status\":{\"code\":2,\"text\":\"QR\"}}"));
            Assert.False(WhatsAppChannelPoster.IsLinkedStatus("QR"));
            Assert.Equal("AUTH", WhatsAppChannelPoster.ParseHealthStatus("{\"status\":\"AUTH\"}"));
            Assert.Equal("4", WhatsAppChannelPoster.ParseHealthStatus("{\"status\":{\"code\":4}}"));

            foreach (var garbage in new[] { "", "not json", "[]", "{}", "{\"status\":null}", "{\"status\":[1]}", "{\"status\":{\"text\":\"\"}}", "\"AUTH\"", "{\"status\":" })
                Assert.Null(WhatsAppChannelPoster.ParseHealthStatus(garbage));
            Assert.False(WhatsAppChannelPoster.IsLinkedStatus(null));
        }

        [Fact]
        public async Task HealthAsksWhapiAndNeverThrows()
        {
            _handler.ResponseBody = "{\"status\":{\"code\":4,\"text\":\"AUTH\"}}";
            var linked = await Poster().HealthAsync();
            Assert.True(linked.Linked);
            Assert.Equal("AUTH", linked.Status);
            Assert.Equal("https://gate.whapi.cloud/health", _handler.Requests[^1].Url);
            Assert.Equal("Bearer test-token", _handler.Requests[^1].Auth);

            _handler.ResponseBody = "{\"status\":{\"code\":2,\"text\":\"QR\"}}";
            var qr = await Poster().HealthAsync();
            Assert.False(qr.Linked);
            Assert.Equal("QR", qr.Status);

            _handler.ResponseBody = "<html>oops</html>";
            var garbage = await Poster().HealthAsync();
            Assert.False(garbage.Linked);
            Assert.Null(garbage.Status);
            Assert.NotNull(garbage.Error);

            _handler.Status = HttpStatusCode.Unauthorized;
            _handler.ResponseBody = "{\"error\":\"bad test-token\"}";
            var refused = await Poster().HealthAsync();
            Assert.False(refused.Linked);
            Assert.StartsWith("Whapi 401", refused.Error);
            Assert.DoesNotContain("test-token", refused.Error);

            _handler.Throw = true;
            var down = await Poster().HealthAsync();
            Assert.False(down.Linked);
            Assert.Contains("HttpRequestException", down.Error);

            _settings["WhatsApp:Whapi:Token"] = "";
            var count = _handler.Requests.Count;
            var off = await Poster().HealthAsync();
            Assert.Null(off.Status);
            Assert.Equal(count, _handler.Requests.Count);
        }

        [Fact]
        public async Task AdminPageGatewayReadsAreCachedForTenMinutes()
        {
            _handler.ResponseBody = "{\"status\":{\"text\":\"AUTH\"}}";
            var first = await Poster().GatewaySnapshotAsync();
            Assert.Equal(3, _handler.Requests.Count); // القنوات والجروبات وحالة الربط
            Assert.True(first.Health.Linked);

            var again = await Poster().GatewaySnapshotAsync();
            Assert.Equal(3, _handler.Requests.Count);
            Assert.Same(first, again);

            await Poster().GatewaySnapshotAsync(refresh: true);
            Assert.Equal(6, _handler.Requests.Count);
        }

        [Fact]
        public async Task TheSweepPathNeverCallsHealth()
        {
            _settings["WhatsApp:Groups"] = "111@g.us";
            await StartAsync();
            Add(1, _now.AddMinutes(1));
            _now = DigestTime;
            await Poster().PostNextAsync();
            await Poster().PostDigestAsync();
            Assert.NotEmpty(_handler.Requests);
            Assert.DoesNotContain(_handler.Requests, r => r.Url.Contains("/health"));
        }

        public void Dispose()
        {
            _db.Dispose();
            _connection.Dispose();
            _cache.Dispose();
            try { Directory.Delete(_root, true); } catch { }
        }

        private sealed record Sent(string Url, string? Auth, string Body);

        private sealed class FakeEmailQueue : IEmailQueue
        {
            public bool Throw { get; set; }
            public List<(string To, string Subject, string Html)> Sent { get; } = new();
            public void Enqueue(string to, string subject, string htmlBody)
            {
                if (Throw) throw new InvalidOperationException("mail down");
                Sent.Add((to, subject, htmlBody));
            }
        }

        private sealed class FakeHandler : HttpMessageHandler
        {
            public List<Sent> Requests { get; } = new();
            public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
            /// <summary>حالة الرد حسب (الرابط، جسم الطلب)؛ إن لم تُضبط فـ Status.</summary>
            public Func<string, string, HttpStatusCode>? StatusFor { get; set; }
            public string ResponseBody { get; set; } = "{\"sent\":true}";
            public bool Throw { get; set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
                var url = request.RequestUri!.ToString();
                Requests.Add(new Sent(url, request.Headers.Authorization?.ToString(), body));
                if (Throw) throw new HttpRequestException("connection refused");
                return new HttpResponseMessage(StatusFor?.Invoke(url, body) ?? Status) { Content = new StringContent(ResponseBody) };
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
