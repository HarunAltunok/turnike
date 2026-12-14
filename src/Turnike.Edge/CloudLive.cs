using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Options;

namespace Turnike.Edge;

public sealed record CloudLiveStatus(bool Enabled, bool Connected, long Notifications, DateTimeOffset? LastNotificationAt,
    DateTimeOffset? ConnectedAt, string? LastError);

/// <summary>Buluta SignalR bağlantısının taşıması. Testler kendi el sıkışma işleyicisini verir.</summary>
public sealed class CloudLiveTransport(Func<HttpMessageHandler> handler, HttpTransportType transports)
{
    public Func<HttpMessageHandler> Handler { get; } = handler;

    public HttpTransportType Transports { get; } = transports;
}

/// <summary>
/// Bulut → Edge canlı kanal (Master 6.4: Cloud ↔ Edge HTTPS + SignalR). Bulut "liste/yetki değişti" deyince eşitleme
/// hemen başlar. Asıl veri yine HTTPS ile çekilir ve doğrulanır; bu kanal kopsa da periyodik eşitleme sürer. Yeniden
/// bağlanınca kaçmış olabilecek haber için ayrıca bir eşitleme turu tetiklenir.
/// </summary>
public sealed class CloudLiveService(IOptions<EdgeOptions> options, CloudSync sync, TimeProvider time, ILogger<CloudLiveService> log,
    CloudLiveTransport? transport = null) : BackgroundService
{
    private readonly EdgeOptions _o = options.Value;
    private HubConnection? _hub;
    private long _notifications;
    private DateTimeOffset? _lastNotification;
    private DateTimeOffset? _connectedAt;
    private string? _lastError;

    public bool Enabled => _o.Cloud.Live && !string.IsNullOrEmpty(_o.Cloud.BaseUrl);

    public CloudLiveStatus Status => new(Enabled, _hub?.State == HubConnectionState.Connected, Interlocked.Read(ref _notifications),
        _lastNotification, _connectedAt, _lastError);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled)
        {
            return;
        }

        var url = new Uri(new Uri(_o.Cloud.BaseUrl!.TrimEnd('/') + "/"), "hubs/edge");
        var hub = new HubConnectionBuilder()
            .WithUrl(url, c =>
            {
                if (transport is not null)
                {
                    c.HttpMessageHandlerFactory = _ => transport.Handler();
                    c.Transports = transport.Transports;
                }
                else
                {
                    // Negotiate/SSE/uzun yoklama: eşitlemeyle aynı istemci sertifikası ve sunucu sabitlemesi.
                    c.HttpMessageHandlerFactory = _ => CloudHandler.Create(_o);
                    c.WebSocketConfiguration = ws => CloudHandler.ConfigureWebSocket(ws, _o);
                }

                if (!string.IsNullOrEmpty(_o.Cloud.ApiKey))
                {
                    c.Headers["X-Api-Key"] = _o.Cloud.ApiKey;
                    c.Headers["X-Edge-Id"] = _o.EdgeId;
                }
            })
            .WithAutomaticReconnect(new ForeverRetry())
            .Build();
        _hub = hub;

        hub.On<System.Text.Json.JsonElement>("changed", _ =>
        {
            Interlocked.Increment(ref _notifications);
            _lastNotification = time.GetUtcNow();
            Trigger();
        });
        hub.Reconnected += async _ =>
        {
            _connectedAt = time.GetUtcNow();
            await WatchAsync(hub, stoppingToken);
            Trigger(); // kopukken kaçan haber olabilir
        };
        hub.Closed += e =>
        {
            _lastError = e?.Message;
            return Task.CompletedTask;
        };

        try
        {
            // İlk bağlantı: otomatik yeniden bağlanma yalnız kurulmuş bağlantı için çalışır; ilk denemeyi biz tekrarlarız.
            var attempt = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                if (hub.State == HubConnectionState.Disconnected)
                {
                    try
                    {
                        await hub.StartAsync(stoppingToken);
                        _connectedAt = time.GetUtcNow();
                        _lastError = null;
                        attempt = 0;
                        await WatchAsync(hub, stoppingToken);
                        Trigger();
                    }
                    catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                    {
                        _lastError = e.Message;
                        log.LogDebug(e, "Bulut canlı kanalına bağlanılamadı.");
                        attempt++;
                    }
                }

                await Task.Delay(ForeverRetry.Delay(attempt), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await hub.DisposeAsync();
            _hub = null;
        }
    }

    private async Task WatchAsync(HubConnection hub, CancellationToken ct)
    {
        try
        {
            await hub.InvokeAsync("Watch", _o.ExhibitionId, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _lastError = e.Message;
            log.LogWarning("Bulut canlı kanalında etkinlik izlenemedi: {Error}", e.Message);
        }
    }

    private void Trigger()
    {
        if (_o.Cloud.BackgroundSync)
        {
            sync.Wake();
        }
        else
        {
            _ = Task.Run(() => sync.SyncOnceAsync());
        }
    }

    private sealed class ForeverRetry : IRetryPolicy
    {
        public static TimeSpan Delay(long attempt) => attempt switch
        {
            0 => TimeSpan.FromSeconds(5),
            1 => TimeSpan.FromSeconds(2),
            2 => TimeSpan.FromSeconds(5),
            3 => TimeSpan.FromSeconds(10),
            _ => TimeSpan.FromSeconds(30),
        };

        public TimeSpan? NextRetryDelay(RetryContext ctx) => ctx.PreviousRetryCount == 0 ? TimeSpan.Zero : Delay(ctx.PreviousRetryCount);
    }
}
