using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Turnike.Core;
using Turnike.Core.Security;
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
builder.Services.AddSingleton<Turnike.Edge.Recovery.BackupManager>();
builder.Services.AddHostedService<Turnike.Edge.Recovery.BackupService>();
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
        http.DefaultRequestHeaders.Add("X-Edge-Id", o.EdgeId);
    }
}).ConfigurePrimaryHttpMessageHandler(sp => CloudHandler.Create(sp.GetRequiredService<IOptions<EdgeOptions>>().Value));

builder.Services.AddSingleton<LocalSessions>();
builder.Services.AddAuthentication(LocalAuthHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, LocalAuthHandler>(LocalAuthHandler.SchemeName, null);
builder.Services.AddAuthorization(a =>
{
    a.AddPolicy(Roles.Viewer, p => p.RequireAssertion(c => Roles.AtLeast(c.User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value, Roles.Viewer)));
    a.AddPolicy(Roles.Operator, p => p.RequireAssertion(c => Roles.AtLeast(c.User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value, Roles.Operator)));
});
builder.Services.AddRateLimiter(r =>
{
    r.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    r.AddPolicy("login", ctx => RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "?",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();

var edgeOptions = app.Services.GetRequiredService<IOptions<EdgeOptions>>().Value;
if (edgeOptions.RequireKeys && new[] { edgeOptions.DeviceKey, edgeOptions.KioskKey, edgeOptions.AdminKey }.Any(string.IsNullOrEmpty))
{
    throw new InvalidOperationException("Edge:DeviceKey, Edge:KioskKey ve Edge:AdminKey dolu olmalı (geliştirmede Edge:RequireKeys=false).");
}

// Liste, durumlar ve kuyruk yüklenmeden istek kabul edilmez.
app.Services.GetRequiredService<AccessController>().Initialize();

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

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

// ---- Yerel giriş ----
app.MapPost("/api/auth/login", (LocalLoginRequest r, LocalSessions sessions) =>
{
    var result = sessions.Login(r.Username, r.Password);
    return result is null
        ? Results.Json(new { error = "Kullanıcı adı veya parola hatalı ya da hesap geçici olarak kilitli." }, statusCode: 401)
        : Results.Ok(new { token = result.Value.Token, expiresAt = result.Value.Session.ExpiresAt,
            user = new { username = result.Value.Session.Username, role = result.Value.Session.Role } });
}).RequireRateLimiting("login");

app.MapPost("/api/auth/logout", (HttpContext http, LocalSessions sessions) =>
{
    var h = http.Request.Headers.Authorization.ToString();
    if (h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
    {
        sessions.Logout(h["Bearer ".Length..].Trim());
    }

    return Results.Ok(new { loggedOut = true });
});

app.MapGet("/api/auth/me", (HttpContext http) => Results.Ok(new
{
    username = http.User.Identity?.Name,
    role = http.User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value,
})).RequireAuthorization(Roles.Viewer);

// ---- Yönetim ----
var admin = app.MapGroup("/api/admin").RequireAuthorization(Roles.Operator);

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

admin.MapPost("/backup", async (Turnike.Edge.Recovery.BackupManager backups, CancellationToken ct) =>
{
    try
    {
        var m = await backups.RunOnceAsync(ct: ct);
        return Results.Ok(new { path = backups.Status.LastFile, manifest = m });
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException
        or System.Security.Cryptography.CryptographicException)
    {
        return Results.Json(new { error = "Yedek alınamadı: " + e.Message }, statusCode: 500);
    }
});

admin.MapPost("/takeover/confirm-gap", (AccessController c, CancellationToken ct) =>
    Handle(async () => { await c.ConfirmTakeoverGapAsync(ct); return new { gapUnresolved = false }; }));

// ---- Durum ----
var status = app.MapGet("/api/status", (AccessController c, CloudSync s, Turnike.Edge.Recovery.BackupManager b) =>
    c.Status() with { Sync = s.Status, Backup = b.Status });
if (!edge.AllowAnonymousStatus)
{
    status.RequireAuthorization(Roles.Viewer);
}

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

public sealed record LocalLoginRequest(string Username, string Password);

/// <summary>Test projesinin WebApplicationFactory ile bu derlemeyi bulabilmesi için işaretçi.</summary>
public sealed class EdgeEntryPoint;
