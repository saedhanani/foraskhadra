using Foras_Khadra.Data;
using Foras_Khadra.Helpers;
using Foras_Khadra.Models;
using Foras_Khadra.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication; // MapJsonKey (مطالبات Google)
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Rewrite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Events;
using System.Globalization;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// ===== Logging (Serilog): الكونسول + ملف يومي في logs/ (يُحتفظ بـ 30 يومًا) =====
builder.Host.UseSerilog((ctx, cfg) => cfg
    .ReadFrom.Configuration(ctx.Configuration)
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File("logs/log-.txt", rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30));

// ===== إعداد قاعدة البيانات =====
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlServer(connectionString));

// ===== مفاتيح حماية البيانات (كوكي الدخول ورموز CSRF) تُحفظ في App_Data حتى لا يُطرد الجميع عند كل إعادة تشغيل للتطبيق على الاستضافة =====
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, "App_Data", "DataProtection-Keys")))
    .SetApplicationName("Foras_Khadra");

// ===== إعداد Identity =====
builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
{
    // الحد الأدنى للموقع كله: 8 أحرف ورقم (تسجيل البوصلة المختصر). نماذج التسجيل الأخرى تبقي شرطها الأشد
    // (حرف كبير وصغير ورمز) عبر RegularExpression في نماذجها. القفل بعد 5 محاولات يحمي من التخمين.
    options.Password.RequireDigit = true;
    options.Password.RequiredLength = 8;
    options.Password.RequireNonAlphanumeric = false;
    options.Password.RequireUppercase = false;
    options.Password.RequireLowercase = false;
    options.Password.RequiredUniqueChars = 1;

    // قفل الحساب 15 دقيقة بعد 5 محاولات فاشلة (ضد تخمين كلمات المرور)
    options.Lockout.AllowedForNewUsers = true;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
})
.AddEntityFrameworkStores<ApplicationDbContext>()
.AddDefaultTokenProviders();

// ===== الدخول والتسجيل بحساب Google (للأفراد) =====
// رقم الموقع عند Google (عام) يكفي للزر الرسمي وبطاقة الضغطة الواحدة؛ في Google Cloud Console يُسجَّل https://www.foraskhadra.com
// في Authorized JavaScript origins. أما الانتقال إلى صفحة Google (أدناه) فيعمل فقط إذا ضُبط ClientSecret في الإعدادات،
// وعنوان الرجوع المسجَّل له: https://www.foraskhadra.com/signin-google
GoogleSignIn.UseSiteClientId(builder.Configuration, builder.Environment.IsProduction());
if (GoogleSignIn.HasSecret(builder.Configuration))
{
    builder.Services.AddAuthentication().AddGoogle(options =>
    {
        options.ClientId = builder.Configuration["Authentication:Google:ClientId"]!;
        options.ClientSecret = builder.Configuration["Authentication:Google:ClientSecret"]!;
        // Google يتحقق من البريد؛ لا نربط بريدًا بحساب موجود إلا إذا قال Google إنه مُتحقَّق منه
        options.ClaimActions.MapJsonKey(GoogleSignIn.EmailVerifiedClaim, "email_verified");
        options.Events.OnRemoteFailure = ctx =>
        {
            // ألغى المستخدم أو انتهت الجلسة: يعود إلى صفحة الدخول برسالة بدل صفحة خطأ (بلغته وreturnUrl إن عُرفا)
            var back = ctx.Properties?.RedirectUri;
            if (string.IsNullOrEmpty(back) || !back.StartsWith('/') || back.StartsWith("//")) back = "/Account/ExternalLoginCallback";
            ctx.Response.Redirect(Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(back, "remoteError", "1"));
            ctx.HandleResponse();
            return Task.CompletedTask;
        };
    });
}

// بطاقة Google بضغطة واحدة (One Tap): مفاتيح توقيع Google تُجلب مرة وتُحفظ في الذاكرة
builder.Services.AddSingleton<Microsoft.IdentityModel.Protocols.IConfigurationManager<Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration>>(_ =>
    new Microsoft.IdentityModel.Protocols.ConfigurationManager<Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration>(
        GoogleIdTokens.MetadataAddress, new Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfigurationRetriever(),
        new Microsoft.IdentityModel.Protocols.HttpDocumentRetriever(new HttpClient { Timeout = TimeSpan.FromSeconds(10) })));
