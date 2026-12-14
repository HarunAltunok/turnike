using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Options;
using Turnike.Core;

namespace Turnike.Edge.Devices;

/// <summary>Ayrı kapı komutu (röle denetleyicisi vb.): okuyucunun kendisi açamıyorsa karar bu yolla uygulanır (Master 10.1).</summary>
public sealed class GateCommandOptions
{
    /// <summary>Komut adresi. Yer tutucular: {laneId} {grantId} {attemptId} {direction}.</summary>
    public string Url { get; set; } = "";

    public string Method { get; set; } = "POST";

    /// <summary>İstek gövdesi şablonu (yer tutucular aynı). Boşsa JSON: laneId, grantId, attemptId, direction, expiresAt.</summary>
    public string? BodyTemplate { get; set; }

    public string ContentType { get; set; } = "application/json";

    /// <summary>Sabit başlıklar (ör. denetleyici anahtarı). Günlüğe yazılmaz.</summary>
    public Dictionary<string, string> Headers { get; set; } = [];

    /// <summary>Tek denemenin üst sınırı; kalan karar bütçesinden büyükse bütçe geçerlidir.</summary>
    public int TimeoutMs { get; set; } = 800;

    /// <summary>
    /// Yalnız bağlantı kurulamadığında (istek hiç gitmediği kesinken) ek deneme sayısı. İstek gitti ama yanıt
    /// gelmediyse asla yeniden gönderilmez: cihaz aynı izni ikinci kez uygulayabilir (Master 10.3).
    /// </summary>
    public int ConnectRetries { get; set; } = 1;
}

/// <summary>Basit okuyucu profili: kodu adres veya düz metin gövdeyle yollayan, yanıtı yalnız HTTP durum koduyla anlayan cihazlar.</summary>
public sealed class SimpleReaderOptions
{
    public int OpenStatus { get; set; } = 200;

    public int DenyStatus { get; set; } = 403;

    /// <summary>
    /// Cihaz başlık ekleyemiyorsa anahtar adreste (?k=) gelebilir. Adresler günlüklere düşebildiği için varsayılan kapalı;
    /// açılırsa o hat için ayrı anahtar (Lanes[].DeviceKey) zorunludur.
    /// </summary>
    public bool AllowQueryKey { get; set; }
}

public enum CommandOutcome
{
    /// <summary>Cihaz olumlu yanıt verdi.</summary>
    Delivered,

    /// <summary>Cihaz yanıt verdi ama reddetti ya da istek hiç gitmedi: kapı açılmadı.</summary>
    NotApplied,

    /// <summary>İstek gitti, yanıt gelmedi: kapının açılıp açılmadığı bilinmiyor.</summary>
    Unknown,

    /// <summary>Karar bütçesi gönderimden önce doldu: komut gönderilmedi.</summary>
    Expired,
}

public sealed record CommandResult(CommandOutcome Outcome, int? StatusCode, string? Error, int Attempts, double ElapsedMs);

public sealed record LaneDeviceStatus(
    string LaneId,
    bool HasCommand,
    DateTimeOffset? LastContact,
    long Requests,
    long AuthFailures,
    long RateLimited,
    long SuppressedDuplicates,
    long CommandsDelivered,
    long CommandsNotApplied,
    long CommandsUnknown,
    long CommandsExpired,
    string? LastCommandError,
    DateTimeOffset? LastCommandAt)
{
    /// <summary>MQTT cihazı bağlı mı (null: bu hatta MQTT cihazı hiç bağlanmadı).</summary>
    public bool? Online { get; init; }

    public DateTimeOffset? OnlineChangedAt { get; init; }

    public string? Firmware { get; init; }
}

/// <summary>Hat bazında cihaz/adaptör sağlığı (Master 10.1 "Sağlık"). Yalnız bellekte; yeniden başlamada sıfırlanır.</summary>
public sealed class DeviceHealth(IOptions<EdgeOptions> options, TimeProvider time)
{
    private readonly ConcurrentDictionary<string, Counters> _lanes = new(StringComparer.Ordinal);

    private Counters For(string laneId) => _lanes.GetOrAdd(laneId, _ => new Counters());

    public void Contact(string laneId)
    {
        var c = For(laneId);
        Interlocked.Increment(ref c.Requests);
        c.LastContact = time.GetUtcNow();
    }

    /// <summary>MQTT cihazının bağlantı durumu (aracıdan veya son vasiyetten).</summary>
    public void Online(string laneId, bool online)
    {
        var c = For(laneId);
        c.Online = online;
        c.OnlineChangedAt = time.GetUtcNow();
    }

    public void Firmware(string laneId, string? firmware) => For(laneId).Firmware = firmware?.Length > 64 ? firmware[..64] : firmware;

    public void AuthFailed(string laneId) => Interlocked.Increment(ref For(laneId).AuthFailures);

