using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Foras_Khadra.Models;

namespace Foras_Khadra.Helpers
{
    /// <summary>
    /// بحث نصي كامل بلا اعتماد على Full-Text Search في SQL Server (غير متاح على الاستضافة المشتركة):
    /// نص الفرصة كله (العناوين والأوصاف والتفاصيل والشروط والمزايا بالثلاث لغات) يُطبَّع ويُخزَّن في
    /// Opportunity.SearchText عند الحفظ (ApplicationDbContext)، وكلمات البحث تُطبَّع بالطريقة نفسها
    /// ثم يُشترط ورودها كلها (LIKE لكل كلمة).
    /// التطبيع: حروف صغيرة، إزالة HTML والتشكيل والتطويل، توحيد الهمزات (أإآ→ا، ؤ→و، ئ→ي) والتاء المربوطة (ة→ه)
    /// والألف المقصورة (ى→ي)، وكل ما ليس حرفًا أو رقمًا يصبح مسافة.
    /// ؤ/ئ أُضيفتا في 2026-12 («موتمرات» لم تكن تجد «مؤتمرات»): النصوص المفهرسة قبلها يعيد Program.cs بناءها مرة واحدة.
    /// </summary>
    public static class SearchIndexer
    {
        private static readonly Regex HtmlTag = new("<.*?>", RegexOptions.Compiled);
        private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

        /// <summary>حرفان كانا يبقيان في SearchText قبل تطبيع 2026-12؛ وجودهما يعني أن النص يحتاج إعادة بناء.</summary>
        public static readonly string[] LegacyIndexChars = { "ؤ", "ئ" };

        /// <summary>
        /// كلمات طلب لا ترد في نص الفرص («ابحث عن مؤتمرات»، «أريد منحة»)، تُحذف من الاستعلام فقط (مطبّعة).
        /// كثيرون يبدؤون بها لأن خانة البحث تقول «ابحث:». «عن» تبقى: «عن بعد» عبارة لها معنى.
        /// </summary>
        private static readonly HashSet<string> Filler = new(StringComparer.Ordinal)
        {
            "ابحث", "نبحث", "ابحثي", "اريد", "نريد", "ابي", "ابغي", "ابغا", "بدي", "عايز", "عاوز", "محتاج",
            "search", "searching", "looking", "cherche", "je"
        };

        /// <summary>أخطاء إملائية شائعة في سجل «بحث بصفر نتائج» → الكتابة الواردة في نصوص الفرص (مطبّعة، تُطابَق أيضًا بعد «ال»).</summary>
        private static readonly Dictionary<string, string> Spelling = new(StringComparer.Ordinal)
        {
            ["ماجيستير"] = "ماجستير",
            ["ماجستر"] = "ماجستير",
            ["بكلوريوس"] = "بكالوريوس",
            ["بكالوريس"] = "بكالوريوس",
            ["اوربا"] = "اوروبا",
            ["دكتوراء"] = "دكتوراه",
        };

        public static string Normalize(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;

            var plain = WebUtility.HtmlDecode(HtmlTag.Replace(text, " ")).ToLowerInvariant();
            var sb = new StringBuilder(plain.Length);

            foreach (var ch in plain)
            {
                switch (ch)
                {
                    case 'أ': case 'إ': case 'آ': sb.Append('ا'); break;
                    case 'ؤ': sb.Append('و'); break;
                    case 'ئ': sb.Append('ي'); break;
                    case 'ة': sb.Append('ه'); break;
                    case 'ى': sb.Append('ي'); break;
                    case 'ـ': break;                              // تطويل
                    case >= 'ً' and <= 'ْ': break;           // تشكيل
                    default:
                        sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
                        break;
                }
            }

            return Whitespace.Replace(sb.ToString(), " ").Trim();
        }

        /// <summary>حرف الجر بعد كلمة الطلب («ابحث عن»، «looking for») يُحذف معها؛ وحده يبقى («عن بعد»).</summary>
        private static readonly HashSet<string> FillerLinks = new(StringComparer.Ordinal) { "عن", "for" };

        /// <summary>كلمات البحث المطبّعة، بلا تكرار، وبلا كلمات من حرف واحد ولا كلمات طلب («ابحث عن»…)، مع تصحيح الأخطاء الإملائية الشائعة.</summary>
        public static List<string> Terms(string? query)
        {
            var terms = new List<string>();
            var afterFiller = false;
            foreach (var t in Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (Filler.Contains(t)) { afterFiller = true; continue; }
                if (afterFiller && FillerLinks.Contains(t)) { afterFiller = false; continue; }
                afterFiller = false;
                if (t.Length > 1) terms.Add(FixSpelling(t));
            }
            return terms.Distinct().Take(10).ToList();
        }

        // «الماجيستير» → «ماجستير»: المطابقة جزئية (LIKE)، فالكلمة بلا «ال» تجد الصيغتين
        private static string FixSpelling(string term) =>
            Spelling.TryGetValue(term, out var fixedTerm) ? fixedTerm
            : term.StartsWith("ال", StringComparison.Ordinal) && Spelling.TryGetValue(term[2..], out fixedTerm) ? fixedTerm
            : term;

        public static string Build(Opportunity o) =>
            Normalize(string.Join(" ", new[]
            {
                o.TitleAr, o.TitleEn, o.TitleFr,
                o.DescriptionAr, o.DescriptionEn, o.DescriptionFr,
                o.DetailsAr, o.DetailsEn, o.DetailsFr,
                o.EligibilityCriteriaAr, o.EligibilityCriteriaEn, o.EligibilityCriteriaFr,
                o.BenefitsAr, o.BenefitsEn, o.BenefitsFr,
                o.PublishedBy
            }));
    }
}
