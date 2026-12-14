using System.Net.Http.Json;
using Turnike.Core;
using Turnike.Edge;
using Turnike.Tests.Infrastructure;

namespace Turnike.Tests.EndToEnd;

/// <summary>
/// MIMARI-v0.1 §3 ilk çalışan demo: CSV yükle → Edge indirsin → sanal kapıda okut → interneti kes →
/// kiosktan bilet → başka kapıda kullan → çık, tekrar gir → interneti getir → bulut sayımlarını karşılaştır.
/// </summary>
public sealed class DemoFlowTests : IAsyncLifetime
{
    private PostgresDatabase? _db;
    private CloudHost? _cloud;

    private CloudHost Cloud => _cloud ?? throw new SkipException("PostgreSQL yok (TURNIKE_TEST_PG).");

    private static readonly List<LaneConfig> TwoGates =
    [
        new("G1", "main", Direction.Entry, SensorProfile.None),
        new("C1", "main", Direction.Exit, SensorProfile.None),
    ];

    private static readonly List<LaneConfig> SixGates =
    [
        new("G1", "main", Direction.Entry, SensorProfile.None),
        new("G2", "main", Direction.Entry, SensorProfile.None),
        new("G3", "main", Direction.Entry, SensorProfile.Correlated),
        new("G4", "main", Direction.Entry, SensorProfile.Correlated),
        new("C1", "main", Direction.Exit, SensorProfile.None),
        new("C2", "main", Direction.Exit, SensorProfile.Correlated),
    ];

    public async Task InitializeAsync()
    {
        _db = await PostgresDatabase.TryCreateAsync();
        if (_db is not null)
        {
            _cloud = new CloudHost(_db.ConnectionString);
            await Cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        }
    }

