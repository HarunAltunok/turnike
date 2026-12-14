using Microsoft.Extensions.Options;
using Turnike.Core;
using Turnike.Edge;

var builder = WebApplication.CreateBuilder(args);

// Sahada Ubuntu'da systemd, Windows'ta Windows hizmeti olarak çalışır (Master 6.3). Docker gerekmez.
builder.Services.AddSystemd();
builder.Services.AddWindowsService();

builder.Services.Configure<EdgeOptions>(builder.Configuration.GetSection(EdgeOptions.Section));
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<StorageFaultInjector>();
builder.Services.AddSingleton(sp => new EdgeStore(
    sp.GetRequiredService<IOptions<EdgeOptions>>().Value.DatabasePath,
    sp.GetRequiredService<StorageFaultInjector>()));
builder.Services.AddSingleton<AccessController>();
builder.Services.AddSingleton<CloudSync>();
builder.Services.AddHostedService<CloudSyncService>();
builder.Services.AddHostedService<SweepService>();
builder.Services.AddHttpClient(CloudSync.HttpClientName, (sp, http) =>
{
    var o = sp.GetRequiredService<IOptions<EdgeOptions>>().Value;
    if (!string.IsNullOrEmpty(o.Cloud.BaseUrl))
    {
        http.BaseAddress = new Uri(o.Cloud.BaseUrl.TrimEnd('/') + "/");
    }

    http.Timeout = TimeSpan.FromMilliseconds(o.Cloud.RequestTimeoutMs);
    if (!string.IsNullOrEmpty(o.Cloud.ApiKey))
    {
        http.DefaultRequestHeaders.Add("X-Api-Key", o.Cloud.ApiKey);
    }

    http.DefaultRequestHeaders.Add("X-Edge-Id", o.EdgeId);
});

var app = builder.Build();

// Liste, durumlar ve kuyruk yüklenmeden istek kabul edilmez.
app.Services.GetRequiredService<AccessController>().Initialize();

app.UseDefaultFiles();
app.UseStaticFiles();

var edge = app.Services.GetRequiredService<IOptions<EdgeOptions>>().Value;

// ---- Kapı cihazları (HTTP adaptörü) ----
var device = app.MapGroup("/api/lanes/{laneId}").AddEndpointFilter(KeyFilter(edge.DeviceKey, "X-Device-Key"));

device.MapPost("/scan", async (string laneId, ScanRequest req, AccessController c, TimeProvider time, CancellationToken ct) =>
{
    var arrival = time.GetTimestamp();
    return await Handle(() => c.ScanAsync(laneId, req, arrival, ct));
});

device.MapPost("/passage", (string laneId, PassageRequest req, AccessController c, CancellationToken ct) =>
    Handle(() => c.PassageAsync(laneId, req, ct)));

device.MapPost("/grants/{grantId}/not-applied", (string laneId, string grantId, AccessController c, CancellationToken ct) =>
    Handle(async () => new { status = await c.GrantNotAppliedAsync(laneId, grantId, ct) }));

// ---- Kiosk / görevli masası ----
app.MapPost("/api/kiosk/tickets", (KioskTicketRequest req, AccessController c, CancellationToken ct) =>
        Handle(() => c.IssueKioskTicketAsync(req, ct)))
    .AddEndpointFilter(KeyFilter(edge.KioskKey, "X-Kiosk-Key"));

// ---- Yönetim ----
var admin = app.MapGroup("/api/admin").AddEndpointFilter(KeyFilter(edge.AdminKey, "X-Admin-Key"));

admin.MapPost("/lists/csv", async (HttpRequest http, bool? activate, AccessController c, CancellationToken ct) =>
{
    using var reader = new StreamReader(http.Body, System.Text.Encoding.UTF8);
    var csv = await reader.ReadToEndAsync(ct);
    return await Handle(async () =>
    {
        var (preview, activation) = await c.ImportCsvAsync(csv, activate ?? false, ct);
        return new
        {
            preview.DataLines,
            valid = preview.Rows.Count,
            preview.ErrorCount,
            preview.WarningCount,
            preview.CanActivate,
            issues = preview.Issues,
            activation,
        };
    });
});

admin.MapPost("/clock/confirm", (AccessController c, CancellationToken ct) =>
    Handle(async () => { await c.ConfirmClockAsync(ct); return new { clockTrusted = true }; }));

admin.MapPost("/sync", (CloudSync s, CancellationToken ct) => Handle(() => s.SyncOnceAsync(ct)));

admin.MapPost("/backup", (EdgeStore store, TimeProvider time) =>
{
    var path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(edge.DatabasePath))!, "backup",
        $"edge-{time.GetUtcNow():yyyyMMddHHmmss}.db");
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    store.BackupTo(path);
    return Results.Ok(new { path });
});

// ---- Durum ----
app.MapGet("/api/status", (AccessController c, CloudSync s) => c.Status() with { Sync = s.Status });
app.MapGet("/health/live", () => Results.Ok(new { live = true }));
app.MapGet("/health/ready", (AccessController c) =>
    c.Ready ? Results.Ok(new { ready = true }) : Results.Json(new { ready = false }, statusCode: 503));

app.Run();

static async Task<IResult> Handle<T>(Func<Task<T>> action)
{
    try
    {
        return Results.Ok(await action());
    }
    catch (EdgeRequestException e)
    {
        return Results.Json(new { error = e.Message }, statusCode: e.StatusCode);
    }
}

static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> KeyFilter(string? key, string header) =>
    async (ctx, next) =>
    {
        if (!string.IsNullOrEmpty(key))
        {
            var given = ctx.HttpContext.Request.Headers[header].ToString();
            if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(given), System.Text.Encoding.UTF8.GetBytes(key)))
            {
                return Results.Json(new { error = "Yetkisiz" }, statusCode: 401);
            }
        }

        return await next(ctx);
    };

/// <summary>Test projesinin WebApplicationFactory ile bu derlemeyi bulabilmesi için işaretçi.</summary>
public sealed class EdgeEntryPoint;
