using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using Turnike.Core;

namespace Turnike.Edge.Devices;

/// <summary>Edge içindeki MQTT aracısı (ESP32 ve benzeri kapı cihazları).</summary>
public sealed class DeviceBrokerOptions
{
    public bool Enabled { get; set; }

    /// <summary>Şifresiz dinleme kapısı. 0 ise şifresiz uç kapalıdır (yalnız TLS).</summary>
    public int Port { get; set; } = 1883;

    /// <summary>Dinlenecek adres. Kutuda yalnız turnike ağına bakan arayüz verilmesi önerilir.</summary>
    public string BindAddress { get; set; } = "0.0.0.0";

    /// <summary>TLS kapısı. Sertifika verilirse açılır.</summary>
    public int TlsPort { get; set; } = 8883;

    /// <summary>Aracının sunucu sertifikası (.pfx veya PEM). Boşsa TLS ucu açılmaz.</summary>
    public string? CertificatePath { get; set; }

    public string? CertificateKeyPath { get; set; }

    public string? CertificatePassword { get; set; }

    /// <summary>
    /// Açma kararının ömrü (ms). Mesaj MQTT 5 "message expiry" ile de işaretlenir; cihaz <c>expiresAt</c> geçmişse veya
    /// aynı <c>grantId</c>'yi daha önce uyguladıysa kararı uygulamaz. Bağlantı kopup geri gelince eski açma uygulanmaz.
    /// </summary>
    public int CommandTtlMs { get; set; } = 3000;

    /// <summary>
    /// Cihaz açma kararını uyguladığını (veya uygulamadığını) <c>ack</c> konusuyla bildirir. true ise teyit gelmeyen açma
    /// "bilinmiyor" sayılır ve incelemeye düşer; "uygulanmadı" teyidinde izin geri alınır.
    /// </summary>
    public bool RequireAck { get; set; } = true;

    /// <summary>Teyit bekleme süresi. Boşsa <see cref="CommandTtlMs"/> + 1000.</summary>
    public int? AckTimeoutMs { get; set; }

    /// <summary>Kabul edilen en büyük mesaj (bayt).</summary>
    public int MaxPayloadBytes { get; set; } = 16 * 1024;

    public int KeepAliveSeconds { get; set; } = 15;
}

/// <summary>Cihaz konuları. Her cihaz yalnız kendi hattının konularını kullanabilir.</summary>
public static class DeviceTopics
{
    public const string Prefix = "turnike/v1/lanes";

    /// <summary>Cihaz → Edge (QoS 1): okutma. <c>{"requestId","code","timeoutMs"?}</c></summary>
    public const string Scan = "scan";

    /// <summary>Edge → cihaz (QoS 0, saklanmaz, kısa ömürlü): karar ve açma izni.</summary>
    public const string Decision = "decision";

    /// <summary>Cihaz → Edge (QoS 1): açma uygulandı mı. <c>{"grantId","status":"applied|expired|rejected|duplicate"}</c></summary>
    public const string Ack = "ack";

    /// <summary>Cihaz → Edge (QoS 1, tekrar gönderilebilir): fiziksel geçiş. <c>{"sensorEventId","grantId"?}</c></summary>
    public const string Passage = "passage";

    /// <summary>Cihaz → Edge: çevrimiçi işareti; son vasiyet olarak <c>{"online":false}</c>.</summary>
    public const string Status = "status";

    public static string For(string laneId, string kind) => $"{Prefix}/{laneId}/{kind}";

    public static bool TryParse(string topic, out string laneId, out string kind)
    {
        laneId = kind = "";
        var parts = topic.Split('/');
        if (parts.Length != 5 || parts[0] != "turnike" || parts[1] != "v1" || parts[2] != "lanes" || parts[3].Length == 0)
        {
            return false;
        }

        laneId = parts[3];
        kind = parts[4];
        return true;
    }
}

public sealed record DeviceBrokerStatus(bool Enabled, bool Running, int? Port, int? TlsPort, int ConnectedDevices, long Rejected,
    long Scans, long Acks, long Passages, string? LastError);

internal sealed record ScanMessage(string? RequestId, string? Code, int? TimeoutMs);

internal sealed record AckMessage(string? GrantId, string? Status);