builder.Services.AddSingleton<IGoogleIdTokens, GoogleIdTokens>();

// ===== إعداد الكوكيز =====
builder.Services.ConfigureApplicationCookie(options =>
{
    // الأفراد من /Account/Login؛ صفحات المنظمات ([Authorize(Roles = "…Organization")]) من /Organization/Login — بلغة الرابط وبـreturnUrl
    options.LoginPath = LoginRedirect.IndividualLoginPath;
    options.ReturnUrlParameter = "returnUrl";
    // "تذكرني" والتطبيق المثبّت: 30 يومًا تتجدد مع كل زيارة (الافتراضي كان 14 يومًا)
    options.ExpireTimeSpan = TimeSpan.FromDays(30);
    options.SlidingExpiration = true;
    options.Events.OnRedirectToLogin = ctx =>
    {
        if (ctx.Request.Path.StartsWithSegments("/api"))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }
        var authorize = ctx.HttpContext.GetEndpoint()?.Metadata.GetOrderedMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>()
                        ?? Array.Empty<Microsoft.AspNetCore.Authorization.IAuthorizeData>();
        ctx.Response.Redirect(LoginRedirect.BuildLoginUrl(ctx.Request.Path.Value, ctx.Request.QueryString.Value, authorize));
        return Task.CompletedTask;
    };
    // مسجَّل بلا صلاحية: صفحة 403 بالعلامة بدل تحويله إلى صفحة دخول أخرى
    options.Events.OnRedirectToAccessDenied = ctx =>
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    };
});

// ===== إعداد خدمات البريد =====
builder.Services.AddTransient<IEmailSender, EmailSender>();
// البريد يُرسل في الخلفية (تأكيد البريد، الاستعادة): الطلب لا ينتظر SMTP
builder.Services.AddSingleton<EmailQueue>();
builder.Services.AddSingleton<IEmailQueue>(sp => sp.GetRequiredService<EmailQueue>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<EmailQueue>());
builder.Services.Configure<MailSettings>(builder.Configuration.GetSection("MailSettings"));
builder.Services.AddScoped<IMailService, MailService>();
builder.Services.AddScoped<IImageUploadService, ImageUploadService>();
builder.Services.AddScoped<ISavedOpportunityService, SavedOpportunityService>();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<IProgramMenu, ProgramMenu>();
builder.Services.AddScoped<StoredImageOptimizer>();

