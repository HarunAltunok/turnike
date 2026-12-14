using System.Buffers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;

namespace Turnike.Core.Messaging;

/// <summary>
/// İsteğe bağlı MQTT bağlantısı. Yalnız haber taşır: "değişiklik var" bildirimi ve cihaz telemetrisi. Asıl veri (liste,
/// olaylar) her zaman HTTPS ile alınır ve doğrulanır; MQTT kopsa veya mesaj kaybolsa sistem periyodik eşitlemeyle
/// aynı sonuca varır (Master 11.3). Bu yüzden gönderilemeyen mesaj kuyruklanmaz.
/// </summary>
public sealed class MqttOptions
{
    public bool Enabled { get; set; }

    public string Host { get; set; } = "localhost";

    public int Port { get; set; } = 1883;

    public bool UseTls { get; set; }

    /// <summary>Aracının sertifikasını imzalayan özel CA (PEM). Boşsa sistem güven deposu.</summary>
    public string? CaCertificatePath { get; set; }

    public string? Username { get; set; }

    public string? Password { get; set; }

    /// <summary>Parola dosyası (Password yerine; yapılandırmada açık parola tutmamak için).</summary>
    public string? PasswordFile { get; set; }

    /// <summary>Boşsa bileşen adından türetilir (ör. turnike-edge-{edgeId}).</summary>
    public string? ClientId { get; set; }

    public int KeepAliveSeconds { get; set; } = 30;

    public int ReconnectMaxSeconds { get; set; } = 30;

    /// <summary>Kabul edilen en büyük mesaj (bayt). Büyüğü yok sayılır.</summary>
    public int MaxPayloadBytes { get; set; } = 64 * 1024;
}

/// <summary>Konu adları. Kimlik parçaları MQTT joker ve ayırıcı karakterlerini içeremez.</summary>
public static class MqttTopics
{
    public const string Prefix = "turnike/v1";

    /// <summary>Bulut → Edge: etkinlikte değişiklik var (liste, yetki...). Edge HTTPS ile eşitler.</summary>
    public static string Changed(string tenantId, string exhibitionId) => $"{Prefix}/{Seg(tenantId)}/ex/{Seg(exhibitionId)}/changed";

    /// <summary>Edge/cihaz → bulut: sağlık özeti.</summary>
    public static string Telemetry(string tenantId, string edgeId) => $"{Prefix}/{Seg(tenantId)}/edge/{Seg(edgeId)}/telemetry";

    /// <summary>Edge → bulut: çevrimiçi işareti (saklı mesaj; bağlantı koparsa aracı "false" yayımlar).</summary>
    public static string Online(string tenantId, string edgeId) => $"{Prefix}/{Seg(tenantId)}/edge/{Seg(edgeId)}/online";

    /// <summary>Bulutun dinlediği tüm Edge konuları.</summary>
    public const string AllEdges = Prefix + "/+/edge/+/+";

    public static bool TryParseEdge(string topic, out string tenantId, out string edgeId, out string kind)
    {
        tenantId = edgeId = kind = "";
        var p = topic.Split('/');
        if (p.Length != 6 || $"{p[0]}/{p[1]}" != Prefix || p[3] != "edge" || p[2].Length == 0 || p[4].Length == 0)
        {
            return false;
        }

        (tenantId, edgeId, kind) = (p[2], p[4], p[5]);
        return true;
    }

    private static string Seg(string s)
    {
        if (string.IsNullOrEmpty(s) || s.IndexOfAny(['/', '+', '#', '\0']) >= 0 || s.Length > 128)
        {
            throw new ArgumentException($"Konu parçası geçersiz: '{s}'.");
        }

        return s;
    }
}

public sealed class MqttLink : IAsyncDisposable
{
    private readonly MqttOptions _o;
    private readonly string _clientId;
    private readonly ILogger _log;
    private readonly IReadOnlyList<string> _subscriptions;
    private readonly Func<string, byte[], Task> _onMessage;
    private readonly Func<CancellationToken, Task>? _onConnected;
    private readonly (string Topic, byte[] Payload)? _will;
    private readonly IMqttClient _client;
    private TaskCompletionSource _disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MqttLink(MqttOptions options, string defaultClientId, ILogger log, IReadOnlyList<string> subscriptions,
        Func<string, byte[], Task> onMessage, Func<CancellationToken, Task>? onConnected = null, (string Topic, byte[] Payload)? will = null)
    {
        _o = options;
        _clientId = string.IsNullOrWhiteSpace(options.ClientId) ? defaultClientId : options.ClientId;
        _log = log;
        _subscriptions = subscriptions;
        _onMessage = onMessage;
        _onConnected = onConnected;
        _will = will;
        _client = new MqttClientFactory().CreateMqttClient();
        _client.ApplicationMessageReceivedAsync += OnReceivedAsync;
        _client.DisconnectedAsync += e =>
        {
            if (e.ClientWasConnected)
            {
                _log.LogWarning("MQTT bağlantısı koptu: {Reason}", e.ReasonString ?? e.Reason.ToString());
            }

            _disconnected.TrySetResult();
            return Task.CompletedTask;
        };
    }

