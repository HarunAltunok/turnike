using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Certificate;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Options;
using Npgsql;
using Turnike.Cloud;
using Turnike.Cloud.Data;
using Turnike.Cloud.Integration;
using Turnike.Cloud.Security;
using Turnike.Core;
using Turnike.Core.Security;

// Windows hizmeti olarak çalışırken çalışma dizini system32'dir; içerik kökü uygulama dizini olmalı (wwwroot, göreli yollar).
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    // Paketli kurulumda (TURNIKE_CONFIG verilmiş) da içerik kökü uygulama dizinidir; elle başlatılınca da panel ve appsettings bulunur.
    ContentRootPath = Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService()
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TURNIKE_CONFIG")) ? AppContext.BaseDirectory : null,
});

// Sahada yapılandırma uygulama dizininde değil /etc/turnike (Linux) veya ProgramData (Windows) altında durur.
// Ortam değişkenleri ve komut satırı dosyayı ezer (ör. sertifika parolası ortamdan verilir).
if (Environment.GetEnvironmentVariable("TURNIKE_CONFIG") is { Length: > 0 } configFile)
{
    builder.Configuration.AddJsonFile(configFile, optional: false, reloadOnChange: false);
    builder.Configuration.AddEnvironmentVariables();
    builder.Configuration.AddCommandLine(args);
}

builder.Services.AddSystemd();
builder.Services.AddWindowsService();

var cloudOptions = builder.Configuration.GetSection(CloudOptions.Section).Get<CloudOptions>() ?? new CloudOptions();
builder.Services.Configure<CloudOptions>(builder.Configuration.GetSection(CloudOptions.Section));
builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.Section));
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddSingleton(TimeProvider.System);

var appConnection = builder.Configuration.GetConnectionString("Cloud")
    ?? throw new InvalidOperationException("ConnectionStrings:Cloud tanımlı değil.");
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(appConnection));
builder.Services.AddSingleton(sp =>
{
    var maint = builder.Configuration.GetConnectionString("CloudMaintenance");
    return new MaintenanceDataSource(string.IsNullOrEmpty(maint) ? sp.GetRequiredService<NpgsqlDataSource>() : NpgsqlDataSource.Create(maint));
});
builder.Services.AddSingleton<CloudDb>();
builder.Services.AddSingleton<CloudStore>();
builder.Services.AddSingleton<IdentityStore>();
builder.Services.AddSingleton<AuthorityStore>();
builder.Services.AddSingleton<ReportStore>();
builder.Services.AddSingleton<TelemetryStore>();
builder.Services.AddSingleton<MqttBridge>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MqttBridge>());
builder.Services.AddSingleton<LiveNotifier>();
builder.Services.AddSingleton<MonitoringStore>();
builder.Services.AddSingleton<Retention>();
builder.Services.AddSingleton<SignedCodes>();
builder.Services.AddSingleton<Checklist>();
builder.Services.AddHostedService<RetentionService>();
builder.Services.AddSingleton<AlarmMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AlarmMonitor>());
builder.Services.AddSignalR();
builder.Services.AddSingleton<Turnike.Cloud.Integration.IntegrationStore>();
builder.Services.AddSingleton<Turnike.Cloud.Integration.WebhookSecretProtector>();
builder.Services.AddSingleton<Turnike.Cloud.Integration.WebhookStore>();
builder.Services.AddSingleton<Turnike.Cloud.Integration.WebhookDispatcher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Turnike.Cloud.Integration.WebhookDispatcher>());
builder.Services.AddSingleton<Turnike.Cloud.Integration.ListPublisher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Turnike.Cloud.Integration.ListPublisher>());

// ---- Cihaz kimliği: karşılıklı TLS (Master 12.2) ----
X509Certificate2? deviceCa = null;
if (!string.IsNullOrEmpty(cloudOptions.Mtls.CaCertificatePath))
{
    deviceCa = X509Certificate2.CreateFromPem(File.ReadAllText(cloudOptions.Mtls.CaCertificatePath));
    builder.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h =>
    {
        // TLS katmanı sertifikayı ister ama zinciri kendi kökümüzle kimlik doğrulama adımı denetler; panel tarayıcıları
        // sertifikasız bağlanabilir. Cihaz uçları ayrıca "edge" politikasıyla korunur.
        h.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
        h.AllowAnyClientCertificate();
    }));
    if (!string.IsNullOrEmpty(cloudOptions.Mtls.ForwardedHeader))
    {
        builder.Services.AddCertificateForwarding(f =>
        {
            f.CertificateHeader = cloudOptions.Mtls.ForwardedHeader;
            f.HeaderConverter = h => ForwardedCertificate.Parse(h)!;
        });
    }
}

