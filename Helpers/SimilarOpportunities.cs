using Foras_Khadra.Data;
using Foras_Khadra.Models;
using Microsoft.EntityFrameworkCore;

namespace Foras_Khadra.Helpers
{
    /// <summary>بطاقة خفيفة لفرصة مشابهة: ما تحتاجه القائمة والترتيب فقط (بلا نصوص التفاصيل الطويلة).</summary>
    public sealed class SimilarOpportunity
    {
        public int Id { get; set; }
        public string TitleAr { get; set; } = string.Empty;
        public string TitleEn { get; set; } = string.Empty;
        public string TitleFr { get; set; } = string.Empty;
        public string? ImagePath { get; set; }
        public OpportunityType? Type { get; set; }
        public DeadlineType? DeadlineType { get; set; }
        public DateTime? EndDate { get; set; }
        public DateTime PublishDate { get; set; }
        public FundingType FundingType { get; set; }
        public DegreeLevels DegreeLevels { get; set; }
        public GreenThemes GreenThemes { get; set; }
        public string? HostCountryIso { get; set; }
        public string? ProgramKey { get; set; }
        public List<int> FieldIds { get; set; } = new();

        public string Title(string lang) => lang == "en" ? TitleEn : lang == "fr" ? TitleFr : TitleAr;
    }

    /// <summary>
    /// «فرص مشابهة مفتوحة» في صفحة الفرصة (خطة النمو 0.7): صفحة الفرصة — خصوصًا المغلقة — كانت نهاية مسدودة؛
    /// زائر Google يصل إليها ثم يغادر. المشابهة = النوع نفسه ومفتوحة، مرتبة بما تشترك فيه مع الفرصة الحالية.
    /// </summary>
    public static class SimilarOpportunities
    {
        public const int Candidates = 80;
        public const int DefaultTake = 4;

        /// <summary>مرشحات من النوع نفسه، منشورة ومفتوحة، الأحدث أولًا — ثم الترتيب في الذاكرة.</summary>
        public static async Task<List<SimilarOpportunity>> ForAsync(ApplicationDbContext db, Opportunity current, DateTime today, int take = DefaultTake)
        {
            today = today.Date;
            var candidates = await db.Opportunities.AsNoTracking()
                .Where(o => o.Status == OpportunityStatus.Published && o.Id != current.Id && o.Type == current.Type
                    && (o.DeadlineType != DeadlineType.SpecificDate || o.EndDate == null || o.EndDate >= today))
                .OrderByDescending(o => o.PublishDate)
                .Take(Candidates)
                .Select(o => new SimilarOpportunity
                {
                    Id = o.Id, TitleAr = o.TitleAr, TitleEn = o.TitleEn, TitleFr = o.TitleFr, ImagePath = o.ImagePath,
                    Type = o.Type, DeadlineType = o.DeadlineType, EndDate = o.EndDate, PublishDate = o.PublishDate,
                    FundingType = o.FundingType, DegreeLevels = o.DegreeLevels, GreenThemes = o.GreenThemes,
                    HostCountryIso = o.HostCountryIso, ProgramKey = o.ProgramKey,
                    FieldIds = o.Fields.Select(f => f.Id).ToList()
                })
                .ToListAsync();
            return Rank(current, candidates, take);
        }

        /// <summary>الترتيب: البرنامج نفسه، ثم المجالات المشتركة، بلد الاستضافة، المحور الأخضر، المرحلة، التمويل الكامل؛ والتعادل للأحدث نشرًا.</summary>
        public static List<SimilarOpportunity> Rank(Opportunity current, IEnumerable<SimilarOpportunity> candidates, int take = DefaultTake)
        {
            // مجال «أي تخصص» لا يدل على تشابه
            var fieldIds = (current.Fields ?? new List<Field>()).Where(f => f.Key != Field.AnyKey).Select(f => f.Id).ToHashSet();
            return candidates
                .Select(c => (Item: c, Score: Score(current, fieldIds, c)))
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.Item.PublishDate)
                .Take(take)
                .Select(x => x.Item)
                .ToList();
        }

        public static int Score(Opportunity current, HashSet<int> currentFieldIds, SimilarOpportunity c)
        {
            var score = 0;
            if (!string.IsNullOrEmpty(current.ProgramKey) && string.Equals(current.ProgramKey, c.ProgramKey, StringComparison.OrdinalIgnoreCase)) score += 6;
            score += 3 * Math.Min(2, c.FieldIds.Count(currentFieldIds.Contains));
            if (!string.IsNullOrEmpty(current.HostCountryIso) && string.Equals(current.HostCountryIso, c.HostCountryIso, StringComparison.OrdinalIgnoreCase)) score += 2;
            if ((current.GreenThemes & c.GreenThemes) != 0) score += 2;
            if ((current.DegreeLevels & c.DegreeLevels) != 0) score += 1;
            if (current.FundingType == FundingType.FullyFunded && c.FundingType == FundingType.FullyFunded) score += 1;
            return score;
        }
    }
}