    public bool Connected => _client.IsConnected;

    public long Received => Interlocked.Read(ref _received);

    public long Dropped => Interlocked.Read(ref _dropped);

    private long _received;
    private long _dropped;

    /// <summary>Bağlanır, koparsa artan beklemeyle yeniden bağlanır. İptal edilene kadar döner.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                _disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await _client.ConnectAsync(BuildOptions(), ct).ConfigureAwait(false);
                if (_subscriptions.Count > 0)
                {
                    var sub = new MqttClientSubscribeOptionsBuilder();
                    foreach (var t in _subscriptions)
                    {
                        sub.WithTopicFilter(t, MqttQualityOfServiceLevel.AtLeastOnce, false, false, MqttRetainHandling.SendAtSubscribe);
                    }

                    await _client.SubscribeAsync(sub.Build(), ct).ConfigureAwait(false);
                }

                _log.LogInformation("MQTT bağlı: {Host}:{Port} ({Client})", _o.Host, _o.Port, _clientId);
                failures = 0;
                if (_onConnected is not null)
                {
                    await _onConnected(ct).ConfigureAwait(false);
                }

                await _disconnected.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                failures++;
                if (failures == 1 || failures % 20 == 0)
                {
                    _log.LogWarning("MQTT bağlanamadı ({Failures}. deneme): {Error}", failures, e.Message);
                }
            }

            var delay = TimeSpan.FromSeconds(Math.Min(_o.ReconnectMaxSeconds, Math.Pow(2, Math.Min(failures, 6)) * 0.5));
            try
            {
                await Task.Delay(delay + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 250)), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>Bağlı değilse false döner; mesaj saklanmaz (HTTPS asıl kaynak).</summary>
    public async Task<bool> PublishAsync(string topic, byte[] payload, bool retain, CancellationToken ct)
    {
        if (!_client.IsConnected)
        {
            return false;
        }

        try
        {
            var msg = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).WithRetainFlag(retain).Build();
            var r = await _client.PublishAsync(msg, ct).ConfigureAwait(false);
            return r.IsSuccess;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogDebug(e, "MQTT yayını başarısız: {Topic}", topic);
            return false;
        }
    }

    public Task<bool> PublishJsonAsync(string topic, object payload, bool retain, CancellationToken ct) =>
        PublishAsync(topic, Encoding.UTF8.GetBytes(Json.Serialize(payload)), retain, ct);

    private async Task OnReceivedAsync(MqttApplicationMessageReceivedEventArgs e)
    {
        var m = e.ApplicationMessage;
        if (m.Payload.Length > _o.MaxPayloadBytes)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        Interlocked.Increment(ref _received);
        try
        {
            await _onMessage(m.Topic, m.Payload.ToArray()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Bozuk mesaj bağlantıyı düşürmez.
            Interlocked.Increment(ref _dropped);
            _log.LogWarning(ex, "MQTT mesajı işlenemedi: {Topic}", m.Topic);
        }
    }

    private MqttClientOptions BuildOptions()
    {
        var b = new MqttClientOptionsBuilder()
            .WithTcpServer(_o.Host, _o.Port)
            .WithClientId(_clientId)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(Math.Max(5, _o.KeepAliveSeconds)))
            .WithCleanStart(true)
            .WithTimeout(TimeSpan.FromSeconds(10));

        var password = !string.IsNullOrEmpty(_o.PasswordFile) ? File.ReadAllText(_o.PasswordFile).Trim() : _o.Password;
        if (!string.IsNullOrEmpty(_o.Username))
        {
            b.WithCredentials(_o.Username, password ?? "");
        }

        if (_o.UseTls)
        {
            b.WithTlsOptions(t =>
            {
                t.UseTls(true).WithTargetHost(_o.Host);
                if (!string.IsNullOrEmpty(_o.CaCertificatePath))
                {
                    var chain = new X509Certificate2Collection();
                    chain.ImportFromPemFile(_o.CaCertificatePath);
                    t.WithTrustChain(chain);
                }
            });
        }

        if (_will is { } w)
        {
            b.WithWillTopic(w.Topic).WithWillPayload(w.Payload).WithWillRetain(true).WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
        }

        return b.Build();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_client.IsConnected)
            {
                await _client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build(), CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _log.LogDebug(e, "MQTT kapatılırken hata.");
        }

        _client.Dispose();
    }
}
