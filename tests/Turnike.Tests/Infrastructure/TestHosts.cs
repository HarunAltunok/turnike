using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Turnike.Cloud;
using Turnike.Cloud.Security;
using Turnike.Core;
using Turnike.Edge;

namespace Turnike.Tests.Infrastructure;

/// <summary>WAN bağlantısını taklit eder: açık, kapalı veya "istek gider ama yanıt kaybolur".</summary>
public sealed class NetworkSwitch
{
    public enum Mode
    {
        Up,
        Down,
        DropResponse,
    }

    public volatile Mode State = Mode.Up;

    public int Requests;
}

/// <summary>
/// Her test sınıfı için ayrı PostgreSQL veritabanı ve en az yetkili uygulama rolü (tablo sahibi değil, BYPASSRLS
/// değil). Göçler sahip rolüyle, uygulama ayrı rolle çalışır; böylece RLS gerçek koşulda sınanır. Sunucu yoksa
/// bulut testleri atlanır. Rol oluşturma yetkisi (CREATEROLE) yoksa sahip rolüyle devam edilir.
/// </summary>
public sealed class PostgresDatabase : IAsyncDisposable
{
    public const string AppPassword = "app-test-password";

    public static readonly string AdminConnectionString =
        Environment.GetEnvironmentVariable("TURNIKE_TEST_PG")
        ?? "Host=localhost;Port=5432;Username=turnike;Password=turnike;Database=postgres;Timeout=3";

    private PostgresDatabase(string name, string ownerConnectionString, string appConnectionString, string? appRole)
    {
        Name = name;
        OwnerConnectionString = ownerConnectionString;
        ConnectionString = appConnectionString;
        AppRole = appRole;
    }

    public string Name { get; }

    /// <summary>Şema sahibi (göç) bağlantısı.</summary>
    public string OwnerConnectionString { get; }

    /// <summary>Uygulama rolü bağlantısı.</summary>
    public string ConnectionString { get; }

    /// <summary>Ayrı uygulama rolü oluşturulabildiyse adı.</summary>
    public string? AppRole { get; }

    public static async Task<PostgresDatabase?> TryCreateAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var name = "turnike_test_" + suffix;
        string? role = "turnike_app_" + suffix;
        try
        {
            await using var conn = new NpgsqlConnection(AdminConnectionString);
            await conn.OpenAsync();
            await using (var cmd = new NpgsqlCommand($"CREATE DATABASE {name}", conn))
            {
                await cmd.ExecuteNonQueryAsync();
            }

            try
            {
                await using var r = new NpgsqlCommand($"CREATE ROLE {role} LOGIN PASSWORD '{AppPassword}' NOSUPERUSER NOBYPASSRLS", conn);
                await r.ExecuteNonQueryAsync();
            }
            catch (PostgresException)
            {
                role = null;
            }
        }
        catch (Exception e) when (e is NpgsqlException or System.Net.Sockets.SocketException or TimeoutException)
        {
            return null;
        }

        var owner = new NpgsqlConnectionStringBuilder(AdminConnectionString) { Database = name, Pooling = false }.ToString();
        var app = role is null
            ? owner
            : new NpgsqlConnectionStringBuilder(AdminConnectionString) { Database = name, Username = role, Password = AppPassword }.ToString();
        return new PostgresDatabase(name, owner, app, role);
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        try
        {
            await using var conn = new NpgsqlConnection(AdminConnectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS {Name} WITH (FORCE)", conn);
            await cmd.ExecuteNonQueryAsync();
            if (AppRole is not null)
            {
                await using var r = new NpgsqlCommand($"DROP ROLE IF EXISTS {AppRole}", conn);
                await r.ExecuteNonQueryAsync();
            }
        }
        catch (NpgsqlException)
        {
            // Temizlik başarısızsa test sonucu etkilenmez.
        }
    }
}

public sealed class CloudHost : WebApplicationFactory<CloudEntryPoint>
{
    public const string AdminKey = "test-admin";
    public const string TenantA = "tenant-a";
    public const string TenantB = "tenant-b";

    private readonly PostgresDatabase _db;
    private readonly Dictionary<string, string?> _extra;
    private readonly TimeProvider? _time;

    public CloudHost(PostgresDatabase db, Dictionary<string, string?>? extra = null, TimeProvider? time = null)
    {
        _db = db;
        _extra = extra ?? [];
        _time = time;
    }

    public PostgresDatabase Database => _db;

