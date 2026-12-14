using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Certificate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Turnike.Core.Security;

namespace Turnike.Cloud.Security;

public static class TurnikeClaims
{
    public const string Kind = "tk:kind";
    public const string Tenant = "tk:tenant";
    public const string Edge = "tk:edge";
    public const string UserId = "tk:uid";
    public const string Method = "tk:method";
    public const string Client = "tk:client";

    public const string KindUser = "user";
    public const string KindService = "service";
    public const string KindEdge = "edge";
    public const string KindIntegration = "integration";
}

public static class Schemes
{
    public const string Turnike = "Turnike";
    public const string Session = "Session";
    public const string AdminKey = "AdminKey";
    public const string EdgeKey = "EdgeKey";
    public const string IntegrationKey = "IntegrationKey";
    public const string Certificate = CertificateAuthenticationDefaults.AuthenticationScheme;
}

public static class Policies
{
    public const string Platform = "platform";
    public const string TenantAdmin = "tenant_admin";
    public const string Operator = "operator";
    public const string Viewer = "viewer";
    public const string Edge = "edge";
    public const string AnyUser = "any_user";
    public const string Integration = "integration";
}

/// <summary>Doğrulanmış çağıranın özeti. Firma her zaman kimlikten gelir, istek gövdesinden değil (Master 12.1).</summary>
public sealed record Caller(string Kind, string? TenantId, string Role, string Actor, Guid? UserId, string? EdgeId)
{
    public bool IsPlatform => Role == Roles.PlatformAdmin;

    public static Caller From(ClaimsPrincipal p) => new(
        p.FindFirstValue(TurnikeClaims.Kind) ?? "",
        p.FindFirstValue(TurnikeClaims.Tenant),
        p.FindFirstValue(ClaimTypes.Role) ?? "",
        p.FindFirstValue(ClaimTypes.Name) ?? "?",
        Guid.TryParse(p.FindFirstValue(TurnikeClaims.UserId), out var g) ? g : null,
        p.FindFirstValue(TurnikeClaims.Edge));

    /// <summary>
    /// Kullanıcının işlem yapacağı firma. Firma kullanıcısı yalnız kendi firması; platform yöneticisi açıkça
    /// seçilen firma. Başka firmanın kaynağı "bulunamadı" ile yanıtlanır (varlığı sızdırılmaz).
    /// </summary>
    public string TenantFor(string? requested)
    {
        if (IsPlatform)
        {
            return requested ?? throw new CloudRequestException(400, "tenantId belirtilmeli.");
        }

        if (TenantId is null || (requested is not null && requested != TenantId))
        {
            throw new CloudRequestException(404, "Bulunamadı.");
        }

        return TenantId;
    }

    public async Task<string> TenantForExhibitionAsync(IdentityStore identity, string exhibitionId, CancellationToken ct)
    {
        var owner = await identity.ExhibitionTenantAsync(exhibitionId, ct);
        if (owner is null || (!IsPlatform && owner != TenantId))
        {
            throw new CloudRequestException(404, "Etkinlik bulunamadı.");
        }

        return owner;
    }
}

