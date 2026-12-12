using System.Collections.Concurrent;
using Foras_Khadra.Data;
using Foras_Khadra.Helpers;
using Foras_Khadra.Models;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;

namespace Foras_Khadra.Services
{
    /// <summary>
    /// تحليلات داخلية بلا كوكيز: مشاهدات الصفحات ومصادر الزيارات والأحداث تُجمَّع في الذاكرة (singleton) وتُكتب كصفوف يومية
    /// كل دقيقة (AnalyticsFlushService). لا عناوين IP ولا معرّفات زوار في الجداول؛ الزاحفات والمديرون لا يُعدّون
    /// (AnalyticsGate: الاسم، لغة المتصفح، السرعة — يمسك عناوين IP بالذاكرة ليوم واحد فقط).
    /// </summary>
    public interface IAnalytics
    {
        /// <param name="visitor">بصمة الزائر (Helpers/VisitorKey) لعدّ الزيارات والزوار الفريدين؛ null = مشاهدة فقط.</param>
        void PageView(string normalizedPath, string culture, string source, int? opportunityId, ulong? visitor = null);
        void Event(string name, string? label = null);
    }

    public sealed record AnalyticsSnapshot(
        Dictionary<(DateOnly Day, string Path, string Culture), int> Views,
        Dictionary<(DateOnly Day, string Source), int> Sources,
        Dictionary<(DateOnly Day, string Event, string? Label), int> Events,
        Dictionary<(DateOnly Day, int OpportunityId), int> OpportunityViews)
    {
        /// <summary>زيارات بدأت في اليوم (خطة النمو 0.1).</summary>
        public Dictionary<DateOnly, int> Visits { get; init; } = new();
        /// <summary>خانات HyperLogLog لزوار اليوم منذ آخر تفريغ — تُدمج مع صف اليوم.</summary>
        public Dictionary<DateOnly, byte[]> Sketches { get; init; } = new();
        public Dictionary<(DateOnly Day, string Source), int> SourceVisits { get; init; } = new();
        /// <summary>صفحات الدخول: أول صفحة في كل زيارة.</summary>
        public Dictionary<(DateOnly Day, string Path, string Culture), int> Entries { get; init; } = new();

        public bool IsEmpty => Views.Count == 0 && Sources.Count == 0 && Events.Count == 0 && OpportunityViews.Count == 0
            && Visits.Count == 0 && Sketches.Count == 0 && SourceVisits.Count == 0 && Entries.Count == 0;
    }

    public sealed class Analytics : IAnalytics
    {
        /// <summary>سقف المفاتيح المختلفة في الذاكرة بين كتابتين — ضد سيل روابط عشوائية.</summary>
        public const int MaxKeysPerBucket = 5000;

        private ConcurrentDictionary<(DateOnly, string, string), int> _views = new();
        private ConcurrentDictionary<(DateOnly, string), int> _sources = new();
        private ConcurrentDictionary<(DateOnly, string, string?), int> _events = new();
        private ConcurrentDictionary<(DateOnly, int), int> _opportunityViews = new();

        // ===== الزيارات والزوار الفريدون (خطة النمو 0.1) =====
        /// <summary>انقطاع 30 دقيقة ينهي الزيارة — التعريف نفسه في Google Analytics وSimilarweb.</summary>
        public static readonly TimeSpan VisitGap = TimeSpan.FromMinutes(30);
        /// <summary>سقف الزوار النشطين في الذاكرة؛ عند الامتلاء لا تُعدّ زيارات جديدة (تحفّظ ضد السيل).</summary>
        public const int MaxLiveVisitors = 100_000;

        private readonly ConcurrentDictionary<ulong, long> _lastSeen = new();
        private ConcurrentDictionary<DateOnly, int> _visits = new();
        private ConcurrentDictionary<(DateOnly, string), int> _sourceVisits = new();
        private ConcurrentDictionary<(DateOnly, string, string), int> _entries = new();
        private Dictionary<DateOnly, byte[]> _sketches = new();
        private readonly object _sketchLock = new();

