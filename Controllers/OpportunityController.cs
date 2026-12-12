using Foras_Khadra.Data;
using Foras_Khadra.Helpers;
using Foras_Khadra.Models;
using Foras_Khadra.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using static Azure.Core.HttpHeader;
using static System.Net.Mime.MediaTypeNames;

namespace Foras_Khadra.Controllers
{
    [Authorize]
    public class OpportunityController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IWebHostEnvironment _env;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IImageUploadService _images;
        private readonly ISavedOpportunityService _saved;
        private readonly IApplicationTracker _tracker;

        public OpportunityController(ApplicationDbContext context, IWebHostEnvironment env, UserManager<ApplicationUser> userManager, IImageUploadService images, ISavedOpportunityService saved, IApplicationTracker tracker)
        {
            _context = context;
            _env = env;
            _userManager = userManager;
            _images = images;
            _saved = saved;
            _tracker = tracker;
        }

        // ================= INDEX =================
        // قائمة الإدارة (تشمل المسودات) — للأدمن فقط
        [Authorize(Roles = "Admin")]
        public IActionResult Index(bool availableOnly)
        {
            var query = _context.Opportunities.AsQueryable();

// اضفنا فلتره للفعاليات المفتوحه وفعاليات لها وقت محدد (غير منتهيه) 
           if (availableOnly)
            {
                query = query.Where(o => o.EndDate == null || o.EndDate >= DateTime.Now);
            }

            // تجميع الفرص مع استبعاد الفرص المجهوله لتجنب انهيار الواجهه 
            var opportunities = query.ToList();
            var grouped = opportunities 
.Where(o => o.Type.HasValue)
.GroupBy(o => o.Type.Value)
.ToDictionary(g => g.Key, g => g.ToList());

            return View(grouped);
        }

        // ================= CREATE =================
[HttpGet]
[Authorize(Roles = "Admin,Organization")]
public async Task<IActionResult> Create()
        {
            var model = new OpportunityCreateVM();
            var countries = await _context.Countries.ToListAsync();

            // احصل على لغة الموقع الحالية
            var culture = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;

            model.CountriesSelectList = countries.Select(c => new SelectListItem
            {
                Text = culture switch
                {
                    "en" => c.NameEn,
                    "fr" => c.NameFr,
                    _ => c.NameAr
                },
                Value = c.Id.ToString(),
                Selected = model.AvailableCountryIds?.Contains(c.Id) ?? false
            }).ToList();


            var currentUser = await _userManager.GetUserAsync(User);

            if (await _userManager.IsInRoleAsync(currentUser, "Organization"))
            {
                if (!currentUser.EmailConfirmed) return RedirectToAction("ConfirmRequired", "Account"); // المنظمة تنشر ببريد مؤكَّد فقط
                var org = await _context.Organizations.FirstOrDefaultAsync(o => o.UserId == currentUser.Id);
                if (org != null) model.PublishedBy = org.Name;
            }
            else if (await _userManager.IsInRoleAsync(currentUser, "Admin"))
            {
                model.PublishedBy = "Admin";
            }

            ViewBag.FieldOptions = await _context.Fields.OrderBy(f => f.SortOrder).ToListAsync();
            return View(model);
        }

