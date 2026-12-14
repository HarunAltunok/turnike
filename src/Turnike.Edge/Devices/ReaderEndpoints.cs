using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.Options;
using Turnike.Core;

namespace Turnike.Edge.Devices;

/// <summary>
/// HTTP okuyucu adaptörü (Master 10). İki profil:
/// <list type="bullet">
/// <item><c>POST /api/lanes/{laneId}/scan</c>: JSON, cihaz istek kimliği zorunlu (tam sözleşme).</item>
/// <item><c>GET|POST /api/readers/{laneId}</c>: kodu adreste (?code=), form alanında veya düz metin gövdede gönderen, yanıtı
/// yalnız HTTP durum koduyla anlayan basit okuyucular. İstek kimliği yoksa kısa pencereli tekrar bastırma uygulanır.</item>
/// </list>
/// Her iki profilde: hat bazında anahtar, hat bazında hız sınırı, gövde sınırı, cihaz bekleme sınırına göre karar bütçesi
/// ve hatta tanımlıysa ayrı kapı komutu (bütçe içinde, belirsizlikte yeniden göndermeden).
/// </summary>
public static class ReaderEndpoints
{
    public const int MaxBodyBytes = 16 * 1024;
    public const string ClientTimeoutHeader = "X-Client-Timeout-Ms";