        public void PageView(string normalizedPath, string culture, string source, int? opportunityId, ulong? visitor = null) =>
            PageView(normalizedPath, culture, source, opportunityId, visitor, DateTime.Now);

        /// <summary>بوقت معطى — للاختبار.</summary>
        public void PageView(string normalizedPath, string culture, string source, int? opportunityId, ulong? visitor, DateTime now)
        {
            var day = DateOnly.FromDateTime(now);
            culture = CultureRouting.Normalize(culture);
            Bump(_views, (day, normalizedPath, culture));
            if (source != "internal") Bump(_sources, (day, source));
            if (opportunityId is > 0) Bump(_opportunityViews, (day, opportunityId.Value));
            if (visitor is not ulong v) return;

            lock (_sketchLock)
            {
                if (!_sketches.TryGetValue(day, out var sketch)) _sketches[day] = sketch = HyperLogLog.Empty();
                HyperLogLog.Add(sketch, v);
            }
            if (!StartsVisit(v, now)) return;
            Bump(_visits, day);
            // زيارة تبدأ بنقرة داخلية (عودة إلى تبويب قديم بعد انقطاع) لا مصدر خارجي لها → مباشر
            Bump(_sourceVisits, (day, source == "internal" ? "direct" : source));
            Bump(_entries, (day, normalizedPath, culture));
        }

        /// <summary>أول مشاهدة للزائر، أو أول مشاهدة بعد انقطاع 30 دقيقة.</summary>
        private bool StartsVisit(ulong visitor, DateTime now)
        {
            var ticks = now.Ticks;
            if (_lastSeen.TryGetValue(visitor, out var last))
            {
                _lastSeen[visitor] = ticks;
                return ticks - last > VisitGap.Ticks;
            }
            if (_lastSeen.Count >= MaxLiveVisitors)
            {
                ForgetIdleVisitors(now);
                if (_lastSeen.Count >= MaxLiveVisitors) return false;
            }
            return _lastSeen.TryAdd(visitor, ticks); // طلبان متزامنان من الزائر نفسه: واحد فقط يبدأ الزيارة
        }

        /// <summary>ينسى من انقطع أكثر من 30 دقيقة (زيارته انتهت؛ عودته زيارة جديدة على أي حال). يُستدعى مع كل تفريغ.</summary>
        public void ForgetIdleVisitors(DateTime now)
        {
            var cutoff = now.Ticks - VisitGap.Ticks;
            foreach (var kv in _lastSeen)
                if (kv.Value < cutoff) _lastSeen.TryRemove(kv);
        }

        public int LiveVisitors => _lastSeen.Count;

        public void Event(string name, string? label = null)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim().ToLowerInvariant();
            if (name.Length > 60) name = name[..60];
            var cleanLabel = string.IsNullOrWhiteSpace(label) ? null : AnalyticsRules.CleanLabel(label);
            Bump(_events, (DateOnly.FromDateTime(DateTime.Now), name, cleanLabel));
        }

