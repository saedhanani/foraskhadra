using System.Globalization;

namespace Foras_Khadra.Helpers
{
    /// <summary>
    /// قائمة الدول في إنشاء حساب الفرد وإعدادات حسابه.
    /// كانت القائمة تُبنى من RegionInfo.NativeName، فظهرت 456 دولة بأسماء بلغاتها (Deutschland، ایران…) ومكررة،
    /// وفلسطين باسم «السلطة الفلسطينية». الآن: جدول ثابت لـ241 دولة بالعربية والإنجليزية والفرنسية
    /// (أسماء CLDR من ICU في ويندوز، 2026-12، مع تصحيحات)، الدول العربية الـ22 أولًا بأسماء جدول Countries نفسها.
    /// النموذج يرسل رمز ISO، ويُخزَّن في ApplicationUser.Country/Nationality الاسم العربي، فيبقى المخزَّن موحَّدًا
    /// ويطابقه MatchScorer.ResolveCountry. القيم القديمة تُعرَّف بـ FindIso.
    /// </summary>
    public static class CountryNames
    {
        public sealed record Choice(string Iso, string Name, bool IsArab);

        /// <summary>نموذج Views/Shared/_CountryOptions.cshtml: الخيارات والرمز المختار.</summary>
        public sealed record SelectModel(IReadOnlyList<Choice> Choices, string? Selected);

        /// <summary>الدول العربية الـ22 (جدول Countries، المعرّفات 3–24).</summary>
        public static readonly IReadOnlySet<string> ArabIsos = new HashSet<string>(StringComparer.Ordinal)
        {
            "PS", "JO", "SY", "LB", "IQ", "SA", "KW", "QA", "BH", "AE", "OM", "YE",
            "EG", "SD", "LY", "TN", "DZ", "MA", "MR", "DJ", "SO", "KM"
        };