    public async Task DisposeAsync()
    {
        if (_cloud is not null)
        {
            await _cloud.DisposeAsync();
        }

        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    private static async Task AssertCloudMatchesEdge(CloudHost cloud, EdgeHost edge)
    {
        var e = await edge.StatusAsync();
        var c = await cloud.SummaryAsync("expo-1");
        Assert.Equal(0, e.Outbox.Pending);
        Assert.Equal(0, e.Outbox.Conflict);
        Assert.Equal(e.Outbox.LastSeq, c.Edges.Single(x => x.EdgeId == e.EdgeId).ContiguousSeq);
        Assert.Equal(
            (e.Passages.VerifiedEntries, e.Passages.EstimatedEntries, e.Passages.VerifiedExits, e.Passages.EstimatedExits,
             e.Passages.UniqueTicketsEntered, e.Passages.InsideVerified, e.Passages.InsideEstimated, e.Passages.Uncertain, e.Passages.Pending),
            (c.VerifiedEntries, c.EstimatedEntries, c.VerifiedExits, c.EstimatedExits,
             c.UniqueTicketsEntered, c.InsideVerified, c.InsideEstimated, c.Uncertain, c.Pending));
        Assert.Equal(
            e.Decisions.OrderBy(d => d.Outcome).ThenBy(d => d.Reason).Select(d => (d.Outcome, d.Reason, d.Count)),
            c.Decisions.OrderBy(d => d.Outcome).ThenBy(d => d.Reason).Select(d => (d.Outcome, d.Reason, d.Count)));
    }

    [SkippableFact]
    public async Task First_demo_flow_with_internet_cut_kiosk_ticket_and_reconciliation()
    {
        // 1. Bulutta CSV
        var import = await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;00042\nR2;42\nR3;0007\n");
        Assert.True(import.Applied);

        // 2. Edge listeyi indirip etkinleştirir
        await using var edge = new EdgeHost(new EdgeConfig { Lanes = SixGates }, TestClock.Create(), Cloud);
        Assert.False(edge.Controller.Ready);
        var first = await edge.Sync.SyncOnceAsync();
        Assert.Null(first.Error);
        Assert.Equal(ActivationStatus.Activated, first.Activation!.Status);
        Assert.True(edge.Controller.Ready);

        using var http = edge.Device();
        var g1 = new VirtualGate(http, "G1");
        var g3 = new VirtualGate(http, "G3");
        var c1 = new VirtualGate(http, "C1");

        // 3. Sanal kapıda okut, yerel kararı gör
        Assert.True((await g1.ScanAsync("00042")).Open);
        Assert.Equal(Reason.UnknownCredential, (await g1.ScanAsync("99999")).Reason);

        // 4. İnternet kesildi
        edge.Network.State = NetworkSwitch.Mode.Down;
        var offline = await edge.Sync.SyncOnceAsync();
        Assert.False(offline.PushOk);
        Assert.True(edge.Controller.Ready); // karar vermeye devam

        // Bu sırada bulutta 0007 iptal edildi; Edge henüz bilmiyor (Master 11.5)
        var r3 = (await Cloud.TicketsAsync("expo-1")).Single(t => t.ExternalRef == "R3");
        using (var admin = Cloud.Admin())
        {
            (await admin.PostAsync($"/api/exhibitions/expo-1/tickets/{r3.TicketId}/revoke", null)).EnsureSuccessStatusCode();
        }

        Assert.True((await g1.ScanAsync("0007")).Open); // eski liste ile verilen karar korunur

        // 5. Kiosktan yeni bilet; ilk yanıt kayboldu varsayıp aynı istekle tekrar
        using var kiosk = edge.Kiosk();
        var k = await kiosk.PostAsJsonAsync("/api/kiosk/tickets", new KioskTicketRequest("desk-1-0001", null, null), Json.Options).OkAsync<KioskTicketResponse>();
        var kRetry = await kiosk.PostAsJsonAsync("/api/kiosk/tickets", new KioskTicketRequest("desk-1-0001", null, null), Json.Options).OkAsync<KioskTicketResponse>();
        Assert.Equal(k.TicketId, kRetry.TicketId);

        // 6. Başka kapıda (sensörlü) kullan
        var kg = await g3.ScanAsync(k.Code);
        Assert.True(kg.Open);
        Assert.Equal("Verified", (await g3.SensorAsync(kg.GrantId)).Result);

        // 7. Çık ve tekrar gir
        Assert.True((await c1.ScanAsync("00042")).Open);
        Assert.True((await g1.ScanAsync("00042")).Open);
        var reentry = await g1.ScanAsync("00042"); // çıkmadan ikinci giriş: uyarı modunda kabul + uyarı
        Assert.True(reentry.Open);
        Assert.Contains(Reason.AlreadyInside, reentry.Warnings);

        // 8. İnternet geri geldi: eksik sürümler ve olaylar tamamlanır
        edge.Network.State = NetworkSwitch.Mode.Up;
        var back = await edge.Sync.SyncOnceAsync();
        Assert.Null(back.Error);
        Assert.Equal(ActivationStatus.Activated, back.Activation!.Status);
        // Kiosk bileti buluta ulaşınca yeni sürüm yayımlanır; bir tur daha çekince Edge'de aynı kayıt "değişmedi" sayılır.
        var settle = await edge.Sync.SyncOnceAsync();
        Assert.Null(settle.Error);
        Assert.Equal(ActivationStatus.Activated, settle.Activation!.Status);
        Assert.Equal(0, settle.Activation.Added);

        // İptal artık sahada: sonraki giriş reddedilir, çıkış serbest
        Assert.Equal(Reason.Revoked, (await g1.ScanAsync("0007")).Reason);
        Assert.True((await c1.ScanAsync("0007")).Open);

        // Kiosk bileti bulutta aynı kimlikle var
        var cloudTickets = await Cloud.TicketsAsync("expo-1");
        Assert.Contains(cloudTickets, t => t.TicketId == k.TicketId && t.Code == k.Code && t.Source == "Kiosk");
        Assert.Equal(Presence.Inside, edge.Controller.StateOfCode(k.Code)!.Presence);

        await edge.Sync.SyncOnceAsync();
        await AssertCloudMatchesEdge(Cloud, edge);

        var summary = await Cloud.SummaryAsync("expo-1");
        Assert.Equal(1, summary.VerifiedEntries);
        Assert.Equal(4, summary.EstimatedEntries); // 00042 ×3, 0007 ×1
        Assert.Equal(3, summary.UniqueTicketsEntered);
        Assert.Equal(1, summary.KioskTickets);
        Assert.Equal(1, summary.RevokedTickets);
    }

    [SkippableFact]
    public async Task Lost_acknowledgement_is_retried_without_double_counting()
    {
        await Cloud.ImportAsync("expo-1", SyntheticTickets.Csv(50));
        await using var edge = new EdgeHost(new EdgeConfig { Lanes = TwoGates }, TestClock.Create(), Cloud);
        await edge.Sync.SyncOnceAsync();
        using var http = edge.Device();
        var g1 = new VirtualGate(http, "G1");
        for (var i = 1; i <= 50; i++)
        {
            Assert.True((await g1.ScanAsync(SyntheticTickets.Code(i))).Open);
        }

        edge.Network.State = NetworkSwitch.Mode.DropResponse; // bulut kaydeder, yanıt kaybolur
        var lost = await edge.Sync.SyncOnceAsync();
        Assert.False(lost.PushOk);
        Assert.True((await edge.StatusAsync()).Outbox.Pending > 0); // onaysız kayıt silinmez

        edge.Network.State = NetworkSwitch.Mode.Up;
        var retry = await edge.Sync.SyncOnceAsync();
        Assert.True(retry.PushOk);
        Assert.True(retry.Duplicates > 0);
        await AssertCloudMatchesEdge(Cloud, edge);
        Assert.Equal(50, (await Cloud.SummaryAsync("expo-1")).EstimatedEntries);
    }

    [SkippableFact]
    public async Task Restart_during_outage_keeps_queue_and_delivers_after_reconnect()
    {
        await Cloud.ImportAsync("expo-1", SyntheticTickets.Csv(20));
        var config = new EdgeConfig { Lanes = SixGates };
        var time = TestClock.Create();
        var network = new NetworkSwitch();
        string pendingGrant;
        await using (var edge = new EdgeHost(config, time, Cloud, network))
        {
            await edge.Sync.SyncOnceAsync();
            network.State = NetworkSwitch.Mode.Down;
            using var http = edge.Device();
            for (var i = 1; i <= 10; i++)
            {
                await new VirtualGate(http, "G1").ScanAsync(SyntheticTickets.Code(i));
            }

            pendingGrant = (await new VirtualGate(http, "G3").ScanAsync(SyntheticTickets.Code(11))).GrantId!;
        }

        // Elektrik kesintisi sonrası, internet hâlâ yok
        await using var restarted = new EdgeHost(config, time, Cloud, network);
        Assert.True(restarted.Controller.Ready);
        var status = await restarted.StatusAsync();
        Assert.True(status.Outbox.Pending >= 12);
        Assert.Equal(Presence.Uncertain, restarted.Controller.StateOfCode(SyntheticTickets.Code(11))!.Presence);

        using var http2 = restarted.Device();
        Assert.True((await new VirtualGate(http2, "G2").ScanAsync(SyntheticTickets.Code(12))).Open);

        network.State = NetworkSwitch.Mode.Up;
        Assert.Null((await restarted.Sync.SyncOnceAsync()).Error);
        await AssertCloudMatchesEdge(Cloud, restarted);
        var c = await Cloud.SummaryAsync("expo-1");
        Assert.Equal(11, c.EstimatedEntries);
        Assert.Equal(1, c.Uncertain);
    }

    [SkippableFact]
    public async Task Deadline_cancellation_is_reflected_in_cloud_counts()
    {
        await Cloud.ImportAsync("expo-1", SyntheticTickets.Csv(3));
        await using var edge = new EdgeHost(new EdgeConfig { Lanes = TwoGates }, TestClock.Create(), Cloud);
        await edge.Sync.SyncOnceAsync();
        using var http = edge.Device();
        edge.Faults.BeforeCommit = () => edge.Time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(Reason.DeadlineExceeded, (await new VirtualGate(http, "G1").ScanAsync(SyntheticTickets.Code(1))).Reason);
        edge.Faults.BeforeCommit = null;
        Assert.True((await new VirtualGate(http, "G1").ScanAsync(SyntheticTickets.Code(2))).Open);
        await edge.Sync.SyncOnceAsync();
        await AssertCloudMatchesEdge(Cloud, edge);
    }

    [SkippableFact]
    public async Task Corrupted_or_stale_list_is_rejected_and_running_list_kept()
    {
        await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;A\n");
        await using var edge = new EdgeHost(new EdgeConfig { Lanes = TwoGates }, TestClock.Create(), Cloud);
        await edge.Sync.SyncOnceAsync();
        Assert.Equal(1, edge.Controller.ListVersion);

        using var http = Cloud.AsEdge("edge-1");
        var snap = (await http.GetFromJsonAsync<ListSnapshotDto>("/api/edge/exhibitions/expo-1/list?known=0", Json.Options))!;

        var tampered = snap with { Version = 2, Tickets = [snap.Tickets[0] with { Code = "HACK" }] };
        Assert.Equal(ActivationStatus.Rejected, (await edge.Controller.ActivateAsync(tampered)).Status);

        var sameVersionOtherContent = snap with { Tickets = [snap.Tickets[0] with { Code = "B" }] };
        sameVersionOtherContent = sameVersionOtherContent with
        {
            Digest = ListDigest.Compute(snap.ExhibitionId, snap.Version, snap.Policy, sameVersionOtherContent.Tickets),
        };
        var r = await edge.Controller.ActivateAsync(sameVersionOtherContent);
        Assert.Equal(ActivationStatus.Rejected, r.Status);
        Assert.Contains("Aynı sürüm", r.Error);

        Assert.Equal(ActivationStatus.AlreadyActive, (await edge.Controller.ActivateAsync(snap)).Status);
        var otherTenant = snap with { TenantId = CloudHost.TenantB };
        Assert.Equal(ActivationStatus.Rejected, (await edge.Controller.ActivateAsync(otherTenant)).Status);

        using var dev = edge.Device();
        Assert.True((await new VirtualGate(dev, "G1").ScanAsync("A")).Open);
        Assert.False((await new VirtualGate(dev, "G1").ScanAsync("HACK")).Open);
    }
}
