namespace Foras_Khadra.Helpers
{
    /// <summary>روابط أزرار المشاركة لفرصة واحدة (خطة النمو 0.6).</summary>
    public sealed record ShareLinks(string WhatsApp, string Telegram, string Facebook, string LinkedIn, string Copy, string Native, string Text);

    /// <summary>
    /// المشاركة بالرابط القصير /o/{id} بدل الرابط الطويل: العنوان العربي في الرابط يتحول عند اللصق إلى مئات الرموز (%D8…)
    /// فيبدو في واتساب كرابط مزعج. كل شبكة تحمل utm_source خاصًا بها (share-whatsapp…) فتظهر في مصادر الزيارات
    /// بدل «مباشر»: واتساب وتيليجرام لا يرسلان مصدر الإحالة.
    /// </summary>
    public static class ShareLinkBuilder
    {
        /// <summary>الشبكات التي يقبلها عدّاد النقرات (share.click).</summary>
        public static readonly string[] Networks = { "whatsapp", "telegram", "facebook", "linkedin", "copy", "native" };

        /// <summary>الرابط القصير بلغة الصفحة: /o/5، /en/o/5، /fr/o/5 — مع utm_source إن أُعطي.</summary>
        public static string ShortUrl(string siteBase, string lang, int id, string? source = null) =>
            siteBase.TrimEnd('/') + CultureRouting.WithCulture($"/o/{id}", lang)
            + (string.IsNullOrEmpty(source) ? string.Empty : "?utm_source=" + Uri.EscapeDataString(source));

        /// <param name="facts">سطر اختياري تحت العنوان: «ممولة بالكامل · آخر موعد 3 يناير 2027».</param>
        public static ShareLinks For(string siteBase, string lang, int id, string title, string? facts)
        {
            title = (title ?? string.Empty).Trim();
            var text = string.IsNullOrWhiteSpace(facts) ? title : title + "\n" + facts.Trim();
            string Url(string network) => ShortUrl(siteBase, lang, id, "share-" + network);
            string E(string s) => Uri.EscapeDataString(s);

            return new ShareLinks(
                WhatsApp: "https://wa.me/?text=" + E(text + "\n" + Url("whatsapp")),
                Telegram: "https://t.me/share/url?url=" + E(Url("telegram")) + "&text=" + E(text),
                Facebook: "https://www.facebook.com/sharer/sharer.php?u=" + E(Url("facebook")),
                LinkedIn: "https://www.linkedin.com/sharing/share-offsite/?url=" + E(Url("linkedin")),
                Copy: Url("copy"),
                Native: Url("native"),
                Text: text);
        }
    }
}