    /// <summary>Webhook gizli anahtarlarını şifreleyen test anahtarı (gerçek şifreleme yolu sınansın diye).</summary>
    private static readonly Lazy<string> WebhookKeyPath = new(() =>
    {
        var path = Path.Combine(Path.GetTempPath(), $"turnike-test-webhook-{Environment.ProcessId}.key");
        File.WriteAllText(path, Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        return path;
    });

    public static IReadOnlyList<(string EdgeId, string Tenant, string Key)> EdgeKeys { get; } =
    [
        ("edge-1", TenantA, "key-edge-1"),
        ("edge-2", TenantA, "key-edge-2"),
        ("edge-b", TenantB, "key-edge-b"),
    ];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        {
            // Program bazı ayarları oluşturma sırasında okur; UseSetting bu aşamada görünür.
            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Cloud"] = _db.ConnectionString,
                ["ConnectionStrings:CloudMaintenance"] = _db.OwnerConnectionString,
                ["Cloud:Database:AppRole"] = _db.AppRole,
                ["Cloud:Database:RequireLeastPrivilege"] = (_db.AppRole is not null).ToString(),
                ["Cloud:AdminKey"] = AdminKey,
                ["Cloud:AllowEdgeApiKeys"] = "true",
                ["Cloud:Sessions:PasswordIterations"] = "1000",
                ["Cloud:Sessions:LoginPerMinutePerIp"] = "1000",
                ["Cloud:Webhooks:SecretKeyPath"] = WebhookKeyPath.Value,
                ["Cloud:Webhooks:AllowInsecureUrls"] = "true",
                ["Cloud:Webhooks:AllowPrivateNetworks"] = "true",
                ["Cloud:Webhooks:PollMilliseconds"] = "100",
                ["Cloud:Webhooks:TimeoutSeconds"] = "3",
                ["Cloud:Integration:PublishDelayMs"] = "200",
                // Alarm gözlemcisi testlerde kendiliğinden çalışmaz; ayrıca sınanır (EvaluateOnceAsync).
                ["Cloud:Monitoring:Enabled"] = "false",
                ["Cloud:Retention:AutoPurge"] = "false",
                ["Logging:LogLevel:Default"] = "Warning",
            };
            for (var i = 0; i < EdgeKeys.Count; i++)
            {
                settings[$"Cloud:Edges:{i}:EdgeId"] = EdgeKeys[i].EdgeId;
                settings[$"Cloud:Edges:{i}:TenantId"] = EdgeKeys[i].Tenant;
                settings[$"Cloud:Edges:{i}:ApiKey"] = EdgeKeys[i].Key;
            }

            foreach (var (k, v) in _extra)
            {
                settings[k] = v;
            }

            foreach (var (k, v) in settings)
            {
                builder.UseSetting(k, v);
            }
        }

        if (_time is not null)
        {
            builder.ConfigureServices(s =>
            {
                s.RemoveAll<TimeProvider>();
                s.AddSingleton(_time);
            });
        }
    }

    public HttpClient Admin()
    {
        var c = CreateClient();
        c.DefaultRequestHeaders.Add("X-Admin-Key", AdminKey);
        return c;
    }

    public HttpClient AsEdge(string edgeId)
    {
        var key = EdgeKeys.First(k => k.EdgeId == edgeId).Key;
        var c = CreateClient();
        c.DefaultRequestHeaders.Add("X-Edge-Id", edgeId);
        c.DefaultRequestHeaders.Add("X-Api-Key", key);
        return c;
    }

    /// <summary>Kullanıcı oluşturur (yönetim anahtarıyla) ve oturum açmış istemci döner.</summary>
    public async Task<HttpClient> AsUserAsync(string username, string role, string? tenant, string password = "correct-horse-battery")
    {
        using (var admin = Admin())
        {
            var resp = await admin.PostAsJsonAsync("/api/users", new CreateUserRequest(username, username, password, role, tenant));
            Assert.True(resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.Conflict, await resp.Content.ReadAsStringAsync());
        }

        return await LoginAsync(username, password);
    }

    public async Task<HttpClient> LoginAsync(string username, string password)
    {
        var c = CreateClient();
        var login = await c.PostAsJsonAsync("/api/auth/login", new { username, password }).OkAsync<LoginResult>();
        c.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", login.Token);
        return c;
    }

    public async Task SetupExhibitionAsync(string tenant, string exhibitionId, string reentryMode = "Warn", string[]? days = null)
    {
        using var admin = Admin();
        (await admin.PostAsJsonAsync("/api/tenants", new CreateTenantRequest(tenant, tenant))).EnsureSuccessStatusCode();
        var resp = await admin.PostAsJsonAsync("/api/exhibitions", new CreateExhibitionRequest(
            exhibitionId, "Test Fuarı", "Europe/Istanbul", [.. (days ?? ["2026-12-15", "2026-12-16", "2026-12-17"])],
            reentryMode, 8000, tenant));
        Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());
    }

    public async Task<ImportResult> ImportAsync(string exhibitionId, string csv, bool dryRun = false, bool revokeMissing = false)
    {
        using var admin = Admin();
        var resp = await admin.PostAsync($"/api/exhibitions/{exhibitionId}/imports?dryRun={dryRun}&revokeMissing={revokeMissing}",
            new StringContent(csv, System.Text.Encoding.UTF8, "text/csv"));
        Assert.True(resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<ImportResult>(Json.Options))!;
    }

    public async Task<ExhibitionSummary> SummaryAsync(string exhibitionId)
    {
        using var admin = Admin();
        return (await admin.GetFromJsonAsync<ExhibitionSummary>($"/api/exhibitions/{exhibitionId}/summary", Json.Options))!;
    }

    public async Task<List<CloudTicket>> TicketsAsync(string exhibitionId)
    {
        var tenant = await Services.GetRequiredService<IdentityStore>().ExhibitionTenantAsync(exhibitionId, CancellationToken.None);
        return await Services.GetRequiredService<CloudStore>().TicketsAsync(tenant!, exhibitionId, CancellationToken.None);
    }
}

