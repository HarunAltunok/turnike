using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using Turnike.Cloud.Data;
using Turnike.Core;
using Turnike.Core.Security;

namespace Turnike.Cloud.Integration;

/// <summary>Abone olunabilen bildirim kategorileri. Olay türü "kategori.ayrıntı" biçimindedir (ör. pass.decision).</summary>
public static class WebhookCategories
{
    public const string Pass = "pass";
    public const string Ticket = "ticket";
    public const string List = "list";
    public const string Review = "review";
    public const string Authority = "authority";
    public const string Alarm = "alarm";
    public const string Ping = "ping";

    public static readonly IReadOnlyList<string> All = [Pass, Ticket, List, Review, Authority, Alarm];

    public static bool IsKnown(string c) => All.Contains(c, StringComparer.Ordinal);
}

public static class DeliveryStatus
{
    public const string Pending = "pending";
    public const string Sending = "sending";
    public const string Delivered = "delivered";

    /// <summary>Kalıcı hata (alıcı 4xx döndü): tekrar denenmez, yetkili yeniden teslim edebilir.</summary>
    public const string Failed = "failed";

    /// <summary>Deneme sınırı doldu.</summary>
    public const string Dead = "dead";

    /// <summary>Hedef kapalıyken oluşan teslimat.</summary>
    public const string Skipped = "skipped";
}

public sealed record WebhookEndpointDto(Guid EndpointId, string Url, IReadOnlyList<string> Categories, IReadOnlyList<string>? Exhibitions,
    int SecretVersion, bool Enabled, DateTimeOffset CreatedAt, string? CreatedBy, DeliveryCounts Deliveries);

public sealed record DeliveryCounts(int Pending, int Delivered, int Failed, int Dead);

public sealed record CreatedWebhook(WebhookEndpointDto Endpoint, string Secret);

public sealed record CreateWebhookRequest(string Url, List<string> Categories, List<string>? Exhibitions = null, string? TenantId = null);

public sealed record WebhookDeliveryDto(Guid DeliveryId, Guid EndpointId, Guid EventId, string Category, string Type, string? ExhibitionId,
    string Status, int Attempts, DateTimeOffset NextAttemptAt, DateTimeOffset? LastAttemptAt, int? LastStatusCode, string? LastError,
    DateTimeOffset CreatedAt, DateTimeOffset? DeliveredAt);

/// <summary>
/// Webhook gizli anahtarları veritabanında AES-256-GCM ile şifrelenir (anahtar dosyası veritabanından ayrı tutulur).
/// Biçim: <c>v1:&lt;base64(nonce|şifreli|etiket)&gt;</c>; geliştirmede açıkça izin verilirse <c>plain:&lt;anahtar&gt;</c>.
/// </summary>
public sealed class WebhookSecretProtector
{
    private readonly byte[]? _key;
    private readonly bool _allowPlain;

    public WebhookSecretProtector(IOptions<CloudOptions> options)
    {
        var o = options.Value.Webhooks;
        _allowPlain = o.AllowPlaintextSecrets;
        if (!string.IsNullOrEmpty(o.SecretKeyPath))
        {
            _key = Convert.FromBase64String(File.ReadAllText(o.SecretKeyPath).Trim());
            if (_key.Length != 32)
            {
                throw new InvalidOperationException("Cloud:Webhooks:SecretKeyPath 32 baytlık (base64) anahtar içermeli.");
            }
        }
        else if (!_allowPlain)
        {
            throw new InvalidOperationException(
                "Cloud:Webhooks:SecretKeyPath tanımlı değil. 'turnike-tool backup keygen --out <dosya>' ile anahtar üretin " +
                "(yalnız geliştirmede Cloud:Webhooks:AllowPlaintextSecrets=true).");
        }
    }

    public string Protect(string secret) => Protect(secret, "turnike-webhook-v1");

    public string Unprotect(string stored) => Unprotect(stored, "turnike-webhook-v1");

