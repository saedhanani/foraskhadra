using Foras_Khadra.Data;
using Foras_Khadra.Helpers;
using Foras_Khadra.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Foras_Khadra.Tests
{
    /// <summary>قائمة الدول في إنشاء الحساب وإعداداته (2026-12): كانت 456 اسمًا بلغات البلدان ومكررة، وفلسطين «السلطة الفلسطينية».</summary>
    public class CountryNamesTests
    {
        [Theory]
        [InlineData("ar")]
        [InlineData("en")]
        [InlineData("fr")]
        public void Choices_ArabWorldFirst_NoDuplicates_NoIsrael(string lang)
        {
            var list = CountryNames.Choices(lang);

            Assert.Equal(241, list.Count);
            Assert.Equal(list.Count, list.Select(c => c.Iso).Distinct().Count());
            Assert.Equal(list.Count, list.Select(c => c.Name).Distinct().Count());
            Assert.True(list.Take(22).All(c => c.IsArab));
            Assert.True(list.Skip(22).All(c => !c.IsArab));
            Assert.DoesNotContain(list, c => c.Iso is "IL" or "EH");
        }

        [Fact]
        public void Choices_InArabic_AreArabicNames_AndPalestineIsPalestine()
        {
            var list = CountryNames.Choices("ar");

            Assert.All(list, c => Assert.Matches(@"\p{IsArabic}", c.Name));
            Assert.Equal("فلسطين", list.Single(c => c.Iso == "PS").Name);
            Assert.DoesNotContain(list, c => c.Name.Contains("السلطة"));
            Assert.Equal("ألمانيا", CountryNames.Name("DE", "ar"));
            Assert.Equal("Allemagne", CountryNames.Name("de", "fr"));
            Assert.Equal("Palestine", CountryNames.Name("PS", "en"));
        }

        [Fact]
        public void StoredName_IsArabic_AndUnknownCodesAreRejected()
        {
            Assert.Equal("ألمانيا", CountryNames.StoredName("DE"));
            Assert.Equal("فلسطين", CountryNames.StoredName("PS"));
            Assert.Null(CountryNames.StoredName("IL"));
            Assert.Null(CountryNames.StoredName("ZZ"));
            Assert.Null(CountryNames.StoredName("Germany"));
            Assert.Null(CountryNames.StoredName(null));
        }

        // القيم المخزَّنة من القائمة القديمة (RegionInfo.NativeName بالعربية، EnglishName بالإنجليزية/الفرنسية)
        [Theory]
        [InlineData("السلطة الفلسطينية", "PS")]
        [InlineData("Palestinian Authority", "PS")]
        [InlineData("المملكة العربية السعودية", "SA")]
        [InlineData("Deutschland", "DE")]
        [InlineData("Germany", "DE")]
        [InlineData("ألمانيا", "DE")]
        [InlineData("Allemagne", "DE")]
        [InlineData("Algérie", "DZ")]
        [InlineData("الجزائر", "DZ")]
        [InlineData("ps", "PS")]
        [InlineData("العالم", null)]
        [InlineData("إسرائيل", null)]
        [InlineData("", null)]
        public void FindIso_RecognisesOldAndNewValues(string stored, string? iso)
        {
            Assert.Equal(iso, CountryNames.FindIso(stored));
        }

        [Fact]
        public void Display_LocalisesKnownValues_AndKeepsUnknownOnes()
        {
            Assert.Equal("Palestine", CountryNames.Display("السلطة الفلسطينية", "fr"));
            Assert.Equal("ألمانيا", CountryNames.Display("DE", "ar"));
            Assert.Equal("العالم", CountryNames.Display("العالم", "ar"));
        }

        /// <summary>ما يُخزَّن الآن يجب أن يربطه الترشيح (MatchScorer) بدولة الجدول نفسها، لكل الدول العربية الـ22.</summary>
        [Fact]
        public void StoredNames_OfArabCountries_ResolveToTheSameTableCountry()
        {
            using var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();
            using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
            db.Database.EnsureCreated();
            var countries = db.Countries.AsNoTracking().ToList();

            foreach (var iso in CountryNames.ArabIsos)
            {
                Assert.Equal(iso, MatchScorer.ResolveCountry(CountryNames.StoredName(iso), countries)?.IsoCode);
                Assert.Equal(iso, MatchScorer.ResolveCountry(CountryNames.Name(iso, "en"), countries)?.IsoCode);
            }
            Assert.Null(MatchScorer.ResolveCountry(CountryNames.StoredName("DE"), countries));
        }
    }
}
