using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Turnike.Cloud;
using Turnike.Cloud.Integration;
using Turnike.Core;
using Turnike.Core.Security;
using Turnike.Edge;
using Turnike.Tests.Infrastructure;

namespace Turnike.Tests.Cloud;

/// <summary>Alarm kuralları (Master 14.2), saf hesap.</summary>
public class AlarmRuleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    private static EdgeHeartbeat Healthy(params LaneHeartbeat[] lanes) => new("edge-1", "expo-1", Now, "test", true, [], true, true, 1, false,
        5, 0, null, Now, true, Now.AddMinutes(-5), 15, 50L * 1024 * 1024 * 1024, 4.2, lanes);

    private static List<AlarmCondition> Eval(AlarmRules rules, EdgeHeartbeat? h, DateTimeOffset? receivedAt = null, long latest = 5,
        string? holder = "edge-1", DateTimeOffset? at = null) =>
        rules.Evaluate(at ?? Now, [new MonitorExhibition("expo-1", holder, latest, Now.AddMinutes(-10))],
            h is null ? new Dictionary<string, MonitorEdge>() : new() { ["edge-1"] = new("edge-1", receivedAt ?? Now, h) });

    [Fact]
    public void Healthy_edge_raises_nothing_and_idle_lanes_are_not_faults()
    {
        var rules = new AlarmRules(new MonitoringOptions());
        Assert.Empty(Eval(rules, Healthy(new LaneHeartbeat("G1", false, null, null, 0, 0, 0))));
    }

    [Fact]
    public void Missing_or_silent_edge_is_critical_and_stale_content_is_ignored()
    {
        var rules = new AlarmRules(new MonitoringOptions());
        Assert.Equal(AlarmKinds.EdgeMissing, Assert.Single(Eval(rules, null, holder: null)).Kind);
        Assert.Equal(AlarmKinds.EdgeSilent, Assert.Single(Eval(rules, null)).Kind);

        // 3 sinyal (30 sn) içinde sessiz sayılmaz; sonrası kritik. Eski sinyaldeki "hazır değil" ayrıca alarm üretmez.
        var notReady = Healthy() with { Ready = false, NotReady = ["Liste yok"] };
        Assert.DoesNotContain(Eval(rules, notReady, Now.AddSeconds(-29)), c => c.Kind == AlarmKinds.EdgeSilent);
        var silent = Assert.Single(Eval(rules, notReady, Now.AddSeconds(-31)));
        Assert.Equal((AlarmKinds.EdgeSilent, AlarmSeverity.Critical), (silent.Kind, silent.Severity));
    }

    [Fact]
    public void Each_health_signal_maps_to_its_own_alarm()
    {
        var rules = new AlarmRules(new MonitoringOptions());
        var h = Healthy() with
        {
            Ready = false,
            NotReady = ["Depolama"],
            StorageHealthy = false,
            ClockTrusted = false,
            OutboxPending = 40,
            OldestPendingAt = Now.AddMinutes(-6),
            ListVersion = 4,
            DiskFreeBytes = 100L * 1024 * 1024,
            LastBackupAt = Now.AddMinutes(-41),
            LatencyP95Ms = 80,
        };
        var kinds = Eval(rules, h).Select(c => c.Kind).Order().ToList();
        Assert.Equal(new[]
        {
            AlarmKinds.BackupStale, AlarmKinds.Clock, AlarmKinds.DiskLow, AlarmKinds.EdgeNotReady, AlarmKinds.Latency,
            AlarmKinds.StaleList, AlarmKinds.Storage, AlarmKinds.SyncBacklog,
        }.Order(), kinds);

        // Saat güvenilir ama kutu saati bulutla farklı: uyarı.
        var skewed = Healthy() with { At = Now.AddSeconds(-40) };
        Assert.Equal(AlarmKinds.Clock, Assert.Single(Eval(rules, skewed)).Kind);

        // Yeni liste yeni yayımlandıysa kutuya ulaşması için süre tanınır.
        var fresh = rules.Evaluate(Now, [new MonitorExhibition("expo-1", "edge-1", 6, Now.AddMinutes(-1))],
            new Dictionary<string, MonitorEdge> { ["edge-1"] = new("edge-1", Now, Healthy()) });
        Assert.Empty(fresh);
    }

    [Fact]
    public void Lane_alarms_use_evidence_not_silence()
    {
        var rules = new AlarmRules(new MonitoringOptions());
        Assert.Empty(Eval(rules, Healthy(new LaneHeartbeat("G1", false, null, true, 2, 0, 0))));

        var lanes = new[]
        {
            new LaneHeartbeat("G1", false, Now, false, 2, 0, 0),  // kart koptu
            new LaneHeartbeat("G2", true, Now, true, 0, 0, 5),    // sensörlü hatta 5 izin geçişsiz doldu
            new LaneHeartbeat("G3", true, Now, true, 0, 0, 4),
        };
        var c = Eval(rules, Healthy(lanes));
        Assert.Contains(c, x => x is { Kind: AlarmKinds.LaneOffline, LaneId: "G1" });
        Assert.Contains(c, x => x is { Kind: AlarmKinds.SensorSuspect, LaneId: "G2" });
        Assert.DoesNotContain(c, x => x.LaneId == "G3");
        Assert.DoesNotContain(c, x => x.Kind == AlarmKinds.LaneCommands);

        // Kapı komutu sorun sayacı arttı: pencere boyunca alarm, sonra kendiliğinden kapanır.
        var failing = Healthy(new LaneHeartbeat("G1", false, Now, true, 3, 0, 0));
        Assert.Contains(Eval(rules, failing), x => x is { Kind: AlarmKinds.LaneCommands, LaneId: "G1" });
        Assert.Contains(Eval(rules, failing, receivedAt: Now.AddMinutes(4), at: Now.AddMinutes(4)), x => x.Kind == AlarmKinds.LaneCommands);
        var later = Eval(rules, failing, receivedAt: Now.AddMinutes(6), at: Now.AddMinutes(6));
        Assert.DoesNotContain(later, x => x.Kind is AlarmKinds.LaneCommands or AlarmKinds.EdgeSilent);
    }
}

