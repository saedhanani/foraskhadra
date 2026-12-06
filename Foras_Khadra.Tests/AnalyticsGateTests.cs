using Foras_Khadra.Helpers;
using Xunit;

namespace Foras_Khadra.Tests
{
    /// <summary>بوابة العدّاد (2026-12): الاسم، لغة المتصفح، والسرعة لكل IP — وتسجيل الاستبعاد مرة في اليوم.</summary>
    public class AnalyticsGateTests
    {
        private const string Chrome = "Mozilla/5.0 (Linux; Android 13) Chrome/120 Mobile Safari/537.36";
        private const string Lang = "ar,en;q=0.9";
        private static readonly DateTime Noon = new(2026, 12, 7, 12, 0, 0);

        [Fact]
        public void RealBrowser_IsCounted()
        {
            var gate = new AnalyticsGate();
            Assert.Equal((null, false), gate.Check("1.2.3.4", Chrome, Lang, Noon));
        }

        [Fact]
        public void DeclaredBot_IsSkipped_AndLoggedOncePerUserAgentPerDay()
        {
            var gate = new AnalyticsGate();
            var googlebot = "Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)";

            Assert.Equal((AnalyticsGate.ReasonUserAgent, true), gate.Check("66.249.0.1", googlebot, null, Noon));
            Assert.Equal((AnalyticsGate.ReasonUserAgent, false), gate.Check("66.249.0.2", googlebot, null, Noon.AddMinutes(1)));
            Assert.Equal((AnalyticsGate.ReasonUserAgent, true), gate.Check("66.249.0.2", googlebot, null, Noon.AddDays(1)));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        public void NoAcceptLanguage_IsSkipped(string? acceptLanguage)
        {
            var gate = new AnalyticsGate();
            Assert.Equal(AnalyticsGate.ReasonNoLanguage, gate.Check("1.2.3.4", Chrome, acceptLanguage, Noon).Reason);
        }

        [Fact]
        public void FastAddress_StopsCountingForTheRestOfTheDay_OtherAddressesUnaffected()
        {
            var gate = new AnalyticsGate();
            for (var i = 0; i < AnalyticsGate.PerMinuteLimit; i++)
                Assert.Null(gate.Check("9.9.9.9", Chrome, Lang, Noon.AddSeconds(i)).Reason);

            Assert.Equal((AnalyticsGate.ReasonRate, true), gate.Check("9.9.9.9", Chrome, Lang, Noon.AddSeconds(40)));
            // حتى بسرعة عادية بعدها: لا يُعدّ بقية اليوم، ولا يُكرَّر في السجل
            Assert.Equal((AnalyticsGate.ReasonRate, false), gate.Check("9.9.9.9", Chrome, Lang, Noon.AddHours(3)));
            Assert.Null(gate.Check("8.8.8.8", Chrome, Lang, Noon.AddSeconds(41)).Reason);
            // يوم جديد: صفحة جديدة
            Assert.Null(gate.Check("9.9.9.9", Chrome, Lang, Noon.AddDays(1)).Reason);
        }

        [Fact]
        public void HumanPace_AcrossManyMinutes_IsAlwaysCounted()
        {
            var gate = new AnalyticsGate();
            // 20 صفحة في الدقيقة لساعة كاملة (شبكة هاتف مشتركة)
            for (var m = 0; m < 60; m++)
                for (var i = 0; i < 20; i++)
                    Assert.Null(gate.Check("5.5.5.5", Chrome, Lang, Noon.AddMinutes(m).AddSeconds(i)).Reason);
        }

        [Fact]
        public void Logs_AreCappedPerDay()
        {
            var gate = new AnalyticsGate();
            var logged = 0;
            for (var i = 0; i < AnalyticsGate.MaxLogsPerDay + 50; i++)
                if (gate.Check("10.0.0." + i, Chrome, null, Noon).Log) logged++;
            Assert.Equal(AnalyticsGate.MaxLogsPerDay, logged);
        }
    }
}
