namespace Foras_Khadra.Helpers
{
    /// <summary>
    /// روابط صفحات التفاصيل القصيرة: /o/12 فرصة، /a/7 مقال، /e/3 نشاط — وهي الروابط الرسمية (canonical) لا تحويلات.
    /// يُستعمل حيث لا يتوفر Url.Action (خدمات الخلفية، البريد، الخلاصات، الإشعارات)؛ داخل الصفحات يكفي Url.Action("Details", …).
    /// </summary>
    public static class ShortLinks
    {
        public const string Opportunity = "o";
        public const string Article = "a";
        public const string Activity = "e";

        /// <summary>اسم المتحكم في الروابط الطويلة القديمة (/Opportunity/Details/12/عنوان) ومقطعه القصير.</summary>
        public static readonly (string Controller, string Segment)[] Legacy =
        {
            ("Opportunity", Opportunity), ("Articles", Article), ("Activities", Activity)
        };

        /// <summary>المسار بلغته: ("o", 12, "ar") → "/o/12"، ("o", 12, "en") → "/en/o/12".</summary>
        public static string Path(string segment, int id, string? culture = null) =>
            CultureRouting.Prefix(culture) + "/" + segment + "/" + id.ToString(System.Globalization.CultureInfo.InvariantCulture);

        public static string OpportunityPath(int id, string? culture = null) => Path(Opportunity, id, culture);
    }
}
