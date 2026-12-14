using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using Turnike.Core;

namespace Turnike.Edge;

public sealed record SyncStatus(
    bool CloudConfigured,
    DateTimeOffset? LastPullOk,
    DateTimeOffset? LastPushOk,
    DateTimeOffset? LastAttempt,
    string? LastError,
    long CloudContiguousSeq,
    int ConsecutiveFailures)
{
    /// <summary>Buluttan son öğrenilen yetki bilgisi ve bu kutu için hükmü.</summary>
    public AuthorityDto? Authority { get; init; }
}

public sealed record SyncResult(bool PullOk, bool PushOk, ActivationResult? Activation, int Sent, int Accepted, int Duplicates, int Conflicts, string? Error);

/// <summary>
/// HTTPS eşitleme (Master 11). İki yön bağımsız ilerler: liste çekme ve olay gönderme.
/// Kayıt yalnız bulutun kalıcı kabul yanıtından sonra kuyruktan düşer; bağlantının kapanması onay değildir.
/// </summary>
public sealed class CloudSync(
    IHttpClientFactory httpFactory,
    AccessController controller,
    EdgeStore store,
    IOptions<EdgeOptions> options,
    TimeProvider time,
    ILogger<CloudSync> log)
{
    public const string HttpClientName = "cloud";

    private readonly EdgeOptions _options = options.Value;
    private readonly SemaphoreSlim _single = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>Bekleyen döngüyü hemen uyandırır (ör. MQTT ile "değişiklik var" haberi). Birden çok çağrı tek tura iner.</summary>
    public void Wake()
    {
        try
        {
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
    }

    /// <summary>Süre dolana veya <see cref="Wake"/> çağrılana kadar bekler.</summary>
    public Task<bool> WaitAsync(TimeSpan delay, CancellationToken ct) => _wake.WaitAsync(delay, ct);
    private SyncStatus _status = new(!string.IsNullOrEmpty(options.Value.Cloud.BaseUrl), null, null, null, null, 0, 0);

    public SyncStatus Status => _status;

    public bool Configured => !string.IsNullOrEmpty(_options.Cloud.BaseUrl);

    /// <summary>Tek eşitleme turu: önce liste, sonra kuyruk boşalana veya hata olana kadar olay partileri.</summary>
    public async Task<SyncResult> SyncOnceAsync(CancellationToken ct = default)
    {
        if (!Configured)
        {
            return new SyncResult(false, false, null, 0, 0, 0, 0, "Bulut yapılandırılmamış");
        }

        await _single.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = time.GetUtcNow();
            string? error = null;
            ActivationResult? activation = null;
            var pullOk = false;
            var pushOk = false;
            int sent = 0, accepted = 0, duplicates = 0, conflicts = 0;

            using var http = httpFactory.CreateClient(HttpClientName);
            try
            {
                // Önce yetki: başka kutu devraldıysa bu kutu girişte karar üretmeyi hemen bırakır.
                await CheckAuthorityAsync(http, ct).ConfigureAwait(false);
                activation = await PullAsync(http, ct).ConfigureAwait(false);
                pullOk = activation?.Status != ActivationStatus.Rejected;
                if (!pullOk)
                {
                    error = "Liste reddedildi: " + activation!.Error;
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                error = "Liste çekilemedi: " + e.Message;
            }

            try
            {
                (sent, accepted, duplicates, conflicts) = await PushAsync(http, ct).ConfigureAwait(false);
                pushOk = true;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or IOException)
            {
                error = (error is null ? "" : error + " | ") + "Olay gönderilemedi: " + e.Message;
            }

            var s = _status;
            _status = s with
            {
                LastAttempt = now,
                LastPullOk = pullOk ? now : s.LastPullOk,
                LastPushOk = pushOk ? now : s.LastPushOk,
                LastError = error,
                ConsecutiveFailures = error is null ? 0 : s.ConsecutiveFailures + 1,
            };
            if (error is not null)
            {
                log.LogWarning("Eşitleme hatası ({Failures}. ardışık): {Error}", _status.ConsecutiveFailures, error);
            }

            return new SyncResult(pullOk, pushOk, activation, sent, accepted, duplicates, conflicts, error);
        }
        finally
        {
            _single.Release();
        }
    }

    private async Task CheckAuthorityAsync(HttpClient http, CancellationToken ct)
    {
        var url = $"api/edge/exhibitions/{Uri.EscapeDataString(_options.ExhibitionId)}/authority";
        using var resp = await http.PostAsJsonAsync(url, new AuthorityClaim(controller.Epoch, controller.TakeoverFrom, controller.TakeoverAt), Json.Options, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            throw new HttpRequestException("Bulutta etkinlik bulunamadı", null, resp.StatusCode);
        }

        resp.EnsureSuccessStatusCode();
        var authority = await resp.Content.ReadFromJsonAsync<AuthorityDto>(Json.Options, ct).ConfigureAwait(false)
            ?? throw new HttpRequestException("Boş yetki yanıtı");
        var verdict = await controller.ApplyAuthorityAsync(authority, ct).ConfigureAwait(false);
        _status = _status with { Authority = authority with { Verdict = verdict } };
    }

    private async Task<ActivationResult?> PullAsync(HttpClient http, CancellationToken ct)
    {
        var url = $"api/edge/exhibitions/{Uri.EscapeDataString(_options.ExhibitionId)}/list?known={controller.ListVersion}";
        using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotModified)
        {
            return null;
        }

        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            throw new HttpRequestException("Bulutta yayımlanmış liste yok", null, resp.StatusCode);
        }

        resp.EnsureSuccessStatusCode();
        var snapshot = await resp.Content.ReadFromJsonAsync<ListSnapshotDto>(Json.Options, ct).ConfigureAwait(false)
            ?? throw new HttpRequestException("Boş liste yanıtı");
        return await controller.ActivateAsync(snapshot, ct).ConfigureAwait(false);
    }

    private async Task<(int Sent, int Accepted, int Duplicates, int Conflicts)> PushAsync(HttpClient http, CancellationToken ct)
    {
        int sent = 0, accepted = 0, duplicates = 0, conflicts = 0;
        while (true)
        {
            var batch = store.ReadPendingOutbox(_options.Cloud.BatchSize);
            if (batch.Count == 0)
            {
                return (sent, accepted, duplicates, conflicts);
            }

            // Olayın akış kimliği yazıldığı anda sabitlenmiştir (devralmada eski kutunun olayları kendi kimliğiyle gider).
            var request = new IngestRequest(Schema.Version, _options.EdgeId, batch.Select(e => new EdgeEventDto(
                e.EventId, e.EdgeId, e.Epoch, e.StreamSeq, e.Type, _options.ExhibitionId, e.OccurredAt, e.Payload)).ToList());
            using var resp = await http.PostAsJsonAsync("api/edge/ingest", request, Json.Options, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var result = await resp.Content.ReadFromJsonAsync<IngestResponse>(Json.Options, ct).ConfigureAwait(false)
                ?? throw new HttpRequestException("Boş kabul yanıtı");

            var bySeq = batch.ToDictionary(b => b.EventId);
            var ack = new List<long>();
            var conflict = new List<long>();
            foreach (var r in result.Results)
            {
                if (!bySeq.TryGetValue(r.EventId, out var ev))
                {
                    continue; // Bulut göndermediğimiz bir kimliği onaylayamaz.
                }

                switch (r.Status)
                {
                    case IngestStatus.Accepted:
                        accepted++;
                        ack.Add(ev.Seq);
                        break;
                    case IngestStatus.Duplicate:
                        duplicates++;
                        ack.Add(ev.Seq);
                        break;
                    case IngestStatus.Conflict:
                        conflicts++;
                        conflict.Add(ev.Seq);
                        log.LogError("Olay {EventId} bulutta farklı içerikle kayıtlı; inceleme gerekiyor.", ev.EventId);
                        break;
                    default:
                        log.LogWarning("Olay {EventId} reddedildi: {Message}", ev.EventId, r.Message);
                        break;
                }
            }

            var at = time.GetUtcNow();
            store.MarkOutbox(ack, 1, at);
            store.MarkOutbox(conflict, 2, at);
            sent += batch.Count;
            _status = _status with { CloudContiguousSeq = result.ContiguousSeq };

            if (ack.Count + conflict.Count < batch.Count)
            {
                // Reddedilen kayıt var: sonsuz döngüye girme, bir sonraki turda tekrar dene.
                return (sent, accepted, duplicates, conflicts);
            }
        }
    }
}

/// <summary>Arka plan eşitleme döngüsü: başarısızlıkta üst sınırlı, dağıtılmış geri çekilme.</summary>
public sealed class CloudSyncService(CloudSync sync, IOptions<EdgeOptions> options, ILogger<CloudSyncService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value.Cloud;
        if (!sync.Configured || !o.BackgroundSync)
        {
            log.LogInformation("Arka plan eşitlemesi kapalı.");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var result = await sync.SyncOnceAsync(stoppingToken).ConfigureAwait(false);
            var failures = sync.Status.ConsecutiveFailures;
            var delay = result.Error is null
                ? o.IntervalMs
                : (int)Math.Min(o.MaxBackoffMs, o.IntervalMs * Math.Pow(2, Math.Min(failures, 10)));
            delay += Random.Shared.Next(0, Math.Max(1, delay / 5));
            try
            {
                await sync.WaitAsync(TimeSpan.FromMilliseconds(delay), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}

/// <summary>Bekleyen izinlerin süresini ve depolama sağlığını izler.</summary>
public sealed class SweepService(AccessController controller, IOptions<EdgeOptions> options) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMilliseconds(Math.Max(50, options.Value.SweepIntervalMs));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
                await controller.SweepAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
