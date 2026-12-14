using Microsoft.Extensions.Hosting.Systemd;

namespace Turnike.Edge;

/// <summary>
/// systemd bekçisi (WatchdogSec). Karar kilidini alıp durum üretebiliyorsak "yaşıyor" sinyali gönderilir;
/// kilit kilitlenirse (ör. sonsuz bekleme) sinyal kesilir ve systemd süreci yeniden başlatır (Master 15.2
/// "Edge süreci sonlandı"). systemd altında değilsek veya bekçi kapalıysa hiçbir şey yapmaz.
/// </summary>
/// <remarks>AddSystemd notifier'ı yalnız systemd altında kaydeder; geliştirmede ve Windows'ta parametre boş gelir.</remarks>
public sealed class WatchdogService(AccessController controller, ILogger<WatchdogService> log, ISystemdNotifier? notifier = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (notifier is null || !notifier.IsEnabled || !long.TryParse(Environment.GetEnvironmentVariable("WATCHDOG_USEC"), out var usec) || usec <= 0)
        {
            return;
        }

        var interval = TimeSpan.FromMicroseconds(usec / 2.0);
        log.LogInformation("systemd bekçisi etkin, aralık {Interval}", interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            var alive = await Task.Run(() => controller.Ping(interval), stoppingToken).ConfigureAwait(false);
            if (alive)
            {
                notifier.Notify(new ServiceState("WATCHDOG=1"));
            }
            else
            {
                log.LogCritical("Karar döngüsü {Interval} içinde yanıt vermedi; bekçi sinyali gönderilmedi.", interval);
            }

            try
            {
                await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
