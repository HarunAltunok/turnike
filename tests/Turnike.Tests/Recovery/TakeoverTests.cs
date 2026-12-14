using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Turnike.Cloud;
using Turnike.Core;
using Turnike.Edge;
using Turnike.Edge.Recovery;
using Turnike.Tests.Infrastructure;

namespace Turnike.Tests.Recovery;

/// <summary>
/// Soğuk yedekle devralma ve yetki dönemi (Master 15.3): iki kutu aynı anda giriş izni vermez; eski olaylar
/// özgün kimlikleriyle uzlaşır; boşluk görünür kalır; eski kutu geri gelince ikinci karar yolu açılmaz.
/// </summary>
public sealed class TakeoverTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("turnike-takeover-").FullName;

    /// <summary>Bulut ve kutular aynı (sahte) saati paylaşır; sahada NTP ile hizalı varsayılır.</summary>
    private readonly FakeTimeProvider _time = TestClock.Create();
    private PostgresDatabase? _db;
    private CloudHost? _cloud;

    private CloudHost Cloud => _cloud ?? throw new SkipException("PostgreSQL yok (TURNIKE_TEST_PG).");

    public async Task InitializeAsync()
    {
        _db = await PostgresDatabase.TryCreateAsync();
        if (_db is not null)
        {
            _cloud = new CloudHost(_db, time: _time);
            await Cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1", reentryMode: "Block");
            await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;CODE-1\nR2;CODE-2\nR3;CODE-3\n");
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

        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private EdgeHost Edge(string edgeId, string dbPath, FakeTimeProvider time, NetworkSwitch? net = null, Dictionary<string, string?>? extra = null) =>
        new(new EdgeConfig { EdgeId = edgeId, DatabasePath = dbPath, Extra = extra ?? [] }, time, Cloud, net);

    private static async Task<ScanResponse> Scan(EdgeHost h, string lane, string code)
    {
        using var dev = h.Device();
        return await new VirtualGate(dev, lane).ScanAsync(code);
    }

    [SkippableFact]
    public async Task Cold_standby_takes_over_from_an_encrypted_backup_and_the_old_box_is_fenced_when_it_returns()
    {
        var time = _time;
        var keyPath = Path.Combine(_dir, "backup.key");
        File.WriteAllText(keyPath, Convert.ToBase64String(BackupCrypto.NewKey()));
        var backupDir = Path.Combine(_dir, "usb");
        var oldDb = Path.Combine(_dir, "old", "edge.db");
        var net = new NetworkSwitch();
        var backupSettings = new Dictionary<string, string?> { ["Edge:Backup:Directory"] = backupDir, ["Edge:Backup:EncryptionKeyPath"] = keyPath };

        string kioskCode;
        string backupFile;
        await using (var old = Edge("edge-1", oldDb, time, net, backupSettings))
        {
            Assert.Null((await old.Sync.SyncOnceAsync()).Error);
            Assert.True((await Scan(old, "G1", "CODE-1")).Open);           // R1 içeride, buluta gitti
            Assert.Null((await old.Sync.SyncOnceAsync()).Error);

            net.State = NetworkSwitch.Mode.Down;                            // WAN kesildi
            using var kiosk = old.Kiosk();
            kioskCode = (await kiosk.PostAsJsonAsync("/api/kiosk/tickets", new KioskTicketRequest("desk-1", null, null), Json.Options)
                .OkAsync<KioskTicketResponse>()).Code;                       // yalnız kutuda ve yedekte var
            Assert.True((await Scan(old, "G1", kioskCode)).Open);

            using var admin = old.AdminClient();
            var b = await admin.PostAsync("/api/admin/backup", null).OkAsync<JsonElement>();
            backupFile = b.GetProperty("path").GetString()!;
            Assert.EndsWith(".tkb", backupFile, StringComparison.Ordinal);

            time.Advance(TimeSpan.FromMinutes(1));
            Assert.True((await Scan(old, "G1", "CODE-2")).Open);           // yedekten SONRA: bu kayıt devralan kutuda yok
        } // ana kutu kayboldu (WAN hâlâ kesik)

        time.Advance(TimeSpan.FromSeconds(30));

        // Onaysız devralma yapılmaz.
        var newDb = Path.Combine(_dir, "standby", "edge.db");
        Assert.Throws<InvalidOperationException>(() => Restore.Run(new RestoreRequest(backupFile, newDb, "edge-2", keyPath), time));
        var restored = Restore.Run(new RestoreRequest(backupFile, newDb, "edge-2", keyPath, OldOwnerIsolatedConfirmed: true), time);
        Assert.Equal(("edge-1", 1, 2), (restored.FromEdgeId, restored.FromEpoch, restored.NewEpoch));
        Assert.Equal(1, restored.Contents.KioskTickets);
        Assert.Throws<IOException>(() => Restore.Run(new RestoreRequest(backupFile, newDb, "edge-2", keyPath, OldOwnerIsolatedConfirmed: true), time));

        time.Advance(TimeSpan.FromMinutes(1));
        await using (var standby = Edge("edge-2", newDb, time))
        {
            var st = await standby.StatusAsync();
            Assert.True(st.Ready, string.Join(", ", st.NotReadyReasons));
            Assert.Equal((2, "edge-1:1", true), (st.Authority!.Epoch, st.Authority.TakeoverFrom, st.Authority.GapUnresolved));

            // Yerel kiosk bileti devralan kutuda tanınır (bilinmeyen kod olarak reddedilmez).
            var k = await Scan(standby, "G1", kioskCode);
            Assert.True(k.Open, k.Reason.ToString());
            // R1 içeride görünüyor; boşluk onaylanmadan Block kesin engel uygulanmaz, uyarıyla geçer.
            var r1 = await Scan(standby, "G1", "CODE-1");
            Assert.True(r1.Open);
            Assert.Contains(Reason.TakeoverGapUnresolved, r1.Warnings);

            // Buluta bağlan: yüksek dönemle yetkiyi alır, eski kutunun yedekteki gönderilmemiş olaylarını özgün kimlikle iletir.
            var sync = await standby.Sync.SyncOnceAsync();
            Assert.Null(sync.Error);
            Assert.Equal(("edge-2", 2, AuthorityVerdicts.Holder), (standby.Sync.Status.Authority!.HolderEdgeId, standby.Sync.Status.Authority.Epoch,
                standby.Sync.Status.Authority.Verdict));
            Assert.Equal(0, (await standby.StatusAsync()).Outbox.Pending);

            // Görevli boşluğu inceleyip onaylar; kesin engel geri gelir.
            using var admin = standby.AdminClient();
            (await admin.PostAsync("/api/admin/takeover/confirm-gap", null)).EnsureSuccessStatusCode();
            var again = await Scan(standby, "G1", "CODE-1");
            Assert.False(again.Open);
            Assert.Equal(Reason.AlreadyInside, again.Reason);
        }

        var summary = await Cloud.SummaryAsync("expo-1");
        Assert.Equal(1, summary.KioskTickets); // eski kutunun çevrimdışı kiosk bileti buluta ulaştı (devralan kutu üzerinden)
        Assert.Contains(summary.Edges, s => s.EdgeId == "edge-1" && s.Epoch == 1);
        Assert.Contains(summary.Edges, s => s.EdgeId == "edge-2" && s.Epoch == 2);

        // Eski kutu geri geldi ve WAN da döndü: yetkisini kaybettiğini öğrenir, giriş izni vermez, çıkışı engellemez.
        net.State = NetworkSwitch.Mode.Up;
        await using (var back = Edge("edge-1", oldDb, time, net))
        {
            var sync = await back.Sync.SyncOnceAsync();
            Assert.Equal(AuthorityVerdicts.Superseded, back.Sync.Status.Authority!.Verdict);
            Assert.True(sync.PushOk, sync.Error); // yedekten sonraki gerçek olaylar (CODE-2) da kaybolmaz
            var entry = await Scan(back, "G1", "CODE-3");
            Assert.False(entry.Open);
            Assert.Equal(Reason.NotAuthoritative, entry.Reason);
            Assert.True((await Scan(back, "C1", "CODE-1")).Open);
            using var kiosk = back.Kiosk();
            Assert.Equal(HttpStatusCode.ServiceUnavailable,
                (await kiosk.PostAsJsonAsync("/api/kiosk/tickets", new KioskTicketRequest("desk-9", null, null), Json.Options)).StatusCode);
        }

        // Çit yeniden başlatmada da sürer (bulut erişilemese bile).
        net.State = NetworkSwitch.Mode.Down;
        await using (var again = Edge("edge-1", oldDb, time, net))
        {
            var st = await again.StatusAsync();
            Assert.False(st.Ready);
            Assert.Equal("edge-2", st.Authority!.Fence!.HolderEdgeId);
            Assert.Equal(Reason.NotAuthoritative, (await Scan(again, "G1", "CODE-3")).Reason);
        }

        // Eski kutunun yedekten sonra verdiği karar bulutta kayıtlı ama incelemeye düştü mü? (CODE-2 devirden önce verildi → çakışma yok)
        using var adminCloud = Cloud.Admin();
        var reviews = await adminCloud.GetFromJsonAsync<List<ReviewItemDto>>("/api/exhibitions/expo-1/reviews", Json.Options);
        Assert.DoesNotContain(reviews!, r => r.Kind == "authority_overlap");
        var view = await adminCloud.GetFromJsonAsync<AuthorityView>("/api/exhibitions/expo-1/authority", Json.Options);
        Assert.Equal(("edge-2", 2), (view!.Current!.HolderEdgeId, view.Current.Epoch));
        Assert.Equal([1, 2], view.History.Select(h => h.Epoch));
    }

    [SkippableFact]
    public async Task Planned_handover_fences_the_old_box_and_the_new_box_adopts_the_next_epoch()
    {
        var time = _time;
        await using var a = Edge("edge-1", Path.Combine(_dir, "a.db"), time);
        await using var b = Edge("edge-2", Path.Combine(_dir, "b.db"), time);
        Assert.Null((await a.Sync.SyncOnceAsync()).Error);
        Assert.True((await Scan(a, "G1", "CODE-1")).Open);

        // İkinci kutu aynı dönemle gelirse yetki ilk kutuda kalır ve inceleme kaydı açılır.
        Assert.Null((await b.Sync.SyncOnceAsync()).Error);
        Assert.Equal(AuthorityVerdicts.Superseded, b.Sync.Status.Authority!.Verdict);
        Assert.Equal(Reason.NotAuthoritative, (await Scan(b, "G1", "CODE-2")).Reason);

        using var op = await Cloud.AsUserAsync("sorumlu", Turnike.Core.Security.Roles.Operator, CloudHost.TenantA);
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsJsonAsync("/api/exhibitions/expo-1/authority", new AssignAuthorityRequest("edge-2", ""))).StatusCode);
        var assigned = await op.PostAsJsonAsync("/api/exhibitions/expo-1/authority",
            new AssignAuthorityRequest("edge-2", "Ana kutu fanı arızalı, planlı devir")).OkAsync<AuthorityDto>();
        Assert.Equal(2, assigned.Epoch);

        await a.Sync.SyncOnceAsync();
        Assert.Equal(Reason.NotAuthoritative, (await Scan(a, "G1", "CODE-2")).Reason);

        await b.Sync.SyncOnceAsync();
        Assert.Equal(AuthorityVerdicts.Adopt, b.Sync.Status.Authority!.Verdict);
        Assert.Equal(2, b.Controller.Epoch);
        Assert.True((await Scan(b, "G1", "CODE-2")).Open);
        Assert.Null((await b.Sync.SyncOnceAsync()).Error);

        var summary = await Cloud.SummaryAsync("expo-1");
        var stream = summary.Edges.Single(e => e.EdgeId == "edge-2" && e.Epoch == 2);
        Assert.True(stream.ContiguousSeq >= 1 && stream.ContiguousSeq == stream.MaxSeq);

        using var admin = Cloud.Admin();
        var reviews = await admin.GetFromJsonAsync<List<ReviewItemDto>>("/api/exhibitions/expo-1/reviews", Json.Options);
        Assert.Contains(reviews!, r => r.Kind == "authority_duplicate_epoch");
    }

    [SkippableFact]
    public async Task Old_box_deciding_after_the_takeover_is_flagged_for_review()
    {
        var time = _time;
        var net = new NetworkSwitch();
        await using var a = Edge("edge-1", Path.Combine(_dir, "a2.db"), time, net);
        Assert.Null((await a.Sync.SyncOnceAsync()).Error);
        net.State = NetworkSwitch.Mode.Down;

        using (var op = Cloud.Admin())
        {
            (await op.PostAsJsonAsync("/api/exhibitions/expo-1/authority", new AssignAuthorityRequest("edge-2", "test"))).EnsureSuccessStatusCode();
        }

        time.Advance(TimeSpan.FromMinutes(2));
        Assert.True((await Scan(a, "G1", "CODE-3")).Open); // eski kutu haberi olmadan izin verdi (adada)
        net.State = NetworkSwitch.Mode.Up;
        await a.Sync.SyncOnceAsync();

        using var admin = Cloud.Admin();
        var reviews = await admin.GetFromJsonAsync<List<ReviewItemDto>>("/api/exhibitions/expo-1/reviews", Json.Options);
        var overlap = Assert.Single(reviews!, r => r.Kind == "authority_overlap");
        Assert.Equal("edge-1:1", overlap.Ref);
        (await admin.PostAsync($"/api/exhibitions/expo-1/reviews/{overlap.Id}/resolve", null)).EnsureSuccessStatusCode();
        Assert.Empty((await admin.GetFromJsonAsync<List<ReviewItemDto>>("/api/exhibitions/expo-1/reviews", Json.Options))!);
    }

    [SkippableFact]
    public async Task Database_copied_from_another_box_without_the_takeover_tool_is_refused()
    {
        var time = _time;
        var src = Path.Combine(_dir, "src.db");
        await using (var a = Edge("edge-1", src, time))
        {
            await a.Sync.SyncOnceAsync();
        }

        await using var b = Edge("edge-2", src, time);
        var st = await b.StatusAsync();
        Assert.False(st.Ready);
        Assert.Contains(st.NotReadyReasons, r => r.Contains("edge-1", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task Relaying_another_edges_events_without_a_takeover_record_is_rejected()
    {
        using var http = Cloud.AsEdge("edge-2");
        var ev = new EdgeEventDto("foreign-1", "edge-1", 1, 1, EventTypes.Decision, "expo-1", DateTimeOffset.UtcNow,
            "{\"attemptId\":\"X\",\"laneId\":\"G1\",\"direction\":\"Entry\",\"ticketId\":null,\"outcome\":\"Deny\",\"reason\":\"UnknownCredential\"}");
        var r = await http.PostAsJsonAsync("/api/edge/ingest", new IngestRequest(Schema.Version, "edge-2", [ev]), Json.Options).OkAsync<IngestResponse>();
        Assert.Equal(IngestStatus.Rejected, r.Results.Single().Status);
    }
}