// الإشعارات الداخلية: الماسح يعمل بعد دقيقة من الإقلاع ثم كل 6 ساعات
builder.Services.AddScoped<INotificationSweeper, NotificationSweeper>();
builder.Services.AddScoped<IApplicationTracker, ApplicationTracker>();
builder.Services.AddScoped<IMatchService, MatchService>();
builder.Services.AddScoped<IReferralService, ReferralService>();
builder.Services.AddScoped<IWeeklySummaryService, WeeklySummaryService>();
builder.Services.AddScoped<IOpportunityReviewService, OpportunityReviewService>();
builder.Services.AddScoped<IApplyClickCounter, ApplyClickCounter>();
// الثقة (3.1): بلاغات المشاكل على الفرص؛ متابعة المنظمات وتقرير الوصول (3.2)
builder.Services.AddScoped<IOpportunityReportService, OpportunityReportService>();
builder.Services.AddScoped<IOrganizationFollowService, OrganizationFollowService>();
builder.Services.AddScoped<IOrgReachReport, OrgReachReport>();
// المرحلة 4: «عزّز للمؤهَّلين» (4.5)، قناة تيليجرام الاختيارية (4.3؛ معطَّلة بلا إعدادات)
builder.Services.AddScoped<IBoostService, BoostService>();
builder.Services.AddHttpClient(TelegramPoster.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddScoped<ITelegramPoster, TelegramPoster>();
builder.Services.AddHttpClient(WhatsAppChannelPoster.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<IWhatsAppChannelPoster, WhatsAppChannelPoster>();
// خطة النمو 0.2: إبلاغ Bing ومحركات IndexNow بكل فرصة جديدة (الإنتاج فقط؛ المفتاح يُولَّد تلقائيًا)
builder.Services.AddHttpClient(IndexNowSubmitter.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddScoped<IIndexNowSubmitter, IndexNowSubmitter>();
// بوابة المنظمات: طلبات النشر بلا حساب + تقدير الأعضاء المؤهَّلين (مخزَّن ساعة)
builder.Services.AddScoped<IPublishRequestService, PublishRequestService>();
builder.Services.AddScoped<IAudienceEstimator, AudienceEstimator>();
// «بوصلة»: الأهلية من ملف العضو (أو كوكي الزائر) على الفرص المفتوحة (مخزَّنة 10 دقائق)
builder.Services.AddScoped<ICompassService, CompassService>();
// تحليلات داخلية بلا كوكيز: عدّادات في الذاكرة تُكتب كل دقيقة كصفوف يومية (Services/Analytics)
builder.Services.AddSingleton<IAnalytics, Analytics>();
builder.Services.AddHostedService<AnalyticsFlushService>();
// لوحة مؤشرات المدير (5.1): أرقام المدة من الجداول الموجودة (تسجيلات، بوصلة، بوابة، فرص/يوم، زمن المراجعة، محتوى)
builder.Services.AddScoped<IKpiReport, KpiReport>();
// إشعارات الدفع (Web Push): مفاتيح VAPID في App_Data/push-vapid.json، والإرسال من NotificationSweepHostedService
builder.Services.AddSingleton<IVapidKeyStore, VapidKeyStore>();
builder.Services.AddHttpClient(WebPushSender.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddScoped<IWebPushSender, WebPushSender>();
builder.Services.AddScoped<IPushDispatcher, PushDispatcher>();
builder.Services.AddHostedService<NotificationSweepHostedService>();
// إعادة إرسال روابط التأكيد لمن سجّل أثناء عطل البريد (لوحة المدير → إعادة إرسال التأكيدات): دفعة صغيرة كل دقيقة
builder.Services.AddSingleton<IConfirmationResend, ConfirmationResend>();
builder.Services.AddHostedService<ConfirmationResendHostedService>();
// نسخة احتياطية يومية (App_Data/backups، 14 يومًا) — Backup:Enabled / Backup:Hour / Backup:KeepDays في الإعدادات
builder.Services.AddScoped<IBackupExporter, BackupExporter>();
builder.Services.AddHostedService<BackupHostedService>();

// الواجهة العامة للقراءة (api/v1) تُستدعى من مواقع أخرى بالمتصفح: GET فقط من أي أصل
builder.Services.AddCors(options => options.AddPolicy("public-api", policy =>
    policy.AllowAnyOrigin().WithMethods("GET").WithHeaders("Accept", "Accept-Language")));


// خطة النمو 0.5: الحروف العربية (والفرنسية المشكولة) تُكتب في HTML كما هي بدل &#x645; — كل حرف كان 8 بايتات،
// فالصفحة العربية أصغر بنحو الخُمس. الرموز الخطرة (< > & " ') تبقى مرمَّزة كما كانت.
builder.Services.AddWebEncoders(o => o.TextEncoderSettings = new System.Text.Encodings.Web.TextEncoderSettings(System.Text.Unicode.UnicodeRanges.All));

builder.Services
    // التحقق من رمز CSRF تلقائيًا في كل POST/PUT/DELETE (واجهة المنصة مستثناة بـ IgnoreAntiforgeryToken)
    .AddControllersWithViews(options => options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()))
    .AddViewLocalization()
    .AddDataAnnotationsLocalization();
builder.Services.AddRazorPages();
// ===== Localization (اللغات) =====
builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");

var supportedCultures = new[]
{
    new CultureInfo("ar"),
    new CultureInfo("en"),
    new CultureInfo("fr")
};

builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    options.DefaultRequestCulture = new RequestCulture("ar"); // الافتراضي عربي
    options.SupportedCultures = supportedCultures;
    options.SupportedUICultures = supportedCultures;
    // اللغة من الرابط فقط (/en/…، /fr/…، والعربية بلا بادئة) — لا من الكوكي ولا من Accept-Language ولا من ?culture=
    options.RequestCultureProviders = new List<IRequestCultureProvider> { new PathRequestCultureProvider() };
});
builder.Services.Configure<RouteOptions>(options => options.ConstraintMap[CultureRouting.ConstraintName] = typeof(CultureRouteConstraint));
builder.Services.AddSingleton<Microsoft.AspNetCore.Mvc.Routing.IUrlHelperFactory, CultureUrlHelperFactory>(); // كل رابط يُولَّد في صفحة en/fr يحمل بادئتها

// ===== Rate limiting: الدخول/التسجيل/استعادة كلمة المرور، نموذج التواصل، وواجهة المنصة (لكل عنوان IP) =====
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (ctx, token) =>
    {
        ctx.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
        await ctx.HttpContext.Response.WriteAsync("محاولات كثيرة جدًا، حاول مرة أخرى بعد قليل.", token);
    };

    static string ClientKey(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    // الدخول والتسجيل والاستعادة كلٌّ بعدّاده (20/دقيقة لكل IP ومسار): شبكات الهاتف في الوطن العربي تشترك في IP واحد (CGNAT)،
    // والقفل الحقيقي ضد التخمين يبقى على الحساب (5 محاولات / 15 دقيقة)
    options.AddPolicy("auth", ctx => RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx) + "|" + ctx.Request.Path.Value?.ToLowerInvariant(),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    // البحث النصي يشغّل عدة LIKE على عمود كبير: 30 بحثًا/دقيقة لكل IP؛ التصفح بلا كلمة بحث غير محدود
    options.AddPolicy("search", ctx => string.IsNullOrWhiteSpace(ctx.Request.Query["search"])
        ? RateLimitPartition.GetNoLimiter("browse")
        : RateLimitPartition.GetFixedWindowLimiter("search|" + ClientKey(ctx),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("contact", ctx => RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(10), QueueLimit = 0 }));
    options.AddPolicy("api", ctx => RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    // عدّاد أحداث المتصفح (نقرات المشاركة، خطوات البوصلة): 60/دقيقة لكل IP
    options.AddPolicy("signal", ctx => RateLimitPartition.GetFixedWindowLimiter("signal|" + ClientKey(ctx),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

// ===== ضغط الاستجابات + فحص الصحة (/health يتحقق من الاتصال بقاعدة البيانات) =====
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    // SVG نص ويُضغط إلى ربعه، وليس ضمن الأنواع الافتراضية
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(new[] { "image/svg+xml" });
});
builder.Services.AddHealthChecks().AddDbContextCheck<ApplicationDbContext>();

// ===== المضيف والتحويلات (المرحلة 0.6) =====
// HSTS سنة كاملة بلا includeSubDomains (نطاقات فرعية مثل mail. ليست كلها HTTPS، وHSTS لا يُتراجع عنه بسهولة)
builder.Services.AddHsts(o => { o.MaxAge = TimeSpan.FromDays(365); o.IncludeSubDomains = false; o.Preload = false; });
if (!builder.Environment.IsDevelopment())
{
    // http → https دائم (301) بدل 307: محركات البحث تنقل الترتيب إلى https
    builder.Services.AddHttpsRedirection(o => o.RedirectStatusCode = StatusCodes.Status301MovedPermanently);
    // AllowedHosts "*" يسمح ببناء روابط الاستعادة وcanonical من ترويسة Host مزوّرة؛ إن تُرك "*" نحصره هنا.
    // لإبقاء نطاق مؤقت يعمل (مثل نطاق الاستضافة التجريبي) أضفه في الإعدادات: "ExtraAllowedHosts": "a.example;b.example"
    var configuredHosts = builder.Configuration["AllowedHosts"];
    if (string.IsNullOrWhiteSpace(configuredHosts) || configuredHosts.Trim() == "*")
    {
        var hosts = new List<string> { "foraskhadra.com", "www.foraskhadra.com" };
        hosts.AddRange((builder.Configuration["ExtraAllowedHosts"] ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        builder.Services.Configure<Microsoft.AspNetCore.HostFiltering.HostFilteringOptions>(o => o.AllowedHosts = hosts);
    }
}

var app = builder.Build();

// ===== إنشاء الأدوار وحساب الأدمن وربط المنظمات =====
try
{
    using (var scope = app.Services.CreateScope())
    {
        var services = scope.ServiceProvider;
        var context = services.GetRequiredService<ApplicationDbContext>();
        var userManager = services.GetRequiredService<UserManager<ApplicationUser>>();
        var roleManager = services.GetRequiredService<RoleManager<IdentityRole>>();

        string[] roles = { "Admin", "User", "Organization" };

        foreach (var role in roles)
        {
            if (!await roleManager.RoleExistsAsync(role))
                await roleManager.CreateAsync(new IdentityRole(role));
        }

        // حساب الأدمن الأول يُزرع فقط إذا ضُبط في الإعدادات (Seed:AdminEmail / Seed:AdminPassword) — لا كلمات مرور في الكود
        string? adminEmail = builder.Configuration["Seed:AdminEmail"];
        string? adminPassword = builder.Configuration["Seed:AdminPassword"];

        var adminUser = string.IsNullOrWhiteSpace(adminEmail) ? null : await userManager.FindByEmailAsync(adminEmail);
        if (adminUser == null && !string.IsNullOrWhiteSpace(adminEmail) && !string.IsNullOrWhiteSpace(adminPassword))
        {
            adminUser = new ApplicationUser
            {
                UserName = adminEmail,
                Email = adminEmail,
                EmailConfirmed = true,
                FullName = "System Admin",
                CreatedAt = DateTime.Now
            };

            var result = await userManager.CreateAsync(adminUser, adminPassword);
            if (result.Succeeded)
                await userManager.AddToRoleAsync(adminUser, "Admin");
        }
    }
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Startup Identity Error");
}

// ✅ بيانات تجريبية (مقالات، معاينة شبكة المنظمات، منظمات، فرص) — Development فقط، لا تُضاف في Production
if (app.Environment.IsDevelopment())
{
    using var previewScope = app.Services.CreateScope();
    var previewDb = previewScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    try
    {
        DbInitializer.SeedArticles(previewDb);
        DbInitializer.SeedOrganizationsMapPreview(previewDb);
        DbInitializer.SeedOrganizations(previewDb);
        DbInitializer.SeedOpportunities(previewDb);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Seed Error");
    }
}
// ===== ملء نص البحث للفرص القديمة (مرة واحدة بعد إضافة العمود؛ الحفظ اللاحق يحدّثه تلقائيًا) =====
// وإعادة بناء ما فُهرس قبل تطبيع ؤ/ئ (2026-12): بعد إعادة البناء لا يبقى الحرفان في أي نص، فلا يتكرر العمل.
using (var scope = app.Services.CreateScope())
{
    try
    {
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var waw = Foras_Khadra.Helpers.SearchIndexer.LegacyIndexChars[0];
        var yaa = Foras_Khadra.Helpers.SearchIndexer.LegacyIndexChars[1];
        // مقارنة ثنائية على SQL Server: ترتيب قاعدة البيانات قد يساوي ؤ بـ و فيُعيد كل الفرص في كل تشغيل
        var missing = db.Database.IsSqlServer()
            ? await db.Opportunities.Where(o => o.SearchText == null
                || EF.Functions.Collate(o.SearchText, "Latin1_General_BIN2").Contains(waw)
                || EF.Functions.Collate(o.SearchText, "Latin1_General_BIN2").Contains(yaa)).ToListAsync()
            : await db.Opportunities.Where(o => o.SearchText == null || o.SearchText.Contains(waw) || o.SearchText.Contains(yaa)).ToListAsync();
        if (missing.Count > 0)
        {
            foreach (var o in missing) o.SearchText = Foras_Khadra.Helpers.SearchIndexer.Build(o);
            await db.SaveChangesAsync();
            app.Logger.LogInformation("SearchText backfilled for {Count} opportunities", missing.Count);
        }
    }
    catch (Exception ex)
    {
        // لا يوقف التشغيل: مثلًا العمود لم يُضف بعد على الخادم (شغّل Migrations/Sql/2026-10-search-text.sql)
        app.Logger.LogError(ex, "SearchText backfill failed");
    }

    // المشاريع الرائدة الثلاثة من ملف الشركاء 2026 تُزرع مرة واحدة إن كان الجدول فارغًا (في كل البيئات)
    try
    {
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var seeded = await FlagshipProgramSeeder.SeedAsync(db);
        if (seeded > 0) app.Logger.LogInformation("Seeded {Count} rows of flagship programs / impact stats", seeded);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Flagship programs seed failed (run Migrations/Sql/2026-10-flagship-programs.sql)");
    }
}

// ===== Configure the HTTP request pipeline =====
app.UseResponseCompression();

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

// الملفات الثابتة (صور/css/js) لا تُسجَّل سطرًا سطرًا: عشرات الأسطر لكل صفحة تُكتب على القرص بلا فائدة
app.UseSerilogRequestLogging(options => options.GetLevel = (ctx, _, ex) =>
    ex != null || ctx.Response.StatusCode >= 500 ? LogEventLevel.Error
    : ctx.Request.Path.StartsWithSegments("/uploads") || ctx.Request.Path.StartsWithSegments("/logos")
      || ctx.Request.Path.StartsWithSegments("/images") || ctx.Request.Path.StartsWithSegments("/css")
      || ctx.Request.Path.StartsWithSegments("/js") || ctx.Request.Path.StartsWithSegments("/lib") ? LogEventLevel.Debug
    : LogEventLevel.Information);

// ❗ خليها بعد exception handling مباشرة
app.UseStatusCodePagesWithReExecute("/Home/StatusCodePage", "?code={0}"); // صفحة 404 بالعلامة (Views/Home/StatusCodePage.cshtml)

if (!app.Environment.IsDevelopment())
{
    // foraskhadra.com → www.foraskhadra.com (301): نسخة واحدة في محركات البحث بدل نسختين مكررتين
    app.UseRewriter(new Microsoft.AspNetCore.Rewrite.RewriteOptions().AddRedirectToWwwPermanent("foraskhadra.com"));
}
app.UseHttpsRedirection();

// ===== ترويسات أمنية أساسية =====
// CSP: الصفحات تعتمد على سكربتات وأنماط مضمّنة، لذا 'unsafe-inline' مسموح لهما؛ القيمة الحقيقية هنا هي حصر
// مصادر السكربتات والإطارات والاتصالات في قائمة معروفة (لا يمكن لسكربت محقون تحميل كود من خادم غريب أو تسريب بيانات إليه).
const string ContentSecurityPolicy =
    "default-src 'self'; " +
    "script-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net https://cdnjs.cloudflare.com https://code.iconify.design https://cdn.quilljs.com https://www.google.com https://www.gstatic.com; " +
    "style-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net https://cdnjs.cloudflare.com https://fonts.googleapis.com https://cdn.quilljs.com; " +
    "font-src 'self' data: https://fonts.gstatic.com https://cdn.jsdelivr.net https://cdnjs.cloudflare.com; " +
    "img-src 'self' data: blob: https:; " +
    "connect-src 'self' https://ipapi.co https://api.iconify.design https://api.simplesvg.com https://api.unisvg.com; " +
    "frame-src 'self' https://www.google.com; " + // 'self': معاينة الودجت في /embed (3.3) داخل iframe من الموقع نفسه
    "frame-ancestors 'self'; " +
    "object-src 'none'; " +
    "base-uri 'self'";

// الودجت المضمَّن (3.3) /embed/opportunities يُعرض داخل iframe على مواقع الجامعات: بلا X-Frame-Options وبـframe-ancestors *
const string EmbeddableCsp = "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; " +
    "font-src 'self' data: https://fonts.gstatic.com; img-src 'self' data: https:; frame-ancestors *; object-src 'none'; base-uri 'self'";
static bool IsEmbeddable(PathString path) =>
    path.StartsWithSegments("/embed/opportunities") || path.StartsWithSegments("/en/embed/opportunities") || path.StartsWithSegments("/fr/embed/opportunities");

// زر Google وبطاقته يحتاجان هذه المصادر فقط، وتُفتح إذا ضُبط رقم الموقع عند Google
var siteCsp = !GoogleSignIn.IsConfigured(app.Configuration) ? ContentSecurityPolicy : ContentSecurityPolicy
    .Replace("script-src 'self'", "script-src 'self' https://accounts.google.com/gsi/client")
    .Replace("style-src 'self'", "style-src 'self' https://accounts.google.com/gsi/style")
    .Replace("connect-src 'self'", "connect-src 'self' https://accounts.google.com/gsi/")
    .Replace("frame-src 'self'", "frame-src 'self' https://accounts.google.com/gsi/");

app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    var embeddable = IsEmbeddable(context.Request.Path);
    headers["X-Content-Type-Options"] = "nosniff";
    if (!embeddable) headers["X-Frame-Options"] = "SAMEORIGIN";
    headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    headers["Content-Security-Policy"] = embeddable ? EmbeddableCsp : siteCsp;
    await next();
});

// الملفات الثابتة تُخزَّن في المتصفح 30 يومًا: الرفوعات تأخذ أسماء عشوائية جديدة عند التغيير،
// وملفات css/js تحمل بصمة المحتوى في الرابط (asp-append-version) فيلتقط المتصفح أي تعديل فورًا
app.UseStaticFiles(new StaticFileOptions
{
    // sw.js يُستثنى حتى يلتقط المتصفح أي تحديث له فورًا
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl =
        ctx.File.Name == "sw.js" ? "no-cache" : "public,max-age=2592000"
});
// ===== Use Localization =====
var localizationOptions = app.Services
    .GetRequiredService<IOptions<RequestLocalizationOptions>>()
    .Value;

app.UseCultureRedirects(); // ?culture= القديمة → 301؛ "/" لزائر كوكيه en/fr → 302؛ تذكّر آخر لغة
app.UseAnalytics(); // مشاهدات الصفحات العامة تُعدّ بعد اكتمال الرد (لا زاحفات ولا مديرين ولا كوكيز)
app.UseRequestLocalization(localizationOptions);

app.UseRouting();
app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// كل مسار صفحات له توأم ببادئة اللغة {culture:culture} (en|fr) يُسجَّل أولاً: الطلب /en/… يطابقه، وتوليد الروابط من صفحة
// إنجليزية يحمل culture كقيمة محيطة فتخرج الروابط كلها /en/… تلقائياً؛ العربية لا تملك القيمة فتسقط إلى المسار بلا بادئة.
void MapLocalized(string name, string pattern, object? defaults = null)
{
    app.MapControllerRoute(name + "-localized", "{culture:" + CultureRouting.ConstraintName + "}/" + pattern, defaults);
    app.MapControllerRoute(name, pattern, defaults);
}

// روابط التفاصيل قصيرة بالرقم وحده: /o/12 فرصة، /a/7 مقال، /e/3 نشاط (ومعها /en/o/12 و/fr/o/12).
// لماذا بلا عنوان: العنوان العربي في الرابط يتحول عند النسخ واللصق إلى مئات الرموز (%D9%85…) فيبدو الرابط في واتساب مزعجًا.
// هذه المسارات تُسجَّل قبل المسار العام، فكل Url.Action("Details", …) في الموقع يخرج بالشكل القصير.
MapLocalized("opportunity-details", ShortLinks.Opportunity + "/{id:int}", new { controller = "Opportunity", action = "Details" });
MapLocalized("article-details", ShortLinks.Article + "/{id:int}", new { controller = "Articles", action = "Details" });
MapLocalized("activity-details", ShortLinks.Activity + "/{id:int}", new { controller = "Activities", action = "Details" });

// الروابط الطويلة القديمة (/Opportunity/Details/12/منحة-ماجستير) المنشورة في واتساب وGoogle تبقى تعمل: 301 إلى القصير مع الاستعلام.
// نهايات MapMethods تسبق المسار العام {controller}/{action}/{id?} في المطابقة، فلا تُعرض الصفحة نفسها على رابطين.
foreach (var (controller, segment) in ShortLinks.Legacy)
    foreach (var culturePrefix in new[] { "", "{culture:" + CultureRouting.ConstraintName + "}/" })
        app.MapMethods(culturePrefix + controller + "/Details/{id:int}/{slug?}", new[] { "GET", "HEAD" }, (HttpContext context, int id) =>
            Results.Redirect(context.Request.PathBase + ShortLinks.Path(segment, id, context.Request.RouteValues["culture"] as string) + context.Request.QueryString, permanent: true));

// صفحات المشاريع الرائدة: /Programs/rcoy-mena (الصفحات الإدارية Programs/Index|Create|Edit|Delete تسبقها في المطابقة)
MapLocalized("program-details", "Programs/{slug:regex(^(?!(Index|Create|Edit|Delete|Details)$)[a-z0-9-]+$)}", new { controller = "Programs", action = "Details" });

// بوابة روابط التقديم: /go/12 تتحقق من الرابط وتعدّ النقرة ثم تحوّل (OpportunityController.Go)؛ /en/go/12 يبقي صفحة الدخول بالإنجليزية
MapLocalized("go", "go/{id:int}", new { controller = "Opportunity", action = "Go" });

MapLocalized("default", "{controller=Home}/{action=Index}/{id?}");

// واجهة منصة الفريق: Controllers/Api (توجيه بالسمات)
app.MapControllers();

app.MapRazorPages();

// فحص الصحة للمراقبة الخارجية (UptimeRobot وأمثاله)
app.MapHealthChecks("/health");

app.Run();

/// <summary>يجعل نقطة الدخول مرئية لاختبارات التكامل (WebApplicationFactory&lt;Program&gt;) — المرحلة 5.2.</summary>
public partial class Program { }