        // ISO، العربية، English، Français. مستبعدة: إسرائيل (سياسة الموقع)، الصحراء الغربية، والأقاليم غير المأهولة.
        private static readonly (string Iso, string Ar, string En, string Fr)[] Rows =
        {
            ("AD", "أندورا", "Andorra", "Andorre"),
            ("AE", "الإمارات العربية المتحدة", "United Arab Emirates", "Émirats arabes unis"),
            ("AF", "أفغانستان", "Afghanistan", "Afghanistan"),
            ("AG", "أنتيغوا وبربودا", "Antigua & Barbuda", "Antigua-et-Barbuda"),
            ("AI", "أنغويلا", "Anguilla", "Anguilla"),
            ("AL", "ألبانيا", "Albania", "Albanie"),
            ("AM", "أرمينيا", "Armenia", "Arménie"),
            ("AO", "أنغولا", "Angola", "Angola"),
            ("AR", "الأرجنتين", "Argentina", "Argentine"),
            ("AS", "ساموا الأمريكية", "American Samoa", "Samoa américaines"),
            ("AT", "النمسا", "Austria", "Autriche"),
            ("AU", "أستراليا", "Australia", "Australie"),
            ("AW", "أروبا", "Aruba", "Aruba"),
            ("AX", "جزر آلاند", "Åland Islands", "Îles Åland"),
            ("AZ", "أذربيجان", "Azerbaijan", "Azerbaïdjan"),
            ("BA", "البوسنة والهرسك", "Bosnia & Herzegovina", "Bosnie-Herzégovine"),
            ("BB", "بربادوس", "Barbados", "Barbade"),
            ("BD", "بنغلاديش", "Bangladesh", "Bangladesh"),
            ("BE", "بلجيكا", "Belgium", "Belgique"),
            ("BF", "بوركينا فاسو", "Burkina Faso", "Burkina Faso"),
            ("BG", "بلغاريا", "Bulgaria", "Bulgarie"),
            ("BH", "البحرين", "Bahrain", "Bahreïn"),
            ("BI", "بوروندي", "Burundi", "Burundi"),
            ("BJ", "بنين", "Benin", "Bénin"),
            ("BL", "سان بارتليمي", "St. Barthélemy", "Saint-Barthélemy"),
            ("BM", "برمودا", "Bermuda", "Bermudes"),
            ("BN", "بروناي", "Brunei", "Brunei"),
            ("BO", "بوليفيا", "Bolivia", "Bolivie"),
            ("BQ", "هولندا الكاريبية", "Bonaire, Sint Eustatius and Saba", "Pays-Bas caribéens"),
            ("BR", "البرازيل", "Brazil", "Brésil"),
            ("BS", "جزر البهاما", "Bahamas", "Bahamas"),
            ("BT", "بوتان", "Bhutan", "Bhoutan"),
            ("BW", "بوتسوانا", "Botswana", "Botswana"),
            ("BY", "بيلاروس", "Belarus", "Biélorussie"),
            ("BZ", "بليز", "Belize", "Belize"),
            ("CA", "كندا", "Canada", "Canada"),
            ("CC", "جزر كوكوس (كيلينغ)", "Cocos (Keeling) Islands", "Îles Cocos"),
            ("CD", "الكونغو الديمقراطية", "DR Congo", "RD Congo"),
            ("CF", "جمهورية أفريقيا الوسطى", "Central African Republic", "République centrafricaine"),
            ("CG", "الكونغو", "Republic of the Congo", "République du Congo"),
            ("CH", "سويسرا", "Switzerland", "Suisse"),
            ("CI", "ساحل العاج", "Côte d’Ivoire", "Côte d’Ivoire"),
            ("CK", "جزر كوك", "Cook Islands", "Îles Cook"),
            ("CL", "تشيلي", "Chile", "Chili"),
            ("CM", "الكاميرون", "Cameroon", "Cameroun"),
            ("CN", "الصين", "China", "Chine"),
            ("CO", "كولومبيا", "Colombia", "Colombie"),
            ("CR", "كوستاريكا", "Costa Rica", "Costa Rica"),
            ("CU", "كوبا", "Cuba", "Cuba"),
            ("CV", "الرأس الأخضر", "Cabo Verde", "Cap-Vert"),
            ("CW", "كوراساو", "Curaçao", "Curaçao"),
            ("CX", "جزيرة كريسماس", "Christmas Island", "Île Christmas"),
            ("CY", "قبرص", "Cyprus", "Chypre"),
            ("CZ", "التشيك", "Czechia", "Tchéquie"),
            ("DE", "ألمانيا", "Germany", "Allemagne"),
            ("DJ", "جيبوتي", "Djibouti", "Djibouti"),
            ("DK", "الدنمارك", "Denmark", "Danemark"),
            ("DM", "دومينيكا", "Dominica", "Dominique"),
            ("DO", "جمهورية الدومينيكان", "Dominican Republic", "République dominicaine"),
            ("DZ", "الجزائر", "Algeria", "Algérie"),
            ("EC", "الإكوادور", "Ecuador", "Équateur"),
            ("EE", "إستونيا", "Estonia", "Estonie"),
            ("EG", "مصر", "Egypt", "Égypte"),
            ("ER", "إريتريا", "Eritrea", "Érythrée"),
            ("ES", "إسبانيا", "Spain", "Espagne"),
            ("ET", "إثيوبيا", "Ethiopia", "Éthiopie"),
            ("FI", "فنلندا", "Finland", "Finlande"),
            ("FJ", "فيجي", "Fiji", "Fidji"),
            ("FK", "جزر فوكلاند", "Falkland Islands", "Îles Malouines"),
            ("FM", "ميكرونيزيا", "Micronesia", "Micronésie"),
            ("FO", "جزر فارو", "Faroe Islands", "Îles Féroé"),
            ("FR", "فرنسا", "France", "France"),
            ("GA", "الغابون", "Gabon", "Gabon"),
            ("GB", "المملكة المتحدة", "United Kingdom", "Royaume-Uni"),
            ("GD", "غرينادا", "Grenada", "Grenade"),
            ("GE", "جورجيا", "Georgia", "Géorgie"),
            ("GF", "غويانا الفرنسية", "French Guiana", "Guyane française"),
            ("GG", "غيرنزي", "Guernsey", "Guernesey"),
            ("GH", "غانا", "Ghana", "Ghana"),
            ("GI", "جبل طارق", "Gibraltar", "Gibraltar"),
            ("GL", "غرينلاند", "Greenland", "Groenland"),
            ("GM", "غامبيا", "Gambia", "Gambie"),
            ("GN", "غينيا", "Guinea", "Guinée"),
            ("GP", "غوادلوب", "Guadeloupe", "Guadeloupe"),
            ("GQ", "غينيا الاستوائية", "Equatorial Guinea", "Guinée équatoriale"),
            ("GR", "اليونان", "Greece", "Grèce"),
            ("GT", "غواتيمالا", "Guatemala", "Guatemala"),
            ("GU", "غوام", "Guam", "Guam"),
            ("GW", "غينيا بيساو", "Guinea-Bissau", "Guinée-Bissau"),
            ("GY", "غيانا", "Guyana", "Guyana"),
            ("HK", "هونغ كونغ", "Hong Kong", "Hong Kong"),
            ("HN", "هندوراس", "Honduras", "Honduras"),
            ("HR", "كرواتيا", "Croatia", "Croatie"),
            ("HT", "هايتي", "Haiti", "Haïti"),
            ("HU", "المجر", "Hungary", "Hongrie"),
            ("ID", "إندونيسيا", "Indonesia", "Indonésie"),
            ("IE", "أيرلندا", "Ireland", "Irlande"),
            ("IM", "جزيرة مان", "Isle of Man", "Île de Man"),
            ("IN", "الهند", "India", "Inde"),
            ("IQ", "العراق", "Iraq", "Irak"),
            ("IR", "إيران", "Iran", "Iran"),
            ("IS", "آيسلندا", "Iceland", "Islande"),
            ("IT", "إيطاليا", "Italy", "Italie"),
            ("JE", "جيرسي", "Jersey", "Jersey"),
            ("JM", "جامايكا", "Jamaica", "Jamaïque"),
            ("JO", "الأردن", "Jordan", "Jordanie"),
            ("JP", "اليابان", "Japan", "Japon"),
            ("KE", "كينيا", "Kenya", "Kenya"),
            ("KG", "قيرغيزستان", "Kyrgyzstan", "Kirghizstan"),
            ("KH", "كمبوديا", "Cambodia", "Cambodge"),
            ("KI", "كيريباتي", "Kiribati", "Kiribati"),
            ("KM", "جزر القمر", "Comoros", "Comores"),
            ("KN", "سانت كيتس ونيفيس", "St. Kitts & Nevis", "Saint-Christophe-et-Niévès"),
            ("KP", "كوريا الشمالية", "North Korea", "Corée du Nord"),
            ("KR", "كوريا الجنوبية", "South Korea", "Corée du Sud"),
            ("KW", "الكويت", "Kuwait", "Koweït"),
            ("KY", "جزر كايمان", "Cayman Islands", "Îles Caïmans"),
            ("KZ", "كازاخستان", "Kazakhstan", "Kazakhstan"),
            ("LA", "لاوس", "Laos", "Laos"),
            ("LB", "لبنان", "Lebanon", "Liban"),
            ("LC", "سانت لوسيا", "St. Lucia", "Sainte-Lucie"),
            ("LI", "ليختنشتاين", "Liechtenstein", "Liechtenstein"),
            ("LK", "سريلانكا", "Sri Lanka", "Sri Lanka"),
            ("LR", "ليبيريا", "Liberia", "Liberia"),
            ("LS", "ليسوتو", "Lesotho", "Lesotho"),
            ("LT", "ليتوانيا", "Lithuania", "Lituanie"),
            ("LU", "لوكسمبورغ", "Luxembourg", "Luxembourg"),
            ("LV", "لاتفيا", "Latvia", "Lettonie"),
            ("LY", "ليبيا", "Libya", "Libye"),
            ("MA", "المغرب", "Morocco", "Maroc"),
            ("MC", "موناكو", "Monaco", "Monaco"),
            ("MD", "مولدوفا", "Moldova", "Moldavie"),
            ("ME", "الجبل الأسود", "Montenegro", "Monténégro"),
            ("MF", "سان مارتن", "St. Martin", "Saint-Martin"),
            ("MG", "مدغشقر", "Madagascar", "Madagascar"),
            ("MH", "جزر مارشال", "Marshall Islands", "Îles Marshall"),
            ("MK", "مقدونيا الشمالية", "North Macedonia", "Macédoine du Nord"),
            ("ML", "مالي", "Mali", "Mali"),
            ("MM", "ميانمار", "Myanmar", "Myanmar"),
            ("MN", "منغوليا", "Mongolia", "Mongolie"),
            ("MO", "ماكاو", "Macao", "Macao"),
            ("MP", "جزر ماريانا الشمالية", "Northern Mariana Islands", "Îles Mariannes du Nord"),
            ("MQ", "جزر المارتينيك", "Martinique", "Martinique"),
            ("MR", "موريتانيا", "Mauritania", "Mauritanie"),
            ("MS", "مونتسرات", "Montserrat", "Montserrat"),
            ("MT", "مالطا", "Malta", "Malte"),
            ("MU", "موريشيوس", "Mauritius", "Maurice"),
            ("MV", "جزر المالديف", "Maldives", "Maldives"),
            ("MW", "ملاوي", "Malawi", "Malawi"),
            ("MX", "المكسيك", "Mexico", "Mexique"),
            ("MY", "ماليزيا", "Malaysia", "Malaisie"),
            ("MZ", "موزمبيق", "Mozambique", "Mozambique"),
            ("NA", "ناميبيا", "Namibia", "Namibie"),
            ("NC", "كاليدونيا الجديدة", "New Caledonia", "Nouvelle-Calédonie"),
            ("NE", "النيجر", "Niger", "Niger"),
            ("NF", "جزيرة نورفولك", "Norfolk Island", "Île Norfolk"),
            ("NG", "نيجيريا", "Nigeria", "Nigeria"),
            ("NI", "نيكاراغوا", "Nicaragua", "Nicaragua"),
            ("NL", "هولندا", "Netherlands", "Pays-Bas"),
            ("NO", "النرويج", "Norway", "Norvège"),
            ("NP", "نيبال", "Nepal", "Népal"),
            ("NR", "ناورو", "Nauru", "Nauru"),
            ("NU", "نيوي", "Niue", "Niue"),
            ("NZ", "نيوزيلندا", "New Zealand", "Nouvelle-Zélande"),
            ("OM", "عُمان", "Oman", "Oman"),
            ("PA", "بنما", "Panama", "Panama"),
            ("PE", "بيرو", "Peru", "Pérou"),
            ("PF", "بولينيزيا الفرنسية", "French Polynesia", "Polynésie française"),
            ("PG", "بابوا غينيا الجديدة", "Papua New Guinea", "Papouasie-Nouvelle-Guinée"),
            ("PH", "الفلبين", "Philippines", "Philippines"),
            ("PK", "باكستان", "Pakistan", "Pakistan"),
            ("PL", "بولندا", "Poland", "Pologne"),
            ("PM", "سان بيير ومكويلون", "St. Pierre & Miquelon", "Saint-Pierre-et-Miquelon"),
            ("PN", "جزر بيتكيرن", "Pitcairn Islands", "Îles Pitcairn"),
            ("PR", "بورتوريكو", "Puerto Rico", "Porto Rico"),
            ("PS", "فلسطين", "Palestine", "Palestine"),
            ("PT", "البرتغال", "Portugal", "Portugal"),
            ("PW", "بالاو", "Palau", "Palaos"),
            ("PY", "باراغواي", "Paraguay", "Paraguay"),
            ("QA", "قطر", "Qatar", "Qatar"),
            ("RE", "روينيون", "Réunion", "La Réunion"),
            ("RO", "رومانيا", "Romania", "Roumanie"),
            ("RS", "صربيا", "Serbia", "Serbie"),
            ("RU", "روسيا", "Russia", "Russie"),
            ("RW", "رواندا", "Rwanda", "Rwanda"),
            ("SA", "السعودية", "Saudi Arabia", "Arabie saoudite"),
            ("SB", "جزر سليمان", "Solomon Islands", "Îles Salomon"),
            ("SC", "سيشل", "Seychelles", "Seychelles"),
            ("SD", "السودان", "Sudan", "Soudan"),
            ("SE", "السويد", "Sweden", "Suède"),
            ("SG", "سنغافورة", "Singapore", "Singapour"),
            ("SH", "سانت هيلينا", "St Helena, Ascension, Tristan da Cunha", "Sainte-Hélène"),
            ("SI", "سلوفينيا", "Slovenia", "Slovénie"),
            ("SJ", "سفالبارد وجان ماين", "Svalbard & Jan Mayen", "Svalbard et Jan Mayen"),
            ("SK", "سلوفاكيا", "Slovakia", "Slovaquie"),
            ("SL", "سيراليون", "Sierra Leone", "Sierra Leone"),
            ("SM", "سان مارينو", "San Marino", "Saint-Marin"),
            ("SN", "السنغال", "Senegal", "Sénégal"),
            ("SO", "الصومال", "Somalia", "Somalie"),
            ("SR", "سورينام", "Suriname", "Suriname"),
            ("SS", "جنوب السودان", "South Sudan", "Soudan du Sud"),
            ("ST", "ساو تومي وبرينسيبي", "São Tomé & Príncipe", "Sao Tomé-et-Principe"),
            ("SV", "السلفادور", "El Salvador", "Salvador"),
            ("SX", "سانت مارتن", "Sint Maarten", "Saint-Martin (partie néerlandaise)"),
            ("SY", "سوريا", "Syria", "Syrie"),
            ("SZ", "إسواتيني", "Eswatini", "Eswatini"),
            ("TC", "جزر توركس وكايكوس", "Turks & Caicos Islands", "Îles Turques-et-Caïques"),
            ("TD", "تشاد", "Chad", "Tchad"),
            ("TG", "توغو", "Togo", "Togo"),
            ("TH", "تايلاند", "Thailand", "Thaïlande"),
            ("TJ", "طاجيكستان", "Tajikistan", "Tadjikistan"),
            ("TK", "توكيلو", "Tokelau", "Tokelau"),
            ("TL", "تيمور - ليشتي", "Timor-Leste", "Timor oriental"),
            ("TM", "تركمانستان", "Turkmenistan", "Turkménistan"),
            ("TN", "تونس", "Tunisia", "Tunisie"),
            ("TO", "تونغا", "Tonga", "Tonga"),
            ("TR", "تركيا", "Türkiye", "Turquie"),
            ("TT", "ترينيداد وتوباغو", "Trinidad & Tobago", "Trinité-et-Tobago"),
            ("TV", "توفالو", "Tuvalu", "Tuvalu"),
            ("TW", "تايوان", "Taiwan", "Taïwan"),
            ("TZ", "تنزانيا", "Tanzania", "Tanzanie"),
            ("UA", "أوكرانيا", "Ukraine", "Ukraine"),
            ("UG", "أوغندا", "Uganda", "Ouganda"),
            ("US", "الولايات المتحدة", "United States", "États-Unis"),
            ("UY", "أورغواي", "Uruguay", "Uruguay"),
            ("UZ", "أوزبكستان", "Uzbekistan", "Ouzbékistan"),
            ("VA", "الفاتيكان", "Vatican City", "État de la Cité du Vatican"),
            ("VC", "سانت فنسنت وجزر غرينادين", "St. Vincent & Grenadines", "Saint-Vincent-et-les Grenadines"),
            ("VE", "فنزويلا", "Venezuela", "Venezuela"),
            ("VG", "جزر فيرجن البريطانية", "British Virgin Islands", "Îles Vierges britanniques"),
            ("VI", "جزر فيرجن التابعة للولايات المتحدة", "U.S. Virgin Islands", "Îles Vierges des États-Unis"),
            ("VN", "فيتنام", "Vietnam", "Viêt Nam"),
            ("VU", "فانواتو", "Vanuatu", "Vanuatu"),
            ("WF", "جزر والس وفوتونا", "Wallis & Futuna", "Wallis-et-Futuna"),
            ("WS", "ساموا", "Samoa", "Samoa"),
            ("XK", "كوسوفو", "Kosovo", "Kosovo"),
            ("YE", "اليمن", "Yemen", "Yémen"),
            ("YT", "مايوت", "Mayotte", "Mayotte"),
            ("ZA", "جنوب أفريقيا", "South Africa", "Afrique du Sud"),
            ("ZM", "زامبيا", "Zambia", "Zambie"),
            ("ZW", "زيمبابوي", "Zimbabwe", "Zimbabwe"),
        };

