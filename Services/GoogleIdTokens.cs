using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Foras_Khadra.Helpers;

namespace Foras_Khadra.Services
{
    /// <summary>
    /// بطاقة Google بضغطة واحدة (One Tap): المتصفح يرسل رمزًا موقّعًا من Google، وهنا نتأكد منه قبل أي دخول.
    /// الشروط من https://developers.google.com/identity/gsi/web/guides/verify-google-id-token :
    /// توقيع Google، والرمز صادر لموقعنا نحن (aud)، ومن accounts.google.com (iss)، ولم تنتهِ مدته.
    /// </summary>
    public interface IGoogleIdTokens
    {
        /// <summary>بيانات الحساب بالشكل نفسه الذي يعطيه زر Google، أو null إذا لم يصح الرمز.</summary>
        Task<ExternalLoginInfo?> ReadAsync(string? credential, CancellationToken ct = default);
    }

    public class GoogleIdTokens : IGoogleIdTokens
    {
        public const string MetadataAddress = "https://accounts.google.com/.well-known/openid-configuration";
        private const int MaxLength = 8192;

        private readonly IConfiguration _config;
        private readonly IConfigurationManager<OpenIdConnectConfiguration> _google;
        private readonly ILogger<GoogleIdTokens> _log;

        public GoogleIdTokens(IConfiguration config, IConfigurationManager<OpenIdConnectConfiguration> google, ILogger<GoogleIdTokens> log)
        {
            _config = config;
            _google = google;
            _log = log;
        }

        public async Task<ExternalLoginInfo?> ReadAsync(string? credential, CancellationToken ct = default)
        {
            if (!GoogleSignIn.IsConfigured(_config) || string.IsNullOrWhiteSpace(credential) || credential.Length > MaxLength) return null;
            try
            {
                var result = await ValidateAsync(credential, ct);
                if (result.Exception is SecurityTokenSignatureKeyNotFoundException)
                {
                    // Google يبدّل مفاتيح التوقيع دوريًا: نجلب الجديدة ونعيد مرة واحدة
                    _google.RequestRefresh();
                    result = await ValidateAsync(credential, ct);
                }
                if (!result.IsValid)
                {
                    _log.LogWarning("Google One Tap token rejected: {Reason}", result.Exception?.GetType().Name);
                    return null;
                }
                return ToLogin(result.ClaimsIdentity);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Google One Tap token could not be checked");
                return null;
            }
        }

        private async Task<TokenValidationResult> ValidateAsync(string credential, CancellationToken ct)
        {
            var google = await _google.GetConfigurationAsync(ct);
            return await new JsonWebTokenHandler().ValidateTokenAsync(credential, new TokenValidationParameters
            {
                ValidIssuers = new[] { "https://accounts.google.com", "accounts.google.com" },
                ValidAudience = _config["Authentication:Google:ClientId"],
                IssuerSigningKeys = google.SigningKeys,
                ValidateIssuerSigningKey = true,
                ValidAlgorithms = new[] { SecurityAlgorithms.RsaSha256 },
                RequireSignedTokens = true,
                RequireExpirationTime = true,
                ClockSkew = TimeSpan.FromMinutes(2)
            });
        }

        private static ExternalLoginInfo? ToLogin(ClaimsIdentity token)
        {
            var id = token.FindFirst("sub")?.Value;
            if (string.IsNullOrEmpty(id)) return null;
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, id) };
            foreach (var (from, to) in new[]
                     {
                         ("email", ClaimTypes.Email), ("email_verified", GoogleSignIn.EmailVerifiedClaim), ("name", ClaimTypes.Name),
                         ("given_name", ClaimTypes.GivenName), ("family_name", ClaimTypes.Surname)
                     })
                if (token.FindFirst(from)?.Value is { Length: > 0 } value) claims.Add(new Claim(to, value));
            return new ExternalLoginInfo(new ClaimsPrincipal(new ClaimsIdentity(claims, GoogleSignIn.Scheme)), GoogleSignIn.Scheme, id, GoogleSignIn.Scheme);
        }
    }
}
