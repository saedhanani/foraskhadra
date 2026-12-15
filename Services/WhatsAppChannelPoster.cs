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
    }

    public sealed record WhatsAppChannelInfo(string Id, string Name, string? Role, int? Subscribers);

    public sealed record WhatsAppPosterStatus(bool Enabled, string? ChannelId, DateTime? StartedAt, DateTime? LastPostedAt,
        int PostedToday, int MaxPerDay, int MinGapMinutes, int LastOpportunityId, string? LastError, DateTime? LastErrorAt);

    public class WhatsAppChannelPoster : IWhatsAppChannelPoster
    {
        public const string HttpClientName = "whapi";
        public const string ApiBase = "https://gate.whapi.cloud";
        /// <summary>فرصة لم تُنشر خلال هذه المدة من نشرها في الموقع تُترك: القناة للجديد لا للمتأخر.</summary>
        public static readonly TimeSpan MaxAge = TimeSpan.FromHours(48);
        /// <summary>توقيت الوطن العربي المعتمد للهدوء الليلي (مكة، UTC+3).</summary>
        public static readonly TimeSpan ArabOffset = TimeSpan.FromHours(3);
        public const int QuietFromHour = 23;   // من 11 ليلًا
        public const int QuietUntilHour = 8;   // حتى 8 صباحًا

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
        }

        /// <summary>يوم الوطن العربي (UTC+3) الذي يُحسب عليه السقف اليومي.</summary>
        public static string ArabDay(DateTime utc) => (utc + ArabOffset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        public static bool IsQuietHour(DateTime utc)
        {
            var h = (utc + ArabOffset).Hour;
            return h >= QuietFromHour || h < QuietUntilHour;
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

            var (ok, error) = await SendTextAsync(Format(next), ct);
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

        private async Task<(bool Ok, string? Error)> SendTextAsync(string body, CancellationToken ct)
        {
            try
            {
                var client = _http.CreateClient(HttpClientName);
                using var req = new HttpRequestMessage(HttpMethod.Post, ApiBase + "/messages/text")
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { to = Channel, body }), System.Text.Encoding.UTF8, "application/json")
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
                s.PostedIds.LastOrDefault(), s.LastError, s.LastErrorAt);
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
