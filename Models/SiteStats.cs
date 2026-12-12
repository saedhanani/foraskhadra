using System.ComponentModel.DataAnnotations;

namespace Foras_Khadra.Models
{
    /// <summary>مشاهدات يومية مجمَّعة لكل صفحة (مسار مطبَّع بلا slug ولا استعلام) ولغة — بلا كوكيز ولا بيانات شخصية.</summary>
    public class PageViewDailyStat
    {
        public int Id { get; set; }
        public DateOnly Day { get; set; }
        [StringLength(200)] public string Path { get; set; } = "/";
        [StringLength(2)] public string Culture { get; set; } = "ar";
        public int Views { get; set; }
        /// <summary>كم زيارة بدأت من هذه الصفحة (صفحة الدخول) — خطة النمو 0.1.</summary>
        public int Entries { get; set; }
    }

    /// <summary>من أين جاءت الزيارات: مضيف الإحالة الخارجي، أو utm:…، أو pwa، أو direct. التنقل الداخلي لا يُعدّ.</summary>
    public class TrafficSourceDailyStat
    {
        public int Id { get; set; }
        public DateOnly Day { get; set; }
        [StringLength(100)] public string Source { get; set; } = "direct";
        public int Views { get; set; }
        /// <summary>زيارات بدأت من هذا المصدر (الزيارة = تصفح متصل بلا انقطاع 30 دقيقة) — خطة النمو 0.1.</summary>
        public int Visits { get; set; }
    }

    /// <summary>
    /// زيارات اليوم وزواره الفريدون (خطة النمو 0.1) — مقياس هدف 500 ألف زيارة شهريًا.
    /// Sketch = خانات HyperLogLog (Helpers/HyperLogLog): لا تحوي عنوانًا ولا معرّفًا، وتُدمج بين الأيام لحساب زوار الشهر.
    /// </summary>
    public class VisitorDailyStat
    {
        public int Id { get; set; }
        public DateOnly Day { get; set; }
        public int Visits { get; set; }
        /// <summary>تقدير الزوار الفريدين لليوم، يُحدَّث مع كل كتابة.</summary>
        public int Visitors { get; set; }
        [MaxLength(4096)] public byte[] Sketch { get; set; } = Array.Empty<byte>();
    }

    /// <summary>أحداث مسمّاة يومية (قمع التسجيل والتقديم، بحث بصفر نتائج مع العبارة في Label، طلبات المنظمات…).</summary>
    public class SiteEventDailyStat
    {
        public int Id { get; set; }
        public DateOnly Day { get; set; }
        [StringLength(60)] public string Event { get; set; } = string.Empty;
        [StringLength(200)] public string? Label { get; set; }
        public int Count { get; set; }
    }
}
