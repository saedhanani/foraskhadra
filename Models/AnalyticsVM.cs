namespace Foras_Khadra.Models
{
    /// <summary>صفحة /Admin/Analytics: ملخص المدة المختارة من الجداول اليومية.</summary>
    public class AnalyticsVM
    {
        public int Days { get; set; } = 7;
        public DateOnly From { get; set; }
        public DateOnly To { get; set; }

        public int TotalViews { get; set; }
        public int PreviousTotalViews { get; set; }
        public List<(DateOnly Day, int Views)> PerDay { get; set; } = new();
        public Dictionary<string, int> ByCulture { get; set; } = new();
        public List<(string Path, int Views)> TopPages { get; set; } = new();
        public List<(string Source, int Views, int Visits)> TopSources { get; set; } = new();

        // ===== الزيارات والزوار الفريدون (خطة النمو 0.1) — مقياس هدف 500 ألف زيارة شهريًا =====
        public const int MonthlyVisitsGoal = 500_000;
        /// <summary>زيارات المدة (الزيارة = تصفح متصل بلا انقطاع 30 دقيقة).</summary>
        public int Visits { get; set; }
        public int PreviousVisits { get; set; }
        /// <summary>زوار فريدون في المدة كلها (دمج خانات الأيام: من زار يومين يُعدّ مرة).</summary>
        public int Visitors { get; set; }
        /// <summary>آخر 30 يومًا مهما كانت المدة المختارة — ما يُقارن بالهدف.</summary>
        public int Visits30 { get; set; }
        public int Visitors30 { get; set; }
        /// <summary>كم يومًا من الثلاثين فيه قياس زيارات (القياس بدأ مع نشر المرحلة 0).</summary>
        public int VisitDays30 { get; set; }
        public DateOnly? VisitsTrackedSince { get; set; }
        /// <summary>القياس يغطي الثلاثين يومًا كلها: رقم الشهر فعلي لا تقدير.</summary>
        public bool VisitsCoverMonth => VisitsTrackedSince.HasValue && VisitsTrackedSince.Value <= To.AddDays(-29);
        /// <summary>زيارات الشهر المتوقعة بمعدل الأيام المقيسة (= الفعلي حين يغطي القياس 30 يومًا).</summary>
        public int ProjectedMonthlyVisits { get; set; }
        /// <summary>«صفحات في الزيارة»: مشاهدات وزيارات الأيام التي قيست زياراتها كاملةً فقط.</summary>
        public int VisitRatioViews { get; set; }
        public int VisitRatioVisits { get; set; }

        /// <summary>
        /// تقدير زيارات الشهر من الأيام المقيسة. يوم بدء القياس واليوم الجاري ناقصان (الأول يبدأ عدّه لحظة النشر، والثاني لم ينتهِ)،
        /// فالمعدل يُحسب من الأيام الكاملة حين توجد؛ وحين يغطي القياس 30 يومًا فالمجموع الفعلي هو الرقم.
        /// </summary>
        public static int ProjectMonthlyVisits(IReadOnlyCollection<(DateOnly Day, int Visits)> last30, DateOnly today, DateOnly? trackedSince)
        {
            if (last30.Count == 0 || trackedSince == null) return 0;
            var total = last30.Sum(d => (long)d.Visits);
            if (trackedSince.Value <= today.AddDays(-29)) return (int)total;
            var full = last30.Where(d => d.Day != today && d.Day != trackedSince.Value).ToList();
            return full.Count > 0
                ? (int)(full.Sum(d => (long)d.Visits) * 30 / full.Count)
                : (int)(total * 30 / last30.Count);
        }
        public List<(DateOnly Day, int Visits, int Visitors)> VisitsPerDay { get; set; } = new();
        /// <summary>صفحات الدخول: أول صفحة في الزيارة.</summary>
        public List<(string Path, int Entries)> TopEntries { get; set; } = new();
        /// <summary>نقرات أزرار المشاركة حسب الشبكة (خطة النمو 0.6).</summary>
        public List<(string Network, int Count)> ShareClicks { get; set; } = new();
        /// <summary>نقرات أزرار متابعة قنواتنا: «القناة.المكان» (whatsapp.opportunity…).</summary>
        public List<(string Label, int Count)> FollowClicks { get; set; } = new();
        /// <summary>خطوات البوصلة التي بلغها الزوار (خطة النمو 0.10): "1"، "2"، "3".</summary>
        public Dictionary<string, int> CompassSteps { get; set; } = new();
        /// <summary>الأحداث بلا تسمية (قمع التسجيل والتقديم والبحث).</summary>
        public Dictionary<string, int> Events { get; set; } = new();
        public List<(string Term, int Count)> ZeroResultSearches { get; set; } = new();
        public List<(int Id, string Title, int Views, int ApplyClicks)> TopOpportunities { get; set; } = new();
        public int ApplyClicks { get; set; }
        /// <summary>لوحة المؤشرات (المرحلة 5.1): Services/KpiReport.</summary>
        public Foras_Khadra.Services.KpiSnapshot Kpi { get; set; } = Foras_Khadra.Services.KpiSnapshot.Empty(default, default);
    }
}