        [HttpPost]
        [Authorize(Roles = "Admin,Organization")]
        public async Task<IActionResult> Create(OpportunityCreateVM model, [FromServices] IOpportunityReviewService review, [FromServices] IOrganizationFollowService follows)
        {
           
            if (model.DeadlineType == DeadlineType.SpecificDate && model.EndDate == null)
            {
                ModelState.AddModelError("EndDate", "End date is required when selecting specific date.");
            }
            if (model.Facets.Validate() is string facetError) ModelState.AddModelError("Facets", facetError);
            if (model.Image != null && _images.Validate(model.Image) is string imageError)
            {
                ModelState.AddModelError("Image", imageError);
            }
            if (!ModelState.IsValid)
            {
                // إعادة ملء قائمة الدول حسب لغة الموقع
                var countries = await _context.Countries.ToListAsync();
                var culture = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;

                model.CountriesSelectList = countries.Select(c => new SelectListItem
                {
                    Text = culture switch
                    {
                        "en" => c.NameEn,
                        "fr" => c.NameFr,
                        _ => c.NameAr
                    },
                    Value = c.Id.ToString(),
                    Selected = model.AvailableCountryIds?.Contains(c.Id) ?? false
                }).ToList();

                ViewBag.FieldOptions = await _context.Fields.OrderBy(f => f.SortOrder).ToListAsync();
                return View(model);
            }

            string imagePath = null;
            if (model.Image != null)
            {
                imagePath = await _images.SaveAsync(model.Image, "uploads/opportunities");
            }

            var currentUser = await _userManager.GetUserAsync(User);
            if (currentUser == null) return RedirectToAction("Login", "Account");

            var org = await _context.Organizations.FirstOrDefaultAsync(o => o.UserId == currentUser.Id);

            var opportunity = new Opportunity
            {
                TitleAr = model.TitleAr,
                TitleEn = model.TitleEn,
                TitleFr = model.TitleFr,
                // تعقيم HTML القادم من المحرر قبل التخزين
                DescriptionAr = SafeHtml.Clean(model.DescriptionAr),
                DescriptionEn = SafeHtml.Clean(model.DescriptionEn),
                DescriptionFr = SafeHtml.Clean(model.DescriptionFr),
                DetailsAr = SafeHtml.Clean(model.DetailsAr),
                DetailsEn = SafeHtml.Clean(model.DetailsEn),
                DetailsFr = SafeHtml.Clean(model.DetailsFr),
                AvailableCountries = model.AvailableCountryIds != null
                    ? await _context.Countries
                        .Where(c => model.AvailableCountryIds.Contains(c.Id))
                        .ToListAsync()
                    : new List<Country>(),
                EligibilityCriteriaAr = SafeHtml.Clean(model.EligibilityCriteriaAr),
                EligibilityCriteriaEn = SafeHtml.Clean(model.EligibilityCriteriaEn),
                EligibilityCriteriaFr = SafeHtml.Clean(model.EligibilityCriteriaFr),
                BenefitsAr = SafeHtml.Clean(model.BenefitsAr),
                BenefitsEn = SafeHtml.Clean(model.BenefitsEn),
                BenefitsFr = SafeHtml.Clean(model.BenefitsFr),
                ApplyLink = HttpUrl.Normalize(model.ApplyLink)!,
                ImagePath = imagePath,
                DeadlineType = model.DeadlineType,

                EndDate = model.DeadlineType == DeadlineType.SpecificDate
        ? model.EndDate
        : null,

                PublishedBy = org != null ? org.Name : "Admin",
                Type = model.Type.Value,
                CreatedByUserId = currentUser.Id,
                IsPublishedByAdmin = await _userManager.IsInRoleAsync(currentUser, "Admin"),
                IsPublishedByOrganization = await _userManager.IsInRoleAsync(currentUser, "Organization")
            };

            model.Facets.ApplyTo(opportunity, await _context.Fields.ToListAsync());

            var isAdminCreate = await _userManager.IsInRoleAsync(currentUser, "Admin");
            if (!isAdminCreate && org != null)
            {
                if (!currentUser.EmailConfirmed) return RedirectToAction("ConfirmRequired", "Account");
                // فرص المنظمات غير الموثَّقة تنتظر اعتماد المدير؛ المنظمة الموقوفة لا تنشر
                if (org.IsSuspended) return Forbid();
                opportunity.Status = review.StatusFor(org);
                if (opportunity.Status == OpportunityStatus.PendingReview) opportunity.SubmittedAt = DateTime.Now; // زمن المراجعة (5.1)
            }

            _context.Opportunities.Add(opportunity);
            await _context.SaveChangesAsync();
            // المنظمة الموثَّقة تنشر مباشرة: متابعوها يُشعَرون الآن (3.2)
            if (opportunity.Status == OpportunityStatus.Published && org != null) await follows.NotifyFollowersAsync(opportunity.Id);
            if (opportunity.Status == OpportunityStatus.PendingReview)
            {
                await review.NotifyAdminsAsync(opportunity.Id);
                TempData["OrgMessage"] = "pending";
            }

            return RedirectToAction(isAdminCreate ? "Index" : "OrgOpportunities");
        }
        [HttpPost]
        [Authorize(Roles = "Admin,Organization")]
        public async Task<IActionResult> Edit(OpportunityEditVM model, [FromServices] IOpportunityReviewService review, [FromServices] IPublishRequestService requests, [FromServices] IOrganizationFollowService follows)
        {
            if (model.Facets.Validate() is string facetError) ModelState.AddModelError("Facets", facetError);
            if (model.Image != null && _images.Validate(model.Image) is string imageError)
            {
                ModelState.AddModelError("Image", imageError);
            }

            // حالة الفرصة وصورتها الحالية: لإعادة عرض الصفحة عند الخطأ، ولشروط نشر المسودة (كما في TeamApi publish)
            var current = await _context.Opportunities
                .Where(o => o.Id == model.Id)
                .Select(o => new { o.Status, o.ImagePath })
                .FirstOrDefaultAsync();
            // زر «حفظ ونشر» للمدير على كل ما ليس منشورًا (مسودة المنصة، بانتظار المراجعة، مرفوضة)
            model.IsDraft = current != null && current.Status != OpportunityStatus.Published && User.IsInRole("Admin");
            model.ImagePath ??= current?.ImagePath;

            if (model.Publish && model.IsDraft)
            {
                if (model.Image == null && string.IsNullOrEmpty(current?.ImagePath))
                    ModelState.AddModelError("Image", "لا يمكن نشر الفرصة دون صورة غلاف؛ ارفع صورة ثم اضغط «حفظ ونشر».");
                if (model.DeadlineType == DeadlineType.SpecificDate && model.EndDate != null && model.EndDate.Value.Date < DateTime.Now.Date)
                    ModelState.AddModelError("EndDate", "موعد التقديم مضى؛ عدّل التاريخ قبل النشر.");
            }

            // أولاً تحقق من صحة الموديل
            if (!ModelState.IsValid)
            {
                var countries = await _context.Countries.ToListAsync();
                var culture = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;

                model.CountriesSelectList = countries.Select(c => new SelectListItem
                {
                    Text = culture switch
                    {
                        "en" => c.NameEn,
                        "fr" => c.NameFr,
                        _ => c.NameAr
                    },
                    Value = c.Id.ToString(),
                    Selected = model.AvailableCountryIds?.Contains(c.Id) ?? false
                }).ToList();

                ViewBag.FieldOptions = await _context.Fields.OrderBy(f => f.SortOrder).ToListAsync();
                return View(model);
            }

            // جلب المستخدم الحالي
            var currentUser = await _userManager.GetUserAsync(User);
            if (currentUser == null) return RedirectToAction("Login", "Account");

            var org = await _context.Organizations.FirstOrDefaultAsync(o => o.UserId == currentUser.Id);

            // جلب الفرصة الحالية بدل إنشاء واحدة جديدة
            var opportunity = await _context.Opportunities
                .Include(o => o.AvailableCountries)
                .Include(o => o.Fields)
                .FirstOrDefaultAsync(o => o.Id == model.Id);

            if (opportunity == null) return NotFound();

            if (opportunity.CreatedByUserId != currentUser.Id && !await _userManager.IsInRoleAsync(currentUser, "Admin"))
                return Forbid();

            // تحديث الحقول
            opportunity.TitleAr = model.TitleAr;
            opportunity.TitleEn = model.TitleEn;
            opportunity.TitleFr = model.TitleFr;
            // تعقيم HTML القادم من المحرر قبل التخزين
            opportunity.DescriptionAr = SafeHtml.Clean(model.DescriptionAr);
            opportunity.DescriptionEn = SafeHtml.Clean(model.DescriptionEn);
            opportunity.DescriptionFr = SafeHtml.Clean(model.DescriptionFr);
            opportunity.DetailsAr = SafeHtml.Clean(model.DetailsAr);
            opportunity.DetailsEn = SafeHtml.Clean(model.DetailsEn);
            opportunity.DetailsFr = SafeHtml.Clean(model.DetailsFr);
            opportunity.EligibilityCriteriaAr = SafeHtml.Clean(model.EligibilityCriteriaAr);
            opportunity.EligibilityCriteriaEn = SafeHtml.Clean(model.EligibilityCriteriaEn);
            opportunity.EligibilityCriteriaFr = SafeHtml.Clean(model.EligibilityCriteriaFr);
            opportunity.BenefitsAr = SafeHtml.Clean(model.BenefitsAr);
            opportunity.BenefitsEn = SafeHtml.Clean(model.BenefitsEn);
            opportunity.BenefitsFr = SafeHtml.Clean(model.BenefitsFr);
            opportunity.ApplyLink = HttpUrl.Normalize(model.ApplyLink) ?? opportunity.ApplyLink;
            opportunity.Type = model.Type ?? opportunity.Type;
            opportunity.DeadlineType = model.DeadlineType;

            opportunity.EndDate = model.DeadlineType == DeadlineType.SpecificDate
                ? model.EndDate
                : null;
            // تحديث الصورة فقط إذا تم رفعها
            if (model.Image != null)
            {
                var oldImage = opportunity.ImagePath;
                opportunity.ImagePath = await _images.SaveAsync(model.Image, "uploads/opportunities");
                _images.Delete(oldImage); // الصورة المستبدلة لا تبقى على القرص
            }

            // تحديث الدول المتاحة
            if (model.AvailableCountryIds != null)
            {
                opportunity.AvailableCountries = await _context.Countries
                    .Where(c => model.AvailableCountryIds.Contains(c.Id))
                    .ToListAsync();
            }
            else
            {
                opportunity.AvailableCountries = new List<Country>();
            }

            // تحديث من نشر
            if (org != null) opportunity.PublishedBy = org.Name; // تعديل المدير لا يسرق اسم المنظمة الناشرة
            opportunity.IsPublishedByAdmin = await _userManager.IsInRoleAsync(currentUser, "Admin");
            opportunity.IsPublishedByOrganization = await _userManager.IsInRoleAsync(currentUser, "Organization");

            model.Facets.ApplyTo(opportunity, await _context.Fields.ToListAsync());

            if (opportunity.IsPublishedByAdmin)
            {
                // اعتماد مسودة المنصة أو فرصة معلّقة/مرفوضة: الأدمن وحده ينشر، ويصير تاريخ النشر لحظة الاعتماد
                if (model.Publish && opportunity.Status != OpportunityStatus.Published && opportunity.Status != OpportunityStatus.Suspended)
                {
                    opportunity.Status = OpportunityStatus.Published;
                    opportunity.PublishDate = DateTime.Now;
                    opportunity.ReviewedAt = DateTime.Now;
                    opportunity.ReviewNote = null;
                }
            }
            else if (org != null)
            {
                // تعديل المنظمة يعيد الفرصة إلى المراجعة ما لم تكن موثَّقة؛ الموقوفة لا تعدّل
                if (org.IsSuspended) return Forbid();
                var wasPending = opportunity.Status == OpportunityStatus.PendingReview;
                if (opportunity.Status != OpportunityStatus.Draft)
                {
                    opportunity.Status = review.StatusFor(org);
                    opportunity.ReviewNote = null;
                    // زمن المراجعة (5.1): يبدأ عند دخول الطابور؛ تعديل فرصة معلّقة أصلًا لا يصفّر العدّاد
                    if (opportunity.Status == OpportunityStatus.PendingReview && (!wasPending || opportunity.SubmittedAt == null)) opportunity.SubmittedAt = DateTime.Now;
                }
            }

            var existingRequest = await _context.ReelsRequests
    .FirstOrDefaultAsync(r => r.OpportunityId == opportunity.Id);

            if (existingRequest != null && existingRequest.Status == ReelsRequestStatus.Rejected)
            {
                existingRequest.SetStatus(ReelsRequestStatus.Pending);
                existingRequest.RejectionReason = null;
                existingRequest.RequestDate = DateTime.Now; // ترجع Pending تلقائياً
            }
            // حفظ التغييرات
            _context.Opportunities.Update(opportunity);
            await _context.SaveChangesAsync();
            // طلب نشر من بوابة المنظمات مرتبط بهذه الفرصة؟ يُغلق وتُراسَل المنظمة بالرابط
            if (opportunity.Status == OpportunityStatus.Published) await requests.MarkPublishedAsync(opportunity.Id);
            // متابعو المنظمة يُشعَرون مرة واحدة لكل فرصة منشورة (الخدمة تتجاهل فرص الإدارة والمكرَّر) — 3.2
            if (opportunity.Status == OpportunityStatus.Published) await follows.NotifyFollowersAsync(opportunity.Id);
            if (opportunity.Status == OpportunityStatus.PendingReview)
            {
                await review.NotifyAdminsAsync(opportunity.Id);
                TempData["OrgMessage"] = "pending";
            }

            // إعادة التوجيه حسب الدور
            bool isAdmin = await _userManager.IsInRoleAsync(currentUser, "Admin");
            return RedirectToAction(isAdmin ? "Index" : "OrgOpportunities");
        }