builder.Services.AddTurnikeAuth(cloudOptions, deviceCa);
builder.Services.AddRateLimiter(r =>
{
    r.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    r.AddPolicy("login", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = Math.Max(1, cloudOptions.Sessions.LoginPerMinutePerIp), Window = TimeSpan.FromMinutes(1) }));
    // Entegrasyon istemcisi başına (anahtar kimliğine göre) sınır; geçersiz anahtarlar IP'ye göre sınırlanır.
    r.AddPolicy(Turnike.Cloud.Integration.IntegrationEndpoints.RateLimitPolicy, ctx =>
    {
        var key = ctx.Request.Headers[IntegrationKeyHandler.Header].ToString();
        var partition = key.Length > 16 && key.StartsWith("tki_", StringComparison.Ordinal) ? key[4..16] : "ip:" + ctx.Connection.RemoteIpAddress;
        return RateLimitPartition.GetSlidingWindowLimiter(partition, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, cloudOptions.Integration.RequestsPerMinute),
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 6,
        });
    });
});
builder.Services.AddWebhookClientFor(cloudOptions.Webhooks);
if (cloudOptions.CorsOrigins.Count > 0)
{
    builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins([.. cloudOptions.CorsOrigins]).AllowAnyHeader().AllowAnyMethod()));
}

var app = builder.Build();

var db = app.Services.GetRequiredService<CloudDb>();
if (app.Services.GetRequiredService<IOptions<DatabaseOptions>>().Value.MigrateOnStartup)
{
    await db.MigrateAsync(CancellationToken.None);
}

await db.CheckPostureAsync(CancellationToken.None);
var identityStore = app.Services.GetRequiredService<IdentityStore>();
await identityStore.SeedEdgesAsync(CancellationToken.None);
await identityStore.EnsureBootstrapAdminAsync(CancellationToken.None);

if (!string.IsNullOrEmpty(cloudOptions.Mtls.ForwardedHeader) && deviceCa is not null)
{
    app.UseCertificateForwarding();
}

if (cloudOptions.CorsOrigins.Count > 0)
{
    app.UseCors();
}

// Panel derlemesi (deploy/publish.sh wwwroot'a koyar). Yoksa yalnız API çalışır.
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// ---- Oturum ----
app.MapPost("/api/auth/login", async (LoginRequest r, IdentityStore id, HttpContext http, CancellationToken ct) =>
{
    var ip = http.Connection.RemoteIpAddress?.ToString();
    var result = await id.LoginAsync(r.Username, r.Password, ip, ct);
    await id.AuditAsync(result?.User.TenantId, r.Username ?? "?", result is null ? "login_failed" : "login", null, null, ip, ct);
    return result is null
        ? Results.Json(new { error = "Kullanıcı adı veya parola hatalı ya da hesap geçici olarak kilitli." }, statusCode: 401)
        : Results.Ok(result);
}).RequireRateLimiting("login").AllowAnonymous();

app.MapPost("/api/auth/logout", async (HttpContext http, IdentityStore id, CancellationToken ct) =>
{
    var header = http.Request.Headers.Authorization.ToString();
    if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
    {
        await id.LogoutAsync(header["Bearer ".Length..].Trim(), ct);
    }

    return Results.Ok(new { loggedOut = true });
}).RequireAuthorization(Policies.AnyUser);

app.MapIntegrationApi();
app.MapIntegrationAdmin();

app.MapGet("/api/auth/me", (HttpContext http) =>
{
    var c = Caller.From(http.User);
    return Results.Ok(new { c.UserId, username = c.Actor, c.Role, c.TenantId, c.Kind });
}).RequireAuthorization();

app.MapPost("/api/auth/password", (ChangePasswordRequest r, HttpContext http, IdentityStore id, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    if (!await id.VerifyPasswordAsync(c.UserId!.Value, r.CurrentPassword, ct))
    {
        throw new CloudRequestException(400, "Mevcut parola hatalı.");
    }

    await id.SetPasswordAsync(c.UserId.Value, r.NewPassword, ct);
    await id.AuditAsync(c.TenantId, c.Actor, "password_changed", c.UserId.ToString(), null, Ip(http), ct);
    return new { changed = true, reloginRequired = true };
})).RequireAuthorization(Policies.AnyUser);

// ---- Platform: firma ve cihaz kaydı ----
app.MapPost("/api/tenants", (CreateTenantRequest r, HttpContext http, IdentityStore id, CancellationToken ct) => Handle(async () =>
{
    await id.CreateTenantAsync(r.TenantId, r.Name, ct);
    await id.AuditAsync(null, Caller.From(http.User).Actor, "tenant_created", r.TenantId, null, Ip(http), ct);
    return new { r.TenantId };
})).RequireAuthorization(Policies.Platform);

app.MapGet("/api/tenants", (HttpContext http, IdentityStore id, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    return await id.TenantsAsync(c.IsPlatform ? null : c.TenantId, ct);
})).RequireAuthorization(Policies.Viewer);

app.MapPost("/api/edges", (RegisterEdgeRequest r, HttpContext http, IdentityStore id, CancellationToken ct) => Handle(async () =>
{
    var edge = await id.RegisterEdgeAsync(r, ct);
    await id.AuditAsync(r.TenantId, Caller.From(http.User).Actor, "edge_registered", r.EdgeId, null, Ip(http), ct);
    return edge;
})).RequireAuthorization(Policies.Platform);

