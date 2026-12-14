using System.Text;

namespace Foras_Khadra.Helpers
{
    /// <summary>
    /// كلمة المرور نفسها تخرج حروفًا مختلفة من جهازين (شكاوى «من الهاتف تعمل ومن اللابتوب لا»، 2026-12-15):
    /// لوحة الهاتف العربية تكتب الأرقام ١٢٣ واللابتوب 123، واللابتوب على اللغة العربية يكتب «شسي» بدل asd (والحقل نقاط)،
    /// وCaps Lock، وحرف أول كبير من لوحة الهاتف. عند الخطأ تُجرَّب هذه الصيغ وحدها (8 على الأكثر) على كلمة المرور المحفوظة؛
    /// لا تُحفظ ولا تتغير كلمة المرور. المرجع نفسه في منصة الفريق (FT::pass_variants).
    /// </summary>
    public static class PasswordVariants
    {
        public const int Max = 8;

        // لوحة المفاتيح العربية في ويندوز: الحرف العربي ← المفتاح اللاتيني نفسه
        private static readonly Dictionary<char, char> ArToLatin = new()
        {
            ['ذ'] = '`', ['ض'] = 'q', ['ص'] = 'w', ['ث'] = 'e', ['ق'] = 'r', ['ف'] = 't', ['غ'] = 'y', ['ع'] = 'u', ['ه'] = 'i', ['خ'] = 'o', ['ح'] = 'p', ['ج'] = '[', ['د'] = ']',
            ['ش'] = 'a', ['س'] = 's', ['ي'] = 'd', ['ب'] = 'f', ['ل'] = 'g', ['ا'] = 'h', ['ت'] = 'j', ['ن'] = 'k', ['م'] = 'l', ['ك'] = ';', ['ط'] = '\'',
            ['ئ'] = 'z', ['ء'] = 'x', ['ؤ'] = 'c', ['ر'] = 'v', ['ى'] = 'n', ['ة'] = 'm', ['و'] = ',', ['ز'] = '.', ['ظ'] = '/', ['أ'] = 'H', ['إ'] = 'Y', ['آ'] = 'N',
        };
        // مفاتيح تكتب حرفين: b ← «لا»، ومع Shift: G ← «لأ»، T ← «لإ»، B ← «لآ»
        private static readonly (string Ar, char Latin)[] Ligatures = { ("لا", 'b'), ("لأ", 'G'), ("لإ", 'T'), ("لآ", 'B') };
        private static readonly Dictionary<char, string> LatinToAr = BuildLatinToAr();

        private static Dictionary<char, string> BuildLatinToAr()
        {
            var d = new Dictionary<char, string>();
            foreach (var (ar, latin) in ArToLatin)
                if (!char.IsUpper(latin)) d[latin] = ar.ToString();
            d['b'] = "لا";
            return d;
        }

        public static IReadOnlyList<string> Of(string? password)
        {
            var p = password ?? "";
            if (p.Length == 0) return Array.Empty<string>();
            var ascii = Digits(p, toAscii: true);
            var list = new List<string>
            {
                p.Trim(),                               // مسافة تضيفها لوحة الهاتف بعد الكلمة
                ascii,                                  // أرقام الهاتف العربية ← أرقام اللابتوب
                Digits(p, toAscii: false),              // والعكس: حُفظت بأرقام الهاتف وكُتبت من اللابتوب
                ArabicKeysToLatin(ascii, withLigatures: true),   // اللابتوب على اللغة العربية وكلمة المرور لاتينية
                ArabicKeysToLatin(ascii, withLigatures: false),  // («لا» قد تكون مفتاح b أو g ثم h)
                LatinKeysToArabic(p),                   // والعكس: كلمة مرور بحروف عربية واللابتوب على الإنجليزية
                Digits(LatinKeysToArabic(p), toAscii: false),
                SwapCase(p),                            // Caps Lock
            };
            if (char.IsLetter(p[0]))
                list.Add((char.IsUpper(p[0]) ? char.ToLowerInvariant(p[0]) : char.ToUpperInvariant(p[0])) + p[1..]); // حرف أول كبير من لوحة الهاتف
            return list.Where(v => v.Length > 0 && v != p).Distinct(StringComparer.Ordinal).Take(Max).ToList();
        }

        private static string Digits(string s, bool toAscii)
        {
            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
            {
                if (toAscii && c >= '٠' && c <= '٩') sb.Append((char) ('0' + (c - '٠')));       // ٠–٩
                else if (toAscii && c >= '۰' && c <= '۹') sb.Append((char) ('0' + (c - '۰')));  // ۰–۹
                else if (!toAscii && c >= '0' && c <= '9') sb.Append((char) ('٠' + (c - '0')));
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private static string ArabicKeysToLatin(string s, bool withLigatures)
        {
            if (withLigatures)
                foreach (var (ar, latin) in Ligatures) s = s.Replace(ar, latin.ToString(), StringComparison.Ordinal);
            var sb = new StringBuilder(s.Length);
            foreach (var c in s) sb.Append(ArToLatin.TryGetValue(c, out var l) ? l : c);
            return sb.ToString();
        }

        private static string LatinKeysToArabic(string s)
        {
            var sb = new StringBuilder(s.Length + 4);
            foreach (var c in s) sb.Append(LatinToAr.TryGetValue(c, out var a) ? a : c.ToString());
            return sb.ToString();
        }

        private static string SwapCase(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
                sb.Append(c is >= 'a' and <= 'z' ? char.ToUpperInvariant(c) : c is >= 'A' and <= 'Z' ? char.ToLowerInvariant(c) : c);
            return sb.ToString();
        }
    }
}