    public static void MapReaderEndpoints(this WebApplication app, EdgeOptions edge)
    {
        var limiters = new ConcurrentDictionary<string, RateLimiter>(StringComparer.Ordinal);
        var lanes = edge.Lanes.ToDictionary(l => l.LaneId, StringComparer.Ordinal);
        var filter = LaneFilter(edge, lanes, limiters);

        var device = app.MapGroup("/api/lanes/{laneId}").AddEndpointFilter(filter).WithMetadata(new BodyLimit(MaxBodyBytes));

        device.MapPost("/scan", async (string laneId, ScanRequest req, HttpContext http, AccessController c, GateCommander commander,
            DeviceHealth health, TimeProvider time, CancellationToken ct) =>
        {
            var arrival = time.GetTimestamp();
            try
            {
                var resp = await ScanAndCommandAsync(laneId, req, arrival, http, edge, lanes, c, commander, health, time, ct);
                return Results.Ok(resp);
            }
            catch (EdgeRequestException e)
            {
                return Results.Json(new { error = e.Message }, statusCode: e.StatusCode);
            }
        });

        device.MapPost("/passage", async (string laneId, PassageRequest req, AccessController c, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await c.PassageAsync(laneId, req, ct));
            }
            catch (EdgeRequestException e)
            {
                return Results.Json(new { error = e.Message }, statusCode: e.StatusCode);
            }
        });

        device.MapPost("/grants/{grantId}/not-applied", async (string laneId, string grantId, AccessController c, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(new { status = await c.GrantNotAppliedAsync(laneId, grantId, ct) });
            }
            catch (EdgeRequestException e)
            {
                return Results.Json(new { error = e.Message }, statusCode: e.StatusCode);
            }
        });

        app.MapMethods("/api/readers/{laneId}", ["GET", "POST"], async (string laneId, HttpContext http, AccessController c,
                GateCommander commander, DeviceHealth health, DuplicateFilter dupes, TimeProvider time, CancellationToken ct) =>
            {
                var arrival = time.GetTimestamp();
                var lane = lanes[laneId]; // filtre bilinmeyen hattı zaten reddetti
                string? code;
                try
                {
                    code = await ReadSimpleCodeAsync(http.Request, ct);
                }
                catch (EdgeRequestException e)
                {
                    return Results.Text($"ERROR {e.Message}\n", "text/plain", Encoding.UTF8, e.StatusCode);
                }

                if (string.IsNullOrEmpty(code))
                {
                    return Results.Text("ERROR code\n", "text/plain", Encoding.UTF8, 400);
                }

                var rid = http.Request.Query["rid"].ToString();
                if (string.IsNullOrEmpty(rid))
                {
                    rid = http.Request.Headers["X-Request-Id"].ToString();
                }

                if (string.IsNullOrEmpty(rid))
                {
                    var (id, duplicate) = dupes.Resolve(laneId, code, lane.DuplicateSuppressMs);
                    rid = id;
                    if (duplicate)
                    {
                        health.Suppressed(laneId);
                    }
                }

                try
                {
                    var r = await ScanAndCommandAsync(laneId, new ScanRequest(rid, code), arrival, http, edge, lanes, c, commander, health, time, ct);
                    return r.Open
                        ? Results.Text($"OPEN\n{r.Message}\n", "text/plain", Encoding.UTF8, lane.SimpleReader.OpenStatus)
                        : Results.Text($"DENY {r.Reason}\n{r.Message}\n", "text/plain", Encoding.UTF8, lane.SimpleReader.DenyStatus);
                }
                catch (EdgeRequestException e)
                {
                    return Results.Text($"ERROR {e.Message}\n", "text/plain", Encoding.UTF8, e.StatusCode);
                }
            })
            .AddEndpointFilter(filter)
            .WithMetadata(new BodyLimit(MaxBodyBytes));
    }

    private static async Task<ScanResponse> ScanAndCommandAsync(string laneId, ScanRequest req, long arrival, HttpContext http, EdgeOptions edge,
        Dictionary<string, LaneOptions> lanes, AccessController c, GateCommander commander, DeviceHealth health, TimeProvider time,
        CancellationToken ct)
    {
        var lane = lanes[laneId];
        var budget = ClientBudget(http.Request, edge.ClientBudgetMarginMs);
        var resp = await c.ScanAsync(laneId, req, arrival, ct, budget);

        // Tekrar eden istek yeni komut üretmez; aynı iznin iki fiziksel komutu olmaz (Master 10.2 "Komut").
        if (lane.Command is null || !resp.Open || resp.Replayed)
        {
            return resp;
        }

        var effective = Math.Min(lane.DeadlineMs, budget ?? int.MaxValue);
        var remaining = TimeSpan.FromMilliseconds(effective) - time.GetElapsedTime(arrival);
        // İstemci bağlantıyı kapatsa da komut sonucu kaydedilmeli: istek iptali komutu yarıda bırakmaz.
        var result = await commander.SendAsync(lane, resp, remaining, CancellationToken.None);
        health.Command(laneId, result);
        return await c.ResolveCommandAsync(resp, result, CancellationToken.None);
    }

    /// <summary>Cihazın bildirdiği bekleme sınırından ağ payı düşülür. Geçersiz değer yok sayılır.</summary>
    public static int? ClientBudget(HttpRequest request, int marginMs)
    {
        var raw = request.Headers[ClientTimeoutHeader].ToString();
        return int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ms) && ms > 0
            ? Math.Max(1, ms - marginMs)
            : null;
    }

    /// <summary>Kod: ?code=, form alanı "code" veya düz metin gövde. Okuyucuların eklediği satır sonu kırpılır, başka bir şey değil.</summary>
    public static async Task<string?> ReadSimpleCodeAsync(HttpRequest request, CancellationToken ct)
    {
        var q = request.Query["code"].ToString();
        if (!string.IsNullOrEmpty(q))
        {
            return TrimLineEnd(q);
        }

        if (!HttpMethods.IsPost(request.Method))
        {
            return null;
        }

        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(ct);
            return TrimLineEnd(form["code"].ToString());
        }

        // Uzunluk bildirmeyen (parçalı) gövde de sınırlı okunur.
        var buffer = new byte[MaxBodyBytes + 1];
        var total = 0;
        int n;
        while (total < buffer.Length && (n = await request.Body.ReadAsync(buffer.AsMemory(total), ct)) > 0)
        {
            total += n;
        }

        if (total > MaxBodyBytes)
        {
            throw new EdgeRequestException(413, "İstek gövdesi çok büyük.");
        }

        try
        {
            return TrimLineEnd(new UTF8Encoding(false, true).GetString(buffer, 0, total));
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static string TrimLineEnd(string s) => s.TrimEnd('\r', '\n');

    private static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> LaneFilter(
        EdgeOptions edge, Dictionary<string, LaneOptions> lanes, ConcurrentDictionary<string, RateLimiter> limiters) =>
        async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            var laneId = http.GetRouteValue("laneId") as string ?? "";
            var simple = http.Request.Path.StartsWithSegments("/api/readers", StringComparison.Ordinal);
            if (!lanes.TryGetValue(laneId, out var lane))
            {
                return Error(simple, 404, $"Bilinmeyen hat '{laneId}'.");
            }

            var health = http.RequestServices.GetRequiredService<DeviceHealth>();

            // Kestrel uç meta verisiyle gövdeyi zaten sınırlar; bildirilen uzunluk baştan da reddedilir.
            if (http.Request.ContentLength > MaxBodyBytes)
            {
                return Error(simple, 413, "İstek gövdesi çok büyük.");
            }

            // Hat anahtarı varsa yalnız o geçer; yoksa genel cihaz anahtarı. İkisi de boşsa (geliştirme) açık.
            var expected = !string.IsNullOrEmpty(lane.DeviceKey) ? lane.DeviceKey : edge.DeviceKey;
            if (!string.IsNullOrEmpty(expected))
            {
                var given = http.Request.Headers["X-Device-Key"].ToString();
                if (given.Length == 0 && simple && lane.SimpleReader.AllowQueryKey && !string.IsNullOrEmpty(lane.DeviceKey))
                {
                    given = http.Request.Query["k"].ToString();
                }

                if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected)))
                {
                    health.AuthFailed(laneId);
                    return Error(simple, 401, "Yetkisiz");
                }
            }

            var limiter = limiters.GetOrAdd(laneId, _ => new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
            {
                PermitLimit = Math.Max(1, lane.MaxRequestsPerSecond),
                Window = TimeSpan.FromSeconds(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
            using var lease = limiter.AttemptAcquire();
            if (!lease.IsAcquired)
            {
                health.RateLimited(laneId);
                return Error(simple, 429, "Hat için istek sınırı aşıldı.");
            }

            health.Contact(laneId);
            return await next(ctx);
        };

    private static IResult Error(bool simple, int status, string message) =>
        simple ? Results.Text($"ERROR {message}\n", "text/plain", Encoding.UTF8, status) : Results.Json(new { error = message }, statusCode: status);

    private sealed class BodyLimit(long max) : IRequestSizeLimitMetadata
    {
        public long? MaxRequestBodySize => max;
    }
}