app.MapPost("/api/edges/{edgeId}/certificates", (string edgeId, AddCertificateRequest r, HttpContext http, IdentityStore id, CancellationToken ct) => Handle(async () =>
{
    await id.AddCertificateAsync(edgeId, r.CertificatePem, ct);
    await id.AuditAsync(null, Caller.From(http.User).Actor, "edge_certificate_added", edgeId, null, Ip(http), ct);
    return new { edgeId };
})).RequireAuthorization(Policies.Platform);

app.MapPost("/api/edges/{edgeId}/revoke", (string edgeId, string? thumbprint, HttpContext http, IdentityStore id, CancellationToken ct) => Handle(async () =>
{
    await id.RevokeEdgeAsync(edgeId, thumbprint, ct);
    await id.AuditAsync(null, Caller.From(http.User).Actor, thumbprint is null ? "edge_revoked" : "edge_certificate_revoked",
        edgeId, thumbprint, Ip(http), ct);
    return new { edgeId, thumbprint, revoked = true };
})).RequireAuthorization(Policies.Platform);

app.MapGet("/api/edges", (HttpContext http, IdentityStore id, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    return await id.EdgesAsync(c.IsPlatform ? null : c.TenantId, ct);
})).RequireAuthorization(Policies.TenantAdmin);

// ---- Kullanıcılar ----
app.MapGet("/api/users", (string? tenantId, HttpContext http, IdentityStore id, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    return await id.UsersAsync(c.IsPlatform ? tenantId : c.TenantFor(tenantId), ct);
})).RequireAuthorization(Policies.TenantAdmin);

app.MapPost("/api/users", (CreateUserRequest r, HttpContext http, IdentityStore id, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    if (!c.IsPlatform && (r.Role == Roles.PlatformAdmin || !Roles.AtLeast(c.Role, r.Role)))
    {
        throw new CloudRequestException(403, "Bu rolü veremezsiniz.");
    }

    var req = r with { TenantId = r.Role == Roles.PlatformAdmin ? null : c.TenantFor(r.TenantId) };
    var user = await id.CreateUserAsync(req, ct);
    await id.AuditAsync(req.TenantId, c.Actor, "user_created", user.Username, user.Role, Ip(http), ct);
    return user;
})).RequireAuthorization(Policies.TenantAdmin);

app.MapPost("/api/users/{userId:guid}/{action:regex(^(disable|enable)$)}", (Guid userId, string action, HttpContext http, IdentityStore id, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    var target = await ManageableUserAsync(c, userId, id, ct);
    if (target.UserId == c.UserId)
    {
        throw new CloudRequestException(400, "Kendi hesabınızı kapatamazsınız.");
    }

    await id.SetDisabledAsync(userId, action == "disable", ct);
    await id.AuditAsync(target.TenantId, c.Actor, "user_" + action + "d", target.Username, null, Ip(http), ct);
    return new { userId, disabled = action == "disable" };
})).RequireAuthorization(Policies.TenantAdmin);

app.MapPost("/api/users/{userId:guid}/password", (Guid userId, ResetPasswordRequest r, HttpContext http, IdentityStore id, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    var target = await ManageableUserAsync(c, userId, id, ct);
    await id.SetPasswordAsync(userId, r.Password, ct);
    await id.AuditAsync(target.TenantId, c.Actor, "password_reset", target.Username, null, Ip(http), ct);
    return new { userId, reset = true };
})).RequireAuthorization(Policies.TenantAdmin);

// Kutuların MQTT telemetrisi (isteğe bağlı; MQTT kapalıysa boş liste).
app.MapGet("/api/telemetry", (string? tenantId, HttpContext http, TelemetryStore t, MqttBridge mqtt) =>
    Handle(() => Task.FromResult(new
    {
        mqtt = new { enabled = mqtt.Enabled, connected = mqtt.Connected, rejected = mqtt.Rejected },
        edges = t.ForTenant(Caller.From(http.User).TenantFor(tenantId)),
    }))).RequireAuthorization(Policies.Viewer);

// ---- İzleme ve alarm (Master 14.2) ----
app.MapGet("/api/alarms", (string? tenantId, bool? open, string? exhibitionId, int? limit, HttpContext http, MonitoringStore m,
    CancellationToken ct) => Handle(() => m.ListAsync(Caller.From(http.User).TenantFor(tenantId), open ?? false, exhibitionId, limit ?? 200, ct)))
    .RequireAuthorization(Policies.Viewer);

app.MapPost("/api/alarms/{alarmId:long}/ack", (long alarmId, AckAlarmRequest r, HttpContext http, MonitoringStore m, IdentityStore id,
    CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    var tenant = c.TenantFor(r.TenantId);
    var result = await m.AcknowledgeAsync(tenant, alarmId, c.Actor, r.Note?.Trim(), ct);
    await id.AuditAsync(tenant, c.Actor, "alarm_ack", alarmId.ToString(System.Globalization.CultureInfo.InvariantCulture), r.Note, Ip(http), ct);
    return result;
})).RequireAuthorization(Policies.Operator);

