namespace Foras_Khadra.Helpers
{
    /// <summary>
    /// روابط متابعة قنواتنا (تيليجرام وواتساب وإنستغرام) في التذييل وصفحة الفرصة والقوائم وصفحة الترحيب.
    /// Follow:TelegramUrl وFollow:WhatsAppUrl في الإعدادات تتقدّم على القيم الافتراضية.
    /// رابط تيليجرام يُشتق من Telegram:ChannelId (@foraskhadra) إن لم يُضبط. رابط واتساب يُقبل من
    /// WhatsApp:ChannelUrl أيضًا (نفس رابط آخر النشرة). أي رابط لا يبدأ بنطاق الشبكة الصحيح يُهمل، والزر يختفي.
    /// </summary>
    public sealed record FollowLinks(string? Telegram, string? WhatsApp, string? Instagram = null)
    {
        public const string DefaultTelegram = "https://t.me/foraskhadra";
        public const string DefaultInstagram = "https://www.instagram.com/foras_khadra/";
        /// <summary>رابط قناة «فرص خضراء» العام على واتساب (من المالك، 2026-12-16).</summary>
        public const string DefaultWhatsApp = "https://whatsapp.com/channel/0029VbF8yW4CxoB0Bmh0M22o";

        /// <summary>أماكن الأزرار، تُعدّ نقراتها في follow.click بالصيغة «القناة.المكان».</summary>
        public static readonly string[] Places = { "footer", "opportunity", "list", "welcome" };
        public static readonly string[] Channels = { "whatsapp", "telegram", "instagram" };
        public static readonly string[] SignalLabels =
            Channels.SelectMany(c => Places.Select(p => c + "." + p)).ToArray();

        public bool Any => Telegram != null || WhatsApp != null || Instagram != null;

        public static FollowLinks From(IConfiguration config)
        {
            var telegram = Valid(config["Follow:TelegramUrl"], "https://t.me/")
                ?? FromChannelId(config["Telegram:ChannelId"])
                ?? Valid(DefaultTelegram, "https://t.me/");
            var whatsApp = Valid(config["Follow:WhatsAppUrl"], "https://whatsapp.com/channel/", "https://www.whatsapp.com/channel/")
                ?? Valid(config["WhatsApp:ChannelUrl"], "https://whatsapp.com/channel/", "https://www.whatsapp.com/channel/")
                ?? Valid(DefaultWhatsApp, "https://whatsapp.com/channel/", "https://www.whatsapp.com/channel/");
            var instagram = Valid(config["Follow:InstagramUrl"], "https://www.instagram.com/", "https://instagram.com/")
                ?? Valid(DefaultInstagram, "https://www.instagram.com/");
            return new FollowLinks(telegram, whatsApp, instagram);
        }

        /// <summary>@name → https://t.me/name. المعرّفات الرقمية (-100…) لقنوات خاصة لا رابط عامًا لها.</summary>
        public static string? FromChannelId(string? channelId)
        {
            var id = channelId?.Trim();
            if (string.IsNullOrEmpty(id) || !id.StartsWith('@') || id.Length < 2) return null;
            var name = id[1..];
            return name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_') ? "https://t.me/" + name : null;
        }

        private static string? Valid(string? url, params string[] prefixes)
        {
            var u = url?.Trim();
            if (string.IsNullOrEmpty(u)) return null;
            if (!prefixes.Any(p => u.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return null;
            if (!Uri.TryCreate(u, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps) return null;
            return u.Length > prefixes.Min(p => p.Length) ? u : null;
        }
    }
}
