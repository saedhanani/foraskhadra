using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Foras_Khadra.Data;
using Foras_Khadra.Helpers;
using Foras_Khadra.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Foras_Khadra.Services
{
    /// <summary>
    /// قناة واتساب آلية عبر Whapi.Cloud (بوابة غير رسمية: رقم ثانٍ مربوط كجهاز «واتساب ويب» ومشرف في القناة).
    /// معطَّل ما لم تُضبط WhatsApp:Whapi:Token وWhatsApp:ChannelId (مثل 120363…@newsletter).
    /// النشر هادئ عمدًا لتقليل خطر حظر الرقم: منشور واحد في الدورة، بفاصل أدنى بين المنشورات، وسقف يومي،
    /// ولا نشر ليلًا بتوقيت الوطن العربي. الحالة في App_Data/whatsapp-state.json.
    /// </summary>
    public interface IWhatsAppChannelPoster
    {
        bool Enabled { get; }
        /// <summary>ينشر فرصة واحدة على الأكثر إن سمحت القواعد. يعيد 1 إن نشر و0 إن لم ينشر.</summary>
        Task<int> PostNextAsync(CancellationToken ct = default);
        /// <summary>القنوات التي يديرها الرقم المربوط (لمعرفة معرّف القناة من لوحة الإدارة).</summary>
        Task<IReadOnlyList<WhatsAppChannelInfo>> ListChannelsAsync(CancellationToken ct = default);
        WhatsAppPosterStatus Status();

        /// <summary>النشرة اليومية للجروبات: مضبوطة إن وُجد الرمز وWhatsApp:Groups.</summary>
        bool GroupsEnabled { get; }
        /// <summary>يرسل النشرة اليومية إلى جروب واحد على الأكثر في الدورة (تباعد بين الجروبات). يعيد 1 إن أرسل.</summary>
        Task<int> PostDigestAsync(CancellationToken ct = default);
        /// <summary>الجروبات التي فيها الرقم المربوط (لمعرفة معرّفاتها من لوحة الإدارة).</summary>
        Task<IReadOnlyList<WhatsAppGroupInfo>> ListGroupsAsync(CancellationToken ct = default);
        WhatsAppDigestStatus DigestStatus();

        /// <summary>حالة ربط الرقم في Whapi (GET /health). لا يرمي استثناءً. لا يُستدعى من الدورة الدورية: الحصة لا تحتمل.</summary>
        Task<WhatsAppHealth> HealthAsync(CancellationToken ct = default);
        /// <summary>
        /// قراءات صفحة الإدارة من Whapi (القنوات والجروبات وحالة الربط)، محفوظة 10 دقائق كي لا يستهلك تحديث الصفحة
        /// حصة الطلبات الشهرية. refresh يتجاوز الحفظ.
        /// </summary>
        Task<WhatsAppGatewaySnapshot> GatewaySnapshotAsync(bool refresh = false, CancellationToken ct = default);
    }

    public sealed record WhatsAppChannelInfo(string Id, string Name, string? Role, int? Subscribers);

    public sealed record WhatsAppGroupInfo(string Id, string Name, int? Participants);

    /// <summary>حالة الربط كما أعادتها Whapi: Status = AUTH يعني أن الرقم مربوط. Error إن تعذّر السؤال.</summary>
    public sealed record WhatsAppHealth(bool Linked, string? Status, string? Error);

    public sealed record WhatsAppGatewaySnapshot(IReadOnlyList<WhatsAppChannelInfo> Channels, string? ChannelsError,
        IReadOnlyList<WhatsAppGroupInfo> Groups, string? GroupsError, WhatsAppHealth Health, DateTime FetchedAt);

    public enum WhatsAppGroupDigestState
    {
        /// <summary>لم يصله شيء بعد اليوم ولم تفشل معه محاولة.</summary>
        Pending,
        Sent,
        /// <summary>فشلت محاولة أو أكثر وستُعاد (أقل من 3 محاولات اليوم).</summary>
        Failed,
        /// <summary>فشلت 3 محاولات اليوم فتُرك حتى الغد.</summary>
        GaveUp,
    }

    public sealed record WhatsAppGroupDigestResult(string GroupId, WhatsAppGroupDigestState State, int Attempts, string? Error);

    public sealed record WhatsAppDigestStatus(bool Enabled, IReadOnlyList<string> Groups, int DigestHour, int DigestSize,
        string? Day, IReadOnlyList<string> SentToday, IReadOnlyList<int> OpportunityIds, string? Note, string? LastError, DateTime? LastErrorAt,
        IReadOnlyList<WhatsAppGroupDigestResult>? GroupResults = null, int ConsecutiveFailures = 0, DateTime? RetryAfter = null);

    public sealed record WhatsAppPosterStatus(bool Enabled, string? ChannelId, DateTime? StartedAt, DateTime? LastPostedAt,
        int PostedToday, int MaxPerDay, int MinGapMinutes, int LastOpportunityId, string? LastError, DateTime? LastErrorAt,
        int QuietFromHour = WhatsAppChannelPoster.DefaultQuietFromHour, int QuietUntilHour = WhatsAppChannelPoster.DefaultQuietUntilHour,
        int ConsecutiveFailures = 0, DateTime? RetryAfter = null);

    public class WhatsAppChannelPoster : IWhatsAppChannelPoster
    {
        public const string HttpClientName = "whapi";
        public const string ApiBase = "https://gate.whapi.cloud";
        /// <summary>فرصة لم تُنشر خلال هذه المدة من نشرها في الموقع تُترك: القناة للجديد لا للمتأخر.</summary>
        public static readonly TimeSpan MaxAge = TimeSpan.FromHours(48);
        /// <summary>توقيت الوطن العربي المعتمد للهدوء الليلي (مكة، UTC+3).</summary>
        public static readonly TimeSpan ArabOffset = TimeSpan.FromHours(3);
        public const int DefaultQuietFromHour = 23;   // من 11 ليلًا
        public const int DefaultQuietUntilHour = 10;  // حتى 10 صباحًا

        /// <summary>
        /// بعد هذا العدد من الإخفاقات المتتالية ينتظر الناشر BackoffDelay بين المحاولات (القناة والنشرة كلٌّ على حدة):
        /// الخطة المجانية في Whapi 1,000 طلب في الشهر، والمحاولة كل 20 دقيقة تستهلك نحو 40 طلبًا فاشلًا في اليوم.
        /// </summary>
        public const int FailuresBeforeBackoff = 3;
        public static readonly TimeSpan BackoffDelay = TimeSpan.FromHours(6);
        /// <summary>جروب يفشل هذا العدد من المرات في يوم واحد يُترك حتى الغد.</summary>
        public const int MaxGroupAttemptsPerDay = 3;
        /// <summary>مدة حفظ قراءات صفحة الإدارة من Whapi.</summary>
        public static readonly TimeSpan GatewayCacheDuration = TimeSpan.FromMinutes(10);
        private const string GatewayCacheKey = "whatsapp:gateway-snapshot";

        private readonly ApplicationDbContext _db;
        private readonly IHttpClientFactory _http;
        private readonly IConfiguration _config;
        private readonly IWebHostEnvironment _env;
        private readonly ILogger<WhatsAppChannelPoster> _log;
        private readonly IEmailQueue? _emails;
        private readonly MailSettings? _mail;
        private readonly IMemoryCache? _cache;

        /// <summary>للاختبارات: الوقت الحالي بالتوقيت العالمي.</summary>
        public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

        public WhatsAppChannelPoster(ApplicationDbContext db, IHttpClientFactory http, IConfiguration config, IWebHostEnvironment env, ILogger<WhatsAppChannelPoster> log,
            IEmailQueue? emails = null, IOptions<MailSettings>? mail = null, IMemoryCache? cache = null)
        {
            _db = db;
            _http = http;
            _config = config;
            _env = env;
            _log = log;
            _emails = emails;
            _mail = mail?.Value;
            _cache = cache;
        }

        private string? Token => _config["WhatsApp:Whapi:Token"];
        private string? Channel => _config["WhatsApp:ChannelId"]?.Trim();
        private string SiteUrl => (_config["Site:BaseUrl"] ?? "https://www.foraskhadra.com").TrimEnd('/');
        public int MaxPerDay => Math.Clamp(_config.GetValue("WhatsApp:MaxPerDay", 6), 1, 20);
        public int MinGapMinutes => Math.Clamp(_config.GetValue("WhatsApp:MinGapMinutes", 60), 15, 24 * 60);
        public bool Enabled => !string.IsNullOrWhiteSpace(Token) && !string.IsNullOrWhiteSpace(Channel);

        /// <summary>
        /// WhatsApp:Groups مصفوفة معرّفات (…@g.us) أو نص مفصول بفواصل. الخطة المجانية في Whapi تسمح بـ5 محادثات
        /// في الشهر، والقناة واحدة منها، فيبقى 4 جروبات.
        /// </summary>
        public IReadOnlyList<string> Groups
        {
            get
            {
                var section = _config.GetSection("WhatsApp:Groups");
                var raw = section.Value != null
                    ? section.Value.Split(',', ';')
                    : section.GetChildren().Select(c => c.Value ?? "");
                return raw.Select(g => g.Trim()).Where(g => g.Length > 0).Distinct().ToList();
            }
        }
        /// <summary>ساعة النشرة بتوقيت مكة (الافتراضي 7 مساءً).</summary>
        public int DigestHour => QuietFromHour == QuietUntilHour
            ? Math.Clamp(_config.GetValue("WhatsApp:DigestHour", 19), 0, 23)
            : Math.Clamp(_config.GetValue("WhatsApp:DigestHour", 19), Math.Min(QuietUntilHour, QuietFromHour), 23);

        /// <summary>
        /// الهدوء الليلي بتوقيت مكة: WhatsApp:QuietFromHour (23) حتى WhatsApp:QuietUntilHour (10).
        /// إن تساوت الساعتان فلا هدوء (للتجربة).
        /// </summary>
        public int QuietFromHour => Math.Clamp(_config.GetValue("WhatsApp:QuietFromHour", DefaultQuietFromHour), 0, 23);
        public int QuietUntilHour => Math.Clamp(_config.GetValue("WhatsApp:QuietUntilHour", DefaultQuietUntilHour), 0, 23);
        public int DigestSize => Math.Clamp(_config.GetValue("WhatsApp:DigestSize", 5), 1, 10);
        /// <summary>رابط دعوة قناة واتساب يُضاف في آخر النشرة (اختياري).</summary>
        /// <summary>رابط القناة في آخر النشرة: من الإعدادات، وإلا رابط أزرار «تابعنا» نفسه.</summary>
        private string? ChannelUrl => Helpers.FollowLinks.From(_config).WhatsApp;
        public bool GroupsEnabled => !string.IsNullOrWhiteSpace(Token) && Groups.Count > 0;

        private string StatePath => Path.Combine(_env.ContentRootPath, "App_Data", "whatsapp-state.json");

        internal sealed class State
        {
            public DateTime? StartedAt { get; set; }
            public DateTime? LastPostedAt { get; set; }
            public string? Day { get; set; }
            public int PostedToday { get; set; }
            public List<int> PostedIds { get; set; } = new();
            public string? LastError { get; set; }
            public DateTime? LastErrorAt { get; set; }

            // النشرة اليومية للجروبات
            public string? DigestDay { get; set; }
            public List<int> DigestIds { get; set; } = new();
            public List<string> DigestSentTo { get; set; } = new();
            public string? DigestNote { get; set; }
            public string? DigestError { get; set; }
            public DateTime? DigestErrorAt { get; set; }

            // أُضيفت لاحقًا: لكل منها قيمة افتراضية آمنة فيُقرأ ملف الحالة القديم كما هو
            /// <summary>إخفاقات النشر في القناة المتتالية (يصفّرها أول نجاح).</summary>
            public int ChannelFailures { get; set; }
            /// <summary>إخفاقات النشرة المتتالية عبر الجروبات كلها (يصفّرها أول نجاح، ويصفّرها اليوم الجديد).</summary>
            public int DigestFailures { get; set; }
            /// <summary>وقت آخر إخفاق للنشرة في يومها (تُحسب منه مهلة الانتظار).</summary>
            public DateTime? DigestLastFailureAt { get; set; }
            /// <summary>محاولات اليوم الفاشلة لكل جروب، وآخر خطأ له: تُصفَّر مع DigestDay الجديد.</summary>
            public Dictionary<string, int> DigestAttempts { get; set; } = new();
            public Dictionary<string, string> DigestGroupErrors { get; set; } = new();
            /// <summary>يوم الوطن العربي الذي أُرسل فيه بريد التنبيه (واحد في اليوم لكلٍّ منهما).</summary>
            public string? ChannelAlertDay { get; set; }
            public string? DigestAlertDay { get; set; }
        }

        private static bool InBackoff(int failures, DateTime? lastFailureAt, DateTime nowUtc) =>
            failures >= FailuresBeforeBackoff && lastFailureAt.HasValue && nowUtc - lastFailureAt.Value < BackoffDelay;

        private static DateTime? RetryAfter(int failures, DateTime? lastFailureAt) =>
            failures >= FailuresBeforeBackoff && lastFailureAt.HasValue ? lastFailureAt.Value + BackoffDelay : null;

        /// <summary>يوم الوطن العربي (UTC+3) الذي يُحسب عليه السقف اليومي.</summary>
        public static string ArabDay(DateTime utc) => (utc + ArabOffset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        public bool IsQuietHour(DateTime utc) => IsQuietHour(utc, QuietFromHour, QuietUntilHour);

        public static bool IsQuietHour(DateTime utc, int from, int until)
        {
            if (from == until) return false;
            var h = (utc + ArabOffset).Hour;
            return from > until ? h >= from || h < until : h >= from && h < until;
        }

        public async Task<int> PostNextAsync(CancellationToken ct = default)
        {
            if (!Enabled) return 0;

            var nowUtc = UtcNow();
            var state = LoadState();

            // أول تشغيل: لا نغرق القناة بالأرشيف — نبدأ مما يُنشر من الآن
            if (state.StartedAt == null)
            {
                state.StartedAt = nowUtc;
                SaveState(state);
                return 0;
            }

            var day = ArabDay(nowUtc);
            if (state.Day != day) { state.Day = day; state.PostedToday = 0; }

            if (IsQuietHour(nowUtc)) return 0;
            if (state.PostedToday >= MaxPerDay) return 0;
            if (state.LastPostedAt.HasValue && nowUtc - state.LastPostedAt.Value < TimeSpan.FromMinutes(MinGapMinutes)) return 0;
            // بعد 3 إخفاقات متتالية: محاولة كل 6 ساعات فقط حفاظًا على حصة الطلبات
            if (InBackoff(state.ChannelFailures, state.LastErrorAt, nowUtc)) return 0;

            var next = await PickNextAsync(state, nowUtc, ct);
            if (next == null) { SaveState(state); return 0; }

            var (ok, error) = await SendTextAsync(Channel!, Format(next), ct);
            if (!ok)
            {
                state.LastError = error;
                state.LastErrorAt = nowUtc;
                state.ChannelFailures++;
                if (state.ChannelFailures >= FailuresBeforeBackoff && state.ChannelAlertDay != day)
                {
                    if (TrySendAlert("تنبيه: النشر في قناة واتساب متعثّر",
                            $"فشل النشر في قناة واتساب {state.ChannelFailures} مرات متتالية، فصار الموقع يحاول مرة كل {BackoffDelay.TotalHours:0} ساعات فقط حتى ينجح.",
                            error))
                        state.ChannelAlertDay = day;
                }
                SaveState(state);
                return 0; // نعيد المحاولة في الدورة القادمة (أو بعد مهلة الانتظار)
            }

            state.PostedIds.Add(next.Id);
            if (state.PostedIds.Count > 500) state.PostedIds.RemoveRange(0, state.PostedIds.Count - 500);
            state.LastPostedAt = nowUtc;
            state.PostedToday++;
            state.LastError = null;
            state.LastErrorAt = null;
            state.ChannelFailures = 0;
            SaveState(state);
            return 1;
        }

        /// <summary>
        /// الأولوية حين تكثر الفرص على السقف اليومي: ما يقترب موعده (خلال 10 أيام) ثم الممولة بالكامل ثم الأقدم نشرًا.
        /// PublishDate في قاعدة البيانات بتوقيت الخادم المحلي، فنقارنه بالوقت المحلي.
        /// </summary>
        private async Task<Opportunity?> PickNextAsync(State state, DateTime nowUtc, CancellationToken ct)
        {
            var nowLocal = nowUtc.ToLocalTime();
            var startedLocal = state.StartedAt!.Value.ToLocalTime();
            var oldest = nowLocal - MaxAge;
            var since = startedLocal > oldest ? startedLocal : oldest;
            var today = nowLocal.Date;
            var posted = state.PostedIds.ToHashSet();

            var candidates = await _db.Opportunities.AsNoTracking()
                .Where(o => o.Status == OpportunityStatus.Published && o.PublishDate > since && o.PublishDate <= nowLocal
                    && (o.DeadlineType != DeadlineType.SpecificDate || o.EndDate == null || o.EndDate >= today))
                .OrderBy(o => o.PublishDate)
                .Take(100)
                .ToListAsync(ct);

            return candidates
                .Where(o => !posted.Contains(o.Id))
                .OrderByDescending(o => o.DeadlineType == DeadlineType.SpecificDate && o.EndDate.HasValue && o.EndDate.Value <= today.AddDays(10))
                .ThenByDescending(o => o.FundingType == FundingType.FullyFunded)
                .ThenBy(o => o.PublishDate)
                .FirstOrDefault();
        }

        /// <summary>نص المنشور بتنسيق واتساب (*عريض*). الرابط في سطر وحده ليولّد واتساب بطاقة المعاينة.</summary>
        public string Format(Opportunity o)
        {
            var type = o.Type.HasValue ? OpportunityTypeExtensions.GetDisplayName(o.Type.Value, "ar") : "فرصة";
            var deadline = o.DeadlineType == DeadlineType.SpecificDate && o.EndDate.HasValue
                ? "⏳ الموعد النهائي: " + o.EndDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : "⏳ مفتوح حتى إشعار آخر";
            var facts = new List<string>();
            if (o.FundingType == FundingType.FullyFunded) facts.Add("ممولة بالكامل");
            if (o.LanguageRequirement == LanguageRequirement.None) facts.Add("بدون شهادة لغة");
            if (o.IsRemote) facts.Add("عن بُعد");
            if (o.ForWomenOnly) facts.Add("للنساء");
            var desc = Plain(o.DescriptionAr);
            if (desc.Length > 220) desc = desc[..217].TrimEnd() + "…";
            var url = ShareLinkBuilder.ShortUrl(SiteUrl, "ar", o.Id, "whatsapp");

            var sb = new System.Text.StringBuilder();
            sb.Append("🟢 *").Append(Clean(type)).Append("*\n");
            sb.Append('*').Append(Clean(o.TitleAr)).Append("*\n\n");
            if (!string.IsNullOrEmpty(desc)) sb.Append(desc).Append("\n\n");
            if (facts.Count > 0) sb.Append("✅ ").Append(string.Join(" · ", facts)).Append('\n');
            sb.Append(deadline).Append("\n\n");
            sb.Append("🔗 التفاصيل والتقديم:\n").Append(url);
            return sb.ToString();
        }

        public async Task<int> PostDigestAsync(CancellationToken ct = default)
        {
            if (!GroupsEnabled) return 0;

            var nowUtc = UtcNow();
            if (IsQuietHour(nowUtc) || (nowUtc + ArabOffset).Hour < DigestHour) return 0;

            var state = LoadState();
            var day = ArabDay(nowUtc);
            if (state.DigestDay != day)
            {
                // نشرة جديدة لهذا اليوم: نثبّت قائمتها الآن فتصل الجروبات كلها النشرةَ نفسها
                state.DigestDay = day;
                state.DigestSentTo = new();
                state.DigestIds = await PickDigestAsync(nowUtc, ct);
                state.DigestNote = state.DigestIds.Count == 0 ? "لا فرص جديدة في آخر 24 ساعة؛ لا نشرة اليوم." : null;
                state.DigestError = null;
                state.DigestErrorAt = null;
                state.DigestAttempts = new();
                state.DigestGroupErrors = new();
                // العدّاد يبدأ من جديد كل يوم: جروب واحد يفشل دائمًا (الكتابة فيه للمشرفين مثلًا) يترك وراءه
                // إخفاقين كل يوم، ولو تراكما لدخلت النشرة كلها الانتظار في اليوم التالي وحُرمت الجروبات السليمة.
                state.DigestFailures = 0;
                state.DigestLastFailureAt = null;
                SaveState(state);
            }
            if (state.DigestIds.Count == 0) return 0;
            // بعد 3 إخفاقات متتالية (عبر الجروبات): محاولة كل 6 ساعات فقط
            if (InBackoff(state.DigestFailures, state.DigestLastFailureAt, nowUtc)) return 0;

            // الجروب الفاشل لا يسدّ الطريق: يأخذ الدور الأقل محاولاتٍ اليوم، ثم ترتيب الإعدادات.
            // ومن فشل 3 مرات اليوم يُترك حتى الغد.
            var group = Groups
                .Select((g, i) => (Id: g, Index: i, Attempts: state.DigestAttempts.GetValueOrDefault(g)))
                .Where(g => !state.DigestSentTo.Contains(g.Id) && g.Attempts < MaxGroupAttemptsPerDay)
                .OrderBy(g => g.Attempts).ThenBy(g => g.Index)
                .Select(g => g.Id)
                .FirstOrDefault();
            if (group == null) return 0;

            var ids = state.DigestIds;
            var items = await _db.Opportunities.AsNoTracking().Where(o => ids.Contains(o.Id)).ToListAsync(ct);
            var ordered = ids.Select(id => items.FirstOrDefault(o => o.Id == id)).Where(o => o != null).Select(o => o!).ToList();
            if (ordered.Count == 0) { state.DigestIds = new(); SaveState(state); return 0; }

            var (ok, error) = await SendTextAsync(group, FormatDigest(ordered), ct);
            if (!ok)
            {
                state.DigestError = error;
                state.DigestErrorAt = nowUtc;
                state.DigestLastFailureAt = nowUtc;
                state.DigestFailures++;
                var attempts = state.DigestAttempts.GetValueOrDefault(group) + 1;
                state.DigestAttempts[group] = attempts;
                if (error != null) state.DigestGroupErrors[group] = error;

                if (state.DigestAlertDay != day)
                {
                    string? what = null;
                    if (attempts >= MaxGroupAttemptsPerDay)
                        what = $"فشل إرسال النشرة اليومية إلى الجروب {group} {attempts} مرات اليوم، فتُرك حتى الغد. الجروبات الأخرى تتابع.";
                    else if (state.DigestFailures >= FailuresBeforeBackoff)
                        what = $"فشل إرسال النشرة اليومية لجروبات واتساب {state.DigestFailures} مرات متتالية، فصار الموقع يحاول مرة كل {BackoffDelay.TotalHours:0} ساعات فقط حتى ينجح.";
                    if (what != null && TrySendAlert("تنبيه: النشرة اليومية لجروبات واتساب متعثّرة", what, error))
                        state.DigestAlertDay = day;
                }
                SaveState(state);
                return 0;
            }
            state.DigestSentTo.Add(group);
            state.DigestGroupErrors.Remove(group);
            state.DigestError = null;
            state.DigestErrorAt = null;
            state.DigestFailures = 0;
            SaveState(state);
            return 1;
        }

        /// <summary>
        /// بريد تنبيه إلى صندوق الفريق (MailSettings:ContactTo) عبر طابور البريد المعتاد. لا يحمل رمز Whapi أبدًا.
        /// فشل البريد لا يوقف النشر: يُسجَّل تحذير ويعيد false.
        /// </summary>
        private bool TrySendAlert(string subject, string what, string? error)
        {
            if (_emails == null) return false;
            try
            {
                var to = (_mail ?? new MailSettings()).ContactInbox;
                var link = SiteUrl + "/Admin/WhatsAppChannel";
                var html =
                    "<div dir=\"rtl\" style=\"font-family:Tahoma,Arial,sans-serif;line-height:1.7\">" +
                    "<p>" + WebUtility.HtmlEncode(what) + "</p>" +
                    (string.IsNullOrEmpty(error) ? "" :
                        "<p>نص الخطأ من Whapi:</p><pre dir=\"ltr\" style=\"white-space:pre-wrap;background:#f5f5f5;padding:8px\">" + WebUtility.HtmlEncode(Redact(error)) + "</pre>") +
                    "<p>التفاصيل وحالة ربط الرقم في صفحة الإدارة: <a href=\"" + WebUtility.HtmlEncode(link) + "\">" + WebUtility.HtmlEncode(link) + "</a></p>" +
                    "<p style=\"color:#777\">هذا التنبيه يُرسل مرة واحدة في اليوم على الأكثر.</p>" +
                    "</div>";
                _emails.Enqueue(to, subject, html);
                _log.LogWarning("WhatsApp alert queued: {Subject}", subject);
                return true;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "WhatsApp alert email could not be queued");
                return false;
            }
        }

        /// <summary>أفضل فرص آخر 24 ساعة: ما يقترب موعده (خلال 10 أيام) ثم الممولة بالكامل ثم الأحدث.</summary>
        private async Task<List<int>> PickDigestAsync(DateTime nowUtc, CancellationToken ct)
        {
            var nowLocal = nowUtc.ToLocalTime();
            var since = nowLocal.AddHours(-24);
            var today = nowLocal.Date;
            var candidates = await _db.Opportunities.AsNoTracking()
                .Where(o => o.Status == OpportunityStatus.Published && o.PublishDate > since && o.PublishDate <= nowLocal
                    && (o.DeadlineType != DeadlineType.SpecificDate || o.EndDate == null || o.EndDate >= today))
                .Take(200)
                .ToListAsync(ct);
            return candidates
                .OrderByDescending(o => o.DeadlineType == DeadlineType.SpecificDate && o.EndDate.HasValue && o.EndDate.Value <= today.AddDays(10))
                .ThenByDescending(o => o.FundingType == FundingType.FullyFunded)
                .ThenByDescending(o => o.PublishDate)
                .Take(DigestSize)
                .Select(o => o.Id)
                .ToList();
        }

        private static readonly string[] Numbers = { "1️⃣", "2️⃣", "3️⃣", "4️⃣", "5️⃣", "6️⃣", "7️⃣", "8️⃣", "9️⃣", "🔟" };

        /// <summary>نص النشرة: سطر عنوان لكل فرصة، ثم ميزاتها وموعدها، ثم رابطها القصير.</summary>
        public string FormatDigest(IReadOnlyList<Opportunity> items)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("🟢 *فرص اليوم من فرص خضراء*\n\n");
            for (var i = 0; i < items.Count; i++)
            {
                var o = items[i];
                var line = new List<string>();
                if (o.FundingType == FundingType.FullyFunded) line.Add("ممولة بالكامل");
                if (o.LanguageRequirement == LanguageRequirement.None) line.Add("بدون شهادة لغة");
                if (o.IsRemote) line.Add("عن بُعد");
                line.Add(o.DeadlineType == DeadlineType.SpecificDate && o.EndDate.HasValue
                    ? "حتى " + o.EndDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : "مفتوح حتى إشعار آخر");
                sb.Append(Numbers[i]).Append(" *").Append(Clean(o.TitleAr)).Append("*\n");
                sb.Append(string.Join(" · ", line)).Append('\n');
                sb.Append(ShareLinkBuilder.ShortUrl(SiteUrl, "ar", o.Id, "whatsapp-group")).Append("\n\n");
            }
            if (!string.IsNullOrEmpty(ChannelUrl))
                sb.Append("📢 كل فرصة فور نشرها في قناتنا على واتساب:\n").Append(ChannelUrl).Append("\n\n");
            sb.Append("🌐 كل الفرص: ").Append(SiteUrl);
            return sb.ToString();
        }

        public WhatsAppDigestStatus DigestStatus()
        {
            var s = LoadState();
            var today = s.DigestDay == ArabDay(UtcNow());
            var results = Groups.Select(g =>
            {
                if (!today) return new WhatsAppGroupDigestResult(g, WhatsAppGroupDigestState.Pending, 0, null);
                var attempts = s.DigestAttempts.GetValueOrDefault(g);
                var error = s.DigestGroupErrors.GetValueOrDefault(g);
                var state = s.DigestSentTo.Contains(g) ? WhatsAppGroupDigestState.Sent
                    : attempts >= MaxGroupAttemptsPerDay ? WhatsAppGroupDigestState.GaveUp
                    : attempts > 0 ? WhatsAppGroupDigestState.Failed
                    : WhatsAppGroupDigestState.Pending;
                return new WhatsAppGroupDigestResult(g, state, attempts, error);
            }).ToList();
            return new WhatsAppDigestStatus(GroupsEnabled, Groups, DigestHour, DigestSize, s.DigestDay,
                today ? s.DigestSentTo : Array.Empty<string>(), today ? s.DigestIds : Array.Empty<int>(),
                today ? s.DigestNote : null, s.DigestError, s.DigestErrorAt,
                results, s.DigestFailures, RetryAfter(s.DigestFailures, s.DigestLastFailureAt));
        }

        public async Task<WhatsAppHealth> HealthAsync(CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(Token)) return new WhatsAppHealth(false, null, null);
            try
            {
                var client = _http.CreateClient(HttpClientName);
                using var req = new HttpRequestMessage(HttpMethod.Get, ApiBase + "/health");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
                using var resp = await client.SendAsync(req, ct);
                var text = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return new WhatsAppHealth(false, null, Redact($"Whapi {(int)resp.StatusCode}: {Truncate(text, 300)}"));
                var status = ParseHealthStatus(text);
                if (status == null)
                    return new WhatsAppHealth(false, null, Redact("رد غير متوقع من Whapi: " + Truncate(text, 200)));
                return new WhatsAppHealth(IsLinkedStatus(status), status, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning("WhatsApp health check failed: {Type}", ex.GetType().Name);
                return new WhatsAppHealth(false, null, Redact(ex.GetType().Name + ": " + Truncate(ex.Message, 200)));
            }
        }

        /// <summary>AUTH = الرقم مربوط. غيرها (QR، INIT، LAUNCH…) يعني أن الربط يحتاج انتباهًا.</summary>
        public static bool IsLinkedStatus(string? status) => string.Equals(status?.Trim(), "AUTH", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// نص الحالة من رد GET /health. المتوقع {"status":{"code":4,"text":"AUTH"}}، ويُقبل أيضًا {"status":"AUTH"}.
        /// يعيد null لأي شكل آخر ولا يرمي.
        /// </summary>
        public static string? ParseHealthStatus(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("status", out var status)) return null;
                switch (status.ValueKind)
                {
                    case JsonValueKind.String:
                        return NullIfBlank(status.GetString());
                    case JsonValueKind.Object:
                        var text = NullIfBlank(Str(status, "text"));
                        if (text != null) return text;
                        if (status.TryGetProperty("code", out var code) && (code.ValueKind == JsonValueKind.Number || code.ValueKind == JsonValueKind.String))
                            return NullIfBlank(code.ToString());
                        return null;
                    default:
                        return null;
                }
            }
            catch (JsonException) { return null; }
        }

        private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

        public async Task<WhatsAppGatewaySnapshot> GatewaySnapshotAsync(bool refresh = false, CancellationToken ct = default)
        {
            var useCache = _cache != null && !string.IsNullOrWhiteSpace(Token);
            if (useCache && !refresh && _cache!.TryGetValue(GatewayCacheKey, out WhatsAppGatewaySnapshot? cached) && cached != null)
                return cached;

            IReadOnlyList<WhatsAppChannelInfo> channels = Array.Empty<WhatsAppChannelInfo>();
            string? channelsError = null;
            try { channels = await ListChannelsAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { channelsError = Redact(ex.Message); }

            IReadOnlyList<WhatsAppGroupInfo> groups = Array.Empty<WhatsAppGroupInfo>();
            string? groupsError = null;
            try { groups = await ListGroupsAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { groupsError = Redact(ex.Message); }

            var health = await HealthAsync(ct);
            var snapshot = new WhatsAppGatewaySnapshot(channels, channelsError, groups, groupsError, health, UtcNow());
            // الأخطاء تُحفظ أيضًا: الطلب الفاشل يُحسب من الحصة كذلك. «تحديث الآن» في الصفحة يتجاوز الحفظ.
            if (useCache) _cache!.Set(GatewayCacheKey, snapshot, GatewayCacheDuration);
            return snapshot;
        }

        public async Task<IReadOnlyList<WhatsAppGroupInfo>> ListGroupsAsync(CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(Token)) return Array.Empty<WhatsAppGroupInfo>();
            var client = _http.CreateClient(HttpClientName);
            using var req = new HttpRequestMessage(HttpMethod.Get, ApiBase + "/groups?count=100");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            using var resp = await client.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException(Redact($"Whapi {(int)resp.StatusCode}: {Truncate(text, 300)}"));
            return ParseGroups(text);
        }

        /// <summary>يقبل مصفوفة مباشرة أو كائنًا فيه groups/items/data. عدد الأعضاء من participants أو size إن وُجد.</summary>
        public static IReadOnlyList<WhatsAppGroupInfo> ParseGroups(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement list = root;
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "groups", "items", "data" })
                    if (root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array) { list = v; break; }
            }
            if (list.ValueKind != JsonValueKind.Array) return Array.Empty<WhatsAppGroupInfo>();

            var result = new List<WhatsAppGroupInfo>();
            foreach (var g in list.EnumerateArray())
            {
                var id = Str(g, "id");
                if (string.IsNullOrEmpty(id)) continue;
                int? count = null;
                if (g.TryGetProperty("participants", out var p) && p.ValueKind == JsonValueKind.Array) count = p.GetArrayLength();
                else if (g.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number) count = sz.GetInt32();
                result.Add(new WhatsAppGroupInfo(id, Str(g, "name") ?? Str(g, "subject") ?? "", count));
            }
            return result;
        }

        private async Task<(bool Ok, string? Error)> SendTextAsync(string to, string body, CancellationToken ct)
        {
            try
            {
                var client = _http.CreateClient(HttpClientName);
                using var req = new HttpRequestMessage(HttpMethod.Post, ApiBase + "/messages/text")
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { to, body }), System.Text.Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
                using var resp = await client.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return (true, null);
                var text = await resp.Content.ReadAsStringAsync(ct);
                var error = Redact($"{(int)resp.StatusCode}: {Truncate(text, 300)}");
                _log.LogWarning("WhatsApp channel post failed: {Error}", error);
                return (false, error);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var error = Redact(ex.GetType().Name + ": " + Truncate(ex.Message, 200));
                _log.LogWarning("WhatsApp channel post threw: {Error}", error);
                return (false, error);
            }
        }

        public async Task<IReadOnlyList<WhatsAppChannelInfo>> ListChannelsAsync(CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(Token)) return Array.Empty<WhatsAppChannelInfo>();
            var client = _http.CreateClient(HttpClientName);
            using var req = new HttpRequestMessage(HttpMethod.Get, ApiBase + "/newsletters?count=100");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            using var resp = await client.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException(Redact($"Whapi {(int)resp.StatusCode}: {Truncate(text, 300)}"));
            return ParseChannels(text);
        }

        /// <summary>يقبل مصفوفة مباشرة أو كائنًا فيه newsletters/items/data.</summary>
        public static IReadOnlyList<WhatsAppChannelInfo> ParseChannels(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement list = root;
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "newsletters", "items", "data" })
                    if (root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array) { list = v; break; }
            }
            if (list.ValueKind != JsonValueKind.Array) return Array.Empty<WhatsAppChannelInfo>();

            var result = new List<WhatsAppChannelInfo>();
            foreach (var n in list.EnumerateArray())
            {
                var id = Str(n, "id");
                if (string.IsNullOrEmpty(id)) continue;
                int? subs = n.TryGetProperty("subscribers_count", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : null;
                result.Add(new WhatsAppChannelInfo(id, Str(n, "name") ?? "", Str(n, "role"), subs));
            }
            return result;
        }

        public WhatsAppPosterStatus Status()
        {
            var s = LoadState();
            var postedToday = s.Day == ArabDay(UtcNow()) ? s.PostedToday : 0;
            return new WhatsAppPosterStatus(Enabled, Channel, s.StartedAt, s.LastPostedAt, postedToday, MaxPerDay, MinGapMinutes,
                s.PostedIds.LastOrDefault(), s.LastError, s.LastErrorAt, QuietFromHour, QuietUntilHour,
                s.ChannelFailures, RetryAfter(s.ChannelFailures, s.LastErrorAt));
        }

        private State LoadState()
        {
            try
            {
                if (File.Exists(StatePath))
                    return JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath)) ?? new State();
            }
            catch (Exception ex) { _log.LogWarning(ex, "whatsapp-state.json unreadable; starting fresh"); }
            return new State();
        }

        private void SaveState(State state)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            File.WriteAllText(StatePath, JsonSerializer.Serialize(state));
        }

        private static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

        /// <summary>احتياط: لو أعادت Whapi الرمز في نص خطأ، لا يصل إلى الحالة أو السجل أو البريد أو الصفحة.</summary>
        private string Redact(string s)
        {
            var token = Token?.Trim();
            return string.IsNullOrEmpty(token) || string.IsNullOrEmpty(s) ? s : s.Replace(token, "***", StringComparison.Ordinal);
        }

        private static string Plain(string? html) =>
            Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html ?? "", "<.*?>", " ")), @"\s+", " ").Trim();

        /// <summary>نجوم العنوان تكسر التنسيق العريض في واتساب.</summary>
        private static string Clean(string? s) => (s ?? "").Replace("*", "").Trim();
    }
}
