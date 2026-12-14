using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Turnike.Cloud;
using Turnike.Core;
using Turnike.Core.Security;
using Turnike.Tests.Infrastructure;
using Turnike.Tool;

namespace Turnike.Tests.Cloud;

/// <summary>
/// KVKK veri yaşam döngüsü (Master 12.5): silme tarihi ve onaylayan kaydedilir; etkinlik bitmeden silinmez; silmede
/// kişiye bağlanabilecek veri gider, kimliksiz kapanış raporu ve kanıt kalır; silinmiş etkinliğe veri girmez.
/// </summary>
public sealed class RetentionTests : IAsyncLifetime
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

    private async Task<long> CountAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_db!.OwnerConnectionString);
        await conn.OpenAsync();
        await using (var set = new NpgsqlCommand("SELECT set_config('turnike.tenant_id', $1, false)", conn))
        {
            set.Parameters.AddWithValue(CloudHost.TenantA);
            await set.ExecuteNonQueryAsync();
        }

        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [SkippableFact]
    public async Task Purge_removes_personal_data_keeps_anonymous_report_and_blocks_new_data()
    {
        Skip.If(_db is null, "PostgreSQL yok (TURNIKE_TEST_PG).");
        var time = TestClock.Create(); // 15 Aralık, etkinlik 15-17 Aralık
        await using var cloud = new CloudHost(_db!, time: time);
        await cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        await cloud.ImportAsync("expo-1", "ticket_ref;code\nZiyaretci-R1;KOD-AAA-111\nZiyaretci-R2;KOD-BBB-222\n");
        await using (var edge = new EdgeHost(new EdgeConfig(), time, cloud))
        {
            Assert.Null((await edge.Sync.SyncOnceAsync()).Error);
            using var dev = edge.Device();
            Assert.True((await new VirtualGate(dev, "G1").ScanAsync("KOD-AAA-111")).Open);
            Assert.False((await new VirtualGate(dev, "G1").ScanAsync("KOD-YOK-999")).Open);
            Assert.True((await new VirtualGate(dev, "C1").ScanAsync("KOD-AAA-111")).Open);
            Assert.Null((await edge.Sync.SyncOnceAsync()).Error);
        }

        using var admin = await cloud.AsUserAsync("yonetici", Roles.TenantAdmin, CloudHost.TenantA);
        using var op = await cloud.AsUserAsync("operator", Roles.Operator, CloudHost.TenantA);
        var before = await admin.GetFromJsonAsync<JsonElement>("/api/exhibitions/expo-1/report", Json.Options);
        Assert.True(await CountAsync("SELECT count(*) FROM events WHERE payload LIKE '%Ziyaretci-R1%' OR payload LIKE '%ticketId%'") > 0);

        // Silme tarihi: son günden sonra olmalı, onaylayan zorunlu; yalnız firma yöneticisi.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/exhibitions/expo-1/retention",
            new RetentionRequest("2026-12-17", "Hukuk", null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/exhibitions/expo-1/retention",
            new RetentionRequest("2027-01-31", " ", null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PutAsJsonAsync("/api/exhibitions/expo-1/retention",
            new RetentionRequest("2027-01-31", "Hukuk", null))).StatusCode);
        var set = await admin.PutAsJsonAsync("/api/exhibitions/expo-1/retention",
            new RetentionRequest("2027-01-31", "Organizatör veri sorumlusu A. Yılmaz", "Sözleşme md. 7"));
        Assert.True(set.IsSuccessStatusCode, await set.Content.ReadAsStringAsync());

        // Etkinlik bitmeden silinmez; onay metni aynen yazılmalı.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/exhibitions/expo-1/purge", new PurgeRequest("evet"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/exhibitions/expo-1/purge", new PurgeRequest("expo-1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync("/api/exhibitions/expo-1/purge", new PurgeRequest("expo-1"))).StatusCode);

        time.Advance(TimeSpan.FromDays(3)); // 18 Aralık (oturumlar sahte saatle doldu, yeniden giriş)
        admin.Dispose();
        using var admin2 = await cloud.LoginAsync("yonetici", "correct-horse-battery");
        var adminAfter = admin2;
        var purge = await adminAfter.PostAsJsonAsync("/api/exhibitions/expo-1/purge", new PurgeRequest("expo-1"));
        Assert.True(purge.IsSuccessStatusCode, await purge.Content.ReadAsStringAsync());
        var view = await purge.Content.ReadFromJsonAsync<RetentionView>(Json.Options);
        Assert.NotNull(view!.PurgedAt);
        Assert.Equal("yonetici", view.PurgedBy);
        Assert.Equal(2, view.Counts!.Value.GetProperty("ticketsDeleted").GetInt32());

        // Kişiye bağlanabilecek veri yok: bilet, kod, referans, bilet kimliği, liste içeriği.
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM tickets WHERE exhibition_id='expo-1'"));
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM ticket_state_view WHERE exhibition_id='expo-1'"));
        Assert.Equal(0, await CountAsync("""
            SELECT count(*) FROM events WHERE exhibition_id='expo-1'
              AND (payload LIKE '%KOD-%' OR payload LIKE '%Ziyaretci%' OR payload LIKE '%ticketId%' OR payload LIKE '%grantId%')
            """));
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM list_versions WHERE exhibition_id='expo-1' AND snapshot <> ''"));
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM decisions WHERE exhibition_id='expo-1' AND ticket_id IS NOT NULL"));
        Assert.True(await CountAsync("SELECT count(*) FROM events WHERE exhibition_id='expo-1' AND payload LIKE '%laneId%'") > 0);

        // Kimliksiz kapanış raporu aynen kalır.
        var after = await adminAfter.GetFromJsonAsync<JsonElement>("/api/exhibitions/expo-1/report", Json.Options);
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(
            System.Text.Json.Nodes.JsonNode.Parse(before.GetProperty("lanes").GetRawText()),
            System.Text.Json.Nodes.JsonNode.Parse(after.GetProperty("lanes").GetRawText())));
        Assert.True(before.GetProperty("lanes").GetArrayLength() > 0);

        // Silinmiş etkinliğe veri girmez, liste dağıtılmaz, ikinci silme yok.
        using (var sysAdmin = cloud.Admin())
        {
            var imp = await sysAdmin.PostAsync("/api/exhibitions/expo-1/imports", new StringContent("ticket_ref;code\nX;Y\n", System.Text.Encoding.UTF8, "text/csv"));
            Assert.Equal(HttpStatusCode.Conflict, imp.StatusCode);
        }

        using var edgeClient = cloud.AsEdge("edge-1");
        Assert.Equal(HttpStatusCode.Gone, (await edgeClient.GetAsync("/api/edge/exhibitions/expo-1/list")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await adminAfter.PostAsJsonAsync("/api/exhibitions/expo-1/purge", new PurgeRequest("expo-1"))).StatusCode);
        Assert.Contains("exhibition_purged", await adminAfter.GetStringAsync("/api/audit"), StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task Due_exhibitions_are_purged_automatically_on_their_date()
    {
        Skip.If(_db is null, "PostgreSQL yok (TURNIKE_TEST_PG).");
        var time = TestClock.Create();
        await using var cloud = new CloudHost(_db!, time: time);
        await cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        await cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-2");
        await cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;AAA\n");
        using var admin = await cloud.AsUserAsync("yonetici", Roles.TenantAdmin, CloudHost.TenantA);
        (await admin.PutAsJsonAsync("/api/exhibitions/expo-1/retention", new RetentionRequest("2026-12-20", "Veri sorumlusu", null))).EnsureSuccessStatusCode();
        var retention = cloud.Services.GetRequiredService<Retention>();

        time.Advance(TimeSpan.FromDays(4)); // 19 Aralık: tarih gelmedi
        Assert.Equal(0, await retention.PurgeDueAsync(CancellationToken.None));
        time.Advance(TimeSpan.FromDays(1)); // 20 Aralık (İstanbul)
        Assert.Equal(1, await retention.PurgeDueAsync(CancellationToken.None));
        using var relog = await cloud.LoginAsync("yonetici", "correct-horse-battery");
        var v = await relog.GetFromJsonAsync<RetentionView>("/api/exhibitions/expo-1/retention", Json.Options);
        Assert.Equal(("system:retention", "Veri sorumlusu"), (v!.PurgedBy, v.ApprovedBy));
        var other = await relog.GetFromJsonAsync<RetentionView>("/api/exhibitions/expo-2/retention", Json.Options);
        Assert.Null(other!.PurgedAt); // tarihi girilmemiş etkinlik dokunulmaz
        Assert.Equal(0, await retention.PurgeDueAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Edge_wipe_refuses_unsynced_data_and_removes_the_local_copy()
    {
        var config = new EdgeConfig();
        await using (var edge = new EdgeHost(config, TestClock.Create()))
        {
            using (var admin = edge.AdminClient())
            {
                (await admin.PostAsync("/api/admin/lists/csv?activate=true", new StringContent("code;ticket_ref\nAAA;R1\n"))).EnsureSuccessStatusCode();
            }

            using var dev = edge.Device();
            Assert.True((await new VirtualGate(dev, "G1").ScanAsync("AAA")).Open);
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var o = new StringWriter();
        var e = new StringWriter();
        Assert.Equal(1, await Cli.RunAsync(["edge", "wipe", "--db", config.DatabasePath], o, e, new StringReader("")));
        Assert.Contains("ulaşmamış", e.ToString() + o.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(config.DatabasePath));

        o = new StringWriter();
        Assert.Equal(0, await Cli.RunAsync(["edge", "wipe", "--db", config.DatabasePath, "--force-unsynced"], o, e, new StringReader("")));
        Assert.False(File.Exists(config.DatabasePath));
        Assert.False(File.Exists(config.DatabasePath + "-wal"));
        Assert.Contains("Bilet 1", o.ToString(), StringComparison.Ordinal);
    }
}