app.MapGet("/api/edge-health", (string? tenantId, HttpContext http, MonitoringStore m, CancellationToken ct) =>
    Handle(() => m.HealthAsync(Caller.From(http.User).TenantFor(tenantId), ct))).RequireAuthorization(Policies.Viewer);

// ---- Etkinlik kontrol listesi (Master 19.3, 19.4) ----
app.MapGet("/api/exhibitions/{exhibitionId}/checklist", (string exhibitionId, HttpContext http, Checklist cl, IdentityStore id, CancellationToken ct) =>
    Handle(async () => await cl.GetAsync(await Caller.From(http.User).TenantForExhibitionAsync(id, exhibitionId, ct), exhibitionId, ct)))
    .RequireAuthorization(Policies.Viewer);

app.MapPut("/api/exhibitions/{exhibitionId}/checklist/{key}", (string exhibitionId, string key, CheckUpdate u, HttpContext http, Checklist cl,
    IdentityStore id, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    var tenant = await c.TenantForExhibitionAsync(id, exhibitionId, ct);
    var v = await cl.UpdateAsync(tenant, exhibitionId, key, u, c.Actor, ct);
    await id.AuditAsync(tenant, c.Actor, "checklist_" + u.Status!.Trim().ToLowerInvariant(), $"{exhibitionId}/{key}", u.Note, Ip(http), ct);
    return v;
})).RequireAuthorization(Policies.Operator);

app.MapGet("/api/exhibitions/{exhibitionId}/checklist.md", async (string exhibitionId, HttpContext http, Checklist cl, IdentityStore id,
    CancellationToken ct) =>
{
    try
    {
        var md = await cl.RecordAsync(await Caller.From(http.User).TenantForExhibitionAsync(id, exhibitionId, ct), exhibitionId, ct);
        return Results.Text(md, "text/markdown; charset=utf-8");
    }
    catch (CloudRequestException e)
    {
        return Results.Json(new { error = e.Message }, statusCode: e.StatusCode);
    }
}).RequireAuthorization(Policies.Viewer);

// ---- İmzalı QR (Master 12.4) ----
app.MapGet("/api/signing-keys", (string? tenantId, HttpContext http, SignedCodes sc, CancellationToken ct) =>
    Handle(() => sc.ListKeysAsync(Caller.From(http.User).TenantFor(tenantId), ct))).RequireAuthorization(Policies.Viewer);

app.MapPost("/api/signing-keys", (string? tenantId, SigningKeyCreateRequest r, HttpContext http, SignedCodes sc, IdentityStore id,
    LiveNotifier live, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    var tenant = c.TenantFor(tenantId);
    var (key, versions) = await sc.CreateKeyAsync(tenant, r, c.Actor, ct);
    await id.AuditAsync(tenant, c.Actor, "signing_key_created", key.Kid, key.Signing ? "üretimde" : "dağıtımda", Ip(http), ct);
    NotifyLists(live, tenant, versions);
    return new { key, versions };
})).RequireAuthorization(Policies.TenantAdmin);

app.MapPost("/api/signing-keys/import", (string? tenantId, SigningKeyImportRequest r, HttpContext http, SignedCodes sc, IdentityStore id,
    LiveNotifier live, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    var tenant = c.TenantFor(tenantId);
    var (key, versions) = await sc.ImportKeyAsync(tenant, r, c.Actor, ct);
    await id.AuditAsync(tenant, c.Actor, "signing_key_imported", key.Kid, key.Issuer, Ip(http), ct);
    NotifyLists(live, tenant, versions);
    return new { key, versions };
})).RequireAuthorization(Policies.TenantAdmin);

app.MapPost("/api/signing-keys/{kid}/{action}", (string kid, string action, string? tenantId, HttpContext http, SignedCodes sc, IdentityStore id,
    LiveNotifier live, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    var tenant = c.TenantFor(tenantId);
    var versions = action switch
    {
        "use" => await sc.UseForSigningAsync(tenant, kid, c.Actor, ct),
        "retire" => await sc.ChangeStatusAsync(tenant, kid, revoke: false, c.Actor, ct),
        "revoke" => await sc.ChangeStatusAsync(tenant, kid, revoke: true, c.Actor, ct),
        _ => throw new CloudRequestException(404, "Bilinmeyen işlem (use, retire, revoke)."),
    };
    await id.AuditAsync(tenant, c.Actor, "signing_key_" + action, kid, null, Ip(http), ct);
    NotifyLists(live, tenant, versions);
    return new { kid, action, versions };
})).RequireAuthorization(Policies.TenantAdmin);

