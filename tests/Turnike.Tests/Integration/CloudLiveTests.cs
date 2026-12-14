using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Turnike.Cloud;
using Turnike.Core;
using Turnike.Tests.Infrastructure;

namespace Turnike.Tests.Integration;

/// <summary>
/// Bulut → Edge canlı kanalı (SignalR, /hubs/edge): değişiklik haberi eşitlemeyi hemen başlatır; yalnız kutu kimliği
/// bağlanır; kutu başka firmanın etkinliğini izleyemez; kanal koparsa HTTPS eşitlemesi aynı sonuca varır.
/// </summary>
public sealed class CloudLiveTests : IAsyncLifetime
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
    public async Task List_change_reaches_edge_through_signalr_without_waiting_for_the_poll()
    {
        Skip.If(_db is null, "PostgreSQL yok (TURNIKE_TEST_PG).");
        await using var cloud = new CloudHost(_db!);
        await cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        await cloud.SetupExhibitionAsync(CloudHost.TenantB, "expo-b");
        await using var edge = new EdgeHost(new EdgeConfig { Extra = new() { ["Edge:Cloud:Live"] = "true" } }, TestClock.Create(), cloud);
        _ = edge.Services;

        await Eventually(async () => (await edge.StatusAsync()).CloudLive is { Connected: true }, "Edge canlı kanala bağlanmadı");

        // Arka plan eşitlemesi testte kapalı: liste yalnız canlı haberle tetiklenen eşitlemeyle gelebilir.
        await cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;AAA\n");
        await Eventually(async () => (await edge.StatusAsync()).ListVersion == 1, "Edge listeyi almadı");
        // Bağlanınca tetiklenen ilk eşitleme listeyi haberden önce getirebilir; haber yine de gelmeli.
        await Eventually(async () => (await edge.StatusAsync()).CloudLive!.Notifications >= 1, "Canlı haber gelmedi");

        // İptal de saniyeler içinde kapıya ulaşır.
        using var op = await cloud.AsUserAsync("operator", Turnike.Core.Security.Roles.Operator, CloudHost.TenantA);
        var tickets = await cloud.TicketsAsync("expo-1");
        (await op.PostAsync($"/api/exhibitions/expo-1/tickets/{tickets[0].TicketId}/revoke", null)).EnsureSuccessStatusCode();
        await Eventually(async () => (await edge.StatusAsync()).ListVersion == 2, "İptal Edge'e ulaşmadı");
        using var dev = edge.Device();
        Assert.False((await new VirtualGate(dev, "G1").ScanAsync("AAA")).Open);

        // Başka firmanın değişikliği bu kutuya haber olarak gelmez.
        // Önceki değişikliklerin geç gelen haberleri bitene kadar sayaç durulsun (yük altında 800 ms yetmeyebiliyor).
        var before = (await edge.StatusAsync()).CloudLive!.Notifications;
        for (var settled = 0; settled < 3;)
        {
            await Task.Delay(500);
            var now = (await edge.StatusAsync()).CloudLive!.Notifications;
            settled = now == before ? settled + 1 : 0;
            before = now;
        }
        await cloud.ImportAsync("expo-b", "ticket_ref;code\nX1;Z\n");
        await Task.Delay(1200);
        Assert.Equal(before, (await edge.StatusAsync()).CloudLive!.Notifications);
    }

    [SkippableFact]
    public async Task Only_edges_connect_and_only_to_their_own_tenant()
    {
        Skip.If(_db is null, "PostgreSQL yok (TURNIKE_TEST_PG).");
        await using var cloud = new CloudHost(_db!);
        await cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        await cloud.SetupExhibitionAsync(CloudHost.TenantB, "expo-b");

        HubConnection Build(Action<Microsoft.AspNetCore.Http.Connections.Client.HttpConnectionOptions>? auth) => new HubConnectionBuilder()
            .WithUrl(new Uri(cloud.Server.BaseAddress, EdgeHub.Path), o =>
            {
                o.HttpMessageHandlerFactory = _ => cloud.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
                auth?.Invoke(o);
            })
            .Build();

        // Kimliksiz bağlantı reddedilir.
        await using (var anon = Build(null))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => anon.StartAsync());
        }

        // Kullanıcı oturumu (panel) kutu kanalına bağlanamaz.
        using var viewer = await cloud.AsUserAsync("izleyici", Turnike.Core.Security.Roles.Viewer, CloudHost.TenantA);
        var token = viewer.DefaultRequestHeaders.Authorization!.Parameter;
        await using (var user = Build(o => o.AccessTokenProvider = () => Task.FromResult<string?>(token)))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => user.StartAsync());
        }

        var (edgeId, _, key) = CloudHost.EdgeKeys.First(k => k.Tenant == CloudHost.TenantA);
        await using var edge = Build(o =>
        {
            o.Headers["X-Edge-Id"] = edgeId;
            o.Headers["X-Api-Key"] = key;
        });
        await edge.StartAsync();
        await edge.InvokeAsync("Watch", "expo-1");
        var e = await Assert.ThrowsAsync<HubException>(() => edge.InvokeAsync("Watch", "expo-b"));
        Assert.Contains("bulunamadı", e.Message, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task Edge_keeps_syncing_over_https_when_the_live_channel_is_down()
    {
        Skip.If(_db is null, "PostgreSQL yok (TURNIKE_TEST_PG).");
        await using var cloud = new CloudHost(_db!);
        await cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        var network = new NetworkSwitch { State = NetworkSwitch.Mode.Down };
        await using var edge = new EdgeHost(new EdgeConfig { Extra = new() { ["Edge:Cloud:Live"] = "true" } }, TestClock.Create(), cloud, network);
        _ = edge.Services;
        await Task.Delay(500);
        Assert.False((await edge.StatusAsync()).CloudLive!.Connected);

        network.State = NetworkSwitch.Mode.Up;
        await cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;AAA\n");
        Assert.Null((await edge.Sync.SyncOnceAsync()).Error);
        Assert.Equal(1, (await edge.StatusAsync()).ListVersion);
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
}