        // ================= EDIT GET =================
        [Authorize(Roles = "Admin,Organization")]
        [HttpGet]
        public async Task<IActionResult> Edit(int id)
        {
            var opp = await _context.Opportunities
                .Include(o => o.AvailableCountries)
                .Include(o => o.Fields)
                .FirstOrDefaultAsync(o => o.Id == id);

            if (opp == null) return NotFound();

            var currentUser = await _userManager.GetUserAsync(User);
            if (currentUser == null) return RedirectToAction("Login", "Account");

            if (opp.CreatedByUserId != currentUser.Id && !await _userManager.IsInRoleAsync(currentUser, "Admin"))
                return Forbid();

            var countries = await _context.Countries.ToListAsync();
            var culture = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;

            var model = new OpportunityEditVM
            {
                Id = opp.Id,
                TitleAr = opp.TitleAr,
                TitleEn = opp.TitleEn,
                TitleFr = opp.TitleFr,
                PublishedBy = opp.PublishedBy,
                Type = opp.Type,
                DescriptionAr = opp.DescriptionAr,
                DescriptionEn = opp.DescriptionEn,
                DescriptionFr = opp.DescriptionFr,
                DetailsAr = opp.DetailsAr,
                DetailsEn = opp.DetailsEn,
                DetailsFr = opp.DetailsFr,
                DeadlineType = opp.DeadlineType ?? DeadlineType.NotSpecified,
                EndDate = opp.EndDate,
                AvailableCountryIds = opp.AvailableCountries?.Select(c => c.Id).ToList() ?? new List<int>(),
                CountriesSelectList = countries.Select(c => new SelectListItem
                {
                    Text = culture switch
                    {
                        "en" => c.NameEn,
                        "fr" => c.NameFr,
                        _ => c.NameAr
                    },
                    Value = c.Id.ToString(),
                    Selected = opp.AvailableCountries?.Any(ac => ac.Id == c.Id) ?? false
                }).ToList(),
                BenefitsAr = opp.BenefitsAr,
                BenefitsEn = opp.BenefitsEn,
                BenefitsFr = opp.BenefitsFr,
                EligibilityCriteriaAr = opp.EligibilityCriteriaAr,
                EligibilityCriteriaEn = opp.EligibilityCriteriaEn,
                EligibilityCriteriaFr = opp.EligibilityCriteriaFr,
                ApplyLink = opp.ApplyLink,
                ImagePath = opp.ImagePath,
                IsDraft = opp.Status != OpportunityStatus.Published && User.IsInRole("Admin"),
                Facets = FacetFormVM.From(opp)
            };
            ViewBag.FieldOptions = await _context.Fields.OrderBy(f => f.SortOrder).ToListAsync();

            return View(model);
        }