    /// <param name="purpose">Ek doğrulama verisi: bir amaç için şifrelenen değer başka amaçla çözülemez
    /// (webhook sırrı imza anahtarı yerine konamaz).</param>
    public string Protect(string secret, string purpose)
    {
        if (_key is null)
        {
            return "plain:" + secret;
        }

        var nonce = RandomNumberGenerator.GetBytes(12);
        var plain = Encoding.UTF8.GetBytes(secret);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(_key, 16))
        {
            gcm.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(purpose));
        }

        return "v1:" + Convert.ToBase64String([.. nonce, .. cipher, .. tag]);
    }

    public string Unprotect(string stored, string purpose)
    {
        if (stored.StartsWith("plain:", StringComparison.Ordinal))
        {
            // Şifreleme anahtarı sonradan eklendiyse eski düz kayıt okunmaya devam eder; anahtar yenilemede şifreliye geçer.
            return stored["plain:".Length..];
        }

        if (!stored.StartsWith("v1:", StringComparison.Ordinal) || _key is null)
        {
            throw new InvalidOperationException("Webhook gizli anahtarı çözülemiyor (şifreleme anahtarı eksik veya biçim tanınmıyor).");
        }

        var data = Convert.FromBase64String(stored[3..]);
        var nonce = data.AsSpan(0, 12);
        var cipher = data.AsSpan(12, data.Length - 28);
        var tag = data.AsSpan(data.Length - 16);
        var plain = new byte[cipher.Length];
        using var gcm = new AesGcm(_key, 16);
        gcm.Decrypt(nonce, cipher, tag, plain, Encoding.UTF8.GetBytes(purpose));
        return Encoding.UTF8.GetString(plain);
    }
}

/// <summary>
/// İşlemsel giden kutusu: bildirim, onu doğuran değişiklikle aynı işlemde yazılır. Değişiklik geri alınırsa
/// bildirim de yoktur; işlem kalıcıysa gönderici en az bir kez teslim eder (Master 13.3).
/// Webhook erişilemezliği hiçbir zaman kapı kararını veya veri kabulünü etkilemez.
/// </summary>
public sealed class WebhookOutbox
{
    private readonly List<(Guid Id, string[] Categories, string[]? Exhibitions)> _targets;
    private readonly string _tenantId;

    private WebhookOutbox(string tenantId, List<(Guid, string[], string[]?)> targets)
    {
        _tenantId = tenantId;
        _targets = targets;
    }

    public bool IsEmpty => _targets.Count == 0;