app.MapPost("/api/exhibitions/{exhibitionId}/tickets/{ticketId}/signed-code", (string exhibitionId, string ticketId, SignedCodeRequest r,
    HttpContext http, SignedCodes sc, IdentityStore id, LiveNotifier live, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    var tenant = await c.TenantForExhibitionAsync(id, exhibitionId, ct);
    var result = await sc.IssueAsync(tenant, exhibitionId, ticketId, r, c.Actor, ct);
    await id.AuditAsync(tenant, c.Actor, "signed_code_issued", ticketId,
        $"code={result.CodeId} kid={result.Kid} revokedPrevious={result.RevokedPrevious.Count}", Ip(http), ct);
    if (result.ListVersion is not null)
    {
        live.Notify(tenant, exhibitionId, LiveKinds.List);
    }

    return result;
})).RequireAuthorization(Policies.Operator);

app.MapGet("/api/exhibitions/{exhibitionId}/tickets/{ticketId}/signed-codes", (string exhibitionId, string ticketId, HttpContext http,
    SignedCodes sc, IdentityStore id, CancellationToken ct) => Handle(async () =>
    await sc.ListCodesAsync(await Caller.From(http.User).TenantForExhibitionAsync(id, exhibitionId, ct), exhibitionId, ticketId, ct)))
    .RequireAuthorization(Policies.Viewer);

app.MapPost("/api/exhibitions/{exhibitionId}/signed-codes/{codeId}/revoke", (string exhibitionId, string codeId, HttpContext http,
    SignedCodes sc, IdentityStore id, LiveNotifier live, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    var tenant = await c.TenantForExhibitionAsync(id, exhibitionId, ct);
    var version = await sc.RevokeCodeAsync(tenant, exhibitionId, codeId, c.Actor, ct);
    await id.AuditAsync(tenant, c.Actor, "signed_code_revoked", codeId, $"version={version}", Ip(http), ct);
    live.Notify(tenant, exhibitionId, LiveKinds.List);
    return new { codeId, version };
})).RequireAuthorization(Policies.Operator);

// ---- KVKK saklama ve silme (Master 12.5) ----
app.MapGet("/api/exhibitions/{exhibitionId}/retention", (string exhibitionId, HttpContext http, Retention rt, IdentityStore id, CancellationToken ct) =>
    Handle(async () => await rt.ViewAsync(await Caller.From(http.User).TenantForExhibitionAsync(id, exhibitionId, ct), exhibitionId, ct)))
    .RequireAuthorization(Policies.Viewer);

app.MapPut("/api/exhibitions/{exhibitionId}/retention", (string exhibitionId, RetentionRequest r, HttpContext http, Retention rt, IdentityStore id,
    CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    var tenant = await c.TenantForExhibitionAsync(id, exhibitionId, ct);
    var v = await rt.SetAsync(tenant, exhibitionId, r, ct);
    await id.AuditAsync(tenant, c.Actor, "retention_set", exhibitionId, $"{v.PurgeAfter} · onay: {v.ApprovedBy}", Ip(http), ct);
    return v;
})).RequireAuthorization(Policies.TenantAdmin);

app.MapPost("/api/exhibitions/{exhibitionId}/purge", (string exhibitionId, PurgeRequest r, HttpContext http, Retention rt, IdentityStore id,
    CancellationToken ct) => Handle(async () =>
{
    // Geri alınamaz: kimliği aynen yazarak onay.
    if (r.Confirm != exhibitionId)
    {
        throw new CloudRequestException(400, "Onay için etkinlik kimliğini 'confirm' alanına aynen yazın.");
    }

    var c = Caller.From(http.User);
    var tenant = await c.TenantForExhibitionAsync(id, exhibitionId, ct);
    var v = await rt.PurgeAsync(tenant, exhibitionId, c.Actor, ct);
    await id.AuditAsync(tenant, c.Actor, "exhibition_purged", exhibitionId, v.Counts?.GetRawText(), Ip(http), ct);
    return v;
})).RequireAuthorization(Policies.TenantAdmin);

app.MapGet("/api/audit", (string? tenantId, long? before, int? limit, HttpContext http, IdentityStore id, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    return await id.AuditLogAsync(c.TenantFor(tenantId), before, limit ?? 100, ct);
})).RequireAuthorization(Policies.TenantAdmin);

// ---- Etkinlik ve liste ----
app.MapGet("/api/exhibitions", (string? tenantId, HttpContext http, CloudStore s, CancellationToken ct) =>
    Handle(() => s.ExhibitionsAsync(Caller.From(http.User).TenantFor(tenantId), ct))).RequireAuthorization(Policies.Viewer);

app.MapPost("/api/exhibitions", (CreateExhibitionRequest r, HttpContext http, CloudStore s, IdentityStore id, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    var tenant = c.TenantFor(r.TenantId);
    await s.CreateExhibitionAsync(tenant, r, ct);
    await id.AuditAsync(tenant, c.Actor, "exhibition_created", r.ExhibitionId, null, Ip(http), ct);
    return new { r.ExhibitionId, tenantId = tenant };
})).RequireAuthorization(Policies.TenantAdmin);