        private static readonly Dictionary<string, (string Ar, string En, string Fr)> ByIso =
            Rows.ToDictionary(r => r.Iso, r => (r.Ar, r.En, r.Fr), StringComparer.Ordinal);

        private static readonly Dictionary<string, IReadOnlyList<Choice>> ChoicesCache = new();
        private static readonly object CacheLock = new();
        private static readonly Lazy<Dictionary<string, string>> IsoByName = new(BuildNameIndex);

        private static string Lang(string? lang) => lang is "en" or "fr" ? lang : "ar";

        /// <summary>اسم الدولة بلغة الواجهة؛ null لرمز غير معروف.</summary>
        public static string? Name(string? iso, string? lang)
        {
            if (iso == null || !ByIso.TryGetValue(iso.Trim().ToUpperInvariant(), out var n)) return null;
            return Lang(lang) switch { "en" => n.En, "fr" => n.Fr, _ => n.Ar };
        }

        /// <summary>ما يُخزَّن للمستخدم: الاسم العربي للرمز، أو null إن لم يكن الرمز من القائمة.</summary>
        public static string? StoredName(string? iso) => Name(iso, "ar");

        /// <summary>خيارات القائمة: الدول العربية أولًا ثم البقية، كل مجموعة مرتّبة أبجديًا بلغة الواجهة.</summary>
        public static IReadOnlyList<Choice> Choices(string? lang)
        {
            var l = Lang(lang);
            lock (CacheLock)
            {
                if (ChoicesCache.TryGetValue(l, out var cached)) return cached;
                var comparer = StringComparer.Create(CultureInfo.GetCultureInfo(l), ignoreCase: true);
                var all = Rows.Select(r => new Choice(r.Iso, Name(r.Iso, l)!, ArabIsos.Contains(r.Iso))).ToList();
                var list = all.Where(c => c.IsArab).OrderBy(c => c.Name, comparer)
                    .Concat(all.Where(c => !c.IsArab).OrderBy(c => c.Name, comparer))
                    .ToList();
                ChoicesCache[l] = list;
                return list;
            }
        }

