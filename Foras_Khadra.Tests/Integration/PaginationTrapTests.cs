using System.Net;
using Foras_Khadra.Data;
using Foras_Khadra.Models;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Foras_Khadra.Tests.Integration
{
    /// <summary>
    /// فخ الترقيم (2026-12): كانت /opportunities/{slug}?page=N تعيد 200 لأي N بعد النهاية، فارغة ومعها «التالي» إلى N+1
    /// وروابط en/fr، فعلِق زاحف فيها بلا نهاية. الآن: 404 بعد الصفحة الأخيرة، ولا رابط «التالي» فيها.
    /// </summary>
    public class PaginationTrapTests : IClassFixture<SiteFactory>
    {
        private readonly SiteFactory _site;
        public PaginationTrapTests(SiteFactory site) => _site = site;

        private static readonly SemaphoreSlim SeedLock = new(1, 1);
        private static bool _seeded;

        /// <summary>13 منحة زمالة = صفحتان (12 في الصفحة)، وصفحة نية تجمعها.</summary>
        private async Task SeedAsync()
        {
            await SeedLock.WaitAsync();
            try
            {
                if (_seeded) return;
                var admin = await _site.CreateUserAsync($"pager-{Guid.NewGuid():N}@test.local", "Admin");
                for (var i = 0; i < 13; i++)
                    await _site.SeedOpportunityAsync(admin.Id, OpportunityType.Fellowships);
                using var scope = _site.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                db.LandingPages.Add(new LandingPage
                {
                    Slug = "test-fellowships", TitleAr = "زمالات", TitleEn = "Fellowships", TitleFr = "Bourses",
                    FilterJson = "{\"type\":[\"Fellowships\"]}", IsPublished = true
                });
                await db.SaveChangesAsync();
                _seeded = true;
            }
            finally { SeedLock.Release(); }
        }

        [Theory]
        [InlineData("/opportunities/fellowships?page=3")]
        [InlineData("/en/opportunities/fellowships?page=3")]
        [InlineData("/fr/opportunities/fellowships?page=500")]
        [InlineData("/opportunities/test-fellowships?page=3")]
        [InlineData("/opportunities/volunteering?page=2")]
        [InlineData("/Home/AllOpportunities?page=9999")]
        [InlineData("/opportunities/closing-soon?page=2")]
        public async Task PagePastTheEnd_IsNotFound(string url)
        {
            await SeedAsync();
            var res = await _site.Client().GetAsync(url);
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        [Theory]
        [InlineData("/opportunities/fellowships")]
        [InlineData("/opportunities/test-fellowships")]
        public async Task FirstPage_LinksToNext_NotToPrevious(string url)
        {
            await SeedAsync();
            var res = await _site.Client().GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var html = await res.Content.ReadAsStringAsync();
            Assert.Contains("rel=\"next\"", html);
            Assert.Contains("page=2", html);
            Assert.DoesNotContain("rel=\"prev\"", html);
        }

        [Theory]
        [InlineData("/opportunities/fellowships?page=2")]
        [InlineData("/opportunities/test-fellowships?page=2")]
        public async Task LastPage_HasNoNextLink(string url)
        {
            await SeedAsync();
            var res = await _site.Client().GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var html = await res.Content.ReadAsStringAsync();
            Assert.Contains("rel=\"prev\"", html);
            Assert.DoesNotContain("rel=\"next\"", html);
            Assert.DoesNotContain("page=3", html);
        }

        [Fact]
        public async Task EmptyList_FirstPageStillServes()
        {
            var res = await _site.Client().GetAsync("/opportunities/volunteering");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }
    }
}
