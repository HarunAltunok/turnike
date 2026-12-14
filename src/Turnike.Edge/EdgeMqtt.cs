using System.Text;
using Microsoft.Extensions.Options;
using Turnike.Core.Messaging;

namespace Turnike.Edge;

public sealed record MqttStatus(bool Enabled, bool Connected, long Notifications, DateTimeOffset? LastNotificationAt, DateTimeOffset? LastTelemetryAt);

/// <summary>
/// Edge'in MQTT ucu (isteğe bağlı). Bulutun "değişiklik var" haberini alınca eşitlemeyi hemen başlatır; haber
/// kaçarsa periyodik eşitleme aynı sonuca varır. Sağlık özetini düzenli yayımlar; bağlantı koparsa aracı "çevrimdışı"
/// işaretini kendisi yayımlar (son vasiyet mesajı).
/// </summary>
public sealed class EdgeMqttService(IOptions<EdgeOptions> options, AccessController controller, CloudSync sync,
    Devices.DeviceHealth devices, TimeProvider time, ILogger<EdgeMqttService> log) : BackgroundService
{
    private readonly EdgeOptions _o = options.Value;
    private MqttLink? _link;
    private long _notifications;
    private DateTimeOffset? _lastNotification;
    private DateTimeOffset? _lastTelemetry;

    private static readonly string Version = typeof(EdgeMqttService).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "dev";

    public MqttStatus Status => new(_o.Mqtt.Enabled, _link?.Connected ?? false, Interlocked.Read(ref _notifications), _lastNotification, _lastTelemetry);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_o.Mqtt.Enabled)
        {
            return;
        }

        var online = MqttTopics.Online(_o.TenantId, _o.EdgeId);
        var offline = Encoding.UTF8.GetBytes("{\"online\":false}");
        await using var link = new MqttLink(_o.Mqtt, $"turnike-edge-{_o.EdgeId}", log,
            [MqttTopics.Changed(_o.TenantId, _o.ExhibitionId)], OnMessageAsync,
            async ct =>
            {
                await _link!.PublishJsonAsync(online, new { online = true, at = time.GetUtcNow(), version = Version }, true, ct);
                await PublishTelemetryAsync(ct);
            },
            (online, offline));
        _link = link;

        var run = link.RunAsync(stoppingToken);
        var interval = TimeSpan.FromSeconds(Math.Max(5, _o.TelemetryIntervalSeconds));
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(interval, stoppingToken);
                await PublishTelemetryAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }

        // Düzgün kapanışta aracı vasiyet mesajını yayımlamaz; çevrimdışı işaretini kendimiz bırakırız.
        await link.PublishAsync(online, offline, true, CancellationToken.None);
        await run;
    }

    private Task OnMessageAsync(string topic, byte[] payload)
    {
        Interlocked.Increment(ref _notifications);
        _lastNotification = time.GetUtcNow();
        if (_o.Cloud.BackgroundSync)
        {
            sync.Wake();
        }
        else
        {
            // Arka plan döngüsü kapalı (ör. elle eşitleme kurulumu): yine de tek tur eşitle.
            _ = Task.Run(() => sync.SyncOnceAsync());
        }

        return Task.CompletedTask;
    }

    public async Task PublishTelemetryAsync(CancellationToken ct)
    {
        if (_link is not { Connected: true })
        {
            return;
        }

        var s = controller.Status();
        var y = sync.Status;
        var ok = await _link.PublishJsonAsync(MqttTopics.Telemetry(_o.TenantId, _o.EdgeId), new
        {
            edgeId = _o.EdgeId,
            exhibitionId = _o.ExhibitionId,
            at = time.GetUtcNow(),
            version = Version,
            ready = s.Ready,
            notReady = s.NotReadyReasons,
            clockTrusted = s.ClockTrusted,
            storageHealthy = s.StorageHealthy,
            listVersion = s.ListVersion,
            tickets = s.TicketCount,
            outboxPending = s.Outbox.Pending,
            lastPullOk = y.LastPullOk,
            lastPushOk = y.LastPushOk,
            syncError = y.LastError,
            latencyP95Ms = s.Latency.P95Ms,
            lanes = devices.Snapshot().Select(d => new
            {
                d.LaneId,
                d.LastContact,
                d.Requests,
                commandFailures = d.CommandsNotApplied + d.CommandsUnknown + d.CommandsExpired,
                d.AuthFailures,
            }),
        }, false, ct);
        if (ok)
        {
            _lastTelemetry = time.GetUtcNow();
        }
    }
}
