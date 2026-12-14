using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Server;
using Turnike.Cloud;
using Turnike.Core;
using Turnike.Core.Messaging;
using Turnike.Core.Security;
using Turnike.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Turnike.Tests.Integration;

/// <summary>Konu adları: kimlik parçaları joker/ayırıcı içeremez, ayrıştırma yalnız kendi biçimini kabul eder.</summary>
public class MqttTopicTests
{
    [Fact]
    public void Topics_are_built_and_parsed_strictly()
    {
        Assert.Equal("turnike/v1/t1/ex/expo/changed", MqttTopics.Changed("t1", "expo"));
        Assert.True(MqttTopics.TryParseEdge(MqttTopics.Telemetry("t1", "edge-1"), out var t, out var e, out var k));
        Assert.Equal(("t1", "edge-1", "telemetry"), (t, e, k));
        Assert.False(MqttTopics.TryParseEdge("turnike/v1/t1/ex/expo/changed", out _, out _, out _));
        Assert.False(MqttTopics.TryParseEdge("other/v1/t1/edge/e/telemetry", out _, out _, out _));
        Assert.False(MqttTopics.TryParseEdge("turnike/v1/t1/edge/e/telemetry/extra", out _, out _, out _));
        foreach (var bad in new[] { "a/b", "+", "#", "" })
        {
            Assert.Throws<ArgumentException>(() => MqttTopics.Changed(bad, "x"));
        }
    }
}

/// <summary>
/// İsteğe bağlı MQTT taşıması: bulut değişikliği haber verir, Edge HTTPS ile hemen eşitler; telemetri ve çevrimiçi
/// işareti bulutta görünür; konudaki firma ile kayıtlı firma tutmazsa mesaj atılır; aracı yokken her şey HTTPS ile sürer.
/// </summary>
public sealed class MqttTests : IAsyncLifetime
{
    private PostgresDatabase? _db;
    private MqttServer? _broker;
    private int _port;

