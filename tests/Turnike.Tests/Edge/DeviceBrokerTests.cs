using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Protocol;
using Turnike.Core;
using Turnike.Edge;
using Turnike.Edge.Devices;
using Turnike.Tests.Infrastructure;

namespace Turnike.Tests.Edge;

/// <summary>
/// Edge içine gömülü MQTT aracısı (ESP32 kapı cihazları). Güvenlik ve tekillik kuralları: hat anahtarıyla bağlanma,
/// yalnız kendi konuları, kalıcı oturum yok, açma kararı QoS 0 + saklanmaz + kısa ömürlü + benzersiz izin kimliği,
/// teyit gelmezse "bilinmiyor", "uygulanmadı" teyidinde izin geri alınır, geçişler tekrar gönderilebilir ama tek sayılır,
/// son vasiyetle çevrimdışı işareti.
/// </summary>
public class DeviceBrokerTests
{
    private const string Csv = "code;ticket_ref\nAAA1;R1\nBBB2;R2\nCCC3;R3\n";
    private const string G1Key = "lane-g1-mqtt-key-0001";
    private const string S1Key = "lane-s1-mqtt-key-0001";

    private static async Task<(EdgeHost Host, int Port)> StartAsync(Dictionary<string, string?>? extra = null)
    {
        var port = FreePort();
        var settings = new Dictionary<string, string?>
        {
            ["Edge:DeviceBroker:Enabled"] = "true",
            ["Edge:DeviceBroker:Port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Edge:DeviceBroker:BindAddress"] = "127.0.0.1",
            ["Edge:DeviceBroker:CommandTtlMs"] = "3000",
            ["Edge:DeviceBroker:AckTimeoutMs"] = "4000",
            ["Edge:Lanes:0:DeviceKey"] = G1Key,
            ["Edge:Lanes:2:DeviceKey"] = S1Key,
        };
        foreach (var (k, v) in extra ?? [])
        {
            settings[k] = v;
        }

        var host = new EdgeHost(new EdgeConfig
        {
            Lanes =
            [
                new("G1", "main", Direction.Entry, SensorProfile.None, ReplayOpensGate: true),
                new("G2", "main", Direction.Entry, SensorProfile.None),
                new("S1", "main", Direction.Entry, SensorProfile.Correlated, ReplayOpensGate: true),
            ],
            Extra = settings,
        }, TestClock.Create());
        using var admin = host.AdminClient();
        (await admin.PostAsync("/api/admin/lists/csv?activate=true", new StringContent(Csv))).EnsureSuccessStatusCode();
        await WaitAsync(async () => (await host.StatusAsync()).DeviceBroker is { Running: true });
        return (host, port);
    }

    /// <summary>Sanal ESP32: kendi hattına bağlanır, karar konusuna abone olur, gelen kararları biriktirir.</summary>
    private sealed class VirtualDevice : IAsyncDisposable
    {
        public IMqttClient Client { get; } = new MqttClientFactory().CreateMqttClient();

        public ConcurrentQueue<MqttApplicationMessage> Received { get; } = new();

        public string Lane { get; private init; } = "";

        public static async Task<(VirtualDevice Device, MqttClientConnectResult Result)> ConnectAsync(int port, string lane, string key,
            bool cleanSession = true, string? clientId = null, bool will = true, bool subscribe = true)
        {
            var d = new VirtualDevice { Lane = lane };
            d.Client.ApplicationMessageReceivedAsync += e =>
            {
                d.Received.Enqueue(e.ApplicationMessage);
                return Task.CompletedTask;
            };
            var b = new MqttClientOptionsBuilder()
                .WithTcpServer("127.0.0.1", port)
                .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500)
                .WithClientId(clientId ?? $"esp32-{lane}-{Guid.NewGuid():N}")
                .WithCredentials(lane, key)
                .WithCleanSession(cleanSession)
                .WithTimeout(TimeSpan.FromSeconds(5));
            if (!cleanSession)
            {
                b.WithSessionExpiryInterval(3600);
            }

            if (will)
            {
                b.WithWillTopic(DeviceTopics.For(lane, DeviceTopics.Status)).WithWillPayload("{\"online\":false}")
                    .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
            }

            MqttClientConnectResult result;
            try
            {
                result = await d.Client.ConnectAsync(b.Build());
            }
            catch (Exception e) when (e.GetType().Name == "MqttConnectingFailedException")
            {
                result = (MqttClientConnectResult)e.GetType().GetProperty("Result")!.GetValue(e)!;
            }

