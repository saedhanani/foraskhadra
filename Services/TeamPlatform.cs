using System.Text;
using System.Text.Json;

namespace Foras_Khadra.Services
{
    /// <summary>
    /// منصة فريق فرص خضراء (team.foraskhadra.com، للمتطوعين) موقع آخر بحسابات أخرى. أعضاء الفريق يكتبون بريدهم وكلمة مرور المنصة
    /// في صفحة دخول هذا الموقع (الاسم نفسه) فيقرؤون «البريد أو كلمة المرور غير صحيحة» ولا يفهمون، و«نسيت كلمة السر» لا يرسل شيئًا
    /// لبريد لا حساب له هنا (2026-12-15). قبل هاتين الرسالتين يسأل الموقع المنصة: هل هذا البريد لعضو في الفريق؟
    /// المصادقة بالمفتاح المشترك نفسه (TeamApi:Key) الذي تستعمله المنصة للكتابة في الموقع.
    /// </summary>
    public interface ITeamPlatform
    {
        /// <returns>true عضو في الفريق، false ليس عضوًا، null تعذّر السؤال (المفتاح غير مضبوط أو المنصة لم ترد): لا تلميح.</returns>
        Task<bool?> IsMemberAsync(string email, CancellationToken ct = default);
    }

    public sealed class TeamPlatformClient : ITeamPlatform
    {
        public const string HttpClientName = "team-platform";
        public const string DefaultUrl = "https://team.foraskhadra.com";

        private readonly IHttpClientFactory _http;
        private readonly IConfiguration _cfg;
        private readonly ILogger<TeamPlatformClient> _log;

        public TeamPlatformClient(IHttpClientFactory http, IConfiguration cfg, ILogger<TeamPlatformClient> log)
        {
            _http = http;
            _cfg = cfg;
            _log = log;
        }

        /// <summary>عنوان المنصة كما يُعرض للزائر (TeamApi:PlatformUrl وإلا الافتراضي).</summary>
        public static string PublicUrl(IConfiguration cfg) => (cfg["TeamApi:PlatformUrl"] ?? DefaultUrl).TrimEnd('/');

        public async Task<bool?> IsMemberAsync(string email, CancellationToken ct = default)
        {
            var key = _cfg["TeamApi:Key"];
            email = (email ?? "").Trim();
            if (string.IsNullOrWhiteSpace(key) || email.Length == 0 || !email.Contains('@')) return null;
            try
            {
                var client = _http.CreateClient(HttpClientName);
                // POST لا GET: البريد في الجسم لا في عنوان يُسجَّل في سجلات الخوادم
                using var req = new HttpRequestMessage(HttpMethod.Post, PublicUrl(_cfg) + "/wp-json/foras-team/v1/account/exists")
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { email }), Encoding.UTF8, "application/json")
                };
                req.Headers.Add("X-Team-Key", key);
                req.Headers.Add("Accept", "application/json");
                using var res = await client.SendAsync(req, ct);
                if (!res.IsSuccessStatusCode)
                {
                    _log.LogWarning("Team platform member check returned {Status}", (int) res.StatusCode);
                    return null;
                }
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
                return doc.RootElement.TryGetProperty("member", out var m) && m.ValueKind == JsonValueKind.True;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Team platform member check failed");
                return null;
            }
        }
    }
}
