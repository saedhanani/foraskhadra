using Foras_Khadra.Helpers;
using Foras_Khadra.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Foras_Khadra.Controllers.Api
{
    /// <summary>
    /// عدّاد أحداث المتصفح (خطة النمو 0.6 و0.10): نقرات أزرار المشاركة وخطوات البوصلة تحدث في المتصفح بلا طلب صفحة،
    /// فيرسلها site.js بـ sendBeacon. يقبل أسماء وقيمًا محددة سلفًا فقط، لا يخزّن شيئًا عن الزائر، ولا يعدّ البرامج الآلية.
    /// </summary>
    [ApiController]
    [Route("api/site")]
    [IgnoreAntiforgeryToken] // عدّاد فقط: لا يغيّر بيانات أحد
    public class SiteSignalController : ControllerBase
    {
        /// <summary>الأحداث المقبولة وقيمها. أي شيء آخر يُهمل بصمت.</summary>
        public static readonly IReadOnlyDictionary<string, string[]> Allowed = new Dictionary<string, string[]>
        {
            ["share.click"] = ShareLinkBuilder.Networks,
            ["follow.click"] = FollowLinks.SignalLabels,
            ["compass.step"] = new[] { "1", "2", "3" }
        };

        public static bool IsAllowed(string? name, string? label) =>
            name != null && label != null && Allowed.TryGetValue(name, out var labels) && labels.Contains(label);

        [HttpPost("signal")]
        [EnableRateLimiting("signal")]
        public IActionResult Signal([FromForm] string? name, [FromForm] string? label, [FromServices] IAnalytics analytics)
        {
            name = name?.Trim().ToLowerInvariant();
            label = label?.Trim().ToLowerInvariant();
            var human = !AnalyticsRules.IsBot(Request.Headers.UserAgent.ToString())
                && !string.IsNullOrWhiteSpace(Request.Headers.AcceptLanguage.ToString());
            if (human && IsAllowed(name, label)) analytics.Event(name!, label);
            return NoContent();
        }
    }
}