            if (subscribe && d.Client.IsConnected)
            {
                await d.Client.SubscribeAsync(DeviceTopics.For(lane, DeviceTopics.Decision), MqttQualityOfServiceLevel.AtLeastOnce);
            }

            return (d, result);
        }

        public Task<MqttClientPublishResult> PublishAsync(string kind, object payload, string? lane = null) =>
            Client.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic(DeviceTopics.For(lane ?? Lane, kind))
                .WithPayload(JsonSerializer.SerializeToUtf8Bytes(payload, Json.Options))
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build());

        public async Task<(MqttApplicationMessage Message, JsonElement Body)> NextDecisionAsync(string requestId)
        {
            var until = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < until)
            {
                foreach (var m in Received)
                {
                    var body = JsonDocument.Parse(m.Payload.ToArray()).RootElement;
                    if (body.TryGetProperty("requestId", out var r) && r.GetString() == requestId && !Seen.Contains(m))
                    {
                        Seen.Add(m);
                        return (m, body);
                    }
                }

                await Task.Delay(10);
            }

            throw new TimeoutException($"{requestId} için karar gelmedi.");
        }

        private HashSet<MqttApplicationMessage> Seen { get; } = [];

        public async ValueTask DisposeAsync()
        {
            if (Client.IsConnected)
            {
                await Client.DisconnectAsync();
            }

            Client.Dispose();
        }
    }

    private static async Task<LaneDeviceStatus> Health(EdgeHost host, string lane) =>
        (await host.StatusAsync()).Devices!.Single(d => d.LaneId == lane);

    [Fact]
    public async Task Scan_over_mqtt_opens_with_a_short_lived_unretained_qos0_grant_and_ack_is_recorded()
    {
        var (host, port) = await StartAsync();
        await using var _ = host;
        var (dev, conn) = await VirtualDevice.ConnectAsync(port, "G1", G1Key);
        await using var __ = dev;
        Assert.Equal(MqttClientConnectResultCode.Success, conn.ResultCode);
        await WaitAsync(async () => (await Health(host, "G1")).Online == true);

        var pub = await dev.PublishAsync(DeviceTopics.Scan, new { requestId = "r1", code = "AAA1" });
        Assert.True(pub.IsSuccess, pub.ReasonCode.ToString());
        var (msg, d) = await dev.NextDecisionAsync("r1");

        Assert.True(d.GetProperty("open").GetBoolean());
        var grantId = d.GetProperty("grantId").GetString();
        Assert.False(string.IsNullOrEmpty(grantId));
        Assert.Equal(MqttQualityOfServiceLevel.AtMostOnce, msg.QualityOfServiceLevel);
        Assert.False(msg.Retain);
        Assert.InRange(msg.MessageExpiryInterval, 1u, 3u);
        var expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(d.GetProperty("expiresAt").GetInt64());
        Assert.Equal(host.Time.GetUtcNow().AddMilliseconds(3000), expiresAt);

        await dev.PublishAsync(DeviceTopics.Ack, new { grantId, status = "applied" });
        await WaitAsync(async () => (await Health(host, "G1")).CommandsDelivered == 1);
        var s = await host.StatusAsync();
        Assert.Equal(1, s.Passages.EstimatedEntries + s.Passages.VerifiedEntries);

        // Aracı hiçbir şeyi saklamaz: sonradan bağlanan cihaz eski kararı almaz.
        var (late, _) = await VirtualDevice.ConnectAsync(port, "G1", G1Key);
        await using var ___ = late;
        await Task.Delay(200);
        Assert.Empty(late.Received);
    }

    [Fact]
    public async Task Devices_authenticate_with_their_lane_key_and_cannot_keep_sessions()
    {
        var (host, port) = await StartAsync();
        await using var _ = host;

        async Task<MqttClientConnectResultCode> Code(string lane, string key, bool clean = true, string? clientId = null)
        {
            var (d, r) = await VirtualDevice.ConnectAsync(port, lane, key, clean, clientId, subscribe: false);
            await d.DisposeAsync();
            return r.ResultCode;
        }

        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await Code("G1", "wrong-key"));
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await Code("G2", G1Key)); // G2 genel anahtarı kullanır
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await Code("G1", EdgeConfig.DeviceKey)); // hat anahtarı varken genel geçmez
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await Code("ZZ", EdgeConfig.DeviceKey));
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, await Code("G1", G1Key, clientId: DeviceBroker.InternalClientId));
        Assert.Equal(MqttClientConnectResultCode.ImplementationSpecificError, await Code("G1", G1Key, clean: false));
        Assert.Equal(MqttClientConnectResultCode.Success, await Code("G2", EdgeConfig.DeviceKey));
        Assert.Equal(MqttClientConnectResultCode.Success, await Code("G1", G1Key));
        Assert.True((await Health(host, "G1")).AuthFailures >= 2);
        Assert.True((await host.StatusAsync()).DeviceBroker!.Rejected >= 6);
    }

    [Fact]
    public async Task A_device_can_only_use_its_own_lane_topics()
    {
        var (host, port) = await StartAsync();
        await using var _ = host;
        var (g1, _) = await VirtualDevice.ConnectAsync(port, "G1", G1Key);
        await using var __ = g1;

        foreach (var filter in new[] { DeviceTopics.For("G2", DeviceTopics.Decision), "turnike/v1/lanes/+/decision", "#" })
        {
            var sub = await g1.Client.SubscribeAsync(filter);
            Assert.Equal(MqttClientSubscribeResultCode.NotAuthorized, sub.Items.Single().ResultCode);
        }

        // Başka hattın adına okutma: reddedilir, karar üretilmez.
        var pub = await g1.PublishAsync(DeviceTopics.Scan, new { requestId = "x1", code = "AAA1" }, lane: "G2");
        Assert.Equal(MqttClientPublishReasonCode.NotAuthorized, pub.ReasonCode);
        var bad = await g1.Client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic("turnike/v1/lanes/G1/decision")
            .WithPayload("{\"open\":true}").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Assert.Equal(MqttClientPublishReasonCode.TopicNameInvalid, bad.ReasonCode);
        Assert.Equal(0, (await host.StatusAsync()).Decisions.Sum(x => x.Count));

        // Bozuk JSON da reddedilir; bağlantı sürer.
        var junk = await g1.Client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(DeviceTopics.For("G1", DeviceTopics.Scan))
            .WithPayload("{not json").WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Assert.Equal(MqttClientPublishReasonCode.PayloadFormatInvalid, junk.ReasonCode);
        Assert.True(g1.Client.IsConnected);
    }

    [Fact]
    public async Task Rejected_ack_undoes_the_grant_and_missing_ack_is_left_unknown()
    {
        var (host, port) = await StartAsync();
        await using var _ = host;
        var (dev, _) = await VirtualDevice.ConnectAsync(port, "G1", G1Key);
        await using var __ = dev;

        // Cihaz açmayı uygulamadı: bilet dışarıda kalır, tekrar okutunca açılır.
        await dev.PublishAsync(DeviceTopics.Scan, new { requestId = "r1", code = "AAA1" });
        var (_, d1) = await dev.NextDecisionAsync("r1");
        await dev.PublishAsync(DeviceTopics.Ack, new { grantId = d1.GetProperty("grantId").GetString(), status = "rejected" });
        await WaitAsync(async () => (await Health(host, "G1")).CommandsNotApplied == 1);
        Assert.Equal(0, (await host.StatusAsync()).Passages.EstimatedEntries);

        await dev.PublishAsync(DeviceTopics.Scan, new { requestId = "r2", code = "AAA1" });
        var (_, d2) = await dev.NextDecisionAsync("r2");
        Assert.True(d2.GetProperty("open").GetBoolean());
        Assert.NotEqual(d1.GetProperty("grantId").GetString(), d2.GetProperty("grantId").GetString());

        // Teyit hiç gelmedi: süre dolunca sonuç "bilinmiyor"; izin yerinde kalır (kapı açılmış olabilir), yeniden gönderilmez.
        await Task.Delay(300); // teyit bekleme zamanlayıcısı kurulsun
        host.Time.Advance(TimeSpan.FromMilliseconds(4001));
        await WaitAsync(async () => (await Health(host, "G1")).CommandsUnknown == 1);
        Assert.Equal(1, (await host.StatusAsync()).Passages.EstimatedEntries);
        Assert.Single(dev.Received, m => Encoding.UTF8.GetString(m.Payload.ToArray()).Contains("\"r2\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Replayed_scan_returns_the_same_grant_until_it_expires_and_never_a_new_one()
    {
        var (host, port) = await StartAsync();
        await using var _ = host;
        var (dev, _) = await VirtualDevice.ConnectAsync(port, "G1", G1Key);
        await using var __ = dev;

        await dev.PublishAsync(DeviceTopics.Scan, new { requestId = "r1", code = "BBB2" });
        var (_, first) = await dev.NextDecisionAsync("r1");
        var grantId = first.GetProperty("grantId").GetString();

        // QoS 1 yeniden gönderimi (veya cihazın aynı kimlikle tekrar denemesi): aynı izin, aynı son geçerlilik.
        await dev.PublishAsync(DeviceTopics.Scan, new { requestId = "r1", code = "BBB2" });
        var (_, again) = await dev.NextDecisionAsync("r1");
        Assert.True(again.GetProperty("replayed").GetBoolean());
        Assert.True(again.GetProperty("open").GetBoolean());
        Assert.Equal(grantId, again.GetProperty("grantId").GetString());
        Assert.Equal(first.GetProperty("expiresAt").GetInt64(), again.GetProperty("expiresAt").GetInt64());

        // Süre dolduktan sonra gelen tekrar asla açma taşımaz (bağlantı dönünce eski açma uygulanmaz).
        host.Time.Advance(TimeSpan.FromMilliseconds(3001));
        await dev.PublishAsync(DeviceTopics.Scan, new { requestId = "r1", code = "BBB2" });
        var (_, late) = await dev.NextDecisionAsync("r1");
        Assert.False(late.GetProperty("open").GetBoolean());
        Assert.Equal(JsonValueKind.Null, late.GetProperty("grantId").ValueKind);

        var s = await host.StatusAsync();
        Assert.Equal(1, s.Decisions.Where(x => x.Outcome == nameof(Outcome.Allow)).Sum(x => x.Count));
    }

    [Fact]
    public async Task Passage_can_be_resent_but_counts_once_and_is_persisted_before_puback()
    {
        var (host, port) = await StartAsync();
        await using var _ = host;
        var (dev, _) = await VirtualDevice.ConnectAsync(port, "S1", S1Key);
        await using var __ = dev;

        await dev.PublishAsync(DeviceTopics.Scan, new { requestId = "r1", code = "CCC3" });
        var (_, d) = await dev.NextDecisionAsync("r1");
        var grantId = d.GetProperty("grantId").GetString();
        Assert.True(d.GetProperty("awaitsSensor").GetBoolean());
        await dev.PublishAsync(DeviceTopics.Ack, new { grantId, status = "applied" });

        var p1 = await dev.PublishAsync(DeviceTopics.Passage, new { sensorEventId = "s-1", grantId });
        Assert.True(p1.IsSuccess);
        // PUBACK geldiyse kayıt kalıcıdır.
        Assert.Equal(1, (await host.StatusAsync()).Passages.VerifiedEntries);

        var p2 = await dev.PublishAsync(DeviceTopics.Passage, new { sensorEventId = "s-1", grantId });
        Assert.True(p2.IsSuccess);
        Assert.Equal(1, (await host.StatusAsync()).Passages.VerifiedEntries);

        var bad = await dev.PublishAsync(DeviceTopics.Passage, new { grantId });
        Assert.Equal(MqttClientPublishReasonCode.PayloadFormatInvalid, bad.ReasonCode);
    }

    [Fact]
    public async Task Last_will_marks_the_device_offline()
    {
        var (host, port) = await StartAsync();
        await using var _ = host;
        var (dev, _) = await VirtualDevice.ConnectAsync(port, "G2", EdgeConfig.DeviceKey);
        await dev.PublishAsync(DeviceTopics.Status, new { online = true, firmware = "esp32-0.1.0" });
        await WaitAsync(async () => (await Health(host, "G2")) is { Online: true, Firmware: "esp32-0.1.0" });

        // Güç kesildi gibi: vasiyet mesajı yayımlanır.
        await dev.Client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder()
            .WithReason(MqttClientDisconnectOptionsReason.DisconnectWithWillMessage).Build());
        await WaitAsync(async () => (await Health(host, "G2")).Online == false);
        Assert.Equal(0, (await host.StatusAsync()).DeviceBroker!.ConnectedDevices);
        dev.Client.Dispose();
    }

    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("Koşul gerçekleşmedi.");
            }

            await Task.Delay(20);
        }
    }

    private static int FreePort()
    {
        using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}
