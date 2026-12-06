namespace Foras_Khadra.Helpers
{
    /// <summary>
    /// بوابة العدّاد (2026-12): بعد قواعد المسار، تقرر هل يُعدّ طلب صفحة أم هو آلي.
    /// موجات نوفمبر 2026 (حتى 141 ألف مشاهدة يوميًا مقابل 4–5 آلاف حقيقية) جاءت من برامج لا تعلن عن نفسها في User-Agent،
    /// فيُضاف إلى فحص الاسم: لغة المتصفح (كل متصفح حقيقي يرسل Accept-Language)، وسرعة غير بشرية لعنوان IP واحد
    /// (أكثر من <see cref="PerMinuteLimit"/> صفحة في دقيقة → لا يُعدّ بقية اليوم).
    /// كل استبعاد يُسجَّل في السجل مرة واحدة لكل برنامج/عنوان في اليوم (بحد أقصى) لنعرف الزائر الآلي باسمه إن عاد.
    /// </summary>
    public sealed class AnalyticsGate
    {
        /// <summary>صفحات HTML في الدقيقة لعنوان واحد. التصفح البشري أقل بكثير؛ والحد واسع لأن شبكات الهاتف تشترك في IP (CGNAT).</summary>
        public const int PerMinuteLimit = 30;
        public const int MaxLogsPerDay = 200;
        private const int MaxTrackedAddresses = 100_000;

        public const string ReasonUserAgent = "user-agent";
        public const string ReasonNoLanguage = "no-accept-language";
        public const string ReasonRate = "rate";

        private readonly object _lock = new();
        private DateOnly _day;
        private readonly Dictionary<string, (long Minute, int Count)> _windows = new();
        private readonly HashSet<string> _flagged = new();
        private readonly HashSet<string> _logged = new();
        private int _logs;

        /// <returns>Reason = null إن كان الطلب يُعدّ؛ وLog = true لأول مرة يُرى فيها هذا الاستبعاد اليوم (ضمن الحد).</returns>
        public (string? Reason, bool Log) Check(string? ip, string? userAgent, string? acceptLanguage, DateTime now)
        {
            if (AnalyticsRules.IsBot(userAgent)) return Skip(ReasonUserAgent, "ua|" + userAgent, now);
            if (string.IsNullOrWhiteSpace(acceptLanguage)) return Skip(ReasonNoLanguage, "lang|" + ip, now);
            if (string.IsNullOrEmpty(ip)) return (null, false);

            lock (_lock)
            {
                NewDay(now);
                if (_flagged.Contains(ip)) return (ReasonRate, false);
                if (_windows.Count >= MaxTrackedAddresses) _windows.Clear();

                var minute = now.Ticks / TimeSpan.TicksPerMinute;
                var count = _windows.TryGetValue(ip, out var w) && w.Minute == minute ? w.Count + 1 : 1;
                _windows[ip] = (minute, count);
                if (count <= PerMinuteLimit) return (null, false);

                _flagged.Add(ip);
                _windows.Remove(ip);
                return (ReasonRate, ShouldLog("rate|" + ip));
            }
        }

        private (string?, bool) Skip(string reason, string logKey, DateTime now)
        {
            lock (_lock)
            {
                NewDay(now);
                return (reason, ShouldLog(logKey));
            }
        }

        private void NewDay(DateTime now)
        {
            var day = DateOnly.FromDateTime(now);
            if (day == _day) return;
            _day = day;
            _windows.Clear();
            _flagged.Clear();
            _logged.Clear();
            _logs = 0;
        }

        private bool ShouldLog(string key)
        {
            if (_logs >= MaxLogsPerDay || !_logged.Add(key.Length > 300 ? key[..300] : key)) return false;
            _logs++;
            return true;
        }
    }
}
