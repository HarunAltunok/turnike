using Microsoft.Extensions.Options;
using Npgsql;
using Turnike.Cloud;
using Turnike.Core;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<CloudOptions>(builder.Configuration.GetSection(CloudOptions.Section));
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
    builder.Configuration.GetConnectionString("Cloud")
    ?? throw new InvalidOperationException("ConnectionStrings:Cloud tanımlı değil.")));
builder.Services.AddSingleton<CloudStore>();
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();
await app.Services.GetRequiredService<CloudStore>().EnsureSchemaAsync();
app.UseCors();

var options = app.Services.GetRequiredService<IOptions<CloudOptions>>().Value;

// ---- Yönetim (platform operatörü) ----
var admin = app.MapGroup("/api").AddEndpointFilter(async (ctx, next) =>
{
    if (!string.IsNullOrEmpty(options.AdminKey) && !KeyEquals(ctx.HttpContext.Request.Headers["X-Admin-Key"], options.AdminKey))
    {
        return Results.Json(new { error = "Yetkisiz" }, statusCode: 401);
    }

    return await next(ctx);
});

admin.MapPost("/tenants", (CreateTenantRequest r, CloudStore s, CancellationToken ct) =>
    Handle(async () => { await s.CreateTenantAsync(r, ct); return new { r.TenantId }; }));

admin.MapPost("/exhibitions", (CreateExhibitionRequest r, CloudStore s, CancellationToken ct) =>
    Handle(async () => { await s.CreateExhibitionAsync(r, ct); return new { r.ExhibitionId }; }));

admin.MapPost("/exhibitions/{exhibitionId}/imports", async (string exhibitionId, bool? dryRun, bool? revokeMissing,
    HttpRequest http, CloudStore s, CancellationToken ct) =>
{
    using var reader = new StreamReader(http.Body, System.Text.Encoding.UTF8);
    var csv = await reader.ReadToEndAsync(ct);
    return await Handle(() => s.ImportCsvAsync(exhibitionId, csv, dryRun ?? false, revokeMissing ?? false, ct));
});

admin.MapPost("/exhibitions/{exhibitionId}/tickets/{ticketId}/revoke", (string exhibitionId, string ticketId, CloudStore s, CancellationToken ct) =>
    Handle(async () => new { version = await s.RevokeTicketAsync(exhibitionId, ticketId, ct) }));

admin.MapGet("/exhibitions/{exhibitionId}/summary", (string exhibitionId, CloudStore s, CancellationToken ct) =>
    Handle(() => s.SummaryAsync(exhibitionId, ct)));

// ---- Edge cihazları ----
app.MapGet("/api/edge/exhibitions/{exhibitionId}/list", async (string exhibitionId, long? known, HttpContext http, CloudStore s, CancellationToken ct) =>
{
    var edge = Authenticate(http, options);
    if (edge is null)
    {
        return Results.Json(new { error = "Yetkisiz" }, statusCode: 401);
    }

    try
    {
        var snapshot = await s.GetSnapshotAsync(edge.TenantId, exhibitionId, known ?? -1, ct);
        return snapshot is null ? Results.StatusCode(304) : Results.Text(snapshot, "application/json");
    }
    catch (CloudRequestException e)
    {
        return Results.Json(new { error = e.Message }, statusCode: e.StatusCode);
    }
});

app.MapPost("/api/edge/ingest", (IngestRequest r, HttpContext http, CloudStore s, CancellationToken ct) =>
{
    var edge = Authenticate(http, options);
    return edge is null
        ? Task.FromResult(Results.Json(new { error = "Yetkisiz" }, statusCode: 401))
        : Handle(() => s.IngestAsync(edge, r, ct));
});

app.MapGet("/health/live", () => Results.Ok(new { live = true }));

app.Run();

static EdgeKey? Authenticate(HttpContext http, CloudOptions o)
{
    var id = http.Request.Headers["X-Edge-Id"].ToString();
    var key = http.Request.Headers["X-Api-Key"].ToString();
    var edge = o.Edges.FirstOrDefault(e => e.EdgeId == id);
    return edge is not null && KeyEquals(key, edge.ApiKey) ? edge : null;
}

static bool KeyEquals(string? given, string expected) =>
    System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
        System.Text.Encoding.UTF8.GetBytes(given ?? ""), System.Text.Encoding.UTF8.GetBytes(expected));

static async Task<IResult> Handle<T>(Func<Task<T>> action)
{
    try
    {
        return Results.Ok(await action());
    }
    catch (CloudRequestException e)
    {
        return Results.Json(new { error = e.Message }, statusCode: e.StatusCode);
    }
}

/// <summary>Test projesinin WebApplicationFactory ile bu derlemeyi bulabilmesi için işaretçi.</summary>
public sealed class CloudEntryPoint;
