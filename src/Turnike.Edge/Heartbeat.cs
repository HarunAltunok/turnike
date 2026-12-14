using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using Turnike.Core;

namespace Turnike.Edge;

public sealed record HeartbeatStatus(bool Enabled, int IntervalSeconds, DateTimeOffset? LastOkAt, DateTimeOffset? LastAttemptAt,
    double? ClockOffsetMs, string? LastError);

/// <summary>
/// Buluta sağlık sinyali (Master 14.2: başlangıç önerisi 10 sn, üç ardışık kayıpta alarm). Eşitleme döngüsünden
/// bağımsızdır: büyük liste inerken veya olay kuyruğu boşalırken de sinyal gider. Bulut saatini de döndürür; fark
/// yalnız bilgi amaçlıdır, kutunun saat güveni yerel kurallarla belirlenir.
/// </summary>
public sealed class HeartbeatService(
    IHttpClientFactory httpFactory,
    AccessController controller,
    EdgeStore store,
    Recovery.BackupManager backups,
    Devices.DeviceHealth devices,
    CloudSync sync,
    IOptions<EdgeOptions> options,
    TimeProvider time,
    ILogger<HeartbeatService> log) : BackgroundService
{
    private static readonly string Version = typeof(HeartbeatService).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "dev";

    private readonly EdgeOptions _o = options.Value;
    private DateTimeOffset? _lastOk;
    private DateTimeOffset? _lastAttempt;
    private double? _offsetMs;
    private string? _lastError;

    public bool Enabled => !string.IsNullOrEmpty(_o.Cloud.BaseUrl) && _o.Cloud.HeartbeatSeconds > 0;

    public HeartbeatStatus Status => new(Enabled, _o.Cloud.HeartbeatSeconds, _lastOk, _lastAttempt, _offsetMs, _lastError);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled || !_o.Cloud.BackgroundSync)
        {
            return;
        }

        var interval = TimeSpan.FromSeconds(_o.Cloud.HeartbeatSeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            await SendAsync(stoppingToken);
            try
            {
                await Task.Delay(interval, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public EdgeHeartbeat Build()
    {
        var s = controller.Status();
        var oldest = store.ReadPendingOutbox(1).FirstOrDefault();
        var backup = backups.Status;
        long? disk = null;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(_o.DatabasePath)) ?? "/";
            disk = new DriveInfo(dir).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }

        var health = devices.Snapshot().ToDictionary(d => d.LaneId, StringComparer.Ordinal);
        return new EdgeHeartbeat(_o.EdgeId, _o.ExhibitionId, time.GetUtcNow(), Version, s.Ready, s.NotReadyReasons, s.ClockTrusted,
            s.StorageHealthy, controller.Epoch, controller.Fence is not null, s.ListVersion, s.Outbox.Pending, oldest?.OccurredAt,
            sync.Status.LastPushOk, backup.Enabled, backup.LastSuccessAt, backup.IntervalMinutes, disk, s.Latency.P95Ms,
            [.. _o.Lanes.Select(l =>
            {
                var d = health.GetValueOrDefault(l.LaneId);
                return new LaneHeartbeat(l.LaneId, l.Sensor == SensorProfile.Correlated, d?.LastContact, d?.Online,
                    d is null ? 0 : d.CommandsNotApplied + d.CommandsUnknown + d.CommandsExpired, d?.AuthFailures ?? 0,
                    controller.ExpiredWithoutPassage(l.LaneId));
            })]);
    }

    public async Task<bool> SendAsync(CancellationToken ct)
    {
        _lastAttempt = time.GetUtcNow();
        try
        {
            using var http = httpFactory.CreateClient(CloudSync.HttpClientName);
            var sentAt = time.GetUtcNow();
            using var resp = await http.PostAsJsonAsync("api/edge/heartbeat", Build(), Json.Options, ct);
            resp.EnsureSuccessStatusCode();
            var r = await resp.Content.ReadFromJsonAsync<HeartbeatResponse>(Json.Options, ct);
            var now = time.GetUtcNow();
            if (r is not null)
            {
                // Gidiş-dönüşün ortası ile bulut saati arasındaki fark (yaklaşık).
                _offsetMs = Math.Round((r.ServerTime - (sentAt + (now - sentAt) / 2)).TotalMilliseconds, 1);
            }

            _lastOk = now;
            _lastError = null;
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            _lastError = e.Message;
            log.LogDebug("Sağlık sinyali gönderilemedi: {Error}", e.Message);
            return false;
        }
    }
}