/// <summary>
/// Gömülü MQTT aracısı. Güvenlik kuralları (Master 10.3 ve saha kararı):
/// <list type="bullet">
/// <item>Cihaz kullanıcı adı hat kimliği, parola o hattın cihaz anahtarıdır; yalnız kendi hattının konularına yazar ve
/// yalnız kendi karar konusuna abone olur.</item>
/// <item>Kalıcı oturum kabul edilmez: bağlantı yokken kuyruğa açma komutu birikmez.</item>
/// <item>Açma kararı QoS 0, saklanmaz (retain yok), MQTT 5 ömrüyle ve payload içinde benzersiz izin kimliği ile
/// geçerlilik sonuyla gider. Cihaz yalnız bağlıyken gönderilir; bağlı değilse izin hemen geri alınır.</item>
/// <item>Okutma tekrarı (QoS 1 yeniden gönderimi) aynı istek kimliğiyle gelir, kayıtlı karar döner, ikinci hak doğmaz.</item>
/// <item>Geçiş ve teyit tekrarları sensör olay kimliği ve izin kimliğiyle tekilleşir. Kalıcı yazma bitmeden PUBACK
/// gönderilmez.</item>
/// <item>Cihaz mesajları başka abonelere aktarılmaz ve saklanmaz.</item>
/// </list>
/// </summary>
public sealed class DeviceBroker(
    IOptions<EdgeOptions> options,
    AccessController controller,
    DeviceHealth health,
    LaneLimits limits,
    TimeProvider time,
    ILogger<DeviceBroker> log) : BackgroundService
{
    /// <summary>Edge'in kendi yayınları için gönderici kimliği. Cihazlar bu kimlikle bağlanamaz.</summary>
    public const string InternalClientId = "turnike-edge-internal";

    private readonly EdgeOptions _o = options.Value;
    private readonly DeviceBrokerOptions _b = options.Value.DeviceBroker;
    private readonly Dictionary<string, LaneOptions> _lanes = options.Value.Lanes.ToDictionary(l => l.LaneId, StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _clientLane = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _laneClient = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _acks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _commandExpiry = new(StringComparer.Ordinal);
    private MqttServer? _server;
    private long _rejected;
    private long _scans;
    private long _ackCount;
    private long _passages;
    private string? _lastError;

    public DeviceBrokerStatus Status => new(_b.Enabled, _server?.IsStarted ?? false,
        _b.Port > 0 ? _b.Port : null, string.IsNullOrEmpty(_b.CertificatePath) ? null : _b.TlsPort,
        _laneClient.Count, Interlocked.Read(ref _rejected), Interlocked.Read(ref _scans), Interlocked.Read(ref _ackCount),
        Interlocked.Read(ref _passages), _lastError);

    private int AckTimeoutMs => _b.AckTimeoutMs ?? _b.CommandTtlMs + 1000;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_b.Enabled)
        {
            return;
        }

        var builder = new MqttServerOptionsBuilder()
            .WithPersistentSessions(false)
            .WithMaxPendingMessagesPerClient(16);
        var bind = IPAddress.Parse(_b.BindAddress);
        if (_b.Port > 0)
        {
            builder.WithDefaultEndpoint().WithDefaultEndpointPort(_b.Port).WithDefaultEndpointBoundIPAddress(bind)
                .WithDefaultEndpointBoundIPV6Address(IPAddress.None);
        }
        else
        {
            builder.WithoutDefaultEndpoint();
        }

        if (!string.IsNullOrEmpty(_b.CertificatePath))
        {
            var cert = LoadCertificate();
            builder.WithEncryptedEndpoint().WithEncryptedEndpointPort(_b.TlsPort).WithEncryptedEndpointBoundIPAddress(bind)
                .WithEncryptedEndpointBoundIPV6Address(IPAddress.None).WithEncryptionCertificate(cert)
                .WithEncryptionSslProtocol(System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13);
        }

        var server = new MqttServerFactory().CreateMqttServer(builder.Build());
        server.ValidatingConnectionAsync += ValidateAsync;
        server.InterceptingSubscriptionAsync += SubscribeAsync;
        server.InterceptingPublishAsync += PublishAsync;
        server.ClientConnectedAsync += e =>
        {
            if (_clientLane.TryGetValue(e.ClientId, out var lane))
            {
                _laneClient[lane] = e.ClientId;
                health.Online(lane, true);
                log.LogInformation("Cihaz bağlandı: hat {Lane} ({Client}, {Endpoint}).", lane, e.ClientId, e.RemoteEndPoint);
            }

            return Task.CompletedTask;
        };
        server.ClientDisconnectedAsync += e =>
        {
            if (_clientLane.TryRemove(e.ClientId, out var lane) && _laneClient.TryGetValue(lane, out var current) && current == e.ClientId)
            {
                _laneClient.TryRemove(lane, out _);
                health.Online(lane, false);
                log.LogWarning("Cihaz bağlantısı koptu: hat {Lane} ({Client}, {Type}).", lane, e.ClientId, e.ReasonCode);
            }

            return Task.CompletedTask;
        };

        try
        {
            await server.StartAsync();
            _server = server;
            log.LogInformation("Cihaz MQTT aracısı dinliyor: {Bind}:{Port}{Tls}.", _b.BindAddress, _b.Port,
                string.IsNullOrEmpty(_b.CertificatePath) ? "" : $", TLS {_b.TlsPort}");
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            _lastError = e.Message;
            log.LogError(e, "Cihaz MQTT aracısı başlatılamadı.");
        }
        finally
        {
            if (server.IsStarted)
            {
                await server.StopAsync();
            }

            server.Dispose();
            _server = null;
        }
    }

    private X509Certificate2 LoadCertificate()
    {
        var path = _b.CertificatePath!;
        if (path.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".p12", StringComparison.OrdinalIgnoreCase))
        {
            return X509CertificateLoader.LoadPkcs12FromFile(path, _b.CertificatePassword);
        }

        using var pem = string.IsNullOrEmpty(_b.CertificateKeyPath)
            ? X509Certificate2.CreateFromPemFile(path)
            : X509Certificate2.CreateFromPemFile(path, _b.CertificateKeyPath);
        // SslStream Windows'ta geçici anahtarla çalışmaz; PKCS#12 üzerinden kalıcı hale getirilir.
        return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
    }

    // ------------------------------------------------------------ Bağlantı ve abonelik

    private Task ValidateAsync(ValidatingConnectionEventArgs e)
    {
        var laneId = e.UserName ?? "";
        if (e.ClientId == InternalClientId || !_lanes.TryGetValue(laneId, out var lane))
        {
            return Reject(e, MqttConnectReasonCode.BadUserNameOrPassword, laneId);
        }

        var expected = !string.IsNullOrEmpty(lane.DeviceKey) ? lane.DeviceKey : _o.DeviceKey;
        if (string.IsNullOrEmpty(expected) && _o.RequireKeys)
        {
            return Reject(e, MqttConnectReasonCode.NotAuthorized, laneId);
        }

        if (!string.IsNullOrEmpty(expected)
            && !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(e.Password ?? ""), Encoding.UTF8.GetBytes(expected)))
        {
            health.AuthFailed(laneId);
            return Reject(e, MqttConnectReasonCode.BadUserNameOrPassword, laneId);
        }

        // Kalıcı oturum yok: bağlantı yokken birikmiş açma komutu sonradan teslim edilemez.
        if (e.CleanSession != true || e.SessionExpiryInterval > 0)
        {
            return Reject(e, MqttConnectReasonCode.ImplementationSpecificError, laneId, "kalıcı oturum desteklenmez (clean session gerekli)");
        }

        _clientLane[e.ClientId] = laneId;
        e.ReasonCode = MqttConnectReasonCode.Success;
        return Task.CompletedTask;
    }

    private Task Reject(ValidatingConnectionEventArgs e, MqttConnectReasonCode code, string laneId, string? why = null)
    {
        Interlocked.Increment(ref _rejected);
        e.ReasonCode = code;
        log.LogWarning("MQTT bağlantısı reddedildi: hat '{Lane}', istemci {Client}, {Endpoint}: {Why}", laneId, e.ClientId,
            e.RemoteEndPoint, why ?? code.ToString());
        return Task.CompletedTask;
    }

    private Task SubscribeAsync(InterceptingSubscriptionEventArgs e)
    {
        if (e.ClientId == InternalClientId)
        {
            return Task.CompletedTask;
        }

        // Cihaz yalnız kendi karar konusuna abone olur; joker yok.
        if (!_clientLane.TryGetValue(e.ClientId, out var lane) || e.TopicFilter.Topic != DeviceTopics.For(lane, DeviceTopics.Decision))
        {
            Interlocked.Increment(ref _rejected);
            e.ProcessSubscription = false;
            e.Response.ReasonCode = MqttSubscribeReasonCode.NotAuthorized;
            log.LogWarning("MQTT aboneliği reddedildi: {Client} → {Topic}", e.ClientId, e.TopicFilter.Topic);
            return Task.CompletedTask;
        }

        // Açma kararı en çok QoS 0 ile teslim edilir (aracı tekrar göndermesin).
        e.TopicFilter.QualityOfServiceLevel = MqttQualityOfServiceLevel.AtMostOnce;
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------ Cihaz mesajları

    private async Task PublishAsync(InterceptingPublishEventArgs e)
    {
        if (e.ClientId == InternalClientId)
        {
            return; // Edge'in kendi kararı: aboneye gider.
        }

        // Cihaz mesajı hiçbir aboneye aktarılmaz ve saklanmaz; Edge işler.
        e.ProcessPublish = false;
        var msg = e.ApplicationMessage;
        string? lane = null;
        // Son vasiyet bağlantı koptuktan sonra yayımlanır; istemci eşlemesi o anda silinmiş olabilir.
        var known = _clientLane.TryGetValue(e.ClientId, out lane) || (e.UserName is { } u && _lanes.ContainsKey(u) && (lane = u) is not null);
        if (!known || !DeviceTopics.TryParse(msg.Topic, out var topicLane, out var kind) || topicLane != lane)
        {
            Refuse(e, MqttPubAckReasonCode.NotAuthorized, $"izinsiz konu {msg.Topic}");
            return;
        }

        if (msg.Payload.Length > _b.MaxPayloadBytes)
        {
            Refuse(e, MqttPubAckReasonCode.PayloadFormatInvalid, "mesaj çok büyük");
            return;
        }

        try
        {
            switch (kind)
            {
                case DeviceTopics.Scan:
                    await OnScanAsync(lane!, msg.Payload, e.CancellationToken);
                    break;
                case DeviceTopics.Ack:
                    OnAck(lane!, msg.Payload);
                    break;
                case DeviceTopics.Passage:
                    await OnPassageAsync(e, lane!, msg.Payload);
                    break;
                case DeviceTopics.Status:
                    OnStatus(lane!, msg.Payload);
                    break;
                default:
                    Refuse(e, MqttPubAckReasonCode.TopicNameInvalid, $"bilinmeyen konu {msg.Topic}");
                    break;
            }
        }
        catch (JsonException)
        {
            Refuse(e, MqttPubAckReasonCode.PayloadFormatInvalid, "geçersiz JSON");
        }
    }

    private void Refuse(InterceptingPublishEventArgs e, MqttPubAckReasonCode code, string why)
    {
        Interlocked.Increment(ref _rejected);
        e.Response.ReasonCode = code;
        log.LogWarning("MQTT mesajı reddedildi ({Client}): {Why}", e.ClientId, why);
    }

    private async Task OnScanAsync(string laneId, ReadOnlySequence<byte> payload, CancellationToken ct)
    {
        var arrival = time.GetTimestamp();
        Interlocked.Increment(ref _scans);
        var lane = _lanes[laneId];
        var scan = JsonSerializer.Deserialize<ScanMessage>(payload.ToArray(), Json.Options);
        health.Contact(laneId);
        if (!limits.TryAcquire(lane))
        {
            health.RateLimited(laneId);
            await PublishDecisionAsync(laneId, ErrorDecision(scan?.RequestId, "RateLimited", "Hat için istek sınırı aşıldı."));
            return;
        }

        int? budget = scan?.TimeoutMs is > 0 ? Math.Max(1, scan.TimeoutMs.Value - _o.ClientBudgetMarginMs) : null;
        ScanResponse resp;
        try
        {
            resp = await controller.ScanAsync(laneId, new ScanRequest(scan?.RequestId, scan?.Code), arrival, ct, budget, deferredCommand: true);
        }
        catch (EdgeRequestException ex)
        {
            await PublishDecisionAsync(laneId, ErrorDecision(scan?.RequestId, "BadRequest", ex.Message));
            return;
        }

        if (!resp.Open)
        {
            await PublishDecisionAsync(laneId, ToDecision(scan!.RequestId!, resp, null));
            return;
        }

        var now = time.GetUtcNow();
        if (resp.Replayed)
        {
            // Tekrar: aynı izin, ilk gönderimin geçerlilik sonuyla. Süre dolduysa açma yeniden gönderilmez.
            var expiry = resp.GrantId is not null && _commandExpiry.TryGetValue(resp.GrantId, out var x) ? x : (DateTimeOffset?)null;
            if (expiry is null || expiry <= now)
            {
                await PublishDecisionAsync(laneId, ToDecision(scan!.RequestId!, resp with { Open = false, Message = "Süre doldu, tekrar okutun" }, null));
            }
            else
            {
                await PublishDecisionAsync(laneId, ToDecision(scan!.RequestId!, resp, expiry));
            }

            return;
        }

        var ttl = TimeSpan.FromMilliseconds(Math.Max(200, _b.CommandTtlMs));
        var expiresAt = now + ttl;
        if (resp.GrantExpiresAt is { } g && g < expiresAt)
        {
            expiresAt = g;
        }

        if (!_laneClient.ContainsKey(laneId))
        {
            // Karar verilirken cihaz düştü: açma hiç gönderilmeyecek, izin geri alınır.
            var r = new CommandResult(CommandOutcome.NotApplied, null, "Cihaz bağlı değil", 0, time.GetElapsedTime(arrival).TotalMilliseconds);
            health.Command(laneId, r);
            await controller.ResolveCommandAsync(resp, r, CancellationToken.None);
            return;
        }

        PruneExpiries(now);
        _commandExpiry[resp.GrantId!] = expiresAt;
        TaskCompletionSource<string>? ack = null;
        if (_b.RequireAck)
        {
            ack = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _acks[resp.GrantId!] = ack;
        }

        await PublishDecisionAsync(laneId, ToDecision(scan!.RequestId!, resp, expiresAt), expiresAt - now);

        if (ack is null)
        {
            var r = new CommandResult(CommandOutcome.Delivered, null, null, 1, time.GetElapsedTime(arrival).TotalMilliseconds);
            health.Command(laneId, r);
            await controller.ResolveCommandAsync(resp, r, CancellationToken.None);
            return;
        }

        // Teyit bekleme cihazın kendi mesaj döngüsünü bloke etmemeli (teyit aynı bağlantıdan gelir).
        _ = Task.Run(() => AwaitAckAsync(laneId, resp, ack, arrival));
    }

    private async Task AwaitAckAsync(string laneId, ScanResponse resp, TaskCompletionSource<string> ack, long arrival)
    {
        string? status = null;
        try
        {
            status = await ack.Task.WaitAsync(TimeSpan.FromMilliseconds(AckTimeoutMs), time);
        }
        catch (TimeoutException)
        {
        }
        finally
        {
            _acks.TryRemove(resp.GrantId!, out _);
        }

        var elapsed = time.GetElapsedTime(arrival).TotalMilliseconds;
        var result = status switch
        {
            null => new CommandResult(CommandOutcome.Unknown, null, "Cihaz teyidi gelmedi", 1, elapsed),
            "applied" or "duplicate" => new CommandResult(CommandOutcome.Delivered, null, null, 1, elapsed),
            "expired" => new CommandResult(CommandOutcome.Expired, null, "Cihaz kararı süresi dolmuş aldı", 1, elapsed),
            _ => new CommandResult(CommandOutcome.NotApplied, null, "Cihaz: " + status, 1, elapsed),
        };
        health.Command(laneId, result);
        try
        {
            await controller.ResolveCommandAsync(resp, result, CancellationToken.None);
        }
        catch (Exception e)
        {
            log.LogError(e, "Kapı teyidi işlenemedi (hat {Lane}, izin {Grant}).", laneId, resp.GrantId);
        }
    }

    private void OnAck(string laneId, ReadOnlySequence<byte> payload)
    {
        Interlocked.Increment(ref _ackCount);
        health.Contact(laneId);
        var a = JsonSerializer.Deserialize<AckMessage>(payload.ToArray(), Json.Options);
        if (a?.GrantId is null || a.Status is null)
        {
            return;
        }

        var status = a.Status.ToLowerInvariant();
        if (_acks.TryGetValue(a.GrantId, out var tcs))
        {
            tcs.TrySetResult(status);
            return;
        }

        // Teyit geç geldi (bekleme bitti, sonuç "bilinmiyor" kaydedildi). Uygulanmadıysa izin yine geri alınabilir.
        if (status is "expired" or "rejected")
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await controller.GrantNotAppliedAsync(laneId, a.GrantId);
                }
                catch (EdgeRequestException ex)
                {
                    log.LogWarning("Geç gelen 'uygulanmadı' teyidi işlenemedi (izin {Grant}): {Error}", a.GrantId, ex.Message);
                }
            });
        }
    }

    private async Task OnPassageAsync(InterceptingPublishEventArgs e, string laneId, ReadOnlySequence<byte> payload)
    {
        Interlocked.Increment(ref _passages);
        health.Contact(laneId);
        var p = JsonSerializer.Deserialize<PassageRequest>(payload.ToArray(), Json.Options);
        try
        {
            // Kalıcı yazma bitmeden PUBACK gitmez; cihaz onay alamazsa aynı sensör olay kimliğiyle yeniden gönderir.
            await controller.PassageAsync(laneId, p ?? new PassageRequest(null, null), e.CancellationToken);
        }
        catch (EdgeRequestException ex)
        {
            Refuse(e, ex.StatusCode >= 500 ? MqttPubAckReasonCode.UnspecifiedError : MqttPubAckReasonCode.PayloadFormatInvalid, ex.Message);
        }
    }

    private void OnStatus(string laneId, ReadOnlySequence<byte> payload)
    {
        using var doc = JsonDocument.Parse(payload.ToArray());
        if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("online", out var o)
            && o.ValueKind is JsonValueKind.False)
        {
            // Son vasiyet: cihaz düzgün kapanmadan koptu.
            health.Online(laneId, false);
        }
        else if (doc.RootElement.TryGetProperty("firmware", out var fw) && fw.ValueKind == JsonValueKind.String)
        {
            health.Firmware(laneId, fw.GetString());
        }
    }

    // ------------------------------------------------------------ Edge → cihaz

    private static object ErrorDecision(string? requestId, string reason, string message) => new
    {
        requestId,
        open = false,
        outcome = "Error",
        reason,
        message,
    };

    private object ToDecision(string requestId, ScanResponse r, DateTimeOffset? expiresAt) => new
    {
        requestId,
        attemptId = r.AttemptId,
        open = r.Open && expiresAt is not null,
        grantId = r.Open ? r.GrantId : null,
        expiresAt = r.Open ? expiresAt?.ToUnixTimeMilliseconds() : null,
        ttlMs = r.Open && expiresAt is not null ? (long?)Math.Max(0, (expiresAt.Value - time.GetUtcNow()).TotalMilliseconds) : null,
        outcome = r.Outcome.ToString(),
        reason = r.Reason.ToString(),
        message = r.Message,
        awaitsSensor = r.AwaitsSensor,
        replayed = r.Replayed,
    };

    private async Task PublishDecisionAsync(string laneId, object decision, TimeSpan? ttl = null)
    {
        var server = _server;
        if (server is null)
        {
            return;
        }

        var seconds = (uint)Math.Max(1, Math.Ceiling((ttl ?? TimeSpan.FromMilliseconds(_b.CommandTtlMs)).TotalSeconds));
        var message = new MqttApplicationMessageBuilder()
            .WithTopic(DeviceTopics.For(laneId, DeviceTopics.Decision))
            .WithPayload(JsonSerializer.SerializeToUtf8Bytes(decision, Json.Options))
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce)
            .WithRetainFlag(false)
            .WithMessageExpiryInterval(seconds)
            .WithContentType("application/json")
            .Build();
        await server.InjectApplicationMessage(new InjectedMqttApplicationMessage(message) { SenderClientId = InternalClientId });
    }

    private void PruneExpiries(DateTimeOffset now)
    {
        if (_commandExpiry.Count < 512)
        {
            return;
        }

        foreach (var kv in _commandExpiry)
        {
            if (kv.Value < now - TimeSpan.FromMinutes(1))
            {
                _commandExpiry.TryRemove(kv);
            }
        }
    }
}
