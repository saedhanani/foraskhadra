using Foras_Khadra.Services;
using Foras_Khadra.Helpers;
using Foras_Khadra.Models;
using Foras_Khadra.ViewModels;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace Foras_Khadra.Controllers
{
    public class AccountController : Controller
    {
        private readonly SignInManager<ApplicationUser> _signInManager;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly Microsoft.AspNetCore.Identity.UI.Services.IEmailSender _emailSender;
        private readonly IStringLocalizer<AccountController> _localizer;
        private readonly Foras_Khadra.Services.IReferralService _referrals;
        private readonly Foras_Khadra.Services.IEmailQueue _emails;
        private readonly Foras_Khadra.Services.ITeamPlatform _team;
        private readonly IConfiguration _cfg;

        /// <summary>كعكة رمز الإحالة (5-3): تُضبط من ?ref=CODE على صفحة التسجيل وتُستهلك عند إنشاء الحساب.</summary>
        private const string ReferralCookie = "fk_ref";

        public AccountController(
            Microsoft.AspNetCore.Identity.UI.Services.IEmailSender emailSender,
            SignInManager<ApplicationUser> signInManager,
            UserManager<ApplicationUser> userManager, IStringLocalizer<AccountController> localizer,
            Foras_Khadra.Services.IReferralService referrals,
            Foras_Khadra.Services.IEmailQueue emails,
            Foras_Khadra.Services.ITeamPlatform team,
            IConfiguration cfg)
        {
            _signInManager = signInManager;
            _emails = emails;
            _team = team;
            _cfg = cfg;
            _userManager = userManager;
            _emailSender = emailSender;
            _localizer = localizer;
            _referrals = referrals;
        }

        // ===== GET: RegisterUser =====
        [HttpGet]
        public IActionResult RegisterUser(string? @ref, string? returnUrl)
        {
            ViewData["ReturnUrl"] = SafeReturnUrl(returnUrl);
            // رابط دعوة صديق: نحفظ الرمز 30 يومًا حتى لو أكمل التسجيل لاحقًا
            if (!string.IsNullOrWhiteSpace(@ref) && @ref.Length <= 12)
                Response.Cookies.Append(ReferralCookie, @ref.Trim().ToUpperInvariant(),
                    new CookieOptions { Expires = DateTimeOffset.UtcNow.AddDays(30), IsEssential = true, HttpOnly = true, SameSite = SameSiteMode.Lax });

            return View(new RegisterViewModel());
        }

        // ===== POST: RegisterUser =====
        [HttpPost]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting("auth")]
        public async Task<IActionResult> RegisterUser(RegisterViewModel model, string? returnUrl, [FromServices] IAnalytics analytics)
        {
            returnUrl = SafeReturnUrl(returnUrl);
            ViewData["ReturnUrl"] = returnUrl;
            // خطة النمو 0.8: بريد وكلمة مرور فقط؛ الدولة والجنسية والاهتمامات تُقبل إن أُرسلت (نماذج قديمة مفتوحة في المتصفح)
            var (countryName, nationalityName) = StoredCountries(model.Country, model.Nationality);
            model.Email = (model.Email ?? string.Empty).Trim();
            // قاعدة Identity (رقم واحد على الأقل) برسالة بلغة الصفحة بدل رسالة Identity الإنجليزية
            if (!string.IsNullOrEmpty(model.Password) && !model.Password.Any(char.IsDigit))
                ModelState.AddModelError(nameof(model.Password), T("أضف رقمًا واحدًا على الأقل إلى كلمة المرور.",
                    "Add at least one digit to the password.", "Ajoutez au moins un chiffre au mot de passe."));

            if (!ModelState.IsValid) return View(model);

            var existingUser = await _userManager.FindByEmailAsync(model.Email);
            if (existingUser != null)
            {
                // لا نكشف وجود الحساب لمن في المتصفح: الصفحة نفسها، ورسالة لصاحب البريد (دخول/استعادة)
                var exists = Foras_Khadra.Services.AccountEmails.AlreadyRegistered(Lang,
                    Url.Action("Login", "Account", null, Request.Scheme)!, Url.Action("ForgotPassword", "Account", null, Request.Scheme)!);
                _emails.Enqueue(model.Email, exists.Subject, exists.Html);
                TempData["RegisteredEmail"] = model.Email;
                return RedirectToAction("RegisterConfirmation", new { returnUrl });
            }

            // بلا اسم: الجزء الأول من البريد (كما في تسجيل البوصلة)؛ يعدّله من ملفه الشخصي
            var firstName = string.IsNullOrWhiteSpace(model.FirstName) ? CompassController.NameFromEmail(model.Email) : model.FirstName.Trim();
            var lastName = (model.LastName ?? string.Empty).Trim();
            var user = new ApplicationUser
            {
                UserName = model.Email,
                Email = model.Email,
                FirstName = firstName,
                LastName = lastName,
                FullName = $"{firstName} {lastName}".Trim(),
                Country = countryName ?? string.Empty,
                Nationality = nationalityName ?? string.Empty,
                Interests = model.Interests ?? new List<string>(),
                Language = Lang,
                Role = UserRole.User,
                CreatedAt = System.DateTime.Now
            };

            var result = await _userManager.CreateAsync(user, model.Password);
            if (!result.Succeeded)
            {
                foreach (var error in result.Errors)
                    ModelState.AddModelError("", error.Description);
                return View(model);
            }

            await _userManager.AddToRoleAsync(user, "User");

            // 5-3 ربط الحساب الجديد بمن دعاه
            if (Request.Cookies.TryGetValue(ReferralCookie, out var refCode))
            {
                await _referrals.ApplyAsync(user, refCode);
                Response.Cookies.Delete(ReferralCookie);
            }

            await SendConfirmationEmailAsync(user, returnUrl);
            // دخول فوري: يتصفح ويحفظ قبل التأكيد؛ التأكيد يلزم عند «قدّم الآن» فقط
            await _signInManager.SignInAsync(user, isPersistent: true);
            analytics.Event("register.done");
            return RedirectToAction("RegisterConfirmation", new { returnUrl });
        }

        [HttpGet]
        public async Task<IActionResult> RegisterConfirmation(string? returnUrl)
        {
            ViewData["ReturnUrl"] = SafeReturnUrl(returnUrl);
            var user = await _userManager.GetUserAsync(User);
            ViewData["Email"] = user?.Email ?? TempData["RegisteredEmail"] as string;
            return View();
        }

        // ===== تأكيد البريد (المرحلة 0.4): التسجيل يرسل الرابط ويُدخل المستخدم؛ رابط «قدّم الآن» (/go/) يتطلب التأكيد =====
        [HttpGet]
        public async Task<IActionResult> ConfirmEmail(string? userId, string? code, string? returnUrl, [FromServices] IAnalytics analytics)
        {
            ViewData["ReturnUrl"] = SafeReturnUrl(returnUrl);
            var token = TokenCodec.Decode(code);
            var user = string.IsNullOrEmpty(userId) ? null : await _userManager.FindByIdAsync(userId);
            if (user == null || token == null)
                return ConfirmView(false, T("الرابط غير صالح.", "This link is not valid.", "Ce lien n'est pas valide."));
            if (user.EmailConfirmed)
                return ConfirmView(true, T("بريدك مؤكَّد من قبل.", "Your email was already confirmed.", "Votre e-mail était déjà confirmé."));
            var result = await _userManager.ConfirmEmailAsync(user, token);
            if (!result.Succeeded)
                return ConfirmView(false, T("انتهت صلاحية الرابط أو استُعمل من قبل. أعد الإرسال من حسابك.",
                    "The link expired or was already used. Resend it from your account.",
                    "Le lien a expiré ou a déjà été utilisé. Renvoyez-le depuis votre compte."));
            // دخول تلقائي على الجهاز الذي فُتح فيه الرابط: الرابط يثبت ملكية البريد ولا يعمل إلا مرة (الحساب المؤكَّد يُرفض أعلاه).
            // حساب آخر مفتوح في المتصفح لا يُستبدل.
            var currentUserId = _userManager.GetUserId(User);
            if (currentUserId == user.Id) await _signInManager.RefreshSignInAsync(user);
            else if (currentUserId == null) await _signInManager.SignInAsync(user, isPersistent: true);
            analytics.Event("email.confirmed");
            return ConfirmView(true, T("شكرًا! بريدك مؤكَّد وروابط التقديم مفتوحة لك الآن.",
                "Thank you! Your email is confirmed and apply links are now open to you.",
                "Merci ! Votre e-mail est confirmé et les liens de candidature vous sont ouverts."));
        }

        /// <summary>تأكيد تغيير بريد الدخول من ProfileSettings — البريد القديم يبقى حتى هنا.</summary>
        [HttpGet]
        public async Task<IActionResult> ConfirmEmailChange(string? userId, string? email, string? code)
        {
            var token = TokenCodec.Decode(code);
            var user = string.IsNullOrEmpty(userId) ? null : await _userManager.FindByIdAsync(userId);
            if (user == null || token == null || string.IsNullOrWhiteSpace(email))
                return ConfirmView(false, T("الرابط غير صالح.", "This link is not valid.", "Ce lien n'est pas valide."));
            var result = await _userManager.ChangeEmailAsync(user, email, token);
            if (result.Succeeded) result = await _userManager.SetUserNameAsync(user, email);
            if (!result.Succeeded)
                return ConfirmView(false, T("انتهت صلاحية الرابط أو البريد مستخدم من قبل.",
                    "The link expired or the email is already in use.",
                    "Le lien a expiré ou l'e-mail est déjà utilisé."));
            if (_userManager.GetUserId(User) == user.Id) await _signInManager.RefreshSignInAsync(user);
            return ConfirmView(true, T("تم تغيير بريد الدخول إلى " + email, "Your sign-in email is now " + email, "Votre e-mail de connexion est maintenant " + email));
        }

        /// <summary>صفحة «أكّد بريدك أولًا» — يصل إليها من /go/ أو من إنشاء فرصة لمنظمة غير مؤكَّدة.</summary>
        [Authorize]
        [HttpGet]
        public async Task<IActionResult> ConfirmRequired(string? returnUrl)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return RedirectToAction("Login");
            if (user.EmailConfirmed) return Url.IsLocalUrl(returnUrl) ? LocalRedirect(returnUrl!) : RedirectToAction("Index", "Home");
            ViewData["Email"] = user.Email;
            ViewData["ReturnUrl"] = Url.IsLocalUrl(returnUrl) ? returnUrl : null;
            return View();
        }

        [Authorize]
        [HttpPost]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting("auth")]
        public async Task<IActionResult> ResendConfirmation(string? returnUrl)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return RedirectToAction("Login");
            if (!user.EmailConfirmed) await SendConfirmationEmailAsync(user, returnUrl);
            TempData["ConfirmationSent"] = T("أُعيد إرسال رابط التأكيد إلى " + user.Email, "Confirmation link resent to " + user.Email, "Lien de confirmation renvoyé à " + user.Email);
            return RedirectToAction("ConfirmRequired", new { returnUrl = Url.IsLocalUrl(returnUrl) ? returnUrl : null });
        }

        private async Task SendConfirmationEmailAsync(ApplicationUser user, string? returnUrl = null)
        {
            var code = await _userManager.GenerateEmailConfirmationTokenAsync(user);
            // returnUrl في رابط البريد: بعد التأكيد يعود إلى الفرصة التي كان يحاول التقديم عليها
            var link = Url.Action("ConfirmEmail", "Account", new { userId = user.Id, code = TokenCodec.Encode(code), returnUrl = SafeReturnUrl(returnUrl) }, Request.Scheme)!;
            var mail = Foras_Khadra.Services.AccountEmails.ConfirmEmail(Lang, link, user.FirstName);
            _emails.Enqueue(user.Email!, mail.Subject, mail.Html);
        }

        private IActionResult ConfirmView(bool success, string message)
        {
            ViewData["Success"] = success;
            ViewData["Message"] = message;
            return View("ConfirmEmail");
        }

        private static string Lang => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        private static string T(string ar, string en, string fr) => Lang == "en" ? en : Lang == "fr" ? fr : ar;

        /// <summary>returnUrl محلي فقط؛ غير ذلك يُهمل (لا تحويل خارج الموقع).</summary>
        private string? SafeReturnUrl(string? returnUrl) => Url.IsLocalUrl(returnUrl) ? returnUrl : null;

        /// <summary>التطبيق المثبّت (كوكي fk_app يضعه _Layout في وضع standalone): الدخول دائم حتى لا يُطلب عند كل فتح.</summary>
        private bool IsInstalledApp => Request.Cookies.ContainsKey("fk_app");

        /// <summary>2026-12-15: كلمة المرور بإحدى صيغ لوحة المفاتيح الأخرى (Helpers/PasswordVariants). لا تزيد عدّاد القفل ولا تغيّر شيئًا.</summary>
        private async Task<bool> MatchesVariantAsync(ApplicationUser user, string? password)
        {
            if (user.PasswordHash == null) return false;
            foreach (var alt in PasswordVariants.Of(password))
                if (await _userManager.CheckPasswordAsync(user, alt)) return true;
            return false;
        }

        /// <summary>
        /// 2026-12-15 (شكاوى «من الهاتف تعمل ومن اللابتوب لا»): أعضاء فريق المتطوعين يكتبون بيانات منصة الفريق (team.foraskhadra.com)
        /// في صفحة دخول الموقع. بعد الرفض يُسأل عن البريد في المنصة، فإن كان عضوًا ظهر له الطريق الصحيح. HTML ثابت بلا نص من الزائر.
        /// </summary>
        private async Task TeamMemberHintAsync(string email, bool hasSiteAccount)
        {
            if (await _team.IsMemberAsync(email, HttpContext.RequestAborted) != true) return;
            var platform = System.Net.WebUtility.HtmlEncode(Foras_Khadra.Services.TeamPlatformClient.PublicUrl(_cfg) + "/");
            var register = System.Net.WebUtility.HtmlEncode(Url.Action("RegisterUser", "Account", new { returnUrl = ViewData["ReturnUrl"] as string }) ?? "/Account/RegisterUser");
            ViewData["AuthHint"] = hasSiteAccount
                ? T($"بريدك مسجّل أيضًا في <b>منصة فريق فرص خضراء</b> (للمتطوعين)، وكلمة مرورها قد تختلف عن كلمة مرور الموقع. إن كنت تقصد المنصة <a href=\"{platform}\">فادخل إليها من هنا</a>، وإن كنت تقصد الموقع فاطلب كلمة مرور جديدة من «هل نسيت كلمة السر؟».",
                    $"Your email is also registered on the <b>Foras Khadra team platform</b> (for volunteers), whose password may differ from the website's. If you meant the platform, <a href=\"{platform}\">sign in there</a>; if you meant the website, request a new password with «Forgot your password?».",
                    $"Votre e-mail est aussi inscrit sur la <b>plateforme de l'équipe Foras Khadra</b> (bénévoles), dont le mot de passe peut différer de celui du site. Pour la plateforme, <a href=\"{platform}\">connectez-vous ici</a> ; pour le site, demandez un nouveau mot de passe via « Mot de passe oublié ? ».")
                : T($"لا يوجد حساب في موقع فرص خضراء بهذا البريد، لكنه مسجّل في <b>منصة فريق فرص خضراء</b> (للمتطوعين)، وبيانات المنصة لا تعمل هنا. <a href=\"{platform}\">ادخل إلى المنصة من هنا</a>، أو <a href=\"{register}\">أنشئ حسابًا في الموقع</a> للتقديم على الفرص.",
                    $"There is no website account with this email, but it is registered on the <b>Foras Khadra team platform</b> (for volunteers), and platform credentials do not work here. <a href=\"{platform}\">Sign in to the platform</a>, or <a href=\"{register}\">create a website account</a> to apply for opportunities.",
                    $"Aucun compte du site n'a cet e-mail, mais il est inscrit sur la <b>plateforme de l'équipe Foras Khadra</b> (bénévoles), et ces identifiants ne fonctionnent pas ici. <a href=\"{platform}\">Connectez-vous à la plateforme</a>, ou <a href=\"{register}\">créez un compte sur le site</a> pour postuler aux opportunités.");
        }


        // ===== GET: Login =====
        [HttpGet]
        [RedirectSignedIn]
        public IActionResult Login(string? returnUrl)
        {
            ViewData["ReturnUrl"] = SafeReturnUrl(returnUrl);
            return View(new LoginViewModel { RememberMe = true });
        }

        // ===== POST: Login =====
        [HttpPost]
        [RedirectSignedIn]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting("auth")]
        public async Task<IActionResult> Login(LoginViewModel model, string? returnUrl, [FromServices] IAnalytics analytics)
        {
            returnUrl = SafeReturnUrl(returnUrl);
            ViewData["ReturnUrl"] = returnUrl;
            if (!ModelState.IsValid) return View(model);

            // 2026-12-15: مسافة من لوحة الهاتف بعد البريد لا تمنع الدخول
            var email = (model.Email ?? "").Trim();
            var user = await _userManager.FindByEmailAsync(email);
            if (user == null)
            {
                ModelState.AddModelError("", _localizer["InvalidCredentials"].Value);
                // بريد بلا حساب هنا: إن كان لعضو في فريق المتطوعين فهو يقصد منصة الفريق (موقع آخر، بالاسم نفسه)
                await TeamMemberHintAsync(email, hasSiteAccount: false);
                return View(model);
            }

            // كلمة المرور قبل الدور: لا نكشف نوع الحساب لمن لا يعرف كلمة المرور

            var result = await _signInManager.CheckPasswordSignInAsync(user, model.Password, lockoutOnFailure: true);

            if (result.IsLockedOut)
            {
                ModelState.AddModelError("", _localizer["AccountLockedOut"].Value);
                return View(model);
            }

            if (!result.Succeeded)
            {
                // الكلمة نفسها من لوحة مفاتيح أخرى (أرقام عربية، لغة اللابتوب، Caps Lock): تُجرَّب صيغها قبل الرفض
                if (await MatchesVariantAsync(user, model.Password))
                {
                    await _userManager.ResetAccessFailedCountAsync(user);
                }
                else
                {
                    ModelState.AddModelError("", _localizer["InvalidCredentials"].Value);
                    if (user.PasswordHash == null && (await _userManager.GetLoginsAsync(user)).Count > 0)
                        ViewData["AuthHint"] = T("حسابك أُنشئ بزر «المتابعة بحساب Google» وليس له كلمة مرور. ادخل بالزر نفسه، أو عيّن كلمة مرور من «هل نسيت كلمة السر؟».",
                            "Your account was created with «Continue with Google» and has no password. Use that button, or set a password from «Forgot your password?».",
                            "Votre compte a été créé avec « Continuer avec Google » et n'a pas de mot de passe. Utilisez ce bouton, ou définissez un mot de passe via « Mot de passe oublié ? ».");
                    else
                        await TeamMemberHintAsync(email, hasSiteAccount: true);
                    return View(model);
                }
            }

            if (await _userManager.IsInRoleAsync(user, "Organization"))
            {
                TempData["OrgLoginAlert"] = _localizer["OrgLoginAlert"].Value;
                TempData["OrgLoginRedirectText"] = _localizer["OrgLoginRedirectText"].Value;
                TempData["OrgLoginRedirect"] = Url.Action("Login", "Organization", new { returnUrl });
                return RedirectToAction("Login", new { returnUrl });
            }
            await _signInManager.SignInAsync(user, isPersistent: model.RememberMe || IsInstalledApp);
            analytics.Event("login.done");
            // جاء من /go أو من نافذة "الدخول مطلوب": نعيده إلى ما كان يفعله بدل لوحة البداية
            if (returnUrl != null) return LocalRedirect(returnUrl);
            if (await _userManager.IsInRoleAsync(user, "Admin"))
            {
                return RedirectToAction("Dashboard", "Admin");
            }
            else
            {
                // بعد الدخول يرى المستخدم "صفحتي": المقترحة حسب اهتماماته ومحفوظاته
                return RedirectToAction("Dashboard", "User");
            }
        }

        // ===== Logout =====
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Logout()
        {
            await _signInManager.SignOutAsync();
            return RedirectToAction("Index", "Home");
        }

        // ===== الدخول والتسجيل بحساب Google (للأفراد؛ يظهر الزر فقط إذا ضُبطت مفاتيح Google) =====
        [HttpPost]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting("auth")]
        public async Task<IActionResult> ExternalLogin(string provider, string? returnUrl)
        {
            returnUrl = SafeReturnUrl(returnUrl);
            var schemes = await _signInManager.GetExternalAuthenticationSchemesAsync();
            if (provider != GoogleSignIn.Scheme || !schemes.Any(s => s.Name == provider))
                return RedirectToAction("Login", new { returnUrl });

            var redirectUrl = Url.Action("ExternalLoginCallback", "Account", new { returnUrl });
            var properties = _signInManager.ConfigureExternalAuthenticationProperties(provider, redirectUrl);
            return Challenge(properties, provider);
        }

        [HttpGet]
        public async Task<IActionResult> ExternalLoginCallback(string? returnUrl, string? remoteError, [FromServices] IAnalytics analytics)
        {
            returnUrl = SafeReturnUrl(returnUrl);
            var notCompleted = T("لم يكتمل الدخول بحساب Google. حاول مرة أخرى أو ادخل ببريدك وكلمة المرور.",
                "Signing in with Google did not complete. Try again or sign in with your email and password.",
                "La connexion avec Google n'a pas abouti. Réessayez ou connectez-vous avec votre e-mail et mot de passe.");
            if (!string.IsNullOrEmpty(remoteError)) return ExternalLoginFailed(returnUrl, notCompleted);

            var info = await _signInManager.GetExternalLoginInfoAsync();
            if (info == null) return ExternalLoginFailed(returnUrl, notCompleted);

            // 1) حساب Google مربوط من قبل
            var signIn = await _signInManager.ExternalLoginSignInAsync(info.LoginProvider, info.ProviderKey, isPersistent: true, bypassTwoFactor: true);
            if (signIn.Succeeded)
            {
                analytics.Event("login.done");
                analytics.Event("login.google");
                return await RedirectAfterSignInAsync(await _userManager.FindByLoginAsync(info.LoginProvider, info.ProviderKey), returnUrl);
            }
            if (signIn.IsLockedOut) return ExternalLoginFailed(returnUrl, _localizer["AccountLockedOut"].Value);

            var email = GoogleSignIn.Email(info.Principal);
            if (email == null || !GoogleSignIn.IsEmailVerified(info.Principal))
                return ExternalLoginFailed(returnUrl, T("حساب Google لم يشارك بريدًا مُتحقَّقًا منه. أنشئ حسابًا ببريدك وكلمة مرور.",
                    "Your Google account did not share a verified email. Create an account with your email and a password.",
                    "Votre compte Google n'a pas partagé d'e-mail vérifié. Créez un compte avec votre e-mail et un mot de passe."));

            var user = await _userManager.FindByEmailAsync(email);
            if (user != null)
            {
                // 2) البريد مسجَّل من قبل بكلمة مرور: Google أثبت ملكيته، فيُربط الحسابان ويُؤكَّد البريد.
                // حسابات المنظمات لا تُربط (لها صفحة دخول خاصة) — الرسالة نفسها التي يراها عند الدخول بكلمة المرور.
                if (await _userManager.IsInRoleAsync(user, "Organization"))
                {
                    await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
                    TempData["OrgLoginAlert"] = _localizer["OrgLoginAlert"].Value;
                    TempData["OrgLoginRedirectText"] = _localizer["OrgLoginRedirectText"].Value;
                    TempData["OrgLoginRedirect"] = Url.Action("Login", "Organization", new { returnUrl });
                    return RedirectToAction("Login", new { returnUrl });
                }
                if (await _userManager.IsLockedOutAsync(user)) return ExternalLoginFailed(returnUrl, _localizer["AccountLockedOut"].Value);

                var linked = await _userManager.AddLoginAsync(user, info);
                if (!linked.Succeeded) return ExternalLoginFailed(returnUrl, notCompleted);
                if (!user.EmailConfirmed)
                {
                    user.EmailConfirmed = true;
                    await _userManager.UpdateAsync(user);
                }
                await _signInManager.SignInAsync(user, isPersistent: true, info.LoginProvider);
                await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
                analytics.Event("login.done");
                analytics.Event("login.google");
                return await RedirectAfterSignInAsync(user, returnUrl);
            }

            // 3) جديد: حساب بلا كلمة مرور وبريد مؤكَّد (روابط «قدّم الآن» مفتوحة فورًا)
            var (first, last) = GoogleSignIn.Names(info.Principal, email);
            user = new ApplicationUser
            {
                UserName = email,
                Email = email,
                EmailConfirmed = true,
                FirstName = first,
                LastName = last,
                FullName = $"{first} {last}".Trim(),
                Language = Lang,
                Role = UserRole.User,
                CreatedAt = System.DateTime.Now
            };
            var created = await _userManager.CreateAsync(user);
            if (!created.Succeeded) return ExternalLoginFailed(returnUrl, notCompleted);
            await _userManager.AddToRoleAsync(user, "User");
            await _userManager.AddLoginAsync(user, info);

            if (Request.Cookies.TryGetValue(ReferralCookie, out var refCode))
            {
                await _referrals.ApplyAsync(user, refCode);
                Response.Cookies.Delete(ReferralCookie);
            }

            await _signInManager.SignInAsync(user, isPersistent: true, info.LoginProvider);
            await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);
            analytics.Event("register.done");
            analytics.Event("register.google");
            // لا دولة ولا اهتمامات بعد: «بوصلتي» تستورد إجاباته إن أجاب كزائر، وإلا تسأله أسئلة البوصلة
            return returnUrl != null ? LocalRedirect(returnUrl) : RedirectToAction("Me", "Compass");
        }

        private IActionResult ExternalLoginFailed(string? returnUrl, string message)
        {
            TempData["ExternalLoginError"] = message;
            return RedirectToAction("Login", new { returnUrl });
        }

        /// <summary>بعد الدخول: إلى ما كان يفعله، وإلا لوحة المدير أو «صفحتي» (كالدخول بكلمة المرور).</summary>
        private async Task<IActionResult> RedirectAfterSignInAsync(ApplicationUser? user, string? returnUrl)
        {
            if (returnUrl != null) return LocalRedirect(returnUrl);
            if (user != null && await _userManager.IsInRoleAsync(user, "Admin")) return RedirectToAction("Dashboard", "Admin");
            return RedirectToAction("Dashboard", "User");
        }

        // ===== الدولة والجنسية: القائمة من Helpers/CountryNames، والنموذج يرسل رمز ISO ويُخزَّن الاسم العربي =====
        private (string? Country, string? Nationality) StoredCountries(string? countryIso, string? nationalityIso)
        {
            var country = CountryNames.StoredName(countryIso);
            var nationality = CountryNames.StoredName(nationalityIso);
            var pick = T("اختر دولة من القائمة", "Choose a country from the list", "Choisissez un pays dans la liste");
            // الحقل الفارغ يرفضه [Required]؛ هنا القيمة غير الموجودة في القائمة
            if (country == null && !string.IsNullOrWhiteSpace(countryIso)) ModelState.AddModelError("Country", pick);
            if (nationality == null && !string.IsNullOrWhiteSpace(nationalityIso)) ModelState.AddModelError("Nationality", pick);
            return (country, nationality);
        }


        // ===== مساعد لجلب الاهتمامات حسب اللغة =====
        private List<InterestItem> GetAvailableInterests(string culture)
        {
            return new List<InterestItem>
            {
                new InterestItem { Key = "competitions", DisplayName = culture == "ar" ? "المسابقات" : culture == "fr" ? "Concours" : "Competitions" },
                new InterestItem { Key = "conferences", DisplayName = culture == "ar" ? "المؤتمرات" : culture == "fr" ? "Conférences" : "Conferences" },
                new InterestItem { Key = "volunteer_opportunities", DisplayName = culture == "ar" ? "فرص التطوع" : culture == "fr" ? "Opportunités de bénévolat" : "Volunteer Opportunities" },
                new InterestItem { Key = "jobs", DisplayName = culture == "ar" ? "الوظائف" : culture == "fr" ? "Emplois" : "Jobs" },
                new InterestItem { Key = "grants", DisplayName = culture == "ar" ? "المنح" : culture == "fr" ? "Bourses" : "Scholarships" },
                new InterestItem { Key = "fellowships", DisplayName = culture == "ar" ? "الزمالات" : culture == "fr" ? "Bourses de recherche" : "Fellowships" },
                new InterestItem { Key = "training_opportunities", DisplayName = culture == "ar" ? "فرص التدريب" : culture == "fr" ? "Opportunités de formation" : "Training Opportunities" }
            };
        }


        // ==== Forgot Password ====
        [HttpGet]
        public IActionResult ForgotPassword()
        {
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting("auth")]
        public async Task<IActionResult> ForgotPassword(string email)
        {
            email = (email ?? "").Trim();
            if (string.IsNullOrEmpty(email))
                return View();

            //  نجيب المستخدم
            var user = await _userManager.FindByEmailAsync(email);
            if (user == null)
            {
                // 2026-12-15: عضو في فريق المتطوعين يطلب الرابط هنا فلا يصله شيء (لا حساب له في الموقع): نقوله له ونرسله إلى المنصة
                if (await _team.IsMemberAsync(email, HttpContext.RequestAborted) == true)
                {
                    ViewData["TeamMember"] = true;
                    ViewData["TeamLostUrl"] = Foras_Khadra.Services.TeamPlatformClient.PublicUrl(_cfg) + "/?lost=1";
                }
                return View("ForgotPasswordConfirmation");
            }
            // مهم: ما نفضح إذا الإيميل موجود أو لا

            //  توليد Token
            var token = await _userManager.GeneratePasswordResetTokenAsync(user);

            //  توليد رابط إعادة التعيين — الرمز base64url (كالمنظمات): رمز Identity الخام فيه + و/ و= تُكسر في بعض برامج البريد
            var resetLink = Url.Action(
                "ResetPassword",
                "Account",
                new { email = user.Email, token = TokenCodec.Encode(token) },
                Request.Scheme
            );

            string emailBody = $@"
<!DOCTYPE html>
<html lang='{CultureInfo.CurrentCulture.TwoLetterISOLanguageName}' dir='{(CultureInfo.CurrentCulture.TwoLetterISOLanguageName == "ar" ? "rtl" : "ltr")}'>
<head>
    <meta charset='UTF-8'>
    <title>{_localizer["ResetPasswordSubject"]}</title>
</head>
<body style='font-family: Tahoma, Arial, sans-serif; background-color: #f4f6f8; padding: 20px;'>
    <div style='max-width: 600px; margin: auto; background-color: #ffffff; padding: 30px; border-radius: 8px;'>

        <h2 style='text-align: center; color: #2c3e50;'>Foras Khadra</h2>

        <p>{_localizer["ResetPasswordGreeting"]}</p>

        <p>{_localizer["ResetPasswordBody"]}</p>

        <div style='text-align: center; margin: 30px 0;'>
            <a href='{resetLink}'
               style='background-color: #28a745; color: #ffffff; padding: 12px 30px;
                      text-decoration: none; border-radius: 6px; font-size: 16px; font-weight: bold;'>
                {_localizer["ResetPasswordButton"]}
            </a>
        </div>

        <p>{_localizer["ResetPasswordIgnore"]}</p>

        <p>{_localizer["ResetPasswordRegards"]}</p>

        <hr style='margin-top: 30px;' />

        <p style='font-size: 12px; color: #777; text-align: center;'>
            {_localizer["ResetPasswordFooter"]}
        </p>
    </div>
</body>
</html>
";

            //  إرسال الإيميل
            string emailSubject = $"{_localizer["SiteName"]} - {_localizer["ResetPasswordSubject"]}";

            _emails.Enqueue(user.Email!, emailSubject, emailBody); // في الخلفية: لا يكشف زمن الرد وجود الحساب ولا يفشل الطلب بتعطّل SMTP

            //  صفحة تأكيد الإرسال
            return View("ForgotPasswordConfirmation");
        }


        [HttpGet]
        public IActionResult ResetPassword(string token, string email)
        {
            if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(email))
                return RedirectToAction("ForgotPassword");

            var model = new ResetPasswordViewModel
            {
                Email = email,
                Token = token
            };

            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResetPassword(ResetPasswordViewModel model)
        {
            if (!ModelState.IsValid)
                return View(model);

            var user = await _userManager.FindByEmailAsync(model.Email);
            if (user == null)
                return RedirectToAction("ResetPasswordConfirmation"); // لا نكشف إذا الإيميل موجود

            var rawToken = TokenCodec.Decode(model.Token);
            if (rawToken == null)
            {
                ModelState.AddModelError("", T("الرابط غير صالح أو منتهي الصلاحية. اطلب رابطًا جديدًا.",
                    "This link is not valid or has expired. Request a new one.",
                    "Ce lien n'est pas valide ou a expiré. Demandez-en un nouveau."));
                return View(model);
            }

            var result = await _userManager.ResetPasswordAsync(user, rawToken, model.Password);
            if (result.Succeeded)
            {
                // الرابط وصل إلى البريد وفُتح منه: هذا يثبت ملكيته، فيُؤكَّد البريد إن لم يكن مؤكَّدًا،
                // ويُرفع قفل الـ15 دقيقة الذي يسببه نسيان كلمة المرور نفسه
                if (!user.EmailConfirmed)
                {
                    user.EmailConfirmed = true;
                    await _userManager.UpdateAsync(user);
                }
                await _userManager.ResetAccessFailedCountAsync(user);
                await _userManager.SetLockoutEndDateAsync(user, null);
                return RedirectToAction("ResetPasswordConfirmation");
            }

            // إذا فشل، اعرض كل الأخطاء (Token منتهي أو PasswordPolicy)
            foreach (var error in result.Errors)
                ModelState.AddModelError("", error.Description);

            return View(model);
        }

        [HttpGet]
        public IActionResult ResetPasswordConfirmation()
        {
            return View();
        }

        [Authorize]
        [HttpGet]
        public async Task<IActionResult> ProfileSettings()
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return RedirectToAction("Login");

            var culture = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;

            var model = new EditProfileViewModel
            {
                FirstName = user.FirstName,
                LastName = user.LastName,
                Email = user.Email,
                // رمز ISO لتحديد الخيار في القائمة (القيم القديمة تُعرَّف أيضًا)؛ ما لا يُعرف يبقى كما هو للعرض
                Country = CountryNames.FindIso(user.Country) ?? user.Country,
                Nationality = CountryNames.FindIso(user.Nationality) ?? user.Nationality,
                Interests = user.Interests,
                Countries = CountryNames.Choices(culture).ToList(),
                Nationalities = CountryNames.Choices(culture).ToList(),
                AvailableInterests = GetAvailableInterests(culture)
            };

            return View(model);
        }

        [Authorize]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ProfileSettings(EditProfileViewModel model)
        {
            var culture = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;

            model.Countries = CountryNames.Choices(culture).ToList();
            model.Nationalities = CountryNames.Choices(culture).ToList();
            model.AvailableInterests = GetAvailableInterests(culture);
            var (countryName, nationalityName) = StoredCountries(model.Country, model.Nationality);

            if (!ModelState.IsValid) return View(model);

            var user = await _userManager.GetUserAsync(User);
            if (user == null) return RedirectToAction("Login");

            user.FirstName = model.FirstName;
            user.LastName = model.LastName;
            user.FullName = $"{model.FirstName} {model.LastName}";
            user.Country = countryName;
            user.Nationality = nationalityName;
            user.Interests = model.Interests;

            var emailChangeRequested = !string.Equals(user.Email, model.Email?.Trim(), StringComparison.OrdinalIgnoreCase);
            if (emailChangeRequested)
            {
                // تغيير بريد الدخول: كلمة المرور الحالية + رابط تأكيد إلى العنوان الجديد؛ البريد الحالي يبقى حتى التأكيد
                if (!await _userManager.HasPasswordAsync(user))
                {
                    // حساب أُنشئ بـ Google بلا كلمة مرور: يضع كلمة مرور أولًا من «نسيت كلمة المرور» (رابط إلى بريده الحالي)
                    ModelState.AddModelError("CurrentPassword", T("حسابك يدخل بـ Google بلا كلمة مرور. ضع كلمة مرور أولًا من «نسيت كلمة المرور» ثم غيّر البريد.",
                        "Your account signs in with Google and has no password. Set one first via \"Forgot password\", then change the email.",
                        "Votre compte se connecte avec Google sans mot de passe. Définissez-en un via « Mot de passe oublié », puis changez l'e-mail."));
                    model.Email = user.Email!;
                    return View(model);
                }
                if (string.IsNullOrEmpty(model.CurrentPassword) || !await _userManager.CheckPasswordAsync(user, model.CurrentPassword))
                {
                    ModelState.AddModelError("CurrentPassword", T("أدخل كلمة المرور الحالية لتغيير البريد", "Enter your current password to change the email", "Saisissez votre mot de passe actuel pour changer l'e-mail"));
                    model.Email = user.Email!;
                    return View(model);
                }
                var newEmail = model.Email!.Trim();
                if (await _userManager.FindByEmailAsync(newEmail) != null)
                {
                    ModelState.AddModelError("Email", _localizer["EmailAlreadyUsed"]);
                    model.Email = user.Email!;
                    return View(model);
                }
                var code = await _userManager.GenerateChangeEmailTokenAsync(user, newEmail);
                var link = Url.Action("ConfirmEmailChange", "Account", new { userId = user.Id, email = newEmail, code = TokenCodec.Encode(code) }, Request.Scheme)!;
                var mail = Foras_Khadra.Services.AccountEmails.ChangeEmail(Lang, link, newEmail);
                _emails.Enqueue(newEmail, mail.Subject, mail.Html);
            }
            var update = await _userManager.UpdateAsync(user);
            if (!update.Succeeded)
            {
                foreach (var e in update.Errors) ModelState.AddModelError("", e.Description);
                model.Email = user.Email!;
                return View(model);
            }
            await _signInManager.RefreshSignInAsync(user);
            TempData["Success"] = emailChangeRequested
                ? T("حُفظت بياناتك. أرسلنا رابط تأكيد إلى البريد الجديد؛ يبقى بريدك الحالي حتى تؤكده.", "Saved. We sent a confirmation link to the new email; your current email stays until you confirm it.", "Enregistré. Un lien de confirmation a été envoyé au nouvel e-mail ; l'actuel reste actif jusqu'à confirmation.")
                : _localizer["ProfileUpdatedSuccess"].Value;
            return RedirectToAction("ProfileSettings");
        }


    }
}