public static class AuthSetup
{
    public static void AddTurnikeAuth(this IServiceCollection services, CloudOptions o, X509Certificate2? deviceCa)
    {
        var auth = services.AddAuthentication(Schemes.Turnike)
            .AddPolicyScheme(Schemes.Turnike, "Turnike", p => p.ForwardDefaultSelector = ctx =>
            {
                var h = ctx.Request.Headers;
                if (h.ContainsKey("Authorization") || ctx.Request.Query.ContainsKey("access_token"))
                {
                    return Schemes.Session;
                }

                if (h.ContainsKey(IntegrationKeyHandler.Header))
                {
                    return Schemes.IntegrationKey;
                }

                if (h.ContainsKey("X-Admin-Key"))
                {
                    return Schemes.AdminKey;
                }

                if (h.ContainsKey("X-Edge-Id") && h.ContainsKey("X-Api-Key"))
                {
                    return Schemes.EdgeKey;
                }

                return ctx.Connection.ClientCertificate is not null && deviceCa is not null ? Schemes.Certificate : Schemes.Session;
            })
            .AddScheme<AuthenticationSchemeOptions, SessionHandler>(Schemes.Session, null)
            .AddScheme<AuthenticationSchemeOptions, AdminKeyHandler>(Schemes.AdminKey, null)
            .AddScheme<AuthenticationSchemeOptions, EdgeKeyHandler>(Schemes.EdgeKey, null)
            .AddScheme<AuthenticationSchemeOptions, IntegrationKeyHandler>(Schemes.IntegrationKey, null);

        if (deviceCa is not null)
        {
            auth.AddCertificate(Schemes.Certificate, c =>
            {
                c.AllowedCertificateTypes = CertificateTypes.Chained;
                c.ChainTrustValidationMode = X509ChainTrustMode.CustomRootTrust;
                c.CustomTrustStore = [deviceCa];
                // İptal bulut kaydından yapılır (parmak izi veya cihaz); CRL/OCSP altyapısı V1'de yok.
                c.RevocationMode = X509RevocationMode.NoCheck;
                c.ValidateCertificateUse = true;
                c.ValidateValidityPeriod = true;
                c.Events = new CertificateAuthenticationEvents
                {
                    OnCertificateValidated = async ctx =>
                    {
                        var identity = ctx.HttpContext.RequestServices.GetRequiredService<IdentityStore>();
                        var edge = await identity.FindEdgeByCertificateAsync(ctx.ClientCertificate, ctx.HttpContext.RequestAborted);
                        if (edge is null)
                        {
                            ctx.Fail("Sertifika kayıtlı ve etkin bir cihaza ait değil.");
                            return;
                        }

                        ctx.Principal = EdgePrincipal(edge, ctx.Scheme.Name);
                        ctx.Success();
                    },
                    OnAuthenticationFailed = ctx =>
                    {
                        ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Turnike.Mtls")
                            .LogWarning("İstemci sertifikası reddedildi: {Error}", ctx.Exception.Message);
                        ctx.Fail(ctx.Exception);
                        return Task.CompletedTask;
                    },
                };
            });
        }

        services.AddAuthorization(a =>
        {
            a.DefaultPolicy = new AuthorizationPolicyBuilder(Schemes.Turnike).RequireAuthenticatedUser().Build();
            a.AddPolicy(Policies.Edge, p => p.AddAuthenticationSchemes(Schemes.Turnike)
                .RequireClaim(TurnikeClaims.Kind, TurnikeClaims.KindEdge));
            a.AddPolicy(Policies.Platform, p => p.AddAuthenticationSchemes(Schemes.Turnike).RequireRole(Roles.PlatformAdmin));
            foreach (var (policy, role) in new[] { (Policies.TenantAdmin, Roles.TenantAdmin), (Policies.Operator, Roles.Operator), (Policies.Viewer, Roles.Viewer) })
            {
                a.AddPolicy(policy, p => p.AddAuthenticationSchemes(Schemes.Turnike).RequireAssertion(ctx =>
                    ctx.User.FindFirstValue(TurnikeClaims.Kind) is TurnikeClaims.KindUser or TurnikeClaims.KindService
                    && Roles.AtLeast(ctx.User.FindFirstValue(ClaimTypes.Role), role)));
            }

            // Kayıt firması: yalnız entegrasyon API'si; panel uçlarına, kapıya ve Edge yoluna erişemez (Master 12.1 tablosu).
            a.AddPolicy(Policies.Integration, p => p.AddAuthenticationSchemes(Schemes.Turnike)
                .RequireClaim(TurnikeClaims.Kind, TurnikeClaims.KindIntegration));
            a.AddPolicy(Policies.AnyUser, p => p.AddAuthenticationSchemes(Schemes.Turnike)
                .RequireClaim(TurnikeClaims.Kind, TurnikeClaims.KindUser));
        });
    }

    public static ClaimsPrincipal EdgePrincipal(EdgeIdentity e, string scheme) => new(new ClaimsIdentity(
    [
        new Claim(TurnikeClaims.Kind, TurnikeClaims.KindEdge),
        new Claim(TurnikeClaims.Edge, e.EdgeId),
        new Claim(TurnikeClaims.Tenant, e.TenantId),
        new Claim(TurnikeClaims.Method, e.Method),
        new Claim(ClaimTypes.Name, "edge:" + e.EdgeId),
    ], scheme));
}