        // ================= DELETE =================
        // POST فقط: الحذف عبر GET يُستغل بمجرد رابط/صورة في صفحة خارجية
        [HttpPost]
        [Authorize(Roles = "Admin,Organization")]
        public async Task<IActionResult> Delete(int id)
        {
            var opp = await _context.Opportunities.FindAsync(id);
            if (opp == null) return NotFound();

            var currentUser = await _userManager.GetUserAsync(User);
            if (currentUser == null) return RedirectToAction("Login", "Account");

            if (opp.CreatedByUserId != currentUser.Id && !await _userManager.IsInRoleAsync(currentUser, "Admin"))
                return Forbid();

            _images.Delete(opp.ImagePath);
            _context.Opportunities.Remove(opp);
            await _context.SaveChangesAsync();

            return RedirectToAction(await _userManager.IsInRoleAsync(currentUser, "Admin") ? "Index" : "OrgOpportunities");
        }

        // ================= GO (بوابة روابط التقديم) =================
        /// <summary>
        /// كل أزرار «قدّم الآن» تمر من هنا: يتحقق أن الرابط http/https (لا javascript:)، يعدّ النقرة في الإحصاء اليومي
        /// (OpportunityDailyStats — أساس تقرير الوصول للمنظمات) ثم يحوّل إلى موقع الجهة. غير المسجَّل يُرسل للدخول.
        /// </summary>
        [AllowAnonymous]
        [HttpGet]
        public async Task<IActionResult> Go(int id, [FromServices] IApplyClickCounter clicks, [FromServices] IAnalytics analytics, [FromServices] IOpportunityReportService reports)
        {
            var opp = await _context.Opportunities.AsNoTracking()
                .Where(o => o.Id == id)
                .Select(o => new { o.Status, o.ApplyLink, o.Type })
                .FirstOrDefaultAsync();
            if (opp == null || opp.Status != OpportunityStatus.Published) return NotFound();

            // بلاغات الزوار أوقفت التقديم مؤقتًا (3.1): لا تحويل حتى يراجع المدير البلاغات
            if (await reports.IsApplyHiddenAsync(id))
            {
                analytics.Event("go.hidden");
                return RedirectToAction("Details", "Opportunity", new { id });
            }

            // الوظائف والتدريب والتطوع مفتوحة للزائر وبلا تأكيد بريد (Google for Jobs يرفض جدار الدخول — المرحلة 2.4)؛
            // بقية الأنواع تطلب الدخول ثم تأكيد البريد عند «قدّم الآن» فقط (التصفح والحفظ بلا تأكيد)
            var jobLike = opp.Type is OpportunityType.Jobs or OpportunityType.Internships or OpportunityType.Volunteering;
            if (User.Identity?.IsAuthenticated != true)
            {
                if (!jobLike)
                {
                    analytics.Event("go.guest");
                    return RedirectToAction("Login", "Account", new { returnUrl = Url.Action("Details", "Opportunity", new { id }) });
                }
                analytics.Event("go.guest.job");
            }
            else if (!jobLike)
            {
                var applicant = await _userManager.GetUserAsync(User);
                if (applicant != null && !applicant.EmailConfirmed && !User.IsInRole("Admin"))
                {
                    analytics.Event("go.unconfirmed");
                    return RedirectToAction("ConfirmRequired", "Account", new { returnUrl = Url.Action("Details", "Opportunity", new { id }) });
                }
            }

            var target = HttpUrl.Normalize(opp.ApplyLink);
            if (target == null) return NotFound();

            await clicks.CountAsync(id);
            analytics.Event("go.click");
            return Redirect(target);
        }

