using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Foras_Khadra.Models;

namespace Foras_Khadra.Helpers
{
    /// <summary>
    /// ما تقرؤه محركات البحث من صفحة الفرصة (خطة النمو، المرحلة 0.3): وصف يبدأ بالحقائق التي يبحث عنها الزائر
    /// (النوع، التمويل، الموعد)، عنوان يذكر التمويل الكامل إن اتسع، مسار تنقّل، وبيانات فعالية للمؤتمرات والمسابقات.
    /// كل الدوال بلا اعتماد على HttpContext لتُختبر.
    /// </summary>
    public static class OpportunitySeo
    {
        public const int MaxDescription = 160;
        public const int MaxTitle = 60;

        private static readonly string[] MonthsAr = { "يناير", "فبراير", "مارس", "أبريل", "مايو", "يونيو", "يوليو", "أغسطس", "سبتمبر", "أكتوبر", "نوفمبر", "ديسمبر" };
        private static readonly string[] MonthsEn = { "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December" };
        private static readonly string[] MonthsFr = { "janvier", "février", "mars", "avril", "mai", "juin", "juillet", "août", "septembre", "octobre", "novembre", "décembre" };

        private static readonly Regex Tag = new("<.*?>", RegexOptions.Compiled | RegexOptions.Singleline);
        private static readonly Regex Space = new(@"\s+", RegexOptions.Compiled);
        private static readonly Regex MentionsFunding = new("ممول|ممو[ّ]ل|funded|financ", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string Plain(string? html) =>
            Space.Replace(WebUtility.HtmlDecode(Tag.Replace(html ?? "", " ")), " ").Trim();

        /// <summary>تاريخ مقروء بأسماء أشهر ثابتة (لا تعتمد على إعدادات الخادم): «3 يناير 2027».</summary>
        public static string LongDate(DateTime date, string lang) => lang switch
        {
            "en" => $"{date.Day} {MonthsEn[date.Month - 1]} {date.Year}",
            "fr" => $"{date.Day} {MonthsFr[date.Month - 1]} {date.Year}",
            _ => $"{date.Day} {MonthsAr[date.Month - 1]} {date.Year}"
        };

        public static bool IsClosed(Opportunity o, DateTime today) =>
            o.DeadlineType == DeadlineType.SpecificDate && o.EndDate.HasValue && o.EndDate.Value.Date < today.Date;

        public static string? FundingLabel(FundingType funding, string lang) => funding switch
        {
            FundingType.FullyFunded => lang == "en" ? "Fully funded" : lang == "fr" ? "Entièrement financée" : "ممولة بالكامل",
            FundingType.PartiallyFunded => lang == "en" ? "Partially funded" : lang == "fr" ? "Partiellement financée" : "تمويل جزئي",
            _ => null
        };

        public static string? DeadlineLabel(Opportunity o, string lang, DateTime today)
        {
            if (o.DeadlineType != DeadlineType.SpecificDate || !o.EndDate.HasValue) return null;
            if (IsClosed(o, today)) return lang == "en" ? "Closed" : lang == "fr" ? "Clôturée" : "انتهى التقديم";
            var date = LongDate(o.EndDate.Value, lang);
            return lang == "en" ? $"Deadline {date}" : lang == "fr" ? $"Date limite : {date}" : $"آخر موعد {date}";
        }

        /// <summary>العنوان كما هو، ويُلحق به «(ممولة بالكامل)» إن كانت كذلك ولم يذكرها العنوان وبقي ضمن 60 حرفًا.</summary>
        public static string PageTitle(Opportunity o, string title, string lang)
        {
            title = (title ?? string.Empty).Trim();
            if (o.FundingType != FundingType.FullyFunded || MentionsFunding.IsMatch(title)) return title;
            var withFunding = $"{title} ({FundingLabel(FundingType.FullyFunded, lang)})";
            return withFunding.Length <= MaxTitle ? withFunding : title;
        }

        /// <summary>وصف الصفحة: «النوع · التمويل · الموعد — أول الوصف…» ضمن 160 حرفًا.</summary>
        public static string MetaDescription(Opportunity o, string lang, string? descriptionHtml, DateTime today)
        {
            var facts = new List<string>();
            if (o.Type.HasValue) facts.Add(o.Type.Value.GetDisplayName(lang));
            var funding = FundingLabel(o.FundingType, lang);
            if (funding != null) facts.Add(funding);
            var deadline = DeadlineLabel(o, lang, today);
            if (deadline != null) facts.Add(deadline);

            var body = Plain(descriptionHtml);
            var text = facts.Count == 0 ? body : body.Length == 0 ? string.Join(" · ", facts) : string.Join(" · ", facts) + " — " + body;
            return text.Length > MaxDescription ? text[..(MaxDescription - 1)].TrimEnd() + "…" : text;
        }

        /// <summary>BreadcrumbList: عناصر (الاسم، الرابط المطلق) بالترتيب من الرئيسية إلى الصفحة.</summary>
        public static string BreadcrumbJson(IEnumerable<(string Name, string Url)> items) =>
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["@context"] = "https://schema.org",
                ["@type"] = "BreadcrumbList",
                ["itemListElement"] = items.Select((item, i) => new Dictionary<string, object?>
                {
                    ["@type"] = "ListItem",
                    ["position"] = i + 1,
                    ["name"] = item.Name,
                    ["item"] = item.Url
                }).ToList()
            });