/// <summary>Bir Edge örneği. Aynı veritabanı yoluyla yeniden oluşturmak yeniden başlatmayı taklit eder.</summary>
public sealed class EdgeHost : WebApplicationFactory<EdgeEntryPoint>
{
    private readonly EdgeConfig _config;
    private readonly TimeProvider _provider;

    public EdgeHost(EdgeConfig config, FakeTimeProvider time, CloudHost? cloud = null, NetworkSwitch? network = null, bool realStopwatch = false)
    {
        _config = config;
        Time = time;
        _provider = realStopwatch ? new HybridTimeProvider(time) : time;
        Cloud = cloud;
        Network = network ?? new NetworkSwitch();
    }

    public FakeTimeProvider Time { get; }

    public CloudHost? Cloud { get; }

    public NetworkSwitch Network { get; }

    public AccessController Controller => Services.GetRequiredService<AccessController>();

    public CloudSync Sync => Services.GetRequiredService<CloudSync>();

    public StorageFaultInjector Faults => Services.GetRequiredService<StorageFaultInjector>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(_config.ToSettings(Cloud is not null)));
        builder.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Warning));
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton(_provider);
            if (Cloud is not null)
            {
                services.AddHttpClient(CloudSync.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => Cloud.Server.CreateHandler())
                    .AddHttpMessageHandler(() => new PassThrough(Network));
                // Canlı kanal (SignalR) da aynı test sunucusundan ve ağ anahtarından geçer. TestServer WebSocket'i
                // ayrı istemciyle desteklediği için uzun yoklama kullanılır.
                services.AddSingleton(new CloudLiveTransport(
                    () => new PassThrough(Network) { InnerHandler = Cloud.Server.CreateHandler() },
                    Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling));
            }
        });
    }

    public HttpClient Device()
    {
        var c = CreateClient();
        c.DefaultRequestHeaders.Add("X-Device-Key", EdgeConfig.DeviceKey);
        return c;
    }

    public HttpClient Kiosk()
    {
        var c = CreateClient();
        c.DefaultRequestHeaders.Add("X-Kiosk-Key", EdgeConfig.KioskKey);
        return c;
    }

    public HttpClient AdminClient()
    {
        var c = CreateClient();
        c.DefaultRequestHeaders.Add("X-Admin-Key", EdgeConfig.AdminKey);
        return c;
    }

    public async Task<EdgeStatus> StatusAsync()
    {
        using var c = AdminClient();
        return (await c.GetFromJsonAsync<EdgeStatus>("/api/status", Json.Options))!;
    }

    /// <summary>NetworkSwitch örneğini birden çok istemci zincirinde paylaşmak için ince sarmalayıcı.</summary>
    private sealed class PassThrough(NetworkSwitch inner) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref inner.Requests);
            switch (inner.State)
            {
                case NetworkSwitch.Mode.Down:
                    throw new HttpRequestException("Simulated WAN outage");
                case NetworkSwitch.Mode.DropResponse:
                    var resp = await base.SendAsync(request, ct);
                    resp.Dispose();
                    throw new HttpRequestException("Simulated lost response after server processed the request");
                default:
                    return await base.SendAsync(request, ct);
            }
        }
    }
}

public sealed record LaneConfig(string LaneId, string GateGroup, Direction Direction, SensorProfile Sensor, int DeadlineMs = 1500, bool ReplayOpensGate = false);