        /// <summary>
        /// «أبلغ عن مشكلة» (3.1): للزائر والعضو. الخدمة تمنع التكرار من المُبلِّغ نفسه، وبلاغان من مُبلِّغَين مختلفَين
        /// يوقفان زر التقديم ويُشعران المدير. يرد JSON لطلبات fetch وإلا يعود إلى صفحة الفرصة برسالة.
        /// </summary>
        [AllowAnonymous]
        [HttpPost]
        [EnableRateLimiting("contact")]
        public async Task<IActionResult> Report(int id, OpportunityReportReason reason, string? details, string? email,
            [FromServices] IOpportunityReportService reports, [FromServices] IAnalytics analytics)
        {
            var userId = _userManager.GetUserId(User);
            var key = OpportunityReportService.ReporterKeyFor(userId, HttpContext.Connection.RemoteIpAddress?.ToString(), Request.Headers.UserAgent.ToString());
            var result = await reports.SubmitAsync(id, reason, details, key, userId, email);
            if (result == null) return NotFound();
            analytics.Event("report.sent", reason.ToString());

            var wantsJson = Request.Headers.XRequestedWith == "XMLHttpRequest" || Request.Headers.Accept.ToString().Contains("application/json");
            if (wantsJson) return Json(new { ok = true, added = result.Added, hidden = result.ApplyHidden });

            TempData["Reported"] = result.Added ? "sent" : "duplicate";
            return RedirectToAction("Details", "Opportunity", new { id });
        }