        /// <summary>
        /// رمز ISO لقيمة مخزَّنة: رمز مباشرة، أو اسم بأي لغة من الجدول، أو اسم قديم من القائمة السابقة
        /// (RegionInfo.NativeName / EnglishName، مثل «السلطة الفلسطينية» و«Deutschland» و«پاکستان»). null إن لم تُعرف.
        /// </summary>
        public static string? FindIso(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var v = value.Trim();
            if (v.Length == 2 && ByIso.ContainsKey(v.ToUpperInvariant())) return v.ToUpperInvariant();
            return IsoByName.Value.TryGetValue(SearchIndexer.Normalize(v), out var iso) ? iso : null;
        }

        /// <summary>للعرض: اسم الدولة بلغة الواجهة إن عُرفت، وإلا القيمة كما خُزّنت.</summary>
        public static string Display(string? value, string? lang) =>
            Name(FindIso(value), lang) ?? value ?? string.Empty;

        private static readonly (string Name, string Iso)[] LegacyNames =
        {
            ("السلطة الفلسطينية", "PS"), ("الأراضي الفلسطينية", "PS"),
            ("Palestinian Authority", "PS"), ("Palestinian Territories", "PS"), ("Territoires palestiniens", "PS"),
            ("المملكة العربية السعودية", "SA"), ("Deutschland", "DE"), ("Algérie", "DZ"),
        };

        private static Dictionary<string, string> BuildNameIndex()
        {
            var index = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var r in Rows)
                foreach (var name in new[] { r.Ar, r.En, r.Fr })
                    index.TryAdd(SearchIndexer.Normalize(name), r.Iso);

            // أسماء من القائمة القديمة تختلف بين بيانات اللغة في Windows (الخادم) وLinux (فحص GitHub):
            // نثبّتها هنا كي لا يتوقف التعرف عليها على نظام التشغيل.
            foreach (var (name, iso) in LegacyNames)
                index.TryAdd(SearchIndexer.Normalize(name), iso);

            // أسماء القائمة القديمة كما بناها الخادم نفسه (كل ثقافة لها اسم البلد بلغتها)
            foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
            {
                try
                {
                    var region = new RegionInfo(culture.Name);
                    if (!ByIso.ContainsKey(region.TwoLetterISORegionName)) continue;
                    index.TryAdd(SearchIndexer.Normalize(region.NativeName), region.TwoLetterISORegionName);
                    index.TryAdd(SearchIndexer.Normalize(region.EnglishName), region.TwoLetterISORegionName);
                }
                catch (ArgumentException) { }
            }
            index.Remove(string.Empty);
            return index;
        }
    }
}
