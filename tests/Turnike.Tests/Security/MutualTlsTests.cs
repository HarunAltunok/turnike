using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Turnike.Cloud;
using Turnike.Cloud.Security;
using Turnike.Core;
using Turnike.Core.Security;
using Turnike.Edge;
using Turnike.Tests.Infrastructure;

namespace Turnike.Tests.Security;

/// <summary>
/// Cihaz kimliği gerçek Kestrel + TLS üzerinde (Master 12.2): yalnız kendi kökümüzden zincirlenen, bulutta kayıtlı
/// ve iptal edilmemiş sertifika Edge olarak kabul edilir. Edge de bulut sunucusunu sabitlenmiş kökle doğrular.
/// </summary>
public sealed class MutualTlsTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "turnike-mtls", Guid.NewGuid().ToString("N"));
    private PostgresDatabase? _db;
    private CloudHost? _cloud;
    private X509Certificate2 _ca = null!;
    private X509Certificate2 _edgeCert = null!;
    private Uri _base = null!;

    private CloudHost Cloud => _cloud ?? throw new SkipException("PostgreSQL yok (TURNIKE_TEST_PG).");

    public async Task InitializeAsync()
    {
        _db = await PostgresDatabase.TryCreateAsync();
        if (_db is null)
        {
            return;
        }

        Directory.CreateDirectory(_dir);
        _ca = DeviceCertificates.CreateAuthority("Test Device CA");
        File.WriteAllText(Path.Combine(_dir, "ca.crt.pem"), _ca.ExportCertificatePem());
        using var server = DeviceCertificates.IssueServer(_ca, ["localhost", "127.0.0.1"]);
        File.WriteAllText(Path.Combine(_dir, "server.crt.pem"), server.ExportCertificatePem());
        File.WriteAllText(Path.Combine(_dir, "server.key.pem"), DeviceCertificates.ExportPrivateKeyPem(server));
        _edgeCert = DeviceCertificates.IssueEdge(_ca, "edge-1");
        File.WriteAllBytes(Path.Combine(_dir, "edge-1.pfx"), DeviceCertificates.ExportPfx(_edgeCert, "pfx-pass"));

        _cloud = new CloudHost(_db, new Dictionary<string, string?>
        {
            ["Cloud:Mtls:CaCertificatePath"] = Path.Combine(_dir, "ca.crt.pem"),
            ["Cloud:AllowEdgeApiKeys"] = "false",
            ["Kestrel:Endpoints:Https:Url"] = "https://127.0.0.1:0",
            ["Kestrel:Endpoints:Https:Certificate:Path"] = Path.Combine(_dir, "server.crt.pem"),
            ["Kestrel:Endpoints:Https:Certificate:KeyPath"] = Path.Combine(_dir, "server.key.pem"),
        });
        _cloud.UseKestrel();
        _cloud.StartServer();
        var address = _cloud.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses
            .First(a => a.StartsWith("https", StringComparison.Ordinal));
        _base = new Uri(address.Replace("[::]", "127.0.0.1").Replace("0.0.0.0", "127.0.0.1") + "/");

        using var admin = Client(null);
        admin.DefaultRequestHeaders.Add("X-Admin-Key", CloudHost.AdminKey);
        (await admin.PostAsJsonAsync("api/tenants", new CreateTenantRequest(CloudHost.TenantA, "A"))).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("api/exhibitions", new CreateExhibitionRequest("expo-1", "Fuar", "Europe/Istanbul",
            ["2026-12-15", "2026-12-16"], TenantId: CloudHost.TenantA))).EnsureSuccessStatusCode();
        (await admin.PostAsync("api/exhibitions/expo-1/imports", new StringContent("ticket_ref;code\nR1;00042\n"))).EnsureSuccessStatusCode();
        var reg = await admin.PostAsJsonAsync("api/edges/edge-1/certificates", new AddCertificateRequest(_edgeCert.ExportCertificatePem()));
        Assert.True(reg.IsSuccessStatusCode, await reg.Content.ReadAsStringAsync());
    }

    public async Task DisposeAsync()
    {
        if (_cloud is not null)
        {
            await _cloud.DisposeAsync();
        }

        if (_db is not null)
        {
            await _db.DisposeAsync();
        }

        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private HttpClient Client(X509Certificate2? clientCert, X509Certificate2? trustRoot = null)
    {
        var root = trustRoot ?? _ca;
        var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
            cert is not null && CloudHandler.ValidateAgainstRoot(new X509Certificate2(cert), root, errors);
        if (clientCert is not null)
        {
            handler.SslOptions.ClientCertificates = [clientCert];
            handler.SslOptions.LocalCertificateSelectionCallback = (_, _, _, _, _) => clientCert;
        }

        return new HttpClient(handler) { BaseAddress = _base };
    }

    /// <summary>Sertifika doğrulayıcısı reddi 403, kimlik hiç yoksa 401 döner; ikisi de erişim yok demektir.</summary>
    private static void AssertRefused(HttpResponseMessage resp)
    {
        using (resp)
        {
            Assert.True(resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, resp.StatusCode.ToString());
        }
    }

    [SkippableFact]
    public async Task Registered_device_certificate_authenticates_the_edge()
    {
        using var http = Client(_edgeCert);
        var who = await http.GetAsync("api/edge/whoami").OkAsync<Dictionary<string, string>>();
        Assert.Equal(("edge-1", CloudHost.TenantA, "certificate"), (who["edgeId"], who["tenantId"], who["method"]));
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("api/edge/exhibitions/expo-1/list?known=0")).StatusCode);
    }

    [SkippableFact]
    public async Task Missing_foreign_unregistered_or_revoked_certificates_are_refused()
    {
        _ = Cloud;
        using (var none = Client(null))
        {
            AssertRefused(await none.GetAsync("api/edge/whoami"));
        }

        // Aynı kimliği taşıyan ama başka kökten imzalanmış sertifika.
        using var rogueCa = DeviceCertificates.CreateAuthority("Rogue CA");
        using var rogue = DeviceCertificates.IssueEdge(rogueCa, "edge-1");
        using (var http = Client(rogue))
        {
            AssertRefused(await http.GetAsync("api/edge/whoami"));
        }

        // Doğru kökten ama bulutta kayıtlı olmayan (ör. çalınan kökle üretilmiş veya henüz eşleştirilmemiş) sertifika.
        using var unregistered = DeviceCertificates.IssueEdge(_ca, "edge-1");
        using (var http = Client(unregistered))
        {
            AssertRefused(await http.GetAsync("api/edge/whoami"));
        }

        // Kayıtlı ama başka cihaz kimliği iddia eden sertifika kayda eklenemez.
        using var other = DeviceCertificates.IssueEdge(_ca, "edge-2");
        using (var admin = Client(null))
        {
            admin.DefaultRequestHeaders.Add("X-Admin-Key", CloudHost.AdminKey);
            var mismatch = await admin.PostAsJsonAsync("api/edges/edge-1/certificates", new AddCertificateRequest(other.ExportCertificatePem()));
            Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);

            // İptal: çevrimiçi istek hemen reddedilir.
            (await admin.PostAsync($"api/edges/edge-1/revoke?thumbprint={DeviceCertificates.Thumbprint(_edgeCert)}", null)).EnsureSuccessStatusCode();
        }

        using (var revoked = Client(_edgeCert))
        {
            AssertRefused(await revoked.GetAsync("api/edge/whoami"));
        }
    }

    [SkippableFact]
    public async Task Api_keys_are_refused_when_only_certificates_are_allowed()
    {
        _ = Cloud;
        using var http = Client(null);
        http.DefaultRequestHeaders.Add("X-Edge-Id", "edge-1");
        http.DefaultRequestHeaders.Add("X-Api-Key", "key-edge-1");
        AssertRefused(await http.GetAsync("api/edge/whoami"));
    }

    [SkippableFact]
    public async Task Edge_syncs_over_mutual_tls_and_refuses_an_unpinned_server()
    {
        _ = Cloud;
        var settings = new Dictionary<string, string?>
        {
            ["Edge:Cloud:BaseUrl"] = _base.ToString(),
            ["Edge:Cloud:ApiKey"] = "",
            ["Edge:Cloud:ClientCertificatePath"] = Path.Combine(_dir, "edge-1.pfx"),
            ["Edge:Cloud:ClientCertificatePassword"] = "pfx-pass",
            ["Edge:Cloud:ServerCaPath"] = Path.Combine(_dir, "ca.crt.pem"),
        };
        await using (var edge = new EdgeHost(new EdgeConfig { Extra = settings }, TestClock.Create()))
        {
            var r = await edge.Sync.SyncOnceAsync();
            Assert.True(r.PullOk && r.PushOk, r.Error);
            Assert.Equal(ActivationStatus.Activated, r.Activation!.Status);
            using var dev = edge.Device();
            Assert.True((await new VirtualGate(dev, "G1").ScanAsync("00042")).Open);
            var pushed = await edge.Sync.SyncOnceAsync();
            Assert.True(pushed.PushOk && pushed.Accepted > 0, pushed.Error);
        }

        // Başka kök sabitlenmişse (ör. araya giren sunucu) bağlantı kurulmaz.
        using var otherRoot = DeviceCertificates.CreateAuthority("Other Root");
        var otherRootPath = Path.Combine(_dir, "other-root.pem");
        File.WriteAllText(otherRootPath, otherRoot.ExportCertificatePem());
        settings["Edge:Cloud:ServerCaPath"] = otherRootPath;
        await using var pinned = new EdgeHost(new EdgeConfig { Extra = settings }, TestClock.Create());
        var fail = await pinned.Sync.SyncOnceAsync();
        Assert.False(fail.PullOk);
        Assert.Contains("Liste çekilemedi", fail.Error, StringComparison.Ordinal);
        Assert.Equal(0L, pinned.Controller.ListVersion);
    }

    [SkippableFact]
    public void Edge_refuses_to_start_with_a_certificate_for_another_identity()
    {
        _ = Cloud;
        using var other = DeviceCertificates.IssueEdge(_ca, "edge-2");
        var path = Path.Combine(_dir, "edge-2.pfx");
        File.WriteAllBytes(path, DeviceCertificates.ExportPfx(other, null));
        var e = Assert.Throws<InvalidOperationException>(() => CloudHandler.Create(new EdgeOptions
        {
            EdgeId = "edge-1",
            Cloud = new Turnike.Edge.CloudOptions { ClientCertificatePath = path },
        }));
        Assert.Contains("edge-2", e.Message, StringComparison.Ordinal);
    }
}