    public async Task InitializeAsync()
    {
        _db = await PostgresDatabase.TryCreateAsync();
        _port = FreePort();
        _broker = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointPort(_port).WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
            .WithDefaultEndpointBoundIPV6Address(IPAddress.None).Build());
        await _broker.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_broker is not null)
        {
            await _broker.StopAsync();
            _broker.Dispose();
        }

        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    private Dictionary<string, string?> Mqtt(string prefix) => new()
    {
        [$"{prefix}:Mqtt:Enabled"] = "true",
        [$"{prefix}:Mqtt:Host"] = "127.0.0.1",
        [$"{prefix}:Mqtt:Port"] = _port.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    [SkippableFact]
    public async Task Cloud_change_wakes_edge_sync_and_edge_telemetry_reaches_cloud()
    {
        Skip.If(_db is null, "PostgreSQL yok (TURNIKE_TEST_PG).");
        await using var cloud = new CloudHost(_db!, Mqtt("Cloud"));
        await cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        await cloud.SetupExhibitionAsync(CloudHost.TenantB, "expo-b");
        var extra = Mqtt("Edge");
        extra["Edge:TelemetryIntervalSeconds"] = "5";
        await using var edge = new EdgeHost(new EdgeConfig { Extra = extra }, TestClock.Create(), cloud);
        _ = edge.Services; // konakları başlat
        _ = cloud.Services;

        await Eventually(async () => (await edge.StatusAsync()).Mqtt!.Connected, "Edge MQTT'ye bağlanmadı");
        await Eventually(() => Task.FromResult(cloud.Services.GetRequiredService<MqttBridge>().Connected), "Bulut MQTT'ye bağlanmadı");

        // Arka plan eşitlemesi testte kapalı: liste yalnız MQTT haberiyle tetiklenen eşitlemeyle gelebilir.
        Assert.Equal(0, (await edge.StatusAsync()).ListVersion);
        await cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;AAA\n");
        await Eventually(async () => (await edge.StatusAsync()).ListVersion == 1, "Edge listeyi almadı");
        Assert.True((await edge.StatusAsync()).Mqtt!.Notifications >= 1);

        // Başka firmanın değişikliği bu kutuya haber olarak gelmez. (İlk eşitlemedeki ilk yetki alımı gerçek bir
        // değişikliktir ve bir haber daha üretir; olağan teyitler üretmez, yoksa kutu sonsuz eşitlemeye girerdi.)
        await Task.Delay(1000);
        var settled = (await edge.StatusAsync()).Mqtt!.Notifications;
        await Task.Delay(1500);
        Assert.Equal(settled, (await edge.StatusAsync()).Mqtt!.Notifications);
        var before = (await edge.StatusAsync()).Mqtt!.Notifications;
        await cloud.ImportAsync("expo-b", "ticket_ref;code\nX1;Z\n");
        await Task.Delay(1000);
        Assert.Equal(before, (await edge.StatusAsync()).Mqtt!.Notifications);

        // Telemetri ve çevrimiçi işareti bulutta, yalnız kutunun firmasına görünür.
        using var a = await cloud.AsUserAsync("izleyici", Roles.Viewer, CloudHost.TenantA);
        await Eventually(async () =>
        {
            var t = await a.GetFromJsonAsync<JsonElement>("/api/telemetry", Json.Options);
            var e = t.GetProperty("edges").EnumerateArray().FirstOrDefault(x => x.GetProperty("edgeId").GetString() == "edge-1");
            return e.ValueKind == JsonValueKind.Object && e.GetProperty("online").ValueKind == JsonValueKind.True
                && e.GetProperty("telemetry").ValueKind == JsonValueKind.Object
                && e.GetProperty("telemetry").GetProperty("listVersion").GetInt64() == 1;
        }, "Telemetri buluta ulaşmadı");
        using var b = await cloud.AsUserAsync("baska", Roles.Viewer, CloudHost.TenantB);
        var other = await b.GetFromJsonAsync<JsonElement>("/api/telemetry", Json.Options);
        Assert.Empty(other.GetProperty("edges").EnumerateArray());
    }

    [SkippableFact]
    public async Task Spoofed_topic_is_rejected_and_broker_outage_does_not_stop_https()
    {
        Skip.If(_db is null, "PostgreSQL yok (TURNIKE_TEST_PG).");
        await using var cloud = new CloudHost(_db!, Mqtt("Cloud"));
        await cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        await cloud.SetupExhibitionAsync(CloudHost.TenantB, "expo-b");
        var bridge = cloud.Services.GetRequiredService<MqttBridge>();
        await Eventually(() => Task.FromResult(bridge.Connected), "Bulut MQTT'ye bağlanmadı");

        // edge-1 tenant-a'ya kayıtlı; tenant-b konusundan gelen telemetri atılır.
        using (var rogue = new MqttClientFactory().CreateMqttClient())
        {
            await rogue.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", _port).WithClientId("rogue").Build());
            await rogue.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic(MqttTopics.Telemetry(CloudHost.TenantB, "edge-1")).WithPayload("{\"listVersion\":999}")
                .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce).Build());
            await rogue.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic(MqttTopics.Telemetry(CloudHost.TenantA, "edge-1")).WithPayload("not json")
                .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce).Build());
        }

        await Eventually(() => Task.FromResult(bridge.Rejected >= 1), "Sahte konu reddedilmedi");
        using var b = await cloud.AsUserAsync("baska", Roles.Viewer, CloudHost.TenantB);
        Assert.Empty((await b.GetFromJsonAsync<JsonElement>("/api/telemetry", Json.Options)).GetProperty("edges").EnumerateArray());
        Assert.True(bridge.Connected); // bozuk mesaj bağlantıyı düşürmedi

        // Aracı kapanır: bulut ve Edge HTTPS ile çalışmaya devam eder.
        await _broker!.StopAsync();
        var extra = Mqtt("Edge");
        await using var edge = new EdgeHost(new EdgeConfig { Extra = extra }, TestClock.Create(), cloud);
        await cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;AAA\n");
        var sync = await edge.Sync.SyncOnceAsync();
        Assert.Null(sync.Error);
        var status = await edge.StatusAsync();
        Assert.Equal(1, status.ListVersion);
        Assert.False(status.Mqtt!.Connected);
        using var dev = edge.Device();
        Assert.True((await new VirtualGate(dev, "G1").ScanAsync("AAA")).Open);
    }

    private static async Task Eventually(Func<Task<bool>> check, string message, int timeoutMs = 15000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await check())
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail(message);
    }

    private static int FreePort()
    {
        using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}
