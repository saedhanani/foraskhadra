using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Foras_Khadra.Data;
using Foras_Khadra.Helpers;
using Foras_Khadra.Models;
using Foras_Khadra.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Foras_Khadra.Controllers.Api
{
    /// <summary>
    /// واجهة منصة الفريق (team.foraskhadra.com). المصادقة بمفتاح مشترك في الترويسة X-Team-Key
    /// يُضبط في الإعدادات: "TeamApi": { "Key": "...", "UserEmail": "admin@..." }.
    /// </summary>
    [ApiController]
    [Route("api/team")]
    [AllowAnonymous]
    [TeamApiKey]
    [IgnoreAntiforgeryToken] // المصادقة بالمفتاح لا بالكوكي، فلا ينطبق عليها CSRF
    [EnableRateLimiting("api")]
    public class TeamApiController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        private readonly UserManager<ApplicationUser> _users;
        private readonly IConfiguration _cfg;
        private readonly IImageUploadService _images;
        private readonly ILogger<TeamApiController> _log;
        private readonly IPublishRequestService _requests;

        public TeamApiController(ApplicationDbContext db, UserManager<ApplicationUser> users, IConfiguration cfg, IImageUploadService images, ILogger<TeamApiController> log, IPublishRequestService requests)
        {
            _db = db;
            _users = users;
            _cfg = cfg;
            _images = images;
            _log = log;
            _requests = requests;
        }

        /// <summary>حد جسم طلب صورة الغلاف: 10 ميغابايت بعد الفك ≈ 14 بترميز base64، مع هامش للحقول الأخرى.</summary>
        public const long ImageRequestMaxBytes = 20 * 1024 * 1024;

        private string BaseUrl => (_cfg["BaseUrl"] ?? "https://www.foraskhadra.com/").TrimEnd('/');

        // ------------------------------------------------------------------ helpers

        /// <summary>تطبيع الرابط للمقارنة: دون بروتوكول/www/utm/شرطة أخيرة.</summary>
        public static string NormalizeUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "";
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) return url.Trim().ToLowerInvariant();
            var host = Regex.Replace(u.Host.ToLowerInvariant(), "^www\\.", "");
            var path = u.AbsolutePath.TrimEnd('/');
            var q = u.Query.TrimStart('?')
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(kv => !Regex.IsMatch(kv, "^(utm_|fbclid|gclid|igsh|ref=|source=|si=)", RegexOptions.IgnoreCase))
                .OrderBy(kv => kv, StringComparer.Ordinal);
            var qs = string.Join("&", q);
            return host + path + (qs.Length > 0 ? "?" + qs : "");
        }

        private static OpportunityType? ParseType(string? t)
        {
            if (string.IsNullOrWhiteSpace(t)) return null;
            return Enum.TryParse<OpportunityType>(t, true, out var v) ? v : null;
        }

        private object Shape(Opportunity o) => new
        {
            id = o.Id,
            status = o.Status.ToString().ToLowerInvariant(),
            titleAr = o.TitleAr,
            titleEn = o.TitleEn,
            type = o.Type?.ToString(),
            endDate = o.EndDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            applyLink = o.ApplyLink,
            hasImage = !string.IsNullOrEmpty(o.ImagePath),
            pipeId = o.PipeId,
            aiGenerated = o.AiGenerated,
            publishDate = o.PublishDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            detailsUrl = BaseUrl + ShortLinks.OpportunityPath(o.Id),
            editUrl = $"{BaseUrl}/Opportunity/Edit/{o.Id}",
            fundingType = o.FundingType.ToString(),
            degreeLevels = DegreeNames(o.DegreeLevels),
            fields = o.Fields?.Select(f => f.Key).ToArray(),
            eligibleCountries = FacetParser.EligibleCodes(o).ToArray(),
            hostCountry = o.HostCountryIso,
            programKey = o.ProgramKey,
            isSponsored = o.IsSponsored, // يضبطه المدير فقط (4.5)؛ للعرض لا للكتابة
            lastCheckedAt = o.LastCheckedAt?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        };

        private static string[] DegreeNames(DegreeLevels levels) =>
            levels == DegreeLevels.Any ? new[] { "Any" }
            : Enum.GetValues<DegreeLevels>().Where(v => v != DegreeLevels.None && v != DegreeLevels.Any && levels.HasFlag(v)).Select(v => v.ToString()).ToArray();

        // ------------------------------------------------------------------ endpoints

        [HttpGet("ping")]
        public IActionResult Ping() => Ok(new { ok = true, site = BaseUrl, time = DateTime.UtcNow });

        /// <summary>قائمة الدول كما هي في قاعدة الموقع، لتختار منها منصة الفريق.</summary>
        [HttpGet("countries")]
        public async Task<IActionResult> Countries()
        {
            var list = await _db.Countries.OrderBy(c => c.NameAr).Select(c => new { id = c.Id, nameAr = c.NameAr, nameEn = c.NameEn }).ToListAsync();
            return Ok(list);
        }

        /// <summary>
        /// كشف التكرار: بالرابط (ApplyLink أو SourceUrl بعد التطبيع) أو بكلمات من العنوان.
        /// يعيد المنشور والمسودات معًا؛ الفرص المنتهية منذ أكثر من سنة تُستثنى.
        /// </summary>
        [HttpGet("opportunities/search")]
        public async Task<IActionResult> Search([FromQuery] string? url, [FromQuery] string? q, [FromQuery] int limit = 10)
        {
            limit = Math.Clamp(limit, 1, 50);
            var cutoff = DateTime.Now.AddYears(-1);
            var baseQ = _db.Opportunities.Where(o => o.EndDate == null || o.EndDate >= cutoff);
            var found = new List<Opportunity>();

            var norm = NormalizeUrl(url);
            if (norm.Length > 0)
            {
                // المقارنة بالمضيف أولًا في SQL ثم التطبيع الكامل في الذاكرة
                var host = norm.Split('/')[0].Split('?')[0];
                var cands = await baseQ.Where(o => o.ApplyLink.Contains(host) || (o.SourceUrl != null && o.SourceUrl.Contains(host))).ToListAsync();
                found.AddRange(cands.Where(o => NormalizeUrl(o.ApplyLink) == norm || NormalizeUrl(o.SourceUrl) == norm));
            }
            if (!string.IsNullOrWhiteSpace(q))
            {
                var words = Regex.Split(q.Trim(), "\\s+").Where(w => w.Length >= 4).Take(5).ToList();
                if (words.Count > 0)
                {
                    var titleQ = baseQ;
                    foreach (var w in words)
                    {
                        var ww = w;
                        titleQ = titleQ.Where(o => o.TitleAr.Contains(ww) || o.TitleEn.Contains(ww));
                    }
                    found.AddRange(await titleQ.OrderByDescending(o => o.Id).Take(limit).ToListAsync());
                }
            }
            var items = found.GroupBy(o => o.Id).Select(g => g.First()).OrderByDescending(o => o.Id).Take(limit).Select(Shape);
            return Ok(new { items });
        }

        /// <summary>أمثلة أسلوب: آخر الفرص المنشورة بنصها العربي، لتغذية التوليد الآلي.</summary>
        [HttpGet("opportunities/examples")]
        public async Task<IActionResult> Examples([FromQuery] int n = 12, [FromQuery] string? type = null)
        {
            n = Math.Clamp(n, 1, 40);
            var t = ParseType(type);
            var q = _db.Opportunities.Where(o => o.Status == OpportunityStatus.Published && !o.AiGenerated);
            if (t != null) q = q.Where(o => o.Type == t);
            var rows = await q.OrderByDescending(o => o.PublishDate).Take(n)
                .Select(o => new { o.Id, o.TitleAr, o.TitleEn, type = o.Type.ToString(), o.DescriptionAr, o.DetailsAr, o.EligibilityCriteriaAr, o.BenefitsAr, o.DescriptionEn, o.DetailsEn })
                .ToListAsync();
            return Ok(new { items = rows });
        }

        [HttpGet("opportunities/{id:int}")]
        public async Task<IActionResult> Get(int id)
        {
            var o = await _db.Opportunities.Include(x => x.AvailableCountries).FirstOrDefaultAsync(x => x.Id == id);
            return o == null ? NotFound(new { error = "not_found" }) : Ok(Shape(o));
        }

        public class CreateDto : FacetDto
        {
            public string TitleAr { get; set; } = "";
            public string TitleEn { get; set; } = "";
            public string TitleFr { get; set; } = "";
            public string DescriptionAr { get; set; } = "";
            public string DescriptionEn { get; set; } = "";
            public string DescriptionFr { get; set; } = "";
            public string DetailsAr { get; set; } = "";
            public string DetailsEn { get; set; } = "";
            public string DetailsFr { get; set; } = "";
            public string EligibilityCriteriaAr { get; set; } = "";
            public string EligibilityCriteriaEn { get; set; } = "";
            public string EligibilityCriteriaFr { get; set; } = "";
            public string BenefitsAr { get; set; } = "";
            public string BenefitsEn { get; set; } = "";
            public string BenefitsFr { get; set; } = "";
            /// <summary>اسم النوع كما في OpportunityType: Competitions, Conferences, Volunteering, Fellowships, Internships, Jobs, Scholarships</summary>
            public string Type { get; set; } = "";
            /// <summary>specific | untilFull | notSpecified</summary>
            public string DeadlineType { get; set; } = "specific";
            public string? EndDate { get; set; }
            public string ApplyLink { get; set; } = "";
            public string? SourceUrl { get; set; }
            public int? PipeId { get; set; }
            public List<int>? CountryIds { get; set; }
            public bool AiGenerated { get; set; } = true;
            /// <summary>true = ينشر مباشرة (يتطلب صورة)، الافتراضي مسودة.</summary>
            public bool Publish { get; set; } = false;
            /// <summary>رقم طلب النشر من بوابة المنظمات (GET requests): يربط الفرصة بالطلب، وعند نشرها تصل المنظمة رسالة بالرابط.</summary>
            public int? RequestId { get; set; }
        }

        /// <summary>إنشاء فرصة (مسودة افتراضيًا) من منصة الفريق.</summary>
        [HttpPost("opportunities")]
        public async Task<IActionResult> Create([FromBody] CreateDto d)
        {
            string Need(string v, string name) => string.IsNullOrWhiteSpace(v) ? name : "";
            var missing = new[] { Need(d.TitleAr, "titleAr"), Need(d.TitleEn, "titleEn"), Need(d.DescriptionAr, "descriptionAr"), Need(d.DetailsAr, "detailsAr"), Need(d.EligibilityCriteriaAr, "eligibilityCriteriaAr"), Need(d.BenefitsAr, "benefitsAr"), Need(d.ApplyLink, "applyLink") }
                .Where(x => x.Length > 0).ToList();
            if (missing.Count > 0) return BadRequest(new { error = "missing", fields = missing });
            var type = ParseType(d.Type);
            if (type == null) return BadRequest(new { error = "bad_type", allowed = Enum.GetNames(typeof(OpportunityType)) });
            // http/https فقط: javascript: أو data: يصيران زر «قدّم الآن» عند النشر
            var applyLink = HttpUrl.Normalize(d.ApplyLink);
            if (applyLink == null) return BadRequest(new { error = "bad_link" });
            var sourceUrl = string.IsNullOrWhiteSpace(d.SourceUrl) ? null : HttpUrl.Normalize(d.SourceUrl);
            if (!string.IsNullOrWhiteSpace(d.SourceUrl) && sourceUrl == null) return BadRequest(new { error = "bad_source" });

            if (d.PipeId != null)
            {
                var existing = await _db.Opportunities.FirstOrDefaultAsync(o => o.PipeId == d.PipeId);
                if (existing != null) return Conflict(new { error = "exists", item = Shape(existing) });
            }

            var user = await ApiUserAsync();
            if (user == null) return StatusCode(500, new { error = "no_api_user", hint = "اضبط TeamApi:UserEmail لمستخدم بدور Admin" });

            var dt = (d.DeadlineType ?? "specific").ToLowerInvariant() switch
            {
                "untilfull" => Models.DeadlineType.UntilFull,
                "notspecified" => Models.DeadlineType.NotSpecified,
                _ => Models.DeadlineType.SpecificDate,
            };
            DateTime? end = null;
            if (dt == Models.DeadlineType.SpecificDate)
            {
                if (!DateTime.TryParse(d.EndDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var e)) return BadRequest(new { error = "bad_end_date" });
                end = e.Date;
            }
            // تعقيم HTML المولّد آليًا قبل التخزين (يُعرض لاحقًا بـ Html.Raw)
            d.DescriptionAr = SafeHtml.Clean(d.DescriptionAr); d.DescriptionEn = SafeHtml.Clean(d.DescriptionEn); d.DescriptionFr = SafeHtml.Clean(d.DescriptionFr);
            d.DetailsAr = SafeHtml.Clean(d.DetailsAr); d.DetailsEn = SafeHtml.Clean(d.DetailsEn); d.DetailsFr = SafeHtml.Clean(d.DetailsFr);
            d.EligibilityCriteriaAr = SafeHtml.Clean(d.EligibilityCriteriaAr); d.EligibilityCriteriaEn = SafeHtml.Clean(d.EligibilityCriteriaEn); d.EligibilityCriteriaFr = SafeHtml.Clean(d.EligibilityCriteriaFr);
            d.BenefitsAr = SafeHtml.Clean(d.BenefitsAr); d.BenefitsEn = SafeHtml.Clean(d.BenefitsEn); d.BenefitsFr = SafeHtml.Clean(d.BenefitsFr);

            // الفرنسية والإنجليزية: إن غابت، تُملأ بالإنجليزية/العربية حتى لا يفشل العرض
            string Or(string v, string fb) => string.IsNullOrWhiteSpace(v) ? fb : v;
            var countries = d.CountryIds is { Count: > 0 }
                ? await _db.Countries.Where(c => d.CountryIds.Contains(c.Id)).ToListAsync()
                : new List<Country>();

            var o = new Opportunity
            {
                TitleAr = d.TitleAr.Trim(), TitleEn = d.TitleEn.Trim(), TitleFr = Or(d.TitleFr, d.TitleEn).Trim(),
                DescriptionAr = d.DescriptionAr, DescriptionEn = Or(d.DescriptionEn, d.DescriptionAr), DescriptionFr = Or(d.DescriptionFr, Or(d.DescriptionEn, d.DescriptionAr)),
                DetailsAr = d.DetailsAr, DetailsEn = Or(d.DetailsEn, d.DetailsAr), DetailsFr = Or(d.DetailsFr, Or(d.DetailsEn, d.DetailsAr)),
                EligibilityCriteriaAr = d.EligibilityCriteriaAr, EligibilityCriteriaEn = Or(d.EligibilityCriteriaEn, d.EligibilityCriteriaAr), EligibilityCriteriaFr = Or(d.EligibilityCriteriaFr, Or(d.EligibilityCriteriaEn, d.EligibilityCriteriaAr)),
                BenefitsAr = d.BenefitsAr, BenefitsEn = Or(d.BenefitsEn, d.BenefitsAr), BenefitsFr = Or(d.BenefitsFr, Or(d.BenefitsEn, d.BenefitsAr)),
                Type = type, DeadlineType = dt, EndDate = end, ApplyLink = applyLink,
                AvailableCountries = countries,
                ImagePath = "",
                PublishedBy = "Admin",
                CreatedByUserId = user.Id,
                PublishDate = DateTime.Now,
                Status = OpportunityStatus.Draft,
                SubmittedAt = DateTime.Now, // زمن المراجعة (5.1): من وصول المسودة حتى اعتماد المدقق
                SourceUrl = sourceUrl,
                PipeId = d.PipeId,
                AiGenerated = d.AiGenerated,
            };
            // الحقول المهيكلة (اختيارية حتى 2026-12-05 ثم إلزامية): قيمة غير معروفة = 400 باسم الحقل، لا تخمين
            var facetError = FacetParser.Apply(o, d, await _db.Countries.ToListAsync(), await _db.Fields.ToListAsync());
            if (facetError != null) return BadRequest(new { error = facetError.Code, allowed = facetError.Allowed });
            o.LastCheckedAt = DateTime.Now;

            if (d.Publish)
            {
                return BadRequest(new { error = "no_image", hint = "النشر المباشر يتطلب صورة؛ أنشئ مسودة ثم ارفع الصورة وانشر." });
            }
            _db.Opportunities.Add(o);
            await _db.SaveChangesAsync();
            if (d.RequestId != null) await _requests.LinkOpportunityAsync(d.RequestId.Value, o.Id);
            return Ok(Shape(o));
        }

        /// <summary>اعتماد مسودة ونشرها. يتطلب صورة (ImagePath) مرفوعة من صفحة التعديل أو من opportunities/{id}/image.</summary>
        /// <summary>المجالات الثابتة التي يقبلها حقل fields (docs/PIPELINE-PROMPT-v2.md).</summary>
        [HttpGet("fields")]
        public async Task<IActionResult> Fields()
        {
            var list = await _db.Fields.OrderBy(f => f.SortOrder)
                .Select(f => new { key = f.Key, nameAr = f.NameAr, nameEn = f.NameEn, nameFr = f.NameFr }).ToListAsync();
            return Ok(list);
        }

        /// <summary>تحديث الحقول المهيكلة لفرصة موجودة (إعادة معالجة القديمة من SourceUrl) دون لمس نصوصها أو حالتها.</summary>
        [HttpPost("opportunities/{id:int}/facets")]
        public async Task<IActionResult> Facets(int id, [FromBody] FacetDto f)
        {
            var o = await _db.Opportunities.Include(x => x.AvailableCountries).Include(x => x.Fields).FirstOrDefaultAsync(x => x.Id == id);
            if (o == null) return NotFound(new { error = "not_found" });
            var err = FacetParser.Apply(o, f, await _db.Countries.ToListAsync(), await _db.Fields.ToListAsync());
            if (err != null) return BadRequest(new { error = err.Code, allowed = err.Allowed });
            o.LastCheckedAt = DateTime.Now;
            await _db.SaveChangesAsync();
            return Ok(Shape(o));
        }

        [HttpPost("opportunities/{id:int}/publish")]
        public async Task<IActionResult> Publish(int id)
        {
            var o = await _db.Opportunities.FirstOrDefaultAsync(x => x.Id == id);
            if (o == null) return NotFound(new { error = "not_found" });
            if (string.IsNullOrEmpty(o.ImagePath)) return BadRequest(new { error = "no_image", editUrl = $"{BaseUrl}/Opportunity/Edit/{o.Id}" });
            if (o.DeadlineType == Models.DeadlineType.SpecificDate && o.EndDate != null && o.EndDate.Value.Date < DateTime.Now.Date)
                return BadRequest(new { error = "expired" });
            if (o.Status != OpportunityStatus.Published)
            {
                o.Status = OpportunityStatus.Published;
                o.PublishDate = DateTime.Now;
                await _db.SaveChangesAsync();
                await _requests.MarkPublishedAsync(o.Id); // طلب نشر مرتبط؟ يُغلق وتُراسَل المنظمة
            }
            return Ok(Shape(o));
        }

        // ------------------------------------------------------------------ طلبات المنظمات (بوابة /for-organizations)

        /// <summary>الطلبات المفتوحة: status=new (الافتراضي) أو inprogress أو all. اكتب الفرصة من sourceUrl وأرسلها مع requestId.</summary>
        [HttpGet("requests")]
        public async Task<IActionResult> Requests([FromQuery] string? status = "new", [FromQuery] int limit = 50)
        {
            var q = _db.PublishRequests.AsNoTracking();
            q = (status ?? "new").Trim().ToLowerInvariant() switch
            {
                "inprogress" => q.Where(r => r.Status == PublishRequestStatus.InProgress),
                "all" => q.Where(r => r.Status == PublishRequestStatus.New || r.Status == PublishRequestStatus.InProgress),
                _ => q.Where(r => r.Status == PublishRequestStatus.New),
            };
            var list = await q.OrderBy(r => r.CreatedAt).Take(Math.Clamp(limit, 1, 200)).ToListAsync();
            return Ok(new { count = list.Count, items = list.Select(ShapeRequest) });
        }

        public class RequestStatusDto
        {
            /// <summary>inprogress (أخذته المنصة) أو rejected (ليس فرصة/منتهية؛ تصل المنظمة رسالة بالسبب).</summary>
            public string Status { get; set; } = "";
            public string? Note { get; set; }
        }

        /// <summary>أخذ طلب أو رفضه. "نُشر" لا يُعلَّم هنا: يحدث تلقائيًا عند نشر الفرصة المرتبطة بـrequestId.</summary>
        [HttpPost("requests/{id:int}/status")]
        public async Task<IActionResult> RequestStatus(int id, [FromBody] RequestStatusDto d)
        {
            var request = await _db.PublishRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id);
            if (request == null) return NotFound(new { error = "not_found" });
            bool? ok = (d.Status ?? "").Trim().ToLowerInvariant() switch
            {
                "inprogress" => await _requests.TakeAsync(id),
                "rejected" => await _requests.RejectAsync(id, d.Note, spam: false),
                _ => null
            };
            if (ok == null) return BadRequest(new { error = "bad_status", allowed = new[] { "inprogress", "rejected" } });
            if (ok == false) return Conflict(new { error = "not_open", status = request.Status.ToString().ToLowerInvariant() });
            return Ok(ShapeRequest(await _db.PublishRequests.AsNoTracking().FirstAsync(r => r.Id == id)));
        }

        private static object ShapeRequest(PublishRequest r) => new
        {
            id = r.Id,
            status = r.Status.ToString().ToLowerInvariant(),
            organizationName = r.OrganizationName,
            contactName = r.ContactName,
            contactEmail = r.ContactEmail,
            website = r.Website,
            sourceUrl = r.SourceUrl,
            notes = r.Notes,
            typeHint = r.TypeHint?.ToString(),
            countryIso = r.CountryIso,
            language = r.Language,
            estimatedReach = r.EstimatedReach,
            createdAt = r.CreatedAt.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
            opportunityId = r.OpportunityId,
        };

        public class ImageDto
        {
            /// <summary>بايتات الصورة بترميز base64 دون بادئة data:. الحقول الأخرى معلومات مساعدة لا يُعتمد عليها.</summary>
            public string? ImageBase64 { get; set; }
            public string? ContentType { get; set; }
            public string? FileName { get; set; }
            public int? Width { get; set; }
            public int? Height { get; set; }
            /// <summary>يُتجاهل: لا تُجلب روابط من الطلب.</summary>
            public string? ImageUrl { get; set; }
            public string? Alt { get; set; }
            public int? PipeId { get; set; }
        }

        private static readonly JsonSerializerOptions ImageJson = new(JsonSerializerDefaults.Web);

        /// <summary>
        /// صورة غلاف المسودة من منصة الفريق: تُحفظ كما يحفظها الرفع اليدوي في صفحة التعديل وتحل محل السابقة.
        /// تنبيه: المنصة تفهم 404/405/501 دون {"error":"not_found"} على أن الموقع لا يستقبل الصور، فلا يُعاد غيرها هنا.
        /// </summary>
        [HttpPost("opportunities/{id:int}/image")]
        [RequestSizeLimit(ImageRequestMaxBytes)]
        public async Task<IActionResult> SetImage(int id)
        {
            var o = await _db.Opportunities.FirstOrDefaultAsync(x => x.Id == id);
            if (o == null) return NotFound(new { error = "not_found" });
            if (o.Status != OpportunityStatus.Draft) return Conflict(new { error = "not_draft" });

            // الجسم يُقرأ هنا لا بالربط التلقائي، فلا يُقرأ قبل التحقق من المفتاح
            ImageDto? d;
            try
            {
                d = await JsonSerializer.DeserializeAsync<ImageDto>(Request.Body, ImageJson, HttpContext.RequestAborted);
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                _log.LogWarning("Team API image {Id}: request body over {Limit} bytes", id, ImageRequestMaxBytes);
                return StatusCode(413, new { error = "too_large" });
            }
            catch (JsonException)
            {
                return BadRequest(new { error = "bad_json" });
            }

            var b64 = d?.ImageBase64?.Trim() ?? "";
            if (b64.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && b64.IndexOf(',') is var comma and > 0)
                b64 = b64[(comma + 1)..];
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(b64);
            }
            catch (FormatException)
            {
                _log.LogWarning("Team API image {Id}: rejected bad_image (base64)", id);
                return UnprocessableEntity(new { error = "bad_image" });
            }

            var check = _images.ValidateBytes(bytes);
            if (check.Error != null)
            {
                _log.LogWarning("Team API image {Id}: rejected {Error} ({Bytes} bytes, {Detail})", id, check.Error, bytes.Length, check.Detail);
                return check.Error == "too_large"
                    ? StatusCode(413, new { error = "too_large" })
                    : UnprocessableEntity(new { error = "bad_image" });
            }

            // الحفظ كالرفع اليدوي في صفحة التعديل: المجلد نفسه واسم عشوائي (fileName من الطلب لا يُستعمل)،
            // والصورة السابقة تبقى على القرص كما في الرفع اليدوي
            var previous = o.ImagePath;
            try
            {
                o.ImagePath = await _images.SaveAsync(bytes, check.Extension, "uploads/opportunities");
                await _db.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Team API image {Id}: save failed", id);
                return StatusCode(500, new { error = "save_failed" });
            }

            _log.LogInformation("Team API image {Id} (pipe {PipeId}): {Path} {Width}x{Height} {Bytes} bytes, replaced {Previous}",
                id, o.PipeId, o.ImagePath, check.Width, check.Height, bytes.Length, string.IsNullOrEmpty(previous) ? "-" : previous);
            return Ok(new { ok = true, imageUrl = BaseUrl + o.ImagePath });
        }

        /// <summary>إلغاء مسودة لم تُنشر (عند رفض الفرصة في المنصة). المنشور لا يُحذف من هنا.</summary>
        [HttpPost("opportunities/{id:int}/discard")]
        public async Task<IActionResult> Discard(int id)
        {
            var o = await _db.Opportunities.FirstOrDefaultAsync(x => x.Id == id);
            if (o == null) return Ok(new { ok = true, gone = true });
            if (o.Status == OpportunityStatus.Published) return Conflict(new { error = "published" });
            _db.Opportunities.Remove(o);
            await _db.SaveChangesAsync();
            return Ok(new { ok = true });
        }

        private async Task<ApplicationUser?> ApiUserAsync()
        {
            var email = _cfg["TeamApi:UserEmail"];
            if (!string.IsNullOrWhiteSpace(email))
            {
                var u = await _users.FindByEmailAsync(email);
                if (u != null) return u;
            }
            var admins = await _users.GetUsersInRoleAsync("Admin");
            return admins.OrderBy(a => a.CreatedAt).FirstOrDefault();
        }
    }

    /// <summary>يرفض كل طلب لا يحمل X-Team-Key مطابقًا لـ TeamApi:Key (مقارنة ثابتة الزمن).</summary>
    public class TeamApiKeyAttribute : Attribute, IAsyncAuthorizationFilter
    {
        // فلتر تفويض لا فلتر إجراء: يعمل قبل ربط النموذج، فلا يُقرأ جسم JSON (حتى 20 ميغابايت) لطلب بلا مفتاح
        public Task OnAuthorizationAsync(AuthorizationFilterContext ctx)
        {
            var cfg = ctx.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
            var expected = cfg["TeamApi:Key"] ?? "";
            var given = ctx.HttpContext.Request.Headers["X-Team-Key"].FirstOrDefault() ?? "";
            if (expected.Length < 24 || given.Length == 0 || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given)))
            {
                ctx.Result = new UnauthorizedObjectResult(new { error = "unauthorized" });
            }
            return Task.CompletedTask;
        }
    }
}