public sealed class EdgeConfig
{
    public const string DeviceKey = "test-device-key-0001";
    public const string KioskKey = "test-kiosk-key-00001";
    public const string AdminKey = "test-edge-admin-0001";

    public string EdgeId { get; init; } = "edge-1";

    public string TenantId { get; init; } = CloudHost.TenantA;

    public string ExhibitionId { get; init; } = "expo-1";

    public string DatabasePath { get; init; } = Path.Combine(Path.GetTempPath(), "turnike-tests", Guid.NewGuid().ToString("N"), "edge.db");

    public List<LaneConfig> Lanes { get; init; } =
    [
        new("G1", "main", Direction.Entry, SensorProfile.None),
        new("C1", "main", Direction.Exit, SensorProfile.None),
    ];

    public string StandaloneReentryMode { get; init; } = "Warn";

    public string[] StandaloneDays { get; init; } = ["2026-12-15", "2026-12-16", "2026-12-17"];

    /// <summary>Ek veya ezen ayarlar (ör. gerçek bulut adresi, istemci sertifikası).</summary>
    public Dictionary<string, string?> Extra { get; init; } = [];

    public Dictionary<string, string?> ToSettings(bool withCloud)
    {
        var s = new Dictionary<string, string?>
        {
            ["Edge:EdgeId"] = EdgeId,
            ["Edge:TenantId"] = TenantId,
            ["Edge:ExhibitionId"] = ExhibitionId,
            ["Edge:DatabasePath"] = DatabasePath,
            ["Edge:DeviceKey"] = DeviceKey,
            ["Edge:KioskKey"] = KioskKey,
            ["Edge:AdminKey"] = AdminKey,
            ["Edge:SweepIntervalMs"] = "3600000",
            ["Edge:Cloud:BaseUrl"] = withCloud ? "http://cloud.test/" : "",
            ["Edge:Cloud:ApiKey"] = withCloud ? CloudHost.EdgeKeys.First(k => k.EdgeId == EdgeId).Key : "",
            ["Edge:Cloud:BackgroundSync"] = "false",
            // Canlı kanal testlerde kendiliğinden eşitleme tetiklemesin; ayrıca sınanır.
            ["Edge:Cloud:Live"] = "false",
            ["Edge:Cloud:BatchSize"] = "500",
            ["Edge:StandalonePolicy:ReentryMode"] = StandaloneReentryMode,
            ["Logging:LogLevel:Default"] = "Warning",
        };
        for (var i = 0; i < StandaloneDays.Length; i++)
        {
            s[$"Edge:StandalonePolicy:Days:{i}"] = StandaloneDays[i];
        }

        foreach (var (k, v) in Extra)
        {
            s[k] = v;
        }

        for (var i = 0; i < Lanes.Count; i++)
        {
            var l = Lanes[i];
            s[$"Edge:Lanes:{i}:LaneId"] = l.LaneId;
            s[$"Edge:Lanes:{i}:GateGroup"] = l.GateGroup;
            s[$"Edge:Lanes:{i}:Direction"] = l.Direction.ToString();
            s[$"Edge:Lanes:{i}:Sensor"] = l.Sensor.ToString();
            s[$"Edge:Lanes:{i}:DeadlineMs"] = l.DeadlineMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
            s[$"Edge:Lanes:{i}:ReplayOpensGate"] = l.ReplayOpensGate.ToString();
            // Yük benzetimleri bir hatta saniyede binlerce okutma yollar; hız sınırı ayrıca sınanır.
            s.TryAdd($"Edge:Lanes:{i}:MaxRequestsPerSecond", "1000000");
        }

        return s;
    }
}

public static class TestClock
{
    /// <summary>2026-12-15 10:00 İstanbul.</summary>
    public static FakeTimeProvider Create() => new(new DateTimeOffset(2026, 12, 15, 7, 0, 0, TimeSpan.Zero));
}

public static class HttpAssert
{
    public static async Task<T> OkAsync<T>(this Task<HttpResponseMessage> call)
    {
        using var resp = await call;
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, $"{(int)resp.StatusCode}: {body}");
        return Json.Deserialize<T>(body);
    }
}

/// <summary>
/// Duvar saati sahte (etkinlik günü sabit), süre ölçümü gerçek. Yük testinde gecikme gerçek ölçülür,
/// geçerlilik günü ise deterministik kalır.
/// </summary>
public sealed class HybridTimeProvider(FakeTimeProvider wall) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => wall.GetUtcNow();

    public override long GetTimestamp() => global::System.Diagnostics.Stopwatch.GetTimestamp();

    public override long TimestampFrequency => global::System.Diagnostics.Stopwatch.Frequency;
}
