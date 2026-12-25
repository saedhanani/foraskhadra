using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Foras_Khadra.Helpers;
using Foras_Khadra.Services;
using Xunit;

namespace Foras_Khadra.Tests
{
    /// <summary>رموز شبيهة برموز Google موقّعة بمفتاح للاختبار.</summary>
    public static class GoogleTestTokens
    {
        public const string ClientId = "integration-test.apps.googleusercontent.com";
        private static readonly RsaSecurityKey Key = new(RSA.Create(2048)) { KeyId = "test-key" };

        public static IConfigurationManager<OpenIdConnectConfiguration> Manager()
        {
            var google = new OpenIdConnectConfiguration();
            google.SigningKeys.Add(Key);
            return new StaticConfigurationManager<OpenIdConnectConfiguration>(google);
        }

        public static string Create(string sub = "g-1", string? email = "sara@gmail.com", bool verified = true, string? first = "Sara", string? last = "Ahmad",
            string audience = ClientId, string issuer = "https://accounts.google.com", int expiresInMinutes = 60, SecurityKey? key = null)
        {
            var claims = new Dictionary<string, object> { ["sub"] = sub, ["email_verified"] = verified };
            if (email != null) claims["email"] = email;
            if (first != null) claims["given_name"] = first;
            if (last != null) claims["family_name"] = last;
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = issuer, Audience = audience, Claims = claims,
                NotBefore = DateTime.UtcNow.AddHours(-3), IssuedAt = DateTime.UtcNow.AddHours(-3), Expires = DateTime.UtcNow.AddMinutes(expiresInMinutes),
                SigningCredentials = new SigningCredentials(key ?? Key, SecurityAlgorithms.RsaSha256)
            });
        }
    }

    public class GoogleIdTokensTests
    {
        private static GoogleIdTokens Reader(bool configured = true) => new(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:Google:ClientId"] = configured ? GoogleTestTokens.ClientId : "", ["Authentication:Google:ClientSecret"] = "x"
            }).Build(), GoogleTestTokens.Manager(), NullLogger<GoogleIdTokens>.Instance);

        [Fact]
        public async Task GoodToken_GivesTheSameDataAsTheGoogleButton()
        {
            var login = await Reader().ReadAsync(GoogleTestTokens.Create());
            Assert.Equal(("Google", "g-1"), (login!.LoginProvider, login.ProviderKey));
            Assert.Equal("sara@gmail.com", GoogleSignIn.Email(login.Principal));
            Assert.True(GoogleSignIn.IsEmailVerified(login.Principal));
            Assert.Equal(("Sara", "Ahmad"), GoogleSignIn.Names(login.Principal, "sara@gmail.com"));
            Assert.Equal("g-1", login.Principal.FindFirstValue(ClaimTypes.NameIdentifier));
        }

        [Fact]
        public async Task UnverifiedEmail_IsReportedAsUnverified() =>
            Assert.False(GoogleSignIn.IsEmailVerified((await Reader().ReadAsync(GoogleTestTokens.Create(verified: false)))!.Principal));

        [Fact]
        public async Task BadTokens_AreRefused()
        {
            var bad = new[]
            {
                null, "", "not-a-token", new string('x', 9000),
                GoogleTestTokens.Create(audience: "another-site.apps.googleusercontent.com"),       // رمز صادر لموقع آخر
                GoogleTestTokens.Create(issuer: "https://accounts.example.com"),
                GoogleTestTokens.Create(expiresInMinutes: -10),
                GoogleTestTokens.Create(key: new RsaSecurityKey(RSA.Create(2048)) { KeyId = "test-key" }), // توقيع مزوّر
                GoogleTestTokens.Create()[..^20]
            };
            foreach (var token in bad) Assert.Null(await Reader().ReadAsync(token));
            Assert.Null(await Reader(configured: false).ReadAsync(GoogleTestTokens.Create()));
        }

        [Theory]
        [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148 Instagram 350.0.0.0", true)]
        [InlineData("Mozilla/5.0 (Linux; Android 14; SM-A546E; wv) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/130.0 Mobile Safari/537.36 [FB_IAB/FB4A;FBAV/480.0]", true)]
        [InlineData("Mozilla/5.0 (Linux; Android 14; SM-A546E) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Mobile Safari/537.36", false)]
        [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1", false)]
        [InlineData(null, false)]
        public void InAppBrowsers_AreRecognised(string? userAgent, bool inApp) => Assert.Equal(inApp, GoogleSignIn.IsInAppBrowser(userAgent));
    }
}