    public void RateLimited(string laneId) => Interlocked.Increment(ref For(laneId).RateLimited);

    public void Suppressed(string laneId) => Interlocked.Increment(ref For(laneId).Suppressed);

    public void Command(string laneId, CommandResult r)
    {
        var c = For(laneId);
        switch (r.Outcome)
        {
            case CommandOutcome.Delivered:
                Interlocked.Increment(ref c.Delivered);
                break;
            case CommandOutcome.NotApplied:
                Interlocked.Increment(ref c.NotApplied);
                break;
            case CommandOutcome.Unknown:
                Interlocked.Increment(ref c.Unknown);
                break;
            default:
                Interlocked.Increment(ref c.Expired);
                break;
        }

        c.LastCommandAt = time.GetUtcNow();
        if (r.Outcome != CommandOutcome.Delivered)
        {
            c.LastCommandError = r.Error ?? r.Outcome.ToString();
        }
    }

    public IReadOnlyList<LaneDeviceStatus> Snapshot() =>
        options.Value.Lanes.Select(l =>
        {
            var c = For(l.LaneId);
            return new LaneDeviceStatus(l.LaneId, l.Command is not null, c.LastContact, Interlocked.Read(ref c.Requests),
                Interlocked.Read(ref c.AuthFailures), Interlocked.Read(ref c.RateLimited), Interlocked.Read(ref c.Suppressed),
                Interlocked.Read(ref c.Delivered), Interlocked.Read(ref c.NotApplied), Interlocked.Read(ref c.Unknown),
                Interlocked.Read(ref c.Expired), c.LastCommandError, c.LastCommandAt)
            {
                Online = c.Online,
                OnlineChangedAt = c.OnlineChangedAt,
                Firmware = c.Firmware,
            };
        }).ToList();

    private sealed class Counters
    {
        public long Requests;
        public long AuthFailures;
        public long RateLimited;
        public long Suppressed;
        public long Delivered;
        public long NotApplied;
        public long Unknown;
        public long Expired;
        public DateTimeOffset? LastContact;
        public DateTimeOffset? LastCommandAt;
        public string? LastCommandError;
        public bool? Online;
        public DateTimeOffset? OnlineChangedAt;
        public string? Firmware;
    }
}

/// <summary>Hat başına hız sınırı (HTTP ve MQTT cihaz yolları ortak): takılı kalmış cihaz diğer hatları yavaşlatmasın.</summary>
public sealed class LaneLimits
{
    private readonly ConcurrentDictionary<string, System.Threading.RateLimiting.RateLimiter> _limiters = new(StringComparer.Ordinal);

