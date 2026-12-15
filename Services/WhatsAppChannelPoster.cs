using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Foras_Khadra.Data;
using Foras_Khadra.Helpers;
using Foras_Khadra.Models;
using Microsoft.EntityFrameworkCore;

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
    }

    public sealed record WhatsAppChannelInfo(string Id, string Name, string? Role, int? Subscribers);

    public sealed record WhatsAppGroupInfo(string Id, string Name, int? Participants);

    public sealed record WhatsAppDigestStatus(bool Enabled, IReadOnlyList<string> Groups, int DigestHour, int DigestSize,
        string? Day, IReadOnlyList<string> SentToday, IReadOnlyList<int> OpportunityIds, string? Note, string? LastError, DateTime? LastErrorAt);

    public sealed record WhatsAppPosterStatus(bool Enabled, string? ChannelId, DateTime? StartedAt, DateTime? LastPostedAt,
        int PostedToday, int MaxPerDay, int MinGapMinutes, int LastOpportunityId, string? LastError, DateTime? LastErrorAt,
        int QuietFromHour = WhatsAppChannelPoster.DefaultQuietFromHour, int QuietUntilHour = WhatsAppChannelPoster.DefaultQuietUntilHour);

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

        private readonly ApplicationDbContext _db;
        private readonly IHttpClientFactory _http;
        private readonly IConfiguration _config;
        private readonly IWebHostEnvironment _env;
        private readonly ILogger<WhatsAppChannelPoster> _log;

        /// <summary>للاختبارات: الوقت الحالي بالتوقيت العالمي.</summary>
        public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

        public WhatsAppChannelPoster(ApplicationDbContext db, IHttpClientFactory http, IConfiguration config, IWebHostEnvironment env, ILogger<WhatsAppChannelPoster> log)
        {
            _db = db;
            _http = http;
            _config = config;
            _env = env;
            _log = log;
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
        private string? ChannelUrl => _config["WhatsApp:ChannelUrl"]?.Trim();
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
        }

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

            var next = await PickNextAsync(state, nowUtc, ct);
            if (next == null) { SaveState(state); return 0; }

            var (ok, error) = await SendTextAsync(Channel!, Format(next), ct);
            if (!ok)
            {
                state.LastError = error;
                state.LastErrorAt = nowUtc;
                SaveState(state);
                return 0; // نعيد المحاولة في الدورة القادمة
            }

            state.PostedIds.Add(next.Id);
            if (state.PostedIds.Count > 500) state.PostedIds.RemoveRange(0, state.PostedIds.Count - 500);
            state.LastPostedAt = nowUtc;
            state.PostedToday++;
            state.LastError = null;
            state.LastErrorAt = null;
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
                SaveState(state);
            }
            if (state.DigestIds.Count == 0) return 0;

            var group = Groups.FirstOrDefault(g => !state.DigestSentTo.Contains(g));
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
                SaveState(state);
                return 0;
            }
            state.DigestSentTo.Add(group);
            state.DigestError = null;
            state.DigestErrorAt = null;
            SaveState(state);
            return 1;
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
            return new WhatsAppDigestStatus(GroupsEnabled, Groups, DigestHour, DigestSize, s.DigestDay,
                today ? s.DigestSentTo : Array.Empty<string>(), today ? s.DigestIds : Array.Empty<int>(),
                today ? s.DigestNote : null, s.DigestError, s.DigestErrorAt);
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
                throw new InvalidOperationException($"Whapi {(int)resp.StatusCode}: {Truncate(text, 300)}");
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
                var error = $"{(int)resp.StatusCode}: {Truncate(text, 300)}";
                _log.LogWarning("WhatsApp channel post failed: {Error}", error);
                return (false, error);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "WhatsApp channel post threw");
                return (false, ex.GetType().Name + ": " + Truncate(ex.Message, 200));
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
                throw new InvalidOperationException($"Whapi {(int)resp.StatusCode}: {Truncate(text, 300)}");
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
                s.PostedIds.LastOrDefault(), s.LastError, s.LastErrorAt, QuietFromHour, QuietUntilHour);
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

        private static string Plain(string? html) =>
            Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html ?? "", "<.*?>", " ")), @"\s+", " ").Trim();

        /// <summary>نجوم العنوان تكسر التنسيق العريض في واتساب.</summary>
        private static string Clean(string? s) => (s ?? "").Replace("*", "").Trim();
    }
}