        /// <summary>سؤال عضو على فرصة (4.6): يُحفظ بانتظار جواب المدير ولا يظهر قبل النشر؛ 5 أسئلة معلّقة كحد أقصى للعضو.</summary>
        [Authorize(Roles = "User")]
        [HttpPost]
        [EnableRateLimiting("contact")]
        public async Task<IActionResult> Ask(int id, string? question)
        {
            var userId = _userManager.GetUserId(User);
            if (userId == null) return Challenge();
            question = (question ?? string.Empty).Trim();
            var exists = await _context.Opportunities.AnyAsync(o => o.Id == id && o.Status == OpportunityStatus.Published);
            if (!exists || question.Length < 10) { TempData["Asked"] = "invalid"; return RedirectToAction("Details", new { id }); }
            if (question.Length > OpportunityQuestion.MaxQuestion) question = question[..OpportunityQuestion.MaxQuestion];
            var pending = await _context.OpportunityQuestions.CountAsync(x => x.UserId == userId && x.Status == QuestionStatus.Pending);
            if (pending >= 5) { TempData["Asked"] = "limit"; return RedirectToAction("Details", new { id }); }

            _context.OpportunityQuestions.Add(new OpportunityQuestion
            {
                OpportunityId = id, QuestionAr = question, UserId = userId,
                Lang = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
            });
            await _context.SaveChangesAsync();
            TempData["Asked"] = "sent";
            return RedirectToAction("Details", new { id });
        }

        /// <summary>تقويم webcal شخصي (4.3): كل مواعيد الفرص المحفوظة القادمة؛ الرابط يحمل رمزًا محميًا بمفاتيح Data Protection فلا يحتاج دخولًا.</summary>
        [AllowAnonymous]
        [HttpGet("/calendar/{token}.ics")]
        public async Task<IActionResult> CalendarFeed(string token, [FromServices] Microsoft.AspNetCore.DataProtection.IDataProtectionProvider dp)
        {
            string userId;
            try { userId = dp.CreateProtector("webcal").Unprotect(token); }
            catch (Exception) { return NotFound(); }

            var lang = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            var today = DateTime.Now.Date;
            var items = await _context.SavedOpportunities.AsNoTracking()
                .Where(s => s.UserId == userId && s.Opportunity!.Status == OpportunityStatus.Published
                    && s.Opportunity.DeadlineType == DeadlineType.SpecificDate && s.Opportunity.EndDate != null && s.Opportunity.EndDate >= today.AddDays(-1))
                .Select(s => new { s.Opportunity!.Id, s.Opportunity.TitleAr, s.Opportunity.TitleEn, s.Opportunity.TitleFr, EndDate = s.Opportunity.EndDate!.Value })
                .ToListAsync();
            var baseUrl = $"{Request.Scheme}://{Request.Host}";
            var prefix = lang == "en" ? "Deadline: " : lang == "fr" ? "Date limite : " : "الموعد النهائي: ";
            var events = items.Select(o =>
            {
                var title = lang == "en" ? o.TitleEn : lang == "fr" ? o.TitleFr : o.TitleAr;
                return (o.Id, prefix + title, o.EndDate, baseUrl + Url.Action("Details", "Opportunity", new { id = o.Id, slug = SlugHelper.Make(title) }));
            });
            var ics = CalendarHelper.BuildCalendar(lang == "en" ? "Foras Khadra — my deadlines" : lang == "fr" ? "Foras Khadra — mes échéances" : "فرص خضراء — مواعيدي", events);
            Response.Headers.CacheControl = "private,max-age=600";
            return File(System.Text.Encoding.UTF8.GetBytes(ics), "text/calendar; charset=utf-8");
        }

        /// <summary>
        /// الرابط القصير للمشاركة (خطة النمو 0.6): /o/12 → 301 إلى الرابط القانوني للفرصة بلغة الرابط.
        /// الاستعلام (utm_source=share-whatsapp…) يبقى فيظهر مصدر الزيارة في التحليلات.
        /// </summary>
        [AllowAnonymous]
        [HttpGet]
        public async Task<IActionResult> Short(int id)
        {
            var lang = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            var opp = await _context.Opportunities.AsNoTracking()
                .Where(o => o.Id == id && o.Status == OpportunityStatus.Published)
                .Select(o => new { o.TitleAr, o.TitleEn, o.TitleFr })
                .FirstOrDefaultAsync();
            if (opp == null) return NotFound();
            var title = lang == "en" ? opp.TitleEn : lang == "fr" ? opp.TitleFr : opp.TitleAr;
            return RedirectPermanent(Url.Action("Details", "Opportunity", new { id, slug = SlugHelper.Make(title) }) + Request.QueryString);
        }