app.MapPost("/api/exhibitions/{exhibitionId}/imports", async (string exhibitionId, bool? dryRun, bool? revokeMissing,
    HttpRequest http, CloudStore s, IdentityStore id, LiveNotifier live, CancellationToken ct) => await Handle(async () =>
{
    var c = Caller.From(http.HttpContext.User);
    var tenant = await c.TenantForExhibitionAsync(id, exhibitionId, ct);
    // CSV veya xlsx; biçim içerikten tanınır (Master 13.1).
    var bytes = await ReadBodyAsync(http, TicketImport.MaxFileBytes, ct)
        ?? throw new CloudRequestException(413, $"Dosya {TicketImport.MaxFileBytes / (1024 * 1024)} MB sınırını aşıyor.");
    var result = await s.ImportAsync(tenant, exhibitionId, TicketImport.Parse(bytes), bytes, dryRun ?? false, revokeMissing ?? false, c.Actor, ct);
    if (result.Applied)
    {
        live.Notify(tenant, exhibitionId, LiveKinds.List);
        await id.AuditAsync(tenant, c.Actor, "list_imported", exhibitionId,
            $"version={result.Version} added={result.Added} updated={result.Updated} revoked={result.RevokedMissing}", Ip(http.HttpContext), ct);
    }

    return result;
})).RequireAuthorization(Policies.Operator);

app.MapPost("/api/exhibitions/{exhibitionId}/tickets/{ticketId}/revoke", (string exhibitionId, string ticketId, HttpContext http,
    CloudStore s, IdentityStore id, LiveNotifier live, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    var tenant = await c.TenantForExhibitionAsync(id, exhibitionId, ct);
    var version = await s.RevokeTicketAsync(tenant, exhibitionId, ticketId, ct);
    live.Notify(tenant, exhibitionId, LiveKinds.List);
    await id.AuditAsync(tenant, c.Actor, "ticket_revoked", ticketId, $"version={version}", Ip(http), ct);
    return new { version };
})).RequireAuthorization(Policies.Operator);

// Bilet arama (görevli masası, iptal). QR kodu yanıtta yoktur; yalnız son 4 karakter ipucu olarak döner.
// q: dış referans veya bilet kimliği parçası, ya da kodun tamamı (tam eşleşme).
app.MapGet("/api/exhibitions/{exhibitionId}/tickets", (string exhibitionId, string? q, string? status, int? limit, int? offset,
    HttpContext http, CloudStore s, IdentityStore id, CancellationToken ct) => Handle(async () =>
{
    var tenant = await Caller.From(http.User).TenantForExhibitionAsync(id, exhibitionId, ct);
    IEnumerable<CloudTicket> all = await s.TicketsAsync(tenant, exhibitionId, ct);
    if (!string.IsNullOrWhiteSpace(status))
    {
        all = all.Where(t => string.Equals(t.Status, status, StringComparison.OrdinalIgnoreCase));
    }

    if (!string.IsNullOrWhiteSpace(q))
    {
        var term = q.Trim();
        all = all.Where(t => t.Code == term
            || t.TicketId.Contains(term, StringComparison.OrdinalIgnoreCase)
            || (t.ExternalRef?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
            || (t.SourceRef?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false));
    }

    var matched = all.OrderBy(t => t.ExternalRef ?? t.TicketId, StringComparer.Ordinal).ToList();
    var page = matched.Skip(Math.Max(0, offset ?? 0)).Take(Math.Clamp(limit ?? 100, 1, 500))
        .Select(t => new TicketListItem(t.TicketId, t.ExternalRef, t.Status, t.Source, t.SourceRef, t.ValidDays, t.GateGroups,
            t.Code.Length <= 4 ? "…" : "…" + t.Code[^4..]))
        .ToList();
    return new TicketPage(matched.Count, page);
})).RequireAuthorization(Policies.Viewer);

app.MapGet("/api/exhibitions/{exhibitionId}/summary", (string exhibitionId, HttpContext http, CloudStore s, IdentityStore id, CancellationToken ct) =>
    Handle(async () => await s.SummaryAsync(await Caller.From(http.User).TenantForExhibitionAsync(id, exhibitionId, ct), exhibitionId, ct)))
    .RequireAuthorization(Policies.Viewer);

app.MapGet("/api/exhibitions/{exhibitionId}/authority", (string exhibitionId, HttpContext http, AuthorityStore a, IdentityStore id, CancellationToken ct) =>
    Handle(async () => await a.ViewAsync(await Caller.From(http.User).TenantForExhibitionAsync(id, exhibitionId, ct), exhibitionId, ct)))
    .RequireAuthorization(Policies.Viewer);

// Planlı devir (çevrimiçi): yetki dönem+1 ile yeni kutuya geçer; eski kutu bir sonraki eşitlemede girişte karar üretmeyi bırakır.
app.MapPost("/api/exhibitions/{exhibitionId}/authority", (string exhibitionId, AssignAuthorityRequest r, HttpContext http, AuthorityStore a,
    IdentityStore id, LiveNotifier live, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    var tenant = await c.TenantForExhibitionAsync(id, exhibitionId, ct);
    var result = await a.AssignAsync(tenant, exhibitionId, r, c.Actor, ct);
    live.Notify(tenant, exhibitionId, LiveKinds.Authority);
    await id.AuditAsync(tenant, c.Actor, "authority_assigned", exhibitionId, $"edge={r.EdgeId} epoch={result.Epoch} reason={r.Reason}", Ip(http), ct);
    return result;
})).RequireAuthorization(Policies.Operator);