/// <summary>Sağlık sinyali ve alarm yaşam döngüsü (gerçek bulut + Edge, sahte saat).</summary>
public sealed class MonitoringTests : IAsyncLifetime
{
    private PostgresDatabase? _db;

    public async Task InitializeAsync() => _db = await PostgresDatabase.TryCreateAsync();

    public async Task DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task Heartbeat_is_stored_per_tenant_and_identity_is_enforced()
    {
        Skip.If(_db is null, "PostgreSQL yok (TURNIKE_TEST_PG).");
        var time = TestClock.Create();
        await using var cloud = new CloudHost(_db!, time: time);
        await cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        await cloud.SetupExhibitionAsync(CloudHost.TenantB, "expo-b");
        await using var edge = new EdgeHost(new EdgeConfig(), time, cloud);
        var hb = edge.Services.GetRequiredService<HeartbeatService>();

        Assert.True(await hb.SendAsync(CancellationToken.None));
        Assert.NotNull((await edge.StatusAsync()).Heartbeat!.LastOkAt);

        using var a = await cloud.AsUserAsync("izleyici", Roles.Viewer, CloudHost.TenantA);
        var health = await a.GetFromJsonAsync<List<EdgeHealthDto>>("/api/edge-health", Json.Options);
        var h = Assert.Single(health!);
        Assert.Equal(("edge-1", "expo-1"), (h.EdgeId, h.ExhibitionId));
        Assert.Equal(["G1", "C1"], h.Heartbeat.Lanes.Select(l => l.LaneId));
        using var b = await cloud.AsUserAsync("baska", Roles.Viewer, CloudHost.TenantB);
        Assert.Empty((await b.GetFromJsonAsync<List<EdgeHealthDto>>("/api/edge-health", Json.Options))!);

        // Kutu başkası adına veya başka firmanın etkinliği için sinyal gönderemez.
        using var raw = cloud.AsEdge("edge-1");
        var spoof = hb.Build() with { EdgeId = "edge-2" };
        Assert.Equal(HttpStatusCode.BadRequest, (await raw.PostAsJsonAsync("/api/edge/heartbeat", spoof, Json.Options)).StatusCode);
        var foreign = hb.Build() with { ExhibitionId = "expo-b" };
        Assert.Equal(HttpStatusCode.NotFound, (await raw.PostAsJsonAsync("/api/edge/heartbeat", foreign, Json.Options)).StatusCode);
        using var viewer = await cloud.AsUserAsync("izleyici", Roles.Viewer, CloudHost.TenantA);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/edge/heartbeat", hb.Build(), Json.Options)).StatusCode);
    }