        // ================= DETAILS =================
        [AllowAnonymous]
        [HttpGet]
        public async Task<IActionResult> Details(int id, [FromServices] IOpportunityReportService reports, [FromServices] IOrganizationFollowService follows)
        {
            var opp = await _context.Opportunities
                .Include(o => o.AvailableCountries)
                .Include(o => o.Fields)
                .FirstOrDefaultAsync(o => o.Id == id);

            if (opp == null) return NotFound();
            // غير المنشور (مسودة المنصة، بانتظار المراجعة، مرفوضة، موقوفة) يراه المدير وصاحبه فقط
            if (opp.Status != OpportunityStatus.Published)
            {
                var viewerId = _userManager.GetUserId(User);
                var canPreview = User.Identity?.IsAuthenticated == true
                    && (User.IsInRole("Admin") || (viewerId != null && viewerId == opp.CreatedByUserId));
                if (!canPreview) return NotFound();
            }

            var creator = await _userManager.FindByIdAsync(opp.CreatedByUserId);
            opp.IsPublishedByAdmin = creator != null && await _userManager.IsInRoleAsync(creator, "Admin");

            var userId = _userManager.GetUserId(User);
            ViewBag.IsSaved = userId != null && await _saved.IsSavedAsync(userId, opp.Id);
            ViewBag.EmailUnconfirmed = userId != null && !User.IsInRole("Admin") && (await _userManager.FindByIdAsync(userId))?.EmailConfirmed == false;
            ViewBag.IsWatching = userId != null && await _tracker.IsWatchingAsync(userId, opp.Id);
            ViewBag.SaveCount = (await _saved.SaveCountsAsync(new[] { opp.Id })).GetValueOrDefault(opp.Id);

            // الثقة (3.1): بلاغان مفتوحان من مُبلِّغَين مختلفَين يوقفان زر التقديم؛ ومنظمة الناشر لشارة التوثيق وزر المتابعة (3.2)
            var openReporters = await reports.OpenReportersAsync(opp.Id);
            ViewBag.OpenReporters = openReporters;
            ViewBag.ApplyHidden = OpportunityReportService.IsApplyHidden(openReporters);
            ViewBag.Reported = TempData["Reported"] as string;
            Organization? creatorOrg = null;
            if (creator != null && !opp.IsPublishedByAdmin)
                creatorOrg = await _context.Organizations.AsNoTracking().FirstOrDefaultAsync(o => o.UserId == creator.Id);
            ViewBag.CreatorOrg = creatorOrg;
            ViewBag.IsFollowing = creatorOrg != null && userId != null && User.IsInRole("User") && await follows.IsFollowingAsync(userId, creatorOrg.Id);

            // المرحلة 4: أسئلة وأجوبة منشورة (4.6)، «N يتابعون» (محفوظات + مراقبو الدورة)، ودليل التقديم للبرنامج (4.1)
            ViewBag.Questions = await _context.OpportunityQuestions.AsNoTracking()
                .Where(x => x.OpportunityId == opp.Id && x.Status == QuestionStatus.Published)
                .OrderByDescending(x => x.IsCurated).ThenBy(x => x.SortOrder).ThenBy(x => x.CreatedAt)
                .ToListAsync();
            ViewBag.Followers = await _context.SavedOpportunities.CountAsync(s => s.OpportunityId == opp.Id)
                + await _context.CycleWatches.CountAsync(w => w.OpportunityId == opp.Id);
            ViewBag.Guide = string.IsNullOrEmpty(opp.ProgramKey) ? null
                : await _context.ApplicationGuides.AsNoTracking().FirstOrDefaultAsync(g => g.ProgramKey == opp.ProgramKey && g.IsPublished);
            ViewBag.Asked = TempData["Asked"] as string;
            // خطة النمو 0.7: فرص مشابهة مفتوحة — الصفحة (خصوصًا المغلقة) ليست نهاية مسدودة
            ViewBag.Similar = opp.Status == OpportunityStatus.Published
                ? await SimilarOpportunities.ForAsync(_context, opp, DateTime.Now)
                : new List<SimilarOpportunity>();

            // "تابعت مؤخرًا" للمسجّلين (المنظمات والإدارة تتصفح لأغراض أخرى)
            if (userId != null && opp.Status == OpportunityStatus.Published && !User.IsInRole("Organization") && !User.IsInRole("Admin"))
                await _tracker.RecordViewAsync(userId, opp.Id);

            return View(opp);
        }

        /// <summary>ملف تقويم (.ics) ليوم الموعد النهائي مع تنبيه قبله بثلاثة أيام — زر "ذكّرني بالموعد".</summary>
        [AllowAnonymous]
        [HttpGet]
        public async Task<IActionResult> Calendar(int id)
        {
            var opp = await _context.Opportunities.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id);
            if (opp == null || opp.Status != OpportunityStatus.Published
                || opp.DeadlineType != Foras_Khadra.Models.DeadlineType.SpecificDate || !opp.EndDate.HasValue)
                return NotFound();

            var lang = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            var title = lang switch { "en" => opp.TitleEn, "fr" => opp.TitleFr, _ => opp.TitleAr };
            var prefix = lang == "en" ? "Deadline: " : lang == "fr" ? "Date limite : " : "الموعد النهائي: ";
            var url = Url.Action("Details", "Opportunity", new { id = opp.Id, slug = SlugHelper.Make(title) }, Request.Scheme) ?? "";

