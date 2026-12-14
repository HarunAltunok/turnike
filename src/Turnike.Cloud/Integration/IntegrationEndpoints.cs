using System.Security.Claims;
using System.Text.Json;
using Turnike.Cloud.Security;
using Turnike.Core;

namespace Turnike.Cloud.Integration;

/// <summary>
/// Kayıt firması API'si (<c>/api/integration/v1</c>) ve firma yöneticisinin entegrasyon/webhook yönetimi.
/// Sözleşme: docs/INTEGRATION-API.md.
/// </summary>
public static class IntegrationEndpoints
{
    public const string RateLimitPolicy = "integration";

    public static void MapIntegrationApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/integration/v1").RequireAuthorization(Policies.Integration).RequireRateLimiting(RateLimitPolicy);

        api.MapGet("/exhibitions", (HttpContext http, IntegrationStore s, CloudStore store, CancellationToken ct) =>
            Handle(() => s.ExhibitionsAsync(Who(http.User), store, ct)));

        // Tek bilet: oluştur veya değiştir. Gövde: { externalRef, code, revision, validDays?, gateGroups? }.
        api.MapPut("/exhibitions/{exhibitionId}/tickets", (string exhibitionId, HttpContext http, IntegrationStore s, IdentityStore id,
            CancellationToken ct) => SingleAsync(http, exhibitionId, TicketOps.Upsert, s, id, ct));

        api.MapPost("/exhibitions/{exhibitionId}/tickets/revoke", (string exhibitionId, HttpContext http, IntegrationStore s, IdentityStore id,
            CancellationToken ct) => SingleAsync(http, exhibitionId, TicketOps.Revoke, s, id, ct));

        api.MapPost("/exhibitions/{exhibitionId}/tickets/reinstate", (string exhibitionId, HttpContext http, IntegrationStore s, IdentityStore id,
            CancellationToken ct) => SingleAsync(http, exhibitionId, TicketOps.Reinstate, s, id, ct));

        // Toplu: { items: [ { op, externalRef, revision, ... } ] }; satır bazında sonuç, tek işlem.
        api.MapPost("/exhibitions/{exhibitionId}/tickets/batch", async (string exhibitionId, HttpContext http, IntegrationStore s, IdentityStore id,
            CancellationToken ct) =>
        {
            var who = Who(http.User);
            return await WriteAsync(http, who, exhibitionId, s, id, ct, async (body, t) =>
            {
                var req = Deserialize<TicketBatchRequest>(body);
                var result = await s.ApplyAsync(t, who, exhibitionId, req.Items ?? [], ct);
                return (StatusCodes.Status200OK, result);
            });
        });

        api.MapGet("/exhibitions/{exhibitionId}/tickets", async (string exhibitionId, string externalRef, HttpContext http, IntegrationStore s,
            IdentityStore id, CancellationToken ct) =>
        {
            var who = Who(http.User);
            return await Handle(async () =>
            {
                await AuthorizeExhibitionAsync(who, exhibitionId, id, ct);
                return await s.TicketAsync(who, exhibitionId, externalRef, ct);
            });
        });

        api.MapGet("/exhibitions/{exhibitionId}/distribution", async (string exhibitionId, HttpContext http, IntegrationStore s, IdentityStore id,
            CancellationToken ct) =>
        {
            var who = Who(http.User);
            return await Handle(async () =>
            {
                await AuthorizeExhibitionAsync(who, exhibitionId, id, ct);
                return await s.DistributionAsync(who, who.TenantId, exhibitionId, ct);
            });
        });