    [SkippableFact]
    public async Task Alarm_opens_on_three_missed_heartbeats_notifies_and_closes_when_signal_returns()
    {
        Skip.If(_db is null, "PostgreSQL yok (TURNIKE_TEST_PG).");
        var time = TestClock.Create();
        await using var cloud = new CloudHost(_db!, time: time);
        await cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        await cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-2");
        await cloud.SetupExhibitionAsync(CloudHost.TenantB, "expo-b", days: ["2027-03-01"]); // bugün etkin değil
        using var admin = cloud.Admin();
        (await admin.PostAsJsonAsync("/api/webhooks", new { url = "http://127.0.0.1:9/hook", categories = new[] { "alarm" }, tenantId = CloudHost.TenantA }))
            .EnsureSuccessStatusCode();
        await cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;AAA\n");

        await using var edge = new EdgeHost(new EdgeConfig(), time, cloud);
        Assert.Null((await edge.Sync.SyncOnceAsync()).Error); // yetkiyi alır, listeyi indirir
        var hb = edge.Services.GetRequiredService<HeartbeatService>();
        Assert.True(await hb.SendAsync(CancellationToken.None));
        var monitor = cloud.Services.GetRequiredService<AlarmMonitor>();

        using var op = await cloud.AsUserAsync("operator", Roles.Operator, CloudHost.TenantA);
        async Task<List<AlarmDto>> Open() => (await op.GetFromJsonAsync<List<AlarmDto>>("/api/alarms?open=true", Json.Options))!;

        await monitor.EvaluateOnceAsync(CancellationToken.None);
        // expo-2'de kutu yok; expo-1 sağlıklı. Bugün etkin olmayan etkinlik izlenmez.
        var only = Assert.Single(await Open());
        Assert.Equal((AlarmKinds.EdgeMissing, "expo-2"), (only.Kind, only.ExhibitionId));

        time.Advance(TimeSpan.FromSeconds(31));
        await monitor.EvaluateOnceAsync(CancellationToken.None);
        var silent = (await Open()).Single(x => x.Kind == AlarmKinds.EdgeSilent);
        Assert.Equal(("expo-1", "edge-1", AlarmSeverity.Critical), (silent.ExhibitionId, silent.EdgeId, silent.Severity));
        var firstSeen = silent.FirstSeen;

        // Sürmekte olan alarm yeniden açılmaz; son görülmesi ilerler.
        time.Advance(TimeSpan.FromSeconds(5));
        await monitor.EvaluateOnceAsync(CancellationToken.None);
        silent = (await Open()).Single(x => x.Kind == AlarmKinds.EdgeSilent);
        Assert.Equal(firstSeen, silent.FirstSeen);
        Assert.True(silent.LastSeen > firstSeen);

        // Sorumlu üstlenir ve aksiyonu yazar.
        var ack = await (await op.PostAsJsonAsync($"/api/alarms/{silent.AlarmId}/ack", new AckAlarmRequest("Sahadaki ekip modemi yeniden başlatıyor"), Json.Options))
            .Content.ReadFromJsonAsync<AlarmDto>(Json.Options);
        Assert.Equal(("operator", "Sahadaki ekip modemi yeniden başlatıyor"), (ack!.AcknowledgedBy, ack.Note));
        using var viewer = await cloud.AsUserAsync("izleyici", Roles.Viewer, CloudHost.TenantA);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"/api/alarms/{silent.AlarmId}/ack", new AckAlarmRequest("x"), Json.Options)).StatusCode);

        // Sinyal geri gelir: alarm kendiliğinden kapanır, geçmişte kalır.
        Assert.True(await hb.SendAsync(CancellationToken.None));
        await monitor.EvaluateOnceAsync(CancellationToken.None);
        Assert.DoesNotContain(await Open(), x => x.Kind == AlarmKinds.EdgeSilent);
        var all = (await op.GetFromJsonAsync<List<AlarmDto>>("/api/alarms", Json.Options))!;
        var closed = all.Single(x => x.AlarmId == silent.AlarmId);
        Assert.NotNull(closed.ClearedAt);
        Assert.Equal("Sahadaki ekip modemi yeniden başlatıyor", closed.Note);

        // Açılış ve kapanış webhook olarak kuyrukta; başka firma göremez.
        var deliveries = (await admin.GetFromJsonAsync<List<WebhookDeliveryDto>>($"/api/webhooks/deliveries?tenantId={CloudHost.TenantA}", Json.Options))!;
        Assert.Contains(deliveries, d => d.Type == "alarm.raised");
        Assert.Contains(deliveries, d => d.Type == "alarm.cleared");
        using var b = await cloud.AsUserAsync("baska", Roles.Viewer, CloudHost.TenantB);
        Assert.Empty((await b.GetFromJsonAsync<List<AlarmDto>>("/api/alarms", Json.Options))!);
        Assert.Equal(HttpStatusCode.NotFound, (await (await cloud.AsUserAsync("baska-op", Roles.Operator, CloudHost.TenantB))
            .PostAsJsonAsync($"/api/alarms/{silent.AlarmId}/ack", new AckAlarmRequest("x"), Json.Options)).StatusCode);

        // Denetim kaydında üstlenme var.
        using var tadmin = await cloud.AsUserAsync("yonetici", Roles.TenantAdmin, CloudHost.TenantA);
        var audit = await tadmin.GetStringAsync("/api/audit");
        Assert.Contains("alarm_ack", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Edge_reports_expired_grants_without_passage_per_sensor_lane()
    {
        var time = TestClock.Create();
        await using var edge = new EdgeHost(new EdgeConfig
        {
            Lanes = [new("S1", "main", Direction.Entry, SensorProfile.Correlated), new("C1", "main", Direction.Exit, SensorProfile.None)],
            StandaloneReentryMode = "Off",
        }, time);
        using (var admin = edge.AdminClient())
        {
            (await admin.PostAsync("/api/admin/lists/csv?activate=true", new StringContent("code;ticket_ref\nA1;R1\nA2;R2\nA3;R3\n"))).EnsureSuccessStatusCode();
        }

        using var dev = edge.Device();
        var gate = new VirtualGate(dev, "S1");
        foreach (var code in new[] { "A1", "A2" })
        {
            Assert.True((await gate.ScanAsync(code)).Open);
            time.Advance(TimeSpan.FromSeconds(30));
            await edge.Controller.SweepAsync();
        }

        var hb = edge.Services.GetRequiredService<HeartbeatService>();
        Assert.Equal(2, hb.Build().Lanes.Single(l => l.LaneId == "S1").ExpiredWithoutPassage);

        // Doğrulanmış geçiş sayacı sıfırlar.
        var open = await gate.ScanAsync("A3");
        (await dev.PostAsJsonAsync("/api/lanes/S1/passage", new PassageRequest("s-1", open.GrantId), Json.Options)).EnsureSuccessStatusCode();
        var lane = hb.Build().Lanes.Single(l => l.LaneId == "S1");
        Assert.Equal((0, true), (lane.ExpiredWithoutPassage, lane.Sensor));
    }
}