        /// <summary>يأخذ ما تجمّع ويبدأ عدّادات فارغة (يستدعيه المُفرِّغ).</summary>
        public AnalyticsSnapshot Drain()
        {
            var views = Interlocked.Exchange(ref _views, new ConcurrentDictionary<(DateOnly, string, string), int>());
            var sources = Interlocked.Exchange(ref _sources, new ConcurrentDictionary<(DateOnly, string), int>());
            var events = Interlocked.Exchange(ref _events, new ConcurrentDictionary<(DateOnly, string, string?), int>());
            var opp = Interlocked.Exchange(ref _opportunityViews, new ConcurrentDictionary<(DateOnly, int), int>());
            var visits = Interlocked.Exchange(ref _visits, new ConcurrentDictionary<DateOnly, int>());
            var sourceVisits = Interlocked.Exchange(ref _sourceVisits, new ConcurrentDictionary<(DateOnly, string), int>());
            var entries = Interlocked.Exchange(ref _entries, new ConcurrentDictionary<(DateOnly, string, string), int>());
            Dictionary<DateOnly, byte[]> sketches;
            lock (_sketchLock)
            {
                sketches = _sketches;
                _sketches = new Dictionary<DateOnly, byte[]>();
            }
            ForgetIdleVisitors(DateTime.Now);
            return new AnalyticsSnapshot(
                views.ToDictionary(kv => (kv.Key.Item1, kv.Key.Item2, kv.Key.Item3), kv => kv.Value),
                sources.ToDictionary(kv => (kv.Key.Item1, kv.Key.Item2), kv => kv.Value),
                events.ToDictionary(kv => (kv.Key.Item1, kv.Key.Item2, kv.Key.Item3), kv => kv.Value),
                opp.ToDictionary(kv => (kv.Key.Item1, kv.Key.Item2), kv => kv.Value))
            {
                Visits = visits.ToDictionary(kv => kv.Key, kv => kv.Value),
                Sketches = sketches,
                SourceVisits = sourceVisits.ToDictionary(kv => (kv.Key.Item1, kv.Key.Item2), kv => kv.Value),
                Entries = entries.ToDictionary(kv => (kv.Key.Item1, kv.Key.Item2, kv.Key.Item3), kv => kv.Value)
            };
        }