        /// <summary>
        /// Event للمؤتمرات والمسابقات: فقط إن كان تاريخ البدء معروفًا وقادمًا والمكان معروفًا (عن بُعد، أو مكان/بلد) —
        /// Google يرفض الفعالية بلا تاريخ أو مكان، ويتجاهل الماضية.
        /// </summary>
        public static string? EventJson(Opportunity o, string title, string description, string canonicalUrl, string? imageUrl, DateTime today)
        {
            if (o.Type is not (OpportunityType.Conferences or OpportunityType.Competitions)) return null;
            if (!o.StartDate.HasValue || o.StartDate.Value.Date < today.Date) return null;

            var online = o.IsOnline || o.IsRemote;
            var hasPlace = !string.IsNullOrWhiteSpace(o.Venue) || !string.IsNullOrWhiteSpace(o.HostCountryIso);
            if (!online && !hasPlace) return null;

            var locations = new List<object>();
            if (hasPlace)
            {
                var place = new Dictionary<string, object?> { ["@type"] = "Place" };
                var country = string.IsNullOrWhiteSpace(o.HostCountryIso) ? null : o.HostCountryIso!.ToUpperInvariant();
                place["name"] = !string.IsNullOrWhiteSpace(o.Venue) ? o.Venue : CountryHelper.NameForIso(country!, "en") ?? country;
                var address = new Dictionary<string, object?> { ["@type"] = "PostalAddress" };
                if (!string.IsNullOrWhiteSpace(o.Venue)) address["streetAddress"] = o.Venue;
                if (country != null) address["addressCountry"] = country;
                place["address"] = address;
                locations.Add(place);
            }
            if (online) locations.Add(new Dictionary<string, object?> { ["@type"] = "VirtualLocation", ["url"] = canonicalUrl });

            var ev = new Dictionary<string, object?>
            {
                ["@context"] = "https://schema.org",
                ["@type"] = "Event",
                ["name"] = title,
                ["startDate"] = o.StartDate.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                ["eventStatus"] = "https://schema.org/EventScheduled",
                ["eventAttendanceMode"] = "https://schema.org/" + (online && hasPlace ? "MixedEventAttendanceMode" : online ? "OnlineEventAttendanceMode" : "OfflineEventAttendanceMode"),
                ["location"] = locations.Count == 1 ? locations[0] : locations,
                ["description"] = description,
                ["url"] = canonicalUrl
            };
            if (!string.IsNullOrWhiteSpace(imageUrl)) ev["image"] = new[] { imageUrl };
            if (!string.IsNullOrWhiteSpace(o.HostOrganizationName))
            {
                var organizer = new Dictionary<string, object?> { ["@type"] = "Organization", ["name"] = o.HostOrganizationName };
                if (!string.IsNullOrWhiteSpace(o.HostOrganizationUrl)) organizer["url"] = o.HostOrganizationUrl;
                ev["organizer"] = organizer;
            }
            return JsonSerializer.Serialize(ev);
        }

        /// <summary>الرئيسية: Organization + WebSite — اسم الموقع وشعاره وحساباته كما يعرضها Google.</summary>
        public static string SiteJson(string baseUrl, string lang) =>
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["@context"] = "https://schema.org",
                ["@graph"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["@type"] = "Organization",
                        ["@id"] = baseUrl + "/#organization",
                        ["name"] = "فرص خضراء",
                        ["alternateName"] = "Foras Khadra",
                        ["url"] = baseUrl + "/",
                        ["logo"] = baseUrl + "/images/logo.png",
                        ["sameAs"] = new[]
                        {
                            "https://www.linkedin.com/company/foraskhadra/",
                            "https://www.facebook.com/profile.php?id=61559156656756",
                            "https://www.instagram.com/foras_khadra/"
                        }
                    },
                    new Dictionary<string, object?>
                    {
                        ["@type"] = "WebSite",
                        ["@id"] = baseUrl + "/#website",
                        ["name"] = lang == "ar" ? "فرص خضراء" : "Foras Khadra",
                        ["alternateName"] = lang == "ar" ? "Foras Khadra" : "فرص خضراء",
                        ["url"] = baseUrl + CultureRouting.WithCulture("/", lang),
                        ["inLanguage"] = lang,
                        ["publisher"] = new Dictionary<string, object?> { ["@id"] = baseUrl + "/#organization" }
                    }
                }
            });
    }
}
