using Foras_Khadra.Services;

namespace Foras_Khadra.Services
{
    /// <summary>يشغّل NotificationSweeper دوريًا (بعد دقيقة من الإقلاع ثم كل 6 ساعات)،
    /// ويرسل ما لم يُرسل من إشعارات الدفع كل 20 دقيقة (PushDispatcher) — فالمؤجَّل ليلًا يخرج صباحًا دون انتظار المسح التالي.</summary>
    public class NotificationSweepHostedService : BackgroundService
    {
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<NotificationSweepHostedService> _logger;

        private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(6);
        private static readonly TimeSpan Tick = TimeSpan.FromMinutes(20);

        public NotificationSweepHostedService(IServiceScopeFactory scopeFactory, ILogger<NotificationSweepHostedService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try { await Task.Delay(InitialDelay, stoppingToken); }
            catch (OperationCanceledException) { return; }

            var lastSweep = DateTime.MinValue;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();

                    if (DateTime.UtcNow - lastSweep >= SweepInterval)
                    {
                        lastSweep = DateTime.UtcNow;
                        var sweeper = scope.ServiceProvider.GetRequiredService<INotificationSweeper>();
                        var created = await sweeper.SweepAsync(stoppingToken);
                        if (created > 0)
                            _logger.LogInformation("Notification sweep created {Count} notifications", created);
                    }

                    var dispatcher = scope.ServiceProvider.GetRequiredService<IPushDispatcher>();
                    var pushed = await dispatcher.DispatchPendingAsync(stoppingToken);

                    // قناة تيليجرام (4.3): معطَّلة ما لم تُضبط Telegram:BotToken وTelegram:ChannelId
                    var telegram = scope.ServiceProvider.GetRequiredService<ITelegramPoster>();
                    if (telegram.Enabled)
                    {
                        try { await telegram.PostNewAsync(stoppingToken); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "Telegram posting failed"); }
                    }
                    // قناة واتساب عبر Whapi: معطَّلة ما لم تُضبط WhatsApp:Whapi:Token وWhatsApp:ChannelId
                    var whatsApp = scope.ServiceProvider.GetRequiredService<IWhatsAppChannelPoster>();
                    if (whatsApp.Enabled)
                    {
                        try { await whatsApp.PostNextAsync(stoppingToken); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "WhatsApp channel posting failed"); }
                    }
                    // النشرة اليومية لجروبات واتساب (WhatsApp:Groups): جروب واحد في الدورة
                    if (whatsApp.GroupsEnabled)
                    {
                        try { await whatsApp.PostDigestAsync(stoppingToken); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "WhatsApp group digest failed"); }
                    }
                    // IndexNow (خطة النمو 0.2): الفرص الجديدة تصل Bing خلال دقائق؛ على الإنتاج فقط
                    var indexNow = scope.ServiceProvider.GetRequiredService<IIndexNowSubmitter>();
                    if (indexNow.Enabled)
                    {
                        try { await indexNow.SubmitNewAsync(stoppingToken); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "IndexNow submit failed"); }
                    }
                    if (pushed > 0)
                        _logger.LogInformation("Sent {Count} push notifications", pushed);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Notification sweep failed");
                }

                try { await Task.Delay(Tick, stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