        api.MapGet("/exhibitions/{exhibitionId}/passes", async (string exhibitionId, long? after, int? limit, HttpContext http, IntegrationStore s,
            IdentityStore id, CancellationToken ct) =>
        {
            var who = Who(http.User);
            return await Handle(async () =>
            {
                await AuthorizeExhibitionAsync(who, exhibitionId, id, ct);
                return await s.PassesAsync(who, exhibitionId, after ?? 0, limit ?? 500, ct);
            });
        });
    }

    public static void MapIntegrationAdmin(this WebApplication app)
    {
        // ---- Entegrasyon istemcileri (firma yöneticisi) ----
        app.MapGet("/api/integrations", (string? tenantId, HttpContext http, IntegrationStore s, CancellationToken ct) =>
            Handle(() => s.ClientsAsync(Caller.From(http.User).TenantFor(tenantId ?? Caller.From(http.User).TenantId), ct)))
            .RequireAuthorization(Policies.TenantAdmin);

        app.MapPost("/api/integrations", (CreateIntegrationRequest r, HttpContext http, IntegrationStore s, IdentityStore id, CancellationToken ct) =>
            Handle(async () =>
            {
                var c = Caller.From(http.User);
                var tenant = c.TenantFor(r.TenantId ?? c.TenantId);
                var (client, key) = await s.CreateClientAsync(tenant, r, c.Actor, ct);
                await id.AuditAsync(tenant, c.Actor, "integration_created", r.ClientId, $"key={key.KeyId}", Ip(http), ct);
                return new { client, key = key.Key, keyId = key.KeyId };
            })).RequireAuthorization(Policies.TenantAdmin);

        app.MapPost("/api/integrations/{clientId}/keys", (string clientId, string? tenantId, HttpContext http, IntegrationStore s, IdentityStore id,
            CancellationToken ct) => Handle(async () =>
            {
                var c = Caller.From(http.User);
                var tenant = c.TenantFor(tenantId ?? c.TenantId);
                var key = await s.IssueKeyAsync(tenant, clientId, ct);
                await id.AuditAsync(tenant, c.Actor, "integration_key_issued", clientId, $"key={key.KeyId}", Ip(http), ct);
                return new { clientId, key = key.Key, keyId = key.KeyId };
            })).RequireAuthorization(Policies.TenantAdmin);

        app.MapPost("/api/integrations/{clientId}/keys/{keyId}/revoke", (string clientId, string keyId, string? tenantId, HttpContext http,
            IntegrationStore s, IdentityStore id, CancellationToken ct) => Handle(async () =>
            {
                var c = Caller.From(http.User);
                var tenant = c.TenantFor(tenantId ?? c.TenantId);
                await s.RevokeKeyAsync(tenant, clientId, keyId, ct);
                await id.AuditAsync(tenant, c.Actor, "integration_key_revoked", clientId, $"key={keyId}", Ip(http), ct);
                return new { clientId, keyId, revoked = true };
            })).RequireAuthorization(Policies.TenantAdmin);

        app.MapPost("/api/integrations/{clientId}/disable", (string clientId, string? tenantId, bool? enable, HttpContext http, IntegrationStore s,
            IdentityStore id, CancellationToken ct) => Handle(async () =>
            {
                var c = Caller.From(http.User);
                var tenant = c.TenantFor(tenantId ?? c.TenantId);
                await s.SetDisabledAsync(tenant, clientId, enable != true, ct);
                await id.AuditAsync(tenant, c.Actor, enable == true ? "integration_enabled" : "integration_disabled", clientId, null, Ip(http), ct);
                return new { clientId, disabled = enable != true };
            })).RequireAuthorization(Policies.TenantAdmin);

        // Panel için dağıtım durumu (yayımlanan / indirilen / uygulanan).
        app.MapGet("/api/exhibitions/{exhibitionId}/distribution", (string exhibitionId, HttpContext http, IntegrationStore s, IdentityStore id,
            CancellationToken ct) => Handle(async () =>
            {
                var tenant = await Caller.From(http.User).TenantForExhibitionAsync(id, exhibitionId, ct);
                return await s.DistributionAsync(null, tenant, exhibitionId, ct);
            })).RequireAuthorization(Policies.Viewer);

        // ---- Webhook hedefleri ----
        app.MapGet("/api/webhooks", (string? tenantId, HttpContext http, WebhookStore w, CancellationToken ct) =>
            Handle(() => w.ListAsync(Caller.From(http.User).TenantFor(tenantId ?? Caller.From(http.User).TenantId), ct)))
            .RequireAuthorization(Policies.TenantAdmin);

        app.MapPost("/api/webhooks", (CreateWebhookRequest r, HttpContext http, WebhookStore w, IdentityStore id, CancellationToken ct) =>
            Handle(async () =>
            {
                var c = Caller.From(http.User);
                var tenant = c.TenantFor(r.TenantId ?? c.TenantId);
                var created = await w.CreateAsync(tenant, r, c.Actor, ct);
                await id.AuditAsync(tenant, c.Actor, "webhook_created", created.Endpoint.EndpointId.ToString(), r.Url, Ip(http), ct);
                return created;
            })).RequireAuthorization(Policies.TenantAdmin);

        app.MapPost("/api/webhooks/{endpointId:guid}/rotate-secret", (Guid endpointId, string? tenantId, HttpContext http, WebhookStore w,
            IdentityStore id, CancellationToken ct) => Handle(async () =>
            {
                var c = Caller.From(http.User);
                var tenant = c.TenantFor(tenantId ?? c.TenantId);
                var (secret, version, until) = await w.RotateSecretAsync(tenant, endpointId, ct);
                await id.AuditAsync(tenant, c.Actor, "webhook_secret_rotated", endpointId.ToString(), $"version={version}", Ip(http), ct);
                return new { endpointId, secret, secretVersion = version, previousValidUntil = until };
            })).RequireAuthorization(Policies.TenantAdmin);

        app.MapPost("/api/webhooks/{endpointId:guid}/enabled", (Guid endpointId, bool enabled, string? tenantId, HttpContext http, WebhookStore w,
            IdentityStore id, CancellationToken ct) => Handle(async () =>
            {
                var c = Caller.From(http.User);
                var tenant = c.TenantFor(tenantId ?? c.TenantId);
                await w.SetEnabledAsync(tenant, endpointId, enabled, ct);
                await id.AuditAsync(tenant, c.Actor, enabled ? "webhook_enabled" : "webhook_disabled", endpointId.ToString(), null, Ip(http), ct);
                return new { endpointId, enabled };
            })).RequireAuthorization(Policies.TenantAdmin);

        app.MapDelete("/api/webhooks/{endpointId:guid}", (Guid endpointId, string? tenantId, HttpContext http, WebhookStore w, IdentityStore id,
            CancellationToken ct) => Handle(async () =>
            {
                var c = Caller.From(http.User);
                var tenant = c.TenantFor(tenantId ?? c.TenantId);
                await w.DeleteAsync(tenant, endpointId, ct);
                await id.AuditAsync(tenant, c.Actor, "webhook_deleted", endpointId.ToString(), null, Ip(http), ct);
                return new { endpointId, deleted = true };
            })).RequireAuthorization(Policies.TenantAdmin);

        app.MapPost("/api/webhooks/{endpointId:guid}/ping", (Guid endpointId, string? tenantId, HttpContext http, WebhookStore w,
            CancellationToken ct) => Handle(async () =>
            {
                var c = Caller.From(http.User);
                await w.PingAsync(c.TenantFor(tenantId ?? c.TenantId), endpointId, ct);
                return new { endpointId, queued = true };
            })).RequireAuthorization(Policies.TenantAdmin);

        app.MapGet("/api/webhooks/deliveries", (Guid? endpointId, string? status, int? limit, string? tenantId, HttpContext http, WebhookStore w,
            CancellationToken ct) => Handle(() =>
                w.DeliveriesAsync(Caller.From(http.User).TenantFor(tenantId ?? Caller.From(http.User).TenantId), endpointId, status, limit ?? 100, ct)))
            .RequireAuthorization(Policies.TenantAdmin);

        app.MapPost("/api/webhooks/deliveries/{deliveryId:guid}/redeliver", (Guid deliveryId, string? tenantId, HttpContext http, WebhookStore w,
            IdentityStore id, CancellationToken ct) => Handle(async () =>
            {
                var c = Caller.From(http.User);
                var tenant = c.TenantFor(tenantId ?? c.TenantId);
                await w.RedeliverAsync(tenant, deliveryId, ct);
                await id.AuditAsync(tenant, c.Actor, "webhook_redelivered", deliveryId.ToString(), null, Ip(http), ct);
                return new { deliveryId, queued = true };
            })).RequireAuthorization(Policies.TenantAdmin);
    }

    private static IntegrationIdentity Who(ClaimsPrincipal p) => IntegrationKeyHandler.Identity(p);

    private static async Task AuthorizeExhibitionAsync(IntegrationIdentity who, string exhibitionId, IdentityStore id, CancellationToken ct)
    {
        // Başka firmanın veya kapsam dışı etkinliğin varlığı sızdırılmaz.
        if (!who.CanAccess(exhibitionId) || await id.ExhibitionTenantAsync(exhibitionId, ct) != who.TenantId)
        {
            throw new CloudRequestException(404, "Etkinlik bulunamadı.");
        }
    }

    private static Task<IResult> SingleAsync(HttpContext http, string exhibitionId, string op, IntegrationStore s, IdentityStore id,
        CancellationToken ct)
    {
        var who = Who(http.User);
        return WriteAsync(http, who, exhibitionId, s, id, ct, async (body, t) =>
        {
            var item = Deserialize<TicketItem>(body) with { Op = op };
            var result = await s.ApplyAsync(t, who, exhibitionId, [item], ct);
            var r = result.Items[0];
            var status = r.Outcome switch
            {
                TicketOutcomes.Created => StatusCodes.Status201Created,
                TicketOutcomes.Conflict => StatusCodes.Status409Conflict,
                TicketOutcomes.NotFound => StatusCodes.Status404NotFound,
                TicketOutcomes.Invalid => StatusCodes.Status400BadRequest,
                _ => StatusCodes.Status200OK,
            };
            return (status, new { ticket = r, result.PendingListVersion, result.PublishedListVersion });
        });
    }

    /// <summary>Yazma iskeleti: gövde sınırı, istek tekilliği (Idempotency-Key), kapsam ve denetim kaydı.</summary>
    private static async Task<IResult> WriteAsync(HttpContext http, IntegrationIdentity who, string exhibitionId, IntegrationStore s, IdentityStore id,
        CancellationToken ct, Func<byte[], Data.TenantTx, Task<(int Status, object Body)>> action)
    {
        try
        {
            await AuthorizeExhibitionAsync(who, exhibitionId, id, ct);
            var body = await ReadBodyAsync(http.Request, 4 * 1024 * 1024, ct)
                ?? throw new CloudRequestException(413, "İstek gövdesi 4 MB sınırını aşıyor.");
            var key = http.Request.Headers["Idempotency-Key"].ToString();
            var hash = IntegrationStore.RequestHash(http.Request.Method, http.Request.Path, body);
            var (status, json, replayed) = await s.IdempotentAsync(who, key, hash, t => action(body, t), ct);
            if (!replayed)
            {
                await id.AuditAsync(who.TenantId, "integration:" + who.ClientId, "integration_write", exhibitionId,
                    $"path={http.Request.Path} status={status} key={key}", http.Connection.RemoteIpAddress?.ToString(), ct);
                http.RequestServices.GetService<LiveNotifier>()?.Notify(who.TenantId, exhibitionId, LiveKinds.Tickets);
            }

            http.Response.Headers["Idempotent-Replayed"] = replayed ? "true" : "false";
            return Results.Text(json, "application/json", System.Text.Encoding.UTF8, status);
        }
        catch (CloudRequestException e)
        {
            return Results.Json(new { error = e.Message }, statusCode: e.StatusCode);
        }
    }

    private static T Deserialize<T>(byte[] body)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, Json.Options) ?? throw new CloudRequestException(400, "Gövde boş.");
        }
        catch (JsonException e)
        {
            throw new CloudRequestException(400, "Geçersiz JSON: " + e.Message);
        }
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpRequest http, int max, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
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

    private static string? Ip(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();

    private static async Task<IResult> Handle<T>(Func<Task<T>> action)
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
}