    public bool TryAcquire(LaneOptions lane)
    {
        var limiter = _limiters.GetOrAdd(lane.LaneId, _ => new System.Threading.RateLimiting.FixedWindowRateLimiter(
            new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = Math.Max(1, lane.MaxRequestsPerSecond),
                Window = TimeSpan.FromSeconds(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
        using var lease = limiter.AttemptAcquire();
        return lease.IsAcquired;
    }
}

/// <summary>
/// İstek kimliği göndermeyen cihazlar için kısa süreli tekrar bastırma (Master 10.3): aynı hatta aynı kod pencere içinde
/// yeniden gelirse aynı yapay kimlik verilir, böylece ilk kararın yanıtı tekrarlanır ve ikinci hak doğmaz.
/// Bu yalnız yardımcı bir filtredir: pencere içindeki gerçek ikinci okutma da tekrar sayılır (raporlanan sınırlama).
/// </summary>
public sealed class DuplicateFilter(TimeProvider time)
{
    private readonly ConcurrentDictionary<(string Lane, string CodeHash), (string RequestId, long At)> _recent = new();
    private long _lastPrune;

    /// <summary>İstek kimliği ve tekrar olup olmadığı.</summary>
    public (string RequestId, bool Duplicate) Resolve(string laneId, string code, int windowMs)
    {
        var now = time.GetTimestamp();
        var key = (laneId, CodeHash.Of(code));
        Prune(now, windowMs);
        if (windowMs > 0 && _recent.TryGetValue(key, out var hit) && time.GetElapsedTime(hit.At, now).TotalMilliseconds < windowMs)
        {
            return (hit.RequestId, true);
        }

        var id = "auto-" + Guid.CreateVersion7().ToString("N");
        _recent[key] = (id, now);
        return (id, false);
    }

    private void Prune(long now, int windowMs)
    {
        var last = Interlocked.Read(ref _lastPrune);
        if (time.GetElapsedTime(last, now).TotalSeconds < 10 || Interlocked.CompareExchange(ref _lastPrune, now, last) != last)
        {
            return;
        }

        var keep = TimeSpan.FromMilliseconds(Math.Max(windowMs, 60_000));
        foreach (var kv in _recent)
        {
            if (time.GetElapsedTime(kv.Value.At, now) > keep)
            {
                _recent.TryRemove(kv);
            }
        }
    }
}

/// <summary>HTTP kapı komutu gönderici. Zaman aşımı bütçeye bağlıdır; belirsiz durumda yeniden gönderilmez.</summary>
public sealed class GateCommander(IHttpClientFactory factory, TimeProvider time, ILogger<GateCommander> log)
{
    public const string HttpClientName = "gate-commands";

    public async Task<CommandResult> SendAsync(LaneOptions lane, ScanResponse decision, TimeSpan remaining, CancellationToken ct)
    {
        var opt = lane.Command ?? throw new InvalidOperationException("Hatta komut tanımlı değil.");
        var started = time.GetTimestamp();
        var attempts = 0;
        string? lastError = null;
        while (true)
        {
            var left = remaining - time.GetElapsedTime(started);
            if (left <= TimeSpan.FromMilliseconds(10))
            {
                // Süresi geçmiş karar kapı açmaz (Master 10.3).
                return Result(attempts == 0 ? CommandOutcome.Expired : CommandOutcome.NotApplied, null,
                    lastError ?? "Karar bütçesi doldu, komut gönderilmedi.", attempts, started);
            }

            attempts++;
            var timeout = TimeSpan.FromMilliseconds(Math.Min(opt.TimeoutMs, left.TotalMilliseconds));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                using var req = Build(opt, lane, decision);
                using var resp = await factory.CreateClient(HttpClientName)
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                var code = (int)resp.StatusCode;
                return resp.IsSuccessStatusCode
                    ? Result(CommandOutcome.Delivered, code, null, attempts, started)
                    : Result(CommandOutcome.NotApplied, code, $"Cihaz {code} döndü.", attempts, started);
            }
            catch (HttpRequestException e) when (e.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
                or HttpRequestError.SecureConnectionError)
            {
                // Bağlantı kurulamadı: istek cihaza ulaşmadı, kapı açılmadı. Bütçe yetiyorsa yeniden denenebilir.
                lastError = "Bağlantı kurulamadı: " + e.Message;
                if (attempts > opt.ConnectRetries)
                {
                    return Result(CommandOutcome.NotApplied, null, lastError, attempts, started);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Result(CommandOutcome.Unknown, null, $"{timeout.TotalMilliseconds:0} ms içinde yanıt gelmedi.", attempts, started);
            }
            catch (HttpRequestException e)
            {
                // Bağlantı kurulduktan sonra kopma: istek gitmiş olabilir.
                return Result(CommandOutcome.Unknown, null, "Yanıt alınamadı: " + e.Message, attempts, started);
            }
        }
    }

    private CommandResult Result(CommandOutcome o, int? status, string? error, int attempts, long started)
    {
        var r = new CommandResult(o, status, error, attempts, time.GetElapsedTime(started).TotalMilliseconds);
        if (o != CommandOutcome.Delivered)
        {
            log.LogWarning("Kapı komutu: {Outcome} ({Error}), deneme {Attempts}", o, error, attempts);
        }

        return r;
    }

    private static HttpRequestMessage Build(GateCommandOptions opt, LaneOptions lane, ScanResponse d)
    {
        // Kimlikler sistemin ürettiği güvenli karakterlerdir; adreste yine de kaçışlanır.
        string Fill(string s, bool escape)
        {
            string V(string v) => escape ? Uri.EscapeDataString(v) : v;
            return s
                .Replace("{laneId}", V(lane.LaneId), StringComparison.Ordinal)
                .Replace("{grantId}", V(d.GrantId ?? ""), StringComparison.Ordinal)
                .Replace("{attemptId}", V(d.AttemptId), StringComparison.Ordinal)
                .Replace("{direction}", V(lane.Direction.ToString()), StringComparison.Ordinal);
        }

        var req = new HttpRequestMessage(new HttpMethod(opt.Method), Fill(opt.Url, true));
        if (req.Method != HttpMethod.Get && req.Method != HttpMethod.Head)
        {
            var body = opt.BodyTemplate is null
                ? Json.Serialize(new { laneId = lane.LaneId, grantId = d.GrantId, attemptId = d.AttemptId, direction = lane.Direction.ToString(), expiresAt = d.GrantExpiresAt })
                : Fill(opt.BodyTemplate, false);
            req.Content = new StringContent(body, Encoding.UTF8);
            req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(opt.ContentType);
        }

        foreach (var (k, v) in opt.Headers)
        {
            req.Headers.TryAddWithoutValidation(k, v);
        }

        req.Headers.ConnectionClose = false;
        return req;
    }

    /// <summary>Komut istemcisi: vekil yok, yönlendirme izlenmez, bağlantı süresi kısa.</summary>
    public static void Register(IServiceCollection services) =>
        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromMilliseconds(500),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                AutomaticDecompression = DecompressionMethods.None,
            });
}