        private static void Bump<TKey>(ConcurrentDictionary<TKey, int> bucket, TKey key) where TKey : notnull
        {
            if (bucket.Count >= MaxKeysPerBucket && !bucket.ContainsKey(key)) return;
            bucket.AddOrUpdate(key, 1, (_, n) => n + 1);
        }
    }

    /// <summary>كتابة اللقطة في الجداول اليومية: زيادة الصف إن وُجد وإلا إنشاؤه. مفصول عن الخدمة ليُختبر.</summary>
    public static class AnalyticsFlusher
    {
        public static async Task FlushAsync(ApplicationDbContext db, AnalyticsSnapshot snap, CancellationToken ct = default)
        {
            if (snap.IsEmpty) return;

            var days = snap.Views.Keys.Select(k => k.Day)
                .Concat(snap.Sources.Keys.Select(k => k.Day))
                .Concat(snap.Events.Keys.Select(k => k.Day))
                .Concat(snap.OpportunityViews.Keys.Select(k => k.Day))
                .Concat(snap.Visits.Keys)
                .Concat(snap.Sketches.Keys)
                .Concat(snap.SourceVisits.Keys.Select(k => k.Day))
                .Concat(snap.Entries.Keys.Select(k => k.Day))
                .Distinct().ToList();

            // المشاهدات وصفحات الدخول في الصف نفسه (يوم، مسار، لغة)
            var views = (await db.PageViewDailyStats.Where(r => days.Contains(r.Day)).ToListAsync(ct))
                .ToDictionary(r => (r.Day, r.Path, r.Culture));
            PageViewDailyStat ViewRow((DateOnly Day, string Path, string Culture) key)
            {
                if (views.TryGetValue(key, out var row)) return row;
                row = new PageViewDailyStat { Day = key.Day, Path = key.Path, Culture = key.Culture };
                db.PageViewDailyStats.Add(row);
                return views[key] = row;
            }
            foreach (var (key, n) in snap.Views) ViewRow(key).Views += n;
            foreach (var (key, n) in snap.Entries) ViewRow(key).Entries += n;

            // مشاهدات المصدر وزياراته في الصف نفسه (يوم، مصدر)
            var sources = (await db.TrafficSourceDailyStats.Where(r => days.Contains(r.Day)).ToListAsync(ct))
                .ToDictionary(r => (r.Day, r.Source));
            TrafficSourceDailyStat SourceRow((DateOnly Day, string Source) key)
            {
                if (sources.TryGetValue(key, out var row)) return row;
                row = new TrafficSourceDailyStat { Day = key.Day, Source = key.Source };
                db.TrafficSourceDailyStats.Add(row);
                return sources[key] = row;
            }
            foreach (var (key, n) in snap.Sources) SourceRow(key).Views += n;
            foreach (var (key, n) in snap.SourceVisits) SourceRow(key).Visits += n;

            // زيارات اليوم وزواره الفريدون: الخانات تُدمج مع ما كُتب سابقًا (إعادة التشغيل لا تضيّع زوار الصباح)
            if (snap.Visits.Count > 0 || snap.Sketches.Count > 0)
            {
                var visitorDays = snap.Visits.Keys.Concat(snap.Sketches.Keys).Distinct().ToList();
                var visitors = await db.VisitorDailyStats.Where(r => visitorDays.Contains(r.Day)).ToListAsync(ct);
                foreach (var day in visitorDays)
                {
                    var row = visitors.FirstOrDefault(r => r.Day == day);
                    if (row == null) db.VisitorDailyStats.Add(row = new VisitorDailyStat { Day = day });
                    if (snap.Visits.TryGetValue(day, out var n)) row.Visits += n;
                    if (snap.Sketches.TryGetValue(day, out var sketch))
                    {
                        row.Sketch = HyperLogLog.Merge(row.Sketch, sketch);
                        row.Visitors = HyperLogLog.Estimate(row.Sketch);
                    }
                }
            }

            var events = await db.SiteEventDailyStats.Where(r => days.Contains(r.Day)).ToListAsync(ct);
            foreach (var (key, n) in snap.Events)
            {
                var row = events.FirstOrDefault(r => r.Day == key.Day && r.Event == key.Event && r.Label == key.Label);
                if (row != null) row.Count += n;
                else db.SiteEventDailyStats.Add(new SiteEventDailyStat { Day = key.Day, Event = key.Event, Label = key.Label, Count = n });
            }

            if (snap.OpportunityViews.Count > 0)
            {
                // صفحات فرص حُذفت بعد المشاهدة لا تُكتب (قيد المفتاح الأجنبي)
                var ids = snap.OpportunityViews.Keys.Select(k => k.OpportunityId).Distinct().ToList();
                var existing = (await db.Opportunities.AsNoTracking().Where(o => ids.Contains(o.Id)).Select(o => o.Id).ToListAsync(ct)).ToHashSet();
                var rows = await db.OpportunityDailyStats.Where(r => ids.Contains(r.OpportunityId) && days.Contains(r.Day)).ToListAsync(ct);
                foreach (var (key, n) in snap.OpportunityViews)
                {
                    if (!existing.Contains(key.OpportunityId)) continue;
                    var row = rows.FirstOrDefault(r => r.OpportunityId == key.OpportunityId && r.Day == key.Day);
                    if (row != null) row.Views += n;
                    else db.OpportunityDailyStats.Add(new OpportunityDailyStat { OpportunityId = key.OpportunityId, Day = key.Day, Views = n });
                }
            }

            await db.SaveChangesAsync(ct);
        }

        /// <summary>الاحتفاظ 400 يومًا (مقارنة سنة بسنة) ثم حذف.</summary>
        public static async Task<int> PruneAsync(ApplicationDbContext db, DateOnly today, CancellationToken ct = default)
        {
            var cutoff = today.AddDays(-400);
            var n = await db.PageViewDailyStats.Where(r => r.Day < cutoff).ExecuteDeleteAsync(ct);
            n += await db.TrafficSourceDailyStats.Where(r => r.Day < cutoff).ExecuteDeleteAsync(ct);
            n += await db.SiteEventDailyStats.Where(r => r.Day < cutoff).ExecuteDeleteAsync(ct);
            n += await db.VisitorDailyStats.Where(r => r.Day < cutoff).ExecuteDeleteAsync(ct);
            return n;
        }
    }

    /// <summary>يفرّغ عدّادات Analytics إلى القاعدة كل دقيقة، وعند إيقاف التطبيق، ويحذف ما تجاوز 400 يوم مرة يوميًا.</summary>
    public sealed class AnalyticsFlushService : BackgroundService
    {
        private static readonly TimeSpan Tick = TimeSpan.FromSeconds(60);

        private readonly Analytics _analytics;
        private readonly IServiceScopeFactory _scopes;
        private readonly ILogger<AnalyticsFlushService> _log;
        private DateOnly _prunedOn;

        public AnalyticsFlushService(IAnalytics analytics, IServiceScopeFactory scopes, ILogger<AnalyticsFlushService> log)
        {
            _analytics = (Analytics)analytics;
            _scopes = scopes;
            _log = log;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await Task.Delay(Tick, stoppingToken); }
                catch (OperationCanceledException) { break; }
                await FlushOnceAsync(stoppingToken);
            }
        }

        /// <summary>عند الإيقاف: آخر دقيقة لا تضيع.</summary>
        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await base.StopAsync(cancellationToken);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await FlushOnceAsync(cts.Token);
        }

        private async Task FlushOnceAsync(CancellationToken ct)
        {
            var snap = _analytics.Drain();
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await AnalyticsFlusher.FlushAsync(db, snap, ct);

                var today = DateOnly.FromDateTime(DateTime.Now);
                if (_prunedOn != today)
                {
                    _prunedOn = today;
                    await AnalyticsFlusher.PruneAsync(db, today, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _log.LogError(ex, "Analytics flush failed ({Views} paths, {Events} events dropped)", snap.Views.Count, snap.Events.Count);
            }
        }
    }

    public static class AnalyticsMiddlewareExtensions
    {
        /// <summary>
        /// يعدّ مشاهدة بعد اكتمال الرد: GET ناجح لصفحة HTML عامة، ليس زاحفًا ولا مديرًا ولا إعادة تنفيذ 404.
        /// يوضع قبل التوجيه؛ القراءة تتم بعد next() فتكون الهوية معروفة.
        /// </summary>
        public static IApplicationBuilder UseAnalytics(this IApplicationBuilder app)
        {
            var analytics = app.ApplicationServices.GetRequiredService<IAnalytics>();
            var log = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("Foras_Khadra.Analytics");
            var gate = new AnalyticsGate(); // عدّادات بالذاكرة ليوم واحد؛ لا يُخزَّن IP في قاعدة البيانات
            // بصمة الزائر لعدّ الزيارات والزوار الفريدين (خطة النمو 0.1) — في الذاكرة فقط
            var env = app.ApplicationServices.GetRequiredService<IWebHostEnvironment>();
            var visitorKey = VisitorKey.Load(Path.Combine(env.ContentRootPath, "App_Data", "visitor-key.bin"), log);
            return app.Use(async (context, next) =>
            {
                await next();

                var request = context.Request;
                var response = context.Response;
                if (!HttpMethods.IsGet(request.Method) || response.StatusCode != StatusCodes.Status200OK) return;
                if (response.ContentType == null || !response.ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase)) return;
                if (context.Features.Get<IStatusCodeReExecuteFeature>() != null) return;
                if (context.User?.IsInRole("Admin") == true) return;

                var bare = CultureRouting.StripPrefix(request.Path.Value);
                if (!AnalyticsRules.ShouldTrack(bare)) return;

                // زاحف معلن، أو بلا لغة متصفح، أو سرعة غير بشرية → لا يُعدّ؛ ويُسجَّل أول مرة في اليوم لنعرفه
                var ip = context.Connection.RemoteIpAddress?.ToString();
                var userAgent = request.Headers.UserAgent.ToString();
                var (reason, firstToday) = gate.Check(ip, userAgent, request.Headers.AcceptLanguage.ToString(), DateTime.Now);
                if (reason != null)
                {
                    if (firstToday)
                        log.LogInformation("Analytics skipped ({Reason}) ip={Ip} path={Path} referer={Referer} ua={UserAgent}",
                            reason, ip, request.Path.Value, request.Headers.Referer.ToString(), userAgent);
                    return;
                }

                var (path, opportunityId) = AnalyticsRules.Normalize(request.Path.Value, request.Query);
                var culture = CultureRouting.FromPath(request.Path.Value) ?? CultureRouting.Default;
                analytics.PageView(path, culture, AnalyticsRules.SourceOf(request), opportunityId, visitorKey.For(ip, userAgent));
            });
        }
    }
}