/// <summary>Panel oturumu: <c>Authorization: Bearer</c> veya (yalnız canlı bağlantı yolunda) <c>access_token</c> sorgusu.</summary>
public sealed class SessionHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e, IdentityStore identity)
    : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? token = null;
        var header = Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = header["Bearer ".Length..].Trim();
        }
        else if (Request.Path.StartsWithSegments("/hubs"))
        {
            // Tarayıcı WebSocket'i başlık taşıyamaz; belirteç yalnız canlı bağlantı yolunda sorgudan okunur.
            token = Request.Query["access_token"].ToString();
        }

        if (string.IsNullOrEmpty(token))
        {
            return AuthenticateResult.NoResult();
        }

        var user = await identity.ValidateSessionAsync(token, Context.RequestAborted);
        if (user is null)
        {
            return AuthenticateResult.Fail("Oturum geçersiz veya süresi dolmuş.");
        }

        var claims = new List<Claim>
        {
            new(TurnikeClaims.Kind, TurnikeClaims.KindUser),
            new(TurnikeClaims.UserId, user.UserId.ToString()),
            new(ClaimTypes.Name, user.Username),
            new(ClaimTypes.Role, user.Role),
        };
        if (user.TenantId is not null)
        {
            claims.Add(new Claim(TurnikeClaims.Tenant, user.TenantId));
        }

        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name));
    }
}

/// <summary>Acil durum platform anahtarı. Yapılandırılmamışsa her istek reddedilir (boş anahtar açık kapı değildir).</summary>
public sealed class AdminKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e, IOptions<CloudOptions> cloud)
    : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var expected = cloud.Value.AdminKey;
        if (string.IsNullOrEmpty(expected) || !Secrets.FixedEquals(Request.Headers["X-Admin-Key"].ToString(), expected))
        {
            return Task.FromResult(AuthenticateResult.Fail("Geçersiz yönetim anahtarı."));
        }

        var id = new ClaimsIdentity(
        [
            new Claim(TurnikeClaims.Kind, TurnikeClaims.KindService),
            new Claim(ClaimTypes.Name, "admin-key"),
            new Claim(ClaimTypes.Role, Roles.PlatformAdmin),
        ], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), Scheme.Name)));
    }
}

/// <summary>Geliştirme için Edge API anahtarı. <see cref="CloudOptions.AllowEdgeApiKeys"/> kapalıysa reddedilir.</summary>
public sealed class EdgeKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e, IOptions<CloudOptions> cloud, IdentityStore identity)
    : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!cloud.Value.AllowEdgeApiKeys)
        {
            return AuthenticateResult.Fail("Edge API anahtarı kapalı; istemci sertifikası gerekir.");
        }

        var edge = await identity.FindEdgeByApiKeyAsync(Request.Headers["X-Edge-Id"].ToString(), Request.Headers["X-Api-Key"].ToString(),
            Context.RequestAborted);
        return edge is null
            ? AuthenticateResult.Fail("Geçersiz Edge anahtarı.")
            : AuthenticateResult.Success(new AuthenticationTicket(AuthSetup.EdgePrincipal(edge, Scheme.Name), Scheme.Name));
    }
}

/// <summary>Kayıt firması anahtarı: <c>X-Integration-Key: tki_...</c>.</summary>
public sealed class IntegrationKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e,
    Integration.IntegrationStore integrations)
    : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
{
    public const string Header = "X-Integration-Key";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var who = await integrations.FindByKeyAsync(Request.Headers[Header].ToString(), Context.RequestAborted);
        if (who is null)
        {
            return AuthenticateResult.Fail("Geçersiz entegrasyon anahtarı.");
        }

        var claims = new List<Claim>
        {
            new(TurnikeClaims.Kind, TurnikeClaims.KindIntegration),
            new(TurnikeClaims.Client, who.ClientId),
            new(TurnikeClaims.Tenant, who.TenantId),
            new(ClaimTypes.Name, "integration:" + who.ClientId),
            new("tk:key", who.KeyId),
        };
        claims.AddRange((who.Exhibitions ?? ["*"]).Select(x => new Claim("tk:exhibition", x)));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name));
    }

    public static Integration.IntegrationIdentity Identity(ClaimsPrincipal p)
    {
        var ex = p.FindAll("tk:exhibition").Select(c => c.Value).ToList();
        return new Integration.IntegrationIdentity(p.FindFirstValue(TurnikeClaims.Client)!, p.FindFirstValue(TurnikeClaims.Tenant)!,
            p.FindFirstValue("tk:key")!, ex.Contains("*") ? null : ex);
    }
}