app.MapGet("/api/exhibitions/{exhibitionId}/reviews", (string exhibitionId, bool? open, HttpContext http, CloudStore s, IdentityStore id, CancellationToken ct) =>
    Handle(async () => await s.ReviewsAsync(await Caller.From(http.User).TenantForExhibitionAsync(id, exhibitionId, ct), exhibitionId, open ?? true, ct)))
    .RequireAuthorization(Policies.Viewer);

app.MapPost("/api/exhibitions/{exhibitionId}/reviews/{reviewId:long}/resolve", (string exhibitionId, long reviewId, HttpContext http, CloudStore s,
    IdentityStore id, LiveNotifier live, CancellationToken ct) => Handle(async () =>
{
    var c = Caller.From(http.User);
    var tenant = await c.TenantForExhibitionAsync(id, exhibitionId, ct);
    await s.ResolveReviewAsync(tenant, exhibitionId, reviewId, c.Actor, ct);
    await id.AuditAsync(tenant, c.Actor, "review_resolved", reviewId.ToString(System.Globalization.CultureInfo.InvariantCulture), null, Ip(http), ct);
    live.Notify(tenant, exhibitionId, LiveKinds.Reviews);
    return new { reviewId, resolved = true };
})).RequireAuthorization(Policies.Operator);

// ---- Edge cihazları ----
app.MapPost("/api/edge/exhibitions/{exhibitionId}/authority", (string exhibitionId, AuthorityClaim claim, HttpContext http, AuthorityStore a,
    LiveNotifier live, CancellationToken ct) =>
{
    var c = Caller.From(http.User);
    return Handle(async () =>
    {
        var (result, changed) = await a.ClaimAsync(new EdgeIdentity(c.EdgeId!, c.TenantId!, ""), exhibitionId, claim, ct);
        // Yalnız gerçek değişiklik bildirilir: her eşitlemedeki olağan teyit bildirilseydi kutular birbirini sonsuz
        // eşitlemeye sokardı (bildirim → eşitleme → teyit → bildirim).
        if (changed)
        {
            live.Notify(c.TenantId!, exhibitionId, LiveKinds.Authority);
        }

        return result;
    });
}).RequireAuthorization(Policies.Edge);

app.MapPost("/api/edge/heartbeat", (EdgeHeartbeat h, HttpContext http, MonitoringStore m, CancellationToken ct) =>
{
    var c = Caller.From(http.User);
    return Handle(() => m.RecordHeartbeatAsync(c.TenantId!, c.EdgeId!, h, ct));
}).RequireAuthorization(Policies.Edge);

app.MapGet("/api/edge/whoami", (HttpContext http) =>
{
    var c = Caller.From(http.User);
    return Results.Ok(new { edgeId = c.EdgeId, tenantId = c.TenantId, method = http.User.FindFirst(TurnikeClaims.Method)?.Value });
}).RequireAuthorization(Policies.Edge);

app.MapGet("/api/edge/exhibitions/{exhibitionId}/list", async (string exhibitionId, long? known, HttpContext http, CloudStore s, CancellationToken ct) =>
{
    var c = Caller.From(http.User);
    try
    {
        var snapshot = await s.GetSnapshotAsync(c.TenantId!, exhibitionId, known ?? -1, ct, c.EdgeId);
        return snapshot is null ? Results.StatusCode(304) : Results.Text(snapshot, "application/json");
    }
    catch (CloudRequestException e)
    {
        return Results.Json(new { error = e.Message }, statusCode: e.StatusCode);
    }
}).RequireAuthorization(Policies.Edge);

app.MapPost("/api/edge/ingest", (IngestRequest r, HttpContext http, CloudStore s, LiveNotifier live, CancellationToken ct) =>
{
    var c = Caller.From(http.User);
    return Handle(async () =>
    {
        var result = await s.IngestAsync(new EdgeIdentity(c.EdgeId!, c.TenantId!, ""), r, ct);
        var accepted = result.Results.Where(x => x.Status == IngestStatus.Accepted).Select(x => x.EventId).ToHashSet(StringComparer.Ordinal);
        foreach (var ex in r.Events.Where(e => accepted.Contains(e.EventId)).Select(e => e.ExhibitionId).Distinct(StringComparer.Ordinal))
        {
            live.Notify(c.TenantId!, ex, LiveKinds.Events);
        }

        return result;
    });
}).RequireAuthorization(Policies.Edge);