    public static async Task<WebhookOutbox> LoadAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, CancellationToken ct, Guid? only = null)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT endpoint_id, categories, exhibitions FROM webhook_endpoints
            WHERE tenant_id=$1 AND ($2::uuid IS NULL OR endpoint_id=$2)
            """, conn, tx);
        cmd.Parameters.AddWithValue(tenantId);
        cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid, (object?)only ?? DBNull.Value);
        var list = new List<(Guid, string[], string[]?)>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add((r.GetGuid(0), r.GetFieldValue<string[]>(1), r.IsDBNull(2) ? null : r.GetFieldValue<string[]>(2)));
        }

        return new WebhookOutbox(tenantId, list);
    }

    /// <summary>Kısayol: hedefleri yükler ve tek olay yazar.</summary>
    public static async Task EnqueueOnceAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, string type, string? exhibitionId,
        object data, DateTimeOffset now, CancellationToken ct)
    {
        var outbox = await LoadAsync(conn, tx, tenantId, ct);
        await outbox.EnqueueAsync(conn, tx, type, exhibitionId, data, now, ct);
    }

    /// <summary>Olayı ilgili her hedef için ayrı teslimat olarak yazar. Olay kimliği tüm hedeflerde aynıdır.</summary>
    public async Task EnqueueAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string type, string? exhibitionId, object data,
        DateTimeOffset now, CancellationToken ct, bool includeDisabledFor = false)
    {
        var category = type.Split('.')[0];
        var matches = _targets.Where(t => (category == WebhookCategories.Ping || t.Categories.Contains(category))
            && (t.Exhibitions is null || (exhibitionId is not null && t.Exhibitions.Contains(exhibitionId)))).ToList();
        if (matches.Count == 0)
        {
            return;
        }

        var eventId = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new
        {
            id = eventId,
            type,
            tenantId = _tenantId,
            exhibitionId,
            occurredAt = now,
            data,
        }, Json.Options);

        var batch = new NpgsqlBatch(conn, tx);
        foreach (var (id, _, _) in matches)
        {
            var c = new NpgsqlBatchCommand("""
                INSERT INTO webhook_deliveries(delivery_id, tenant_id, endpoint_id, event_id, category, exhibition_id, payload, status, next_attempt_at)
                SELECT $1,$2,$3,$4,$5,$6,$7, CASE WHEN e.enabled THEN 'pending' ELSE 'skipped' END, now()
                FROM webhook_endpoints e WHERE e.endpoint_id=$3
                """);
            c.Parameters.AddWithValue(Guid.NewGuid());
            c.Parameters.AddWithValue(_tenantId);
            c.Parameters.AddWithValue(id);
            c.Parameters.AddWithValue(eventId);
            c.Parameters.AddWithValue(type);
            c.Parameters.AddWithValue((object?)exhibitionId ?? DBNull.Value);
            c.Parameters.AddWithValue(payload);
            batch.BatchCommands.Add(c);
        }

        var due = new NpgsqlBatchCommand("""
            INSERT INTO webhook_due(tenant_id, next_at) VALUES($1, now())
            ON CONFLICT(tenant_id) DO UPDATE SET next_at = LEAST(webhook_due.next_at, excluded.next_at)
            """);
        due.Parameters.AddWithValue(_tenantId);
        batch.BatchCommands.Add(due);
        await batch.ExecuteNonQueryAsync(ct);
        await batch.DisposeAsync();
    }
}

/// <summary>Webhook hedef yönetimi (firma yöneticisi) ve teslimat geçmişi.</summary>
public sealed class WebhookStore(CloudDb db, WebhookSecretProtector protector, IOptions<CloudOptions> options, TimeProvider time)
{
    private readonly WebhookOptions _o = options.Value.Webhooks;

    public async Task<CreatedWebhook> CreateAsync(string tenantId, CreateWebhookRequest r, string actor, CancellationToken ct)
    {
        ValidateUrl(r.Url);
        var categories = (r.Categories ?? []).Distinct(StringComparer.Ordinal).ToArray();
        Require(categories.Length > 0 && categories.All(WebhookCategories.IsKnown),
            "categories en az bir değer içermeli: " + string.Join(", ", WebhookCategories.All));
        var secret = "whsec_" + Secrets.NewToken();
        var id = Guid.NewGuid();
        await using var t = await db.BeginAsync(tenantId, ct);
        if (r.Exhibitions is { Count: > 0 })
        {
            foreach (var ex in r.Exhibitions)
            {
                Require(await t.ScalarAsync<long>("SELECT count(*) FROM exhibitions WHERE exhibition_id=$1", ct, ex) == 1, $"Etkinlik bulunamadı: {ex}");
            }
        }

        await t.ExecAsync("""
            INSERT INTO webhook_endpoints(endpoint_id, tenant_id, url, categories, exhibitions, secret, secret_version, created_by)
            VALUES($1,$2,$3,$4,$5,$6,1,$7)
            """, ct, id, tenantId, r.Url, categories, r.Exhibitions is { Count: > 0 } ? r.Exhibitions.ToArray() : DBNull.Value,
            protector.Protect(secret), actor);
        await t.CommitAsync(ct);
        return new CreatedWebhook((await ListAsync(tenantId, ct)).Single(e => e.EndpointId == id), secret);
    }

    public async Task<List<WebhookEndpointDto>> ListAsync(string tenantId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        await using var cmd = t.Command("""
            SELECT e.endpoint_id, e.url, e.categories, e.exhibitions, e.secret_version, e.enabled, e.created_at, e.created_by,
                count(*) FILTER (WHERE d.status IN ('pending','sending')), count(*) FILTER (WHERE d.status='delivered'),
                count(*) FILTER (WHERE d.status='failed'), count(*) FILTER (WHERE d.status='dead')
            FROM webhook_endpoints e LEFT JOIN webhook_deliveries d ON d.endpoint_id = e.endpoint_id
            GROUP BY e.endpoint_id ORDER BY e.created_at
            """);
        var list = new List<WebhookEndpointDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new WebhookEndpointDto(r.GetGuid(0), r.GetString(1), r.GetFieldValue<string[]>(2),
                r.IsDBNull(3) ? null : r.GetFieldValue<string[]>(3), r.GetInt32(4), r.GetBoolean(5), r.GetFieldValue<DateTimeOffset>(6),
                r.IsDBNull(7) ? null : r.GetString(7),
                new DeliveryCounts((int)r.GetInt64(8), (int)r.GetInt64(9), (int)r.GetInt64(10), (int)r.GetInt64(11))));
        }

        return list;
    }

    public async Task SetEnabledAsync(string tenantId, Guid endpointId, bool enabled, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        Found(await t.ExecAsync("UPDATE webhook_endpoints SET enabled=$2 WHERE endpoint_id=$1", ct, endpointId, enabled));
        await t.CommitAsync(ct);
    }

    public async Task DeleteAsync(string tenantId, Guid endpointId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        Found(await t.ExecAsync("DELETE FROM webhook_endpoints WHERE endpoint_id=$1", ct, endpointId));
        await t.CommitAsync(ct);
    }

    /// <summary>Yeni gizli anahtar; eski anahtar geçiş süresince ikinci imza olarak gönderilmeye devam eder.</summary>
    public async Task<(string Secret, int Version, DateTimeOffset PreviousValidUntil)> RotateSecretAsync(string tenantId, Guid endpointId, CancellationToken ct)
    {
        var secret = "whsec_" + Secrets.NewToken();
        var until = time.GetUtcNow().AddHours(_o.PreviousSecretGraceHours);
        await using var t = await db.BeginAsync(tenantId, ct);
        var version = await t.ScalarAsync<int?>("""
            UPDATE webhook_endpoints SET previous_secret = secret, previous_valid_until = $3, secret = $2, secret_version = secret_version + 1
            WHERE endpoint_id=$1 RETURNING secret_version
            """, ct, endpointId, protector.Protect(secret), until) ?? throw new CloudRequestException(404, "Webhook bulunamadı.");
        await t.CommitAsync(ct);
        return (secret, version, until);
    }

    public async Task<List<WebhookDeliveryDto>> DeliveriesAsync(string tenantId, Guid? endpointId, string? status, int limit, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        await using var cmd = t.Command("""
            SELECT delivery_id, endpoint_id, event_id, category, exhibition_id, status, attempts, next_attempt_at, last_attempt_at,
                last_status_code, last_error, created_at, delivered_at
            FROM webhook_deliveries
            WHERE ($1::uuid IS NULL OR endpoint_id=$1) AND ($2::text IS NULL OR status=$2)
            ORDER BY created_at DESC, delivery_id LIMIT $3
            """, (object?)endpointId ?? DBNull.Value, (object?)status ?? DBNull.Value, Math.Clamp(limit, 1, 500));
        cmd.Parameters[0].NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid;
        cmd.Parameters[1].NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text;
        var list = new List<WebhookDeliveryDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var type = r.GetString(3);
            list.Add(new WebhookDeliveryDto(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), type.Split('.')[0], type,
                r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetInt32(6), r.GetFieldValue<DateTimeOffset>(7),
                r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8), r.IsDBNull(9) ? null : r.GetInt32(9),
                r.IsDBNull(10) ? null : r.GetString(10), r.GetFieldValue<DateTimeOffset>(11), r.IsDBNull(12) ? null : r.GetFieldValue<DateTimeOffset>(12)));
        }

        return list;
    }

    /// <summary>Yetkili yeniden teslim: başarısız, ölü, atlanmış veya teslim edilmiş bildirim aynı olay kimliğiyle yeniden kuyruğa girer.</summary>
    public async Task RedeliverAsync(string tenantId, Guid deliveryId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        Found(await t.ExecAsync("""
            UPDATE webhook_deliveries SET status='pending', attempts=0, next_attempt_at=now(), last_error=NULL
            WHERE delivery_id=$1 AND status <> 'sending'
            """, ct, deliveryId));
        await t.ExecAsync("""
            INSERT INTO webhook_due(tenant_id, next_at) VALUES($1, now())
            ON CONFLICT(tenant_id) DO UPDATE SET next_at = LEAST(webhook_due.next_at, excluded.next_at)
            """, ct, tenantId);
        await t.CommitAsync(ct);
    }

    /// <summary>Bağlantı denemesi: yalnız bu hedefe "ping" bildirimi.</summary>
    public async Task PingAsync(string tenantId, Guid endpointId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        var outbox = await WebhookOutbox.LoadAsync(t.Connection, t.Transaction, tenantId, ct, endpointId);
        if (outbox.IsEmpty)
        {
            throw new CloudRequestException(404, "Webhook bulunamadı.");
        }

        await outbox.EnqueueAsync(t.Connection, t.Transaction, "ping", null, new { message = "Turnike webhook bağlantı denemesi" }, time.GetUtcNow(), ct);
        await t.CommitAsync(ct);
    }

    private void ValidateUrl(string url)
    {
        Require(Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || (_o.AllowInsecureUrls && u.Scheme == Uri.UriSchemeHttp)),
            _o.AllowInsecureUrls ? "url http(s) olmalı." : "url https olmalı.");
        Require(string.IsNullOrEmpty(u!.UserInfo), "url kullanıcı bilgisi içeremez.");
        Require(url.Length <= 2048, "url çok uzun.");
        if (!_o.AllowPrivateNetworks && IPAddress.TryParse(u.Host.Trim('[', ']'), out var ip))
        {
            Require(!WebhookNetwork.IsPrivate(ip), "url özel veya yerel ağ adresine işaret ediyor.");
        }
    }

    private static void Found(int rows)
    {
        if (rows == 0)
        {
            throw new CloudRequestException(404, "Bulunamadı.");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new CloudRequestException(400, message);
        }
    }
}

/// <summary>SSRF koruması: teslimat bağlantısı kurulurken çözülen adres özel/yerel ağdaysa bağlanılmaz (DNS yeniden bağlamaya karşı).</summary>
public static class WebhookNetwork
{
    public const string ClientName = "turnike-webhooks";

    public static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.Broadcast))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] is 0 or 10 or 127 || b[0] >= 224
                || (b[0] == 100 && b[1] is >= 64 and <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                || (b[0] == 198 && b[1] is 18 or 19);
        }

        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6UniqueLocal;
    }

    public static void AddWebhookClientFor(this IServiceCollection services, WebhookOptions o)
    {
        services.AddHttpClient(ClientName, c =>
            {
                c.Timeout = TimeSpan.FromSeconds(o.TimeoutSeconds);
                c.DefaultRequestHeaders.UserAgent.ParseAdd("Turnike-Webhooks/1");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromSeconds(Math.Min(5, o.TimeoutSeconds)),
                ConnectCallback = async (ctx, ct) =>
                {
                    var addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct).ConfigureAwait(false);
                    var allowed = addresses.Where(a => o.AllowPrivateNetworks || !IsPrivate(a)).ToArray();
                    if (allowed.Length == 0)
                    {
                        throw new HttpRequestException($"Hedef adres özel veya yerel ağda ({ctx.DnsEndPoint.Host}); teslim edilmedi.");
                    }

                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(allowed, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                },
            });
    }
}

/// <summary>
/// Teslim edici. Kuyruktan sıradaki bildirimleri kiralayarak alır (birden çok bulut örneği güvenle çalışır),
/// imzalar ve gönderir. 2xx başarı; 408/429/5xx ve ağ hataları artan aralıkla tekrar; diğer 4xx kalıcı hata.
/// Zamanlama veritabanı saatiyle yapılır.
/// </summary>
public sealed class WebhookDispatcher(CloudDb db, IHttpClientFactory http, WebhookSecretProtector protector, IOptions<CloudOptions> options,
    TimeProvider time, ILogger<WebhookDispatcher> log) : BackgroundService
{
    private static readonly TimeSpan[] DefaultBackoff =
    [
        TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30), TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(4),
    ];

    private readonly WebhookOptions _o = options.Value.Webhooks;
    private DateTimeOffset _lastSweep = DateTimeOffset.MinValue;
    private DateTimeOffset _lastCleanup = DateTimeOffset.MinValue;

    private TimeSpan[] Backoff => _o.BackoffSeconds is { Length: > 0 } b ? b.Select(x => TimeSpan.FromSeconds(x)).ToArray() : DefaultBackoff;

    public TimeSpan BackoffFor(int attempts) => Backoff[Math.Clamp(attempts - 1, 0, Backoff.Length - 1)];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException or TimeoutException)
            {
                log.LogWarning(e, "Webhook gönderici turu başarısız; tekrar denenecek.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(_o.PollMilliseconds), time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Bir tur: zamanı gelmiş firmaların bekleyen bildirimlerini gönderir. Gönderilen teslimat sayısını döndürür.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var sweep = time.GetUtcNow() - _lastSweep > TimeSpan.FromSeconds(30);
        var tenants = new List<string>();
        await using (var conn = await db.OpenDirectoryAsync(ct))
        await using (var cmd = new NpgsqlCommand(
            // Ara sıra bütün firmalar taranır: ipucu satırı bir yarışta silinse bile bekleyen bildirim kalmaz.
            sweep ? "SELECT tenant_id FROM tenants WHERE disabled_at IS NULL" : "SELECT tenant_id FROM webhook_due WHERE next_at <= now()", conn))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                tenants.Add(r.GetString(0));
            }
        }

        if (sweep)
        {
            _lastSweep = time.GetUtcNow();
        }

        var sent = 0;
        foreach (var tenant in tenants)
        {
            sent += await ProcessTenantAsync(tenant, ct).ConfigureAwait(false);
        }

        if (sweep && time.GetUtcNow() - _lastCleanup > TimeSpan.FromHours(1))
        {
            _lastCleanup = time.GetUtcNow();
            foreach (var tenant in tenants)
            {
                await CleanupAsync(tenant, ct).ConfigureAwait(false);
            }
        }

        return sent;
    }

    private sealed record Claimed(Guid DeliveryId, Guid EndpointId, Guid EventId, string Type, string Payload, int Attempts);

    private sealed record Target(string Url, string Secret, int Version, string? Previous, DateTimeOffset? PreviousUntil);

    private async Task<int> ProcessTenantAsync(string tenantId, CancellationToken ct)
    {
        var lease = TimeSpan.FromSeconds((_o.TimeoutSeconds * 3) + 10);
        var claimed = new List<Claimed>();
        var targets = new Dictionary<Guid, Target>();
        await using (var t = await db.BeginAsync(tenantId, ct))
        {
            // Kiralama: "sending" süresi dolmuşsa (süreç çöktü) yeniden alınır; en az bir kez teslim.
            await using (var cmd = t.Command("""
                UPDATE webhook_deliveries d SET status='sending', attempts = d.attempts + 1, last_attempt_at = now(),
                    next_attempt_at = now() + $1::interval
                WHERE d.delivery_id IN (
                    SELECT delivery_id FROM webhook_deliveries
                    WHERE status IN ('pending','sending') AND next_attempt_at <= now()
                    ORDER BY next_attempt_at, created_at LIMIT 50 FOR UPDATE SKIP LOCKED)
                RETURNING d.delivery_id, d.endpoint_id, d.event_id, d.category, d.payload, d.attempts
                """, lease))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                while (await r.ReadAsync(ct))
                {
                    claimed.Add(new Claimed(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetString(3), r.GetString(4), r.GetInt32(5)));
                }
            }

            if (claimed.Count > 0)
            {
                await using var ep = t.Command("""
                    SELECT endpoint_id, url, secret, secret_version, previous_secret, previous_valid_until, enabled
                    FROM webhook_endpoints WHERE endpoint_id = ANY($1)
                    """, claimed.Select(c => c.EndpointId).Distinct().ToArray());
                await using var r = await ep.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    if (r.GetBoolean(6))
                    {
                        targets[r.GetGuid(0)] = new Target(r.GetString(1), r.GetString(2), r.GetInt32(3),
                            r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5));
                    }
                }
            }

            await t.CommitAsync(ct);
        }

        var results = new System.Collections.Concurrent.ConcurrentBag<(Claimed C, string Status, int? Code, string? Error)>();
        await Parallel.ForEachAsync(claimed, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (c, token) =>
        {
            if (!targets.TryGetValue(c.EndpointId, out var target))
            {
                results.Add((c, DeliveryStatus.Skipped, null, "Hedef kapalı."));
                return;
            }

            results.Add(await SendAsync(c, target, token).ConfigureAwait(false));
        }).ConfigureAwait(false);

        if (claimed.Count == 0 && targets.Count == 0)
        {
            await RefreshDueAsync(tenantId, ct).ConfigureAwait(false);
            return 0;
        }

        await using (var t = await db.BeginAsync(tenantId, ct))
        {
            var batch = new NpgsqlBatch(t.Connection, t.Transaction);
            foreach (var (c, status, code, error) in results)
            {
                var final = status;
                string next = "now()";
                if (status == DeliveryStatus.Pending)
                {
                    if (c.Attempts >= _o.MaxAttempts)
                    {
                        final = DeliveryStatus.Dead;
                    }
                    else
                    {
                        // ±10% sapma: aynı anda düşen alıcıya topluca yüklenilmez.
                        var wait = BackoffFor(c.Attempts) * (0.9 + (Random.Shared.NextDouble() * 0.2));
                        next = $"now() + interval '{(int)wait.TotalMilliseconds} milliseconds'";
                    }
                }

                var cmd = new NpgsqlBatchCommand($"""
                    UPDATE webhook_deliveries SET status=$2, last_status_code=$3, last_error=$4, next_attempt_at={next},
                        delivered_at = CASE WHEN $2='delivered' THEN now() ELSE delivered_at END
                    WHERE delivery_id=$1 AND status='sending'
                    """);
                cmd.Parameters.AddWithValue(c.DeliveryId);
                cmd.Parameters.AddWithValue(final);
                cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Integer, (object?)code ?? DBNull.Value);
                cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)error ?? DBNull.Value);
                batch.BatchCommands.Add(cmd);
                if (final is DeliveryStatus.Dead or DeliveryStatus.Failed)
                {
                    log.LogWarning("Webhook teslim edilemedi ({Status}): teslimat {Delivery}, olay {Type}, son hata {Error}", final, c.DeliveryId, c.Type, error);
                }
            }

            if (batch.BatchCommands.Count > 0)
            {
                await batch.ExecuteNonQueryAsync(ct);
            }

            await batch.DisposeAsync();
            await t.CommitAsync(ct);
        }

        await RefreshDueAsync(tenantId, ct).ConfigureAwait(false);
        return results.Count(r => r.Status == DeliveryStatus.Delivered);
    }

    private async Task<(Claimed, string, int?, string?)> SendAsync(Claimed c, Target target, CancellationToken ct)
    {
        try
        {
            var body = Encoding.UTF8.GetBytes(c.Payload);
            var secrets = new List<string> { protector.Unprotect(target.Secret) };
            if (target.Previous is not null && target.PreviousUntil > time.GetUtcNow())
            {
                secrets.Add(protector.Unprotect(target.Previous));
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, target.Url) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            request.Headers.Add(WebhookSignature.DeliveryHeader, c.DeliveryId.ToString());
            request.Headers.Add(WebhookSignature.EventHeader, c.EventId.ToString());
            request.Headers.Add(WebhookSignature.CategoryHeader, c.Type);
            request.Headers.Add(WebhookSignature.KeyVersionHeader, target.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
            request.Headers.Add(WebhookSignature.Header, WebhookSignature.HeaderValue(time.GetUtcNow().ToUnixTimeSeconds(), body, [.. secrets]));
            using var response = await http.CreateClient(WebhookNetwork.ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (code is >= 200 and < 300)
            {
                return (c, DeliveryStatus.Delivered, code, null);
            }

            var transient = code is 408 or 425 or 429 or >= 500;
            return (c, transient ? DeliveryStatus.Pending : DeliveryStatus.Failed, code, $"HTTP {code}");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or SocketException)
        {
            return (c, DeliveryStatus.Pending, null, e.Message.Length > 500 ? e.Message[..500] : e.Message);
        }
        catch (Exception e) when (e is CryptographicException or FormatException or InvalidOperationException)
        {
            return (c, DeliveryStatus.Failed, null, "İmzalanamadı: " + e.Message);
        }
    }

    /// <summary>Saklama: sonuçlanmış teslimatlar ve süresi dolan istek anahtarları silinir (bekleyenlere dokunulmaz).</summary>
    private async Task CleanupAsync(string tenantId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        var deliveries = await t.ExecAsync("""
            DELETE FROM webhook_deliveries WHERE status IN ('delivered','failed','dead','skipped') AND created_at < now() - $1::interval
            """, ct, TimeSpan.FromDays(_o.RetentionDays));
        var requests = await t.ExecAsync("DELETE FROM integration_requests WHERE created_at < now() - $1::interval", ct,
            TimeSpan.FromHours(options.Value.Integration.IdempotencyHours));
        await t.CommitAsync(ct);
        if (deliveries + requests > 0)
        {
            log.LogInformation("Saklama: {Deliveries} teslimat, {Requests} istek anahtarı silindi ({Tenant}).", deliveries, requests, tenantId);
        }
    }

    private async Task RefreshDueAsync(string tenantId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        var next = await t.ScalarAsync<DateTime?>(
            "SELECT min(next_attempt_at) FROM webhook_deliveries WHERE status IN ('pending','sending')", ct);
        if (next is null)
        {
            await t.ExecAsync("DELETE FROM webhook_due WHERE tenant_id=$1", ct, tenantId);
        }
        else
        {
            await t.ExecAsync("UPDATE webhook_due SET next_at=$2 WHERE tenant_id=$1", ct, tenantId, next.Value);
        }

        await t.CommitAsync(ct);
    }
}
