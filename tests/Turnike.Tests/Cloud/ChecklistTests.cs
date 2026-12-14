using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Turnike.Cloud;
using Turnike.Core;
using Turnike.Core.Security;
using Turnike.Edge;
using Turnike.Tests.Infrastructure;

namespace Turnike.Tests.Cloud;

/// <summary>
/// Etkinlik kontrol listesi (Master 19.3, 19.4): durumu insan işaretler, gerekçesiz risk kabulü ve kanıtsız "tamam" yok;
/// otomatik kontroller kutunun sağlık sinyalinden kanıt gösterir; tutanak indirilir; firma ayrımı korunur.
/// </summary>
public sealed class ChecklistTests : IAsyncLifetime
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

    private static Task<HttpResponseMessage> Put(HttpClient c, string key, string status, string? note = null, string? owner = null) =>
        c.PutAsJsonAsync($"/api/exhibitions/expo-1/checklist/{key}", new CheckUpdate(status, note, owner), Json.Options);

    [SkippableFact]
    public async Task Items_need_evidence_and_phases_complete_only_when_required_items_are_ready()
    {
        Skip.If(_db is null, "PostgreSQL yok (TURNIKE_TEST_PG).");
        var time = TestClock.Create();
        await using var cloud = new CloudHost(_db!, time: time);
        await cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        await cloud.SetupExhibitionAsync(CloudHost.TenantB, "expo-b");
        using var op = await cloud.AsUserAsync("operator", Roles.Operator, CloudHost.TenantA);
        using var viewer = await cloud.AsUserAsync("izleyici", Roles.Viewer, CloudHost.TenantA);
        using var other = await cloud.AsUserAsync("baska", Roles.Operator, CloudHost.TenantB);

        var v = (await viewer.GetFromJsonAsync<ChecklistView>("/api/exhibitions/expo-1/checklist", Json.Options))!;
        Assert.Equal(Checklist.Catalog.Count, v.Items.Count);
        Assert.All(v.Items, i => Assert.Equal(CheckStatus.Open, i.Status));
        Assert.All(v.Phases.Values, p => Assert.False(p.Complete));
        Assert.Equal(10, v.Phases[Checklist.PreLive].Total);

        // Kural: kanıtsız tamam, gerekçesiz risk, gerekli maddeye "uygulanmaz", bilinmeyen madde/durum, yetkisiz kişi.
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(op, "device", "done")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(op, "device", "accepted_risk", " ")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(op, "device", "na", "yok")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(op, "device", "bitti", "x")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Put(op, "nope", "done", "x")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(viewer, "device", "done", "x")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Put(other, "device", "done", "x")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync("/api/exhibitions/expo-1/checklist")).StatusCode);

        // İsteğe bağlı madde gerekçeyle "uygulanmaz" olabilir; otomatik kanıtlı madde notsuz tamamlanabilir.
        (await Put(op, "test-data", "na", "Deneme okutması yapılmadı")).EnsureSuccessStatusCode();
        (await Put(op, "lanes", "done")).EnsureSuccessStatusCode();

        foreach (var item in Checklist.Catalog.Where(c => c.Phase == Checklist.PreLive && c.Key != "lanes"))
        {
            var status = item.Key == "shadow" ? "accepted_risk" : "done";
            var r = await Put(op, item.Key, status, $"Kanıt: {item.Key}", item.Key == "exits" ? "Mekân işletmecisi B. Kaya" : null);
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        }

        v = (await viewer.GetFromJsonAsync<ChecklistView>("/api/exhibitions/expo-1/checklist", Json.Options))!;
        Assert.True(v.Phases[Checklist.PreLive].Complete);
        Assert.Equal(10, v.Phases[Checklist.PreLive].Ready);
        Assert.False(v.Phases[Checklist.Opening].Complete);
        var exits = v.Items.Single(i => i.Key == "exits");
        Assert.Equal(("Mekân işletmecisi B. Kaya", "operator"), (exits.Owner, exits.UpdatedBy));
        Assert.Equal(time.GetUtcNow(), exits.UpdatedAt);

        // Geri açmak aşamayı tekrar "hazır değil" yapar.
        (await Put(op, "network", "open")).EnsureSuccessStatusCode();
        v = (await viewer.GetFromJsonAsync<ChecklistView>("/api/exhibitions/expo-1/checklist", Json.Options))!;
        Assert.False(v.Phases[Checklist.PreLive].Complete);

        var md = await viewer.GetStringAsync("/api/exhibitions/expo-1/checklist.md");
        Assert.Contains("## Canlı pilot öncesi: HAZIR DEĞİL (9/10)", md, StringComparison.Ordinal);
        Assert.Contains("| Çıkış | Mekân işletmecisi B. Kaya | Tamam | Kanıt: exits | operator, 2026-12-15 07:00 |", md, StringComparison.Ordinal);
        Assert.Contains("Kabul edilen risk", md, StringComparison.Ordinal);
        Assert.Contains("checklist_accepted_risk", await (await cloud.AsUserAsync("yonetici", Roles.TenantAdmin, CloudHost.TenantA))
            .GetStringAsync("/api/audit"), StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task Automatic_checks_show_evidence_from_edge_heartbeat()
    {
        Skip.If(_db is null, "PostgreSQL yok (TURNIKE_TEST_PG).");
        var time = TestClock.Create();
        await using var cloud = new CloudHost(_db!, time: time);
        await cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        using var viewer = await cloud.AsUserAsync("izleyici", Roles.Viewer, CloudHost.TenantA);

        CheckView Item(ChecklistView v, string key) => v.Items.Single(i => i.Key == key);
        var v = (await viewer.GetFromJsonAsync<ChecklistView>("/api/exhibitions/expo-1/checklist", Json.Options))!;
        Assert.False(Item(v, "list-version").Auto!.Passed);
        Assert.Contains("sağlık sinyali yok", Item(v, "queue-empty").Auto!.Detail, StringComparison.Ordinal);
        Assert.False(Item(v, "retention").Auto!.Passed);
        Assert.True(Item(v, "alarms").Auto!.Passed);
        Assert.Null(Item(v, "device").Auto);

        await cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;KOD-AAA-111\n");
        await using (var edge = new EdgeHost(new EdgeConfig(), time, cloud))
        {
            Assert.Null((await edge.Sync.SyncOnceAsync()).Error);
            using var dev = edge.Device();
            Assert.True((await new VirtualGate(dev, "G1").ScanAsync("KOD-AAA-111")).Open);
            Assert.True(await edge.Services.GetRequiredService<HeartbeatService>().SendAsync(CancellationToken.None));

            v = (await viewer.GetFromJsonAsync<ChecklistView>("/api/exhibitions/expo-1/checklist", Json.Options))!;
            Assert.True(Item(v, "lanes").Auto!.Passed, Item(v, "lanes").Auto!.Detail);
            Assert.Contains("edge-1", Item(v, "lanes").Auto!.Detail, StringComparison.Ordinal);
            Assert.True(Item(v, "list-version").Auto!.Passed, Item(v, "list-version").Auto!.Detail);
            Assert.True(Item(v, "clock-disk").Auto!.Passed, Item(v, "clock-disk").Auto!.Detail);
            // Geçiş buluta gönderilmeden kuyruk boş sayılmaz.
            Assert.False(Item(v, "queue-empty").Auto!.Passed, Item(v, "queue-empty").Auto!.Detail);

            Assert.Null((await edge.Sync.SyncOnceAsync()).Error);
            Assert.True(await edge.Services.GetRequiredService<HeartbeatService>().SendAsync(CancellationToken.None));
            v = (await viewer.GetFromJsonAsync<ChecklistView>("/api/exhibitions/expo-1/checklist", Json.Options))!;
            Assert.True(Item(v, "queue-empty").Auto!.Passed, Item(v, "queue-empty").Auto!.Detail);
        }

        // Yeni liste yayımlanınca kutunun sürümü geride kalır; sinyal eskiyince kuyruk kanıtı da düşer.
        await cloud.ImportAsync("expo-1", "ticket_ref;code\nR2;KOD-BBB-222\n");
        time.Advance(TimeSpan.FromMinutes(10));
        v = (await viewer.GetFromJsonAsync<ChecklistView>("/api/exhibitions/expo-1/checklist", Json.Options))!;
        Assert.False(Item(v, "list-version").Auto!.Passed);
        Assert.False(Item(v, "queue-empty").Auto!.Passed);
        Assert.Contains("sinyal eski", Item(v, "queue-empty").Auto!.Detail, StringComparison.Ordinal);

        // Otomatik kontrol durumu değiştirmez: insan işaretlemeden açık kalır.
        Assert.All(v.Items, i => Assert.Equal(CheckStatus.Open, i.Status));
    }
}
