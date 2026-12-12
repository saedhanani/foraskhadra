using System.Security.Cryptography;
using System.Text.Json;
using Foras_Khadra.Data;
using Foras_Khadra.Helpers;
using Foras_Khadra.Models;
using Microsoft.EntityFrameworkCore;

namespace Foras_Khadra.Services
{
    /// <summary>
    /// IndexNow (خطة النمو 0.2): يُبلغ Bing ومحركات البحث المشاركة بكل فرصة جديدة منشورة خلال دقائق، بلغاتها الثلاث،
    /// بدل انتظار زيارة الزاحف لخريطة الموقع. بحث ChatGPT يعتمد على فهرس Bing.
    /// بلا إعداد من المالك: المفتاح يُولَّد مرة ويُحفظ مع وقت نشر آخر فرصة أُبلغ عنها في App_Data/indexnow.json،
    /// ويُخدَم للتحقق من /indexnow-key.txt (SeoController). يعمل على الإنتاج فقط، ويُعطَّل بـ Seo:IndexNowDisabled=true.
    /// </summary>
    public interface IIndexNowSubmitter
    {
        bool Enabled { get; }
        /// <summary>المفتاح الحالي (يُولَّد عند أول طلب).</summary>
        string Key { get; }
        /// <summary>يُبلغ عن الفرص التي نُشرت بعد آخر إبلاغ (حتى 50 فرصة في الدفعة). يعيد عدد الروابط المُرسلة.</summary>
        Task<int> SubmitNewAsync(CancellationToken ct = default);
    }

    public class IndexNowSubmitter : IIndexNowSubmitter
    {
        public const string HttpClientName = "indexnow";
        public const string Endpoint = "https://api.indexnow.org/indexnow";
        public const string KeyPath = "/indexnow-key.txt";
        public const int MaxPerRun = 50;

        private readonly ApplicationDbContext _db;
        private readonly IHttpClientFactory _http;
        private readonly IConfiguration _config;
        private readonly IWebHostEnvironment _env;
        private readonly ILogger<IndexNowSubmitter> _log;

        public IndexNowSubmitter(ApplicationDbContext db, IHttpClientFactory http, IConfiguration config, IWebHostEnvironment env, ILogger<IndexNowSubmitter> log)
        {
            _db = db;
            _http = http;
            _config = config;
            _env = env;
            _log = log;
        }

        private string SiteUrl => (_config["Site:BaseUrl"] ?? "https://www.foraskhadra.com").TrimEnd('/');
        public bool Enabled => _env.IsProduction() && !string.Equals(_config["Seo:IndexNowDisabled"], "true", StringComparison.OrdinalIgnoreCase);

        private string StatePath => Path.Combine(_env.ContentRootPath, "App_Data", "indexnow.json");

        public sealed class State
        {
            public string? Key { get; set; }
            /// <summary>
            /// وقت نشر آخر فرصة أُبلغ عنها. بالوقت لا بالرقم: مسودات المنصة تأخذ رقمها عند الإنشاء وتُنشر لاحقًا،
            /// فرقمها قد يكون أصغر من فرص أُبلغ عنها قبلها؛ تاريخ النشر يُضبط لحظة النشر.
            /// </summary>
            public DateTime? LastPublishedAt { get; set; }
            public DateTime? LastSubmittedAt { get; set; }
        }

        public string Key
        {
            get
            {
                var state = LoadState();
                if (IsValidKey(state.Key)) return state.Key!;
                state.Key = NewKey();
                SaveState(state);
                return state.Key;
            }
        }

        /// <summary>IndexNow يقبل مفتاحًا من 8 إلى 128 حرفًا: أحرف لاتينية وأرقام وشرطة.</summary>
        public static bool IsValidKey(string? key) =>
            key is { Length: >= 8 and <= 128 } && key.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

        public static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        /// <summary>روابط الفرصة بلغاتها الثلاث كما في خريطة الموقع.</summary>
        public static IEnumerable<string> UrlsFor(string siteUrl, int id, string titleAr)
        {
            var path = $"/Opportunity/Details/{id}/{Uri.EscapeDataString(SlugHelper.Make(titleAr))}";
            return CultureRouting.Supported.Select(culture => siteUrl + CultureRouting.WithCulture(path, culture));
        }

        public async Task<int> SubmitNewAsync(CancellationToken ct = default)
        {
            if (!Enabled) return 0;

            var state = LoadState();
            if (!IsValidKey(state.Key)) state.Key = NewKey();

            // أول تشغيل: الأرشيف يصل المحركات من خريطة الموقع؛ IndexNow لما يُنشر من الآن
            if (state.LastPublishedAt == null)
            {
                state.LastPublishedAt = DateTime.Now;
                SaveState(state);
                return 0;
            }

            var since = state.LastPublishedAt.Value;
            var fresh = await _db.Opportunities.AsNoTracking()
                .Where(o => o.Status == OpportunityStatus.Published && o.PublishDate > since)
                .OrderBy(o => o.PublishDate)
                .Take(MaxPerRun)
                .Select(o => new { o.Id, o.TitleAr, o.PublishDate })
                .ToListAsync(ct);
            if (fresh.Count == 0) return 0;

            var urls = fresh.SelectMany(o => UrlsFor(SiteUrl, o.Id, o.TitleAr)).ToList();
            var host = new Uri(SiteUrl).Host;
            var payload = JsonSerializer.Serialize(new { host, key = state.Key, keyLocation = SiteUrl + KeyPath, urlList = urls });

            try
            {
                var client = _http.CreateClient(HttpClientName);
                using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
                using var resp = await client.PostAsync(Endpoint, content, ct);
                // 200 و202 نجاح؛ غير ذلك نعيد المحاولة في الدورة القادمة من الفرص نفسها
                if (!resp.IsSuccessStatusCode)
                {
                    _log.LogWarning("IndexNow submit failed: {Status} {Body}", (int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
                    return 0;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "IndexNow submit threw");
                return 0;
            }

            state.LastPublishedAt = fresh[^1].PublishDate;
            state.LastSubmittedAt = DateTime.Now;
            SaveState(state);
            _log.LogInformation("IndexNow: submitted {Count} URLs for {Opportunities} new opportunities", urls.Count, fresh.Count);
            return urls.Count;
        }

        private State LoadState()
        {
            try
            {
                if (File.Exists(StatePath))
                    return JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath)) ?? new State();
            }
            catch (Exception ex) { _log.LogWarning(ex, "indexnow.json unreadable; starting fresh"); }
            return new State();
        }

        private void SaveState(State state)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
                File.WriteAllText(StatePath, JsonSerializer.Serialize(state));
            }
            catch (Exception ex) { _log.LogWarning(ex, "indexnow.json not writable"); }
        }
    }
}