            var ics = CalendarHelper.BuildDeadlineEvent(opp.Id, prefix + title, opp.EndDate.Value, url);
            return File(System.Text.Encoding.UTF8.GetBytes(ics), "text/calendar; charset=utf-8", $"foras-khadra-{opp.Id}.ics");
        }

        // ================= SAVED OPPORTUNITIES =================
        /// <summary>يحفظ الفرصة أو يلغي حفظها (زر الإشارة المرجعية). JSON: { saved: true/false }.</summary>
        [HttpPost]
        public async Task<IActionResult> ToggleSave(int id)
        {
            var userId = _userManager.GetUserId(User);
            if (userId == null) return Unauthorized();

            var saved = await _saved.ToggleAsync(userId, id);
            return Json(new { saved });
        }

        /// <summary>"فرصي": المحفوظات مقسّمة (عاجل / قيد التحضير / قدّمت / النتائج / انتهت) مع العدّ التنازلي — الشاشة الأساسية في تطبيق الهاتف.</summary>
        [HttpGet]
        public async Task<IActionResult> Saved([FromServices] Microsoft.AspNetCore.DataProtection.IDataProtectionProvider dp)
        {
            var userId = _userManager.GetUserId(User);
            if (userId == null) return Challenge();

            var opportunities = await _saved.ListAsync(userId);
            var cards = await _tracker.CardsAsync(userId, opportunities.Select(o => o.Id));
            var lang = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            // رابط التقويم الشخصي (webcal، 4.3): رمز محمي ثابت لهذا العضو
            ViewBag.WebcalPath = "/calendar/" + dp.CreateProtector("webcal").Protect(userId) + ".ics";
            return View(MyOpportunitiesViewModel.Build(opportunities, cards, lang));
        }

        // ================= ORG OPPORTUNITIES =================
        [Authorize(Roles = "Organization")]
        public async Task<IActionResult> OrgOpportunities()
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return RedirectToAction("Login", "Account");

            var org = await _context.Organizations.FirstOrDefaultAsync(o => o.UserId == user.Id);
            var opportunities = await _context.Opportunities
    .Where(o => o.CreatedByUserId == user.Id)
    .Include(o => o.AvailableCountries)
    .AsNoTracking()
    .ToListAsync();

            // طلبات الريلز للمنظمة كلها باستعلام واحد بدل استعلام لكل فرصة
            var requestsByOpportunity = org == null
                ? new Dictionary<int, ReelsRequest>()
                : (await _context.ReelsRequests
                        .Where(r => r.OrganizationId == org.Id)
                        .AsNoTracking()
                        .ToListAsync())
                    .GroupBy(r => r.OpportunityId)
                    .ToDictionary(g => g.Key, g => g.First());

            var model = new OrgOpportunityPageVM
            {
                OrganizationName = org?.Name,
                Opportunities = opportunities.Select(o =>
                {
                    requestsByOpportunity.TryGetValue(o.Id, out var request);

                    return new OrgOpportunityVM
                    {
                        Id = o.Id,
                        ReviewStatus = o.Status,
                        ReviewNote = o.ReviewNote,
                        TitleAr = o.TitleAr,
                        TitleEn = o.TitleEn,
                        TitleFr = o.TitleFr,
                        DescriptionAr = o.DescriptionAr,
                        DescriptionEn = o.DescriptionEn,
                        DescriptionFr = o.DescriptionFr,
                        AvailableCountries = o.DisplayCountries.ToList(), // «كل دول العالم»/«الوطن العربي» تُعرض بلا قائمة دولها
                        Type = o.Type,
                        PublishDate = o.PublishDate,
                        ImagePath = o.ImagePath,
                        HasRequestedReels = request != null,
                        IsReelsCompleted = request?.IsCompleted ?? false,
                        IsReelsRejected = request?.IsRejected ?? false,
                        RejectionReason = request?.RejectionReason ?? "",
                        IsReelsInProgress = request?.IsInProgress ?? false
                    };
                }).ToList()
            };

            return View(model);
        }

        // ================= TOGGLE REELS REQUEST =================
        [HttpPost]
        [Authorize(Roles = "Organization")]
        public async Task<IActionResult> ToggleReelsRequest(int id, [FromBody] ReelsRequestDto dto)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return BadRequest();

            var org = await _context.Organizations.FirstOrDefaultAsync(o => o.UserId == user.Id);
            if (org == null) return BadRequest();
            // المنظمة تطلب الريلز لفرصها فقط
            if (!await _context.Opportunities.AnyAsync(o => o.Id == id && o.CreatedByUserId == user.Id)) return NotFound();

            var request = await _context.ReelsRequests
                .FirstOrDefaultAsync(r => r.OpportunityId == id && r.OrganizationId == org.Id);

            if (dto.RequestReels)
            {
                if (request == null)
                {
                    request = new ReelsRequest
                    {
                        OpportunityId = id,
                        OrganizationId = org.Id,
                        RequestDate = DateTime.Now,
                        IsCompleted = false
                    };
                    _context.ReelsRequests.Add(request);
                }
            }
            else
            {
                if (request != null)
                {
                    _context.ReelsRequests.Remove(request);
                }
            }

            await _context.SaveChangesAsync();
            return Ok();
        }

        public class ReelsRequestDto
        {
            public bool RequestReels { get; set; }
        }


    }
}