// ---- Raporlar ve dışa aktarım (Master 14.1) ----
app.MapGet("/api/exhibitions/{exhibitionId}/report", async (string exhibitionId, HttpContext http, ReportStore rs, Retention rt, IdentityStore id,
    CancellationToken ct) =>
{
    try
    {
        var tenant = await Caller.From(http.User).TenantForExhibitionAsync(id, exhibitionId, ct);
        // Verisi silinmiş etkinlikte silme anında saklanan kapanış raporu döner.
        return await rt.StoredReportAsync(tenant, exhibitionId, ct) is { } stored
            ? Results.Text(stored, "application/json")
            : Results.Json(await rs.ReportAsync(tenant, exhibitionId, ct), Json.Options);
    }
    catch (CloudRequestException e)
    {
        return Results.Json(new { error = e.Message }, statusCode: e.StatusCode);
    }
}).RequireAuthorization(Policies.Viewer);

// Toplu dışa aktarım görevli (viewer) için kapalıdır; her indirme kim, ne zaman, hangi kapsam olarak kaydedilir.
app.MapGet("/api/exhibitions/{exhibitionId}/exports/report.xlsx", async (string exhibitionId, HttpContext http, ReportStore rs, IdentityStore id,
    CancellationToken ct) =>
{
    try
    {
        var c = Caller.From(http.User);
        var tenant = await c.TenantForExhibitionAsync(id, exhibitionId, ct);
        var report = await rs.ReportAsync(tenant, exhibitionId, ct);
        var bytes = ReportStore.ReportWorkbook(report, c.Actor);
        await id.AuditAsync(tenant, c.Actor, "export_report", exhibitionId, $"lanes={report.Lanes.Count} gaps={report.Gaps.Count}", Ip(http), ct);
        return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"turnike-{exhibitionId}-rapor-{report.GeneratedAt:yyyyMMdd-HHmm}.xlsx");
    }
    catch (CloudRequestException e)
    {
        return Results.Json(new { error = e.Message }, statusCode: e.StatusCode);
    }
}).RequireAuthorization(Policies.Operator);

app.MapGet("/api/exhibitions/{exhibitionId}/exports/passes.xlsx", async (string exhibitionId, HttpContext http, ReportStore rs, IdentityStore id,
    TimeProvider time, CancellationToken ct) =>
{
    try
    {
        var c = Caller.From(http.User);
        var tenant = await c.TenantForExhibitionAsync(id, exhibitionId, ct);
        var rows = await rs.PassesAsync(tenant, exhibitionId, ct);
        var bytes = ReportStore.PassesWorkbook(rows);
        await id.AuditAsync(tenant, c.Actor, "export_passes", exhibitionId, $"rows={rows.Count}", Ip(http), ct);
        return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"turnike-{exhibitionId}-gecisler-{time.GetUtcNow():yyyyMMdd-HHmm}.xlsx");
    }
    catch (CloudRequestException e)
    {
        return Results.Json(new { error = e.Message }, statusCode: e.StatusCode);
    }
}).RequireAuthorization(Policies.Operator);

app.MapHub<LiveHub>(LiveHub.Path);
app.MapHub<EdgeHub>(EdgeHub.Path);

var version = typeof(CloudEntryPoint).Assembly
    .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
    .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "dev";
app.MapGet("/health/live", () => Results.Ok(new { live = true, component = "cloud", version })).AllowAnonymous();

app.Run();

// Gövdeyi sınırla okur; sınır aşılırsa null.
static async Task<byte[]?> ReadBodyAsync(HttpRequest http, int max, CancellationToken ct)
{
    if (http.ContentLength > max)
    {
        return null;
    }

    using var ms = new MemoryStream();
    var buffer = new byte[81920];
    int read;
    while ((read = await http.Body.ReadAsync(buffer, ct)) > 0)
    {
        if (ms.Length + read > max)
        {
            return null;
        }

        ms.Write(buffer, 0, read);
    }

    return ms.ToArray();
}

static void NotifyLists(LiveNotifier live, string tenant, IReadOnlyDictionary<string, long> versions)
{
    foreach (var ex in versions.Keys)
    {
        live.Notify(tenant, ex, LiveKinds.List);
    }
}

static string? Ip(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();

/// <summary>Firma yöneticisi yalnız kendi firmasının (platform dışı) kullanıcısını yönetir.</summary>
static async Task<UserDto> ManageableUserAsync(Caller c, Guid userId, IdentityStore id, CancellationToken ct)
{
    var target = await id.FindUserAsync(userId, ct);
    if (target is null || (!c.IsPlatform && (target.TenantId != c.TenantId || target.Role == Roles.PlatformAdmin)))
    {
        throw new CloudRequestException(404, "Kullanıcı bulunamadı.");
    }

    if (!c.IsPlatform && !Roles.AtLeast(c.Role, target.Role))
    {
        throw new CloudRequestException(403, "Bu kullanıcıyı yönetemezsiniz.");
    }

    return target;
}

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

public sealed record LoginRequest(string Username, string Password);

public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

public sealed record ResetPasswordRequest(string Password);

public sealed record AddCertificateRequest(string CertificatePem);

/// <summary>Test projesinin WebApplicationFactory ile bu derlemeyi bulabilmesi için işaretçi.</summary>
public sealed class CloudEntryPoint;
