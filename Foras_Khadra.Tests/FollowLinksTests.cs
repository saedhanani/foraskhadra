using Foras_Khadra.Controllers.Api;
using Foras_Khadra.Helpers;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Foras_Khadra.Tests
{
    /// <summary>أزرار «تابعنا» (تيليجرام وواتساب): مصدر الروابط وعدّ النقرات.</summary>
    public class FollowLinksTests
    {
        private static FollowLinks From(params (string Key, string? Value)[] settings) =>
            FollowLinks.From(new ConfigurationBuilder()
                .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)))
                .Build());

        [Fact]
        public void AllThreeChannelsHaveOurLinksByDefault()
        {
            var links = From();
            Assert.Equal("https://t.me/foraskhadra", links.Telegram);
            Assert.Equal("https://www.instagram.com/foras_khadra/", links.Instagram);
            Assert.Equal("https://whatsapp.com/channel/0029VbF8yW4CxoB0Bmh0M22o", links.WhatsApp);
            Assert.True(links.Any);
        }

        [Fact]
        public void InstagramCanBeChangedButOnlyToAnInstagramLink()
        {
            Assert.Equal("https://www.instagram.com/other/", From(("Follow:InstagramUrl", "https://www.instagram.com/other/")).Instagram);
            Assert.Equal("https://www.instagram.com/foras_khadra/", From(("Follow:InstagramUrl", "https://evil.example/")).Instagram);
        }

        [Fact]
        public void TelegramComesFromTheBotChannelNameWhenSet()
        {
            Assert.Equal("https://t.me/other_channel", From(("Telegram:ChannelId", "@other_channel")).Telegram);
            // معرّف رقمي لقناة خاصة: لا رابط عام له، فيُستعمل الافتراضي
            Assert.Equal("https://t.me/foraskhadra", From(("Telegram:ChannelId", "-1001234567890")).Telegram);
            Assert.Equal("https://t.me/x", From(("Follow:TelegramUrl", "https://t.me/x"), ("Telegram:ChannelId", "@y")).Telegram);
        }

        [Fact]
        public void WhatsAppComesFromFollowOrTheDigestChannelUrl()
        {
            Assert.Equal("https://whatsapp.com/channel/0029Va",
                From(("WhatsApp:ChannelUrl", " https://whatsapp.com/channel/0029Va ")).WhatsApp);
            Assert.Equal("https://www.whatsapp.com/channel/AAA",
                From(("Follow:WhatsAppUrl", "https://www.whatsapp.com/channel/AAA"), ("WhatsApp:ChannelUrl", "https://whatsapp.com/channel/BBB")).WhatsApp);
        }

        [Theory]
        [InlineData("http://whatsapp.com/channel/abc")]        // ليس https
        [InlineData("https://evil.example/whatsapp.com/channel/abc")]
        [InlineData("https://whatsapp.com/channel/")]          // بلا رمز القناة
        [InlineData("javascript:alert(1)")]
        [InlineData("120363431715283408@newsletter")]           // معرّف Whapi وليس رابطًا
        public void BadWhatsAppLinksAreIgnored(string url)
        {
            // الرابط الخاطئ يُهمل ويبقى رابط قناتنا
            Assert.Equal(FollowLinks.DefaultWhatsApp, From(("Follow:WhatsAppUrl", url)).WhatsApp);
        }

        [Theory]
        [InlineData("whatsapp.opportunity", true)]
        [InlineData("telegram.footer", true)]
        [InlineData("telegram.list", true)]
        [InlineData("whatsapp.welcome", true)]
        [InlineData("instagram.footer", true)]
        [InlineData("instagram.opportunity", true)]
        [InlineData("whatsapp.sidebar", false)]
        [InlineData("facebook.footer", false)]
        public void FollowClicksAreCountedOnlyForKnownChannelsAndPlaces(string label, bool expected)
        {
            Assert.Equal(expected, SiteSignalController.IsAllowed("follow.click", label));
        }
    }
}
