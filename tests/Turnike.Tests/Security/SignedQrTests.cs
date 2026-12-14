using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Turnike.Cloud;
using Turnike.Core;
using Turnike.Core.Security;
using Turnike.Tests.Infrastructure;

namespace Turnike.Tests.Security;

/// <summary>İmzalı QR profili (Master 12.4): biçim, sabit algoritma, anahtar, veren kapsamı, zaman.</summary>
public class SignedQrVerifierTests
{
    internal static readonly DateTimeOffset Now = new(2026, 12, 15, 7, 0, 0, TimeSpan.Zero);

    internal sealed class Issuer : IDisposable
    {
        public Issuer(string issuer = "kayit-masasi-1", string status = SigningKeyDto.Statuses.Active, string[]? groups = null, string[]? days = null,
            DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null)
        {
            Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var pub = Convert.ToBase64String(Key.ExportSubjectPublicKeyInfo());
            Dto = new SigningKeyDto(SignedQr.KeyIdFor(pub), issuer, pub, status, notBefore, notAfter, groups ?? [], days ?? []);
        }

        public ECDsa Key { get; }

        public SigningKeyDto Dto { get; }

        public SignedTicketClaims Claims(string ticketId = "T-1", string codeId = "c1", string[]? days = null, string[]? groups = null,
            DateTimeOffset? iat = null, DateTimeOffset? exp = null, string tenant = CloudHost.TenantA, string exhibition = "expo-1",
            string? audience = null, int version = SignedQr.ProfileVersion) => new(
            version, Dto.Issuer, audience ?? SignedQr.DefaultAudience, tenant, exhibition, ticketId, codeId,
            (iat ?? Now.AddHours(-1)).ToUnixTimeSeconds(), (iat ?? Now.AddHours(-1)).ToUnixTimeSeconds(),
            (exp ?? Now.AddDays(3)).ToUnixTimeSeconds(), days ?? [], groups ?? []);

        public string Sign(SignedTicketClaims c) => SignedQr.Sign(c, Dto.Kid, Key);

        public string Sign(string ticketId = "T-1", string codeId = "c1", string[]? days = null, string[]? groups = null) =>
            Sign(Claims(ticketId, codeId, days, groups));

        public void Dispose() => Key.Dispose();
    }

    private static SignedQrResult Verify(string code, params SigningKeyDto[] keys)
    {
        using var v = new SignedQr.Verifier(keys);
        return v.Verify(code, CloudHost.TenantA, "expo-1", Now);
    }

    [Fact]
    public void Valid_code_round_trips_and_stays_small_enough_for_a_qr()
    {
        using var issuer = new Issuer();
        var code = issuer.Sign(days: ["2026-12-15"], groups: ["main"]);
        var r = Verify(code, issuer.Dto);
        Assert.Equal(SignedQrStatus.Valid, r.Status);
        Assert.Equal(("T-1", "c1"), (r.Claims!.TicketId, r.Claims.CodeId));
        Assert.True(code.Length < 450, $"{code.Length} karakter");
        Assert.DoesNotContain("=", code, StringComparison.Ordinal);
    }

    [Fact]
    public void Codes_of_other_formats_fall_through_to_list_lookup()
    {
        using var issuer = new Issuer();
        // Başka sistemin JWT'si (typ farklı) ve sıradan kodlar bu profile ait sayılmaz.
        var foreignHeader = Base64Url.EncodeToString("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"u8);
        foreach (var code in new[] { "00042", "a.b.c", $"{foreignHeader}.e30.sig", "...", "eyJ.eyJ.eyJ" })
        {
            Assert.Equal(SignedQrStatus.NotSigned, Verify(code, issuer.Dto).Status);
        }
    }

    [Fact]
    public void Tampering_and_header_tricks_are_rejected_without_fallback()
    {
        using var issuer = new Issuer();
        using var other = new Issuer();
        var code = issuer.Sign();
        var parts = code.Split('.');

        // Yükte tek karakter değişimi (ör. başka bilet).
        var claims = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Base64Url.DecodeFromChars(parts[1]))!;
        var forged = JsonSerializer.SerializeToUtf8Bytes(claims.ToDictionary(k => k.Key, k => k.Key == "tkt" ? (object)"T-2" : k.Value));
        Assert.Equal("signature", Verify($"{parts[0]}.{Base64Url.EncodeToString(forged)}.{parts[2]}", issuer.Dto).Error);

        // alg=none, imzasız.
        string H(string json) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));
        Assert.Equal("alg", Verify($"{H($"{{\"alg\":\"none\",\"kid\":\"{issuer.Dto.Kid}\",\"typ\":\"{SignedQr.Type}\"}}")}.{parts[1]}.", issuer.Dto).Error);

        // Mesajın gösterdiği dış anahtar adresi veya gömülü anahtar kullanılmaz.
        Assert.Equal("header_fields",
            Verify($"{H($"{{\"alg\":\"ES256\",\"jku\":\"https://x\",\"kid\":\"{issuer.Dto.Kid}\",\"typ\":\"{SignedQr.Type}\"}}")}.{parts[1]}.{parts[2]}", issuer.Dto).Error);

        // Tanınmayan anahtar, başka anahtarın imzası.
        Assert.Equal("unknown_key", Verify(code, other.Dto).Error);
        var swapped = SignedQr.Sign(issuer.Claims(), issuer.Dto.Kid, other.Key);
        Assert.Equal("signature", Verify(swapped, issuer.Dto).Error);

        // Kesilmiş kod.
        Assert.Equal(SignedQrStatus.Invalid, Verify(code[..^4], issuer.Dto).Status);
    }

    [Fact]
    public void Audience_tenant_exhibition_and_version_must_match()
    {
        using var issuer = new Issuer();
        Assert.Equal("audience", Verify(issuer.Sign(issuer.Claims(audience: "baska-uygulama")), issuer.Dto).Error);
        Assert.Equal("tenant", Verify(issuer.Sign(issuer.Claims(tenant: CloudHost.TenantB)), issuer.Dto).Error);
        Assert.Equal("exhibition", Verify(issuer.Sign(issuer.Claims(exhibition: "expo-2")), issuer.Dto).Error);
        Assert.Equal("version", Verify(issuer.Sign(issuer.Claims(version: 2)), issuer.Dto).Error);
        using var wrongIssuer = new Issuer();
        var dto = wrongIssuer.Dto with { Issuer = "baska-veren" };
        Assert.Equal("issuer", Verify(wrongIssuer.Sign(), dto).Error);
    }

    [Fact]
    public void Retired_key_still_verifies_but_revoked_never_does()
    {
        using var issuer = new Issuer();
        var code = issuer.Sign();
        Assert.Equal(SignedQrStatus.Valid, Verify(code, issuer.Dto with { Status = SigningKeyDto.Statuses.Retired }).Status);
        Assert.Equal("key_revoked", Verify(code, issuer.Dto with { Status = SigningKeyDto.Statuses.Revoked }).Error);

        // Aynı kid iki kaynaktan gelirse (yapılandırma + liste) iptal kazanır, sıra fark etmez.
        Assert.Equal("key_revoked", Verify(code, issuer.Dto, issuer.Dto with { Status = SigningKeyDto.Statuses.Revoked }).Error);
        Assert.Equal("key_revoked", Verify(code, issuer.Dto with { Status = SigningKeyDto.Statuses.Revoked }, issuer.Dto).Error);
    }

    [Fact]
    public void Issuer_cannot_grant_more_than_its_scope()
    {
        using var issuer = new Issuer(groups: ["kiosk-salonu"], days: ["2026-12-15"]);
        Assert.Equal(SignedQrStatus.Valid, Verify(issuer.Sign(days: ["2026-12-15"], groups: ["kiosk-salonu"]), issuer.Dto).Status);
        Assert.Equal("scope_groups", Verify(issuer.Sign(days: ["2026-12-15"], groups: ["main"]), issuer.Dto).Error);
        // Boş küme "her yer" demektir: kısıtlı veren bunu üretemez.
        Assert.Equal("scope_groups", Verify(issuer.Sign(days: ["2026-12-15"], groups: []), issuer.Dto).Error);
        Assert.Equal("scope_days", Verify(issuer.Sign(days: ["2026-12-16"], groups: ["kiosk-salonu"]), issuer.Dto).Error);
    }

    [Fact]
    public void Time_window_and_key_issue_window_are_enforced()
    {
        using var issuer = new Issuer(notBefore: Now.AddDays(-10), notAfter: Now.AddDays(-2));
        Assert.Equal("key_not_valid_at_issue", Verify(issuer.Sign(), issuer.Dto).Error);
        Assert.Equal(SignedQrStatus.Valid, Verify(issuer.Sign(issuer.Claims(iat: Now.AddDays(-3))), issuer.Dto).Status);

        // Anahtar ile kod aynı saniyede üretilebilir: anahtarın başlangıcı saniye altı hassasiyet taşısa da kod geçerli.
        using var sameSecond = new Issuer(notBefore: Now.AddMilliseconds(700));
        Assert.Equal(SignedQrStatus.Valid, Verify(sameSecond.Sign(sameSecond.Claims(iat: Now)), sameSecond.Dto).Status);

        using var open = new Issuer();
        Assert.Equal(SignedQrStatus.OutsideValidity, Verify(open.Sign(open.Claims(iat: Now.AddDays(-5), exp: Now.AddMinutes(-3))), open.Dto).Status);
        // Saat sapması payı (2 dk) içinde süresi az önce dolan kod kabul edilir.
        Assert.Equal(SignedQrStatus.Valid, Verify(open.Sign(open.Claims(iat: Now.AddDays(-5), exp: Now.AddMinutes(-1))), open.Dto).Status);
        Assert.Equal("issued_in_future", Verify(open.Sign(open.Claims(iat: Now.AddHours(1))), open.Dto).Error);
    }

    [Fact]
    public void Keys_change_the_list_digest_only_when_present()
    {
        using var issuer = new Issuer();
        var policy = new PolicyDto("Europe/Istanbul", ["2026-12-15"], "Warn", 5000);
        TicketDto[] tickets = [new("T1", "A", "Active", [], [], "List")];
        var plain = ListDigest.Compute("expo-1", 3, policy, tickets);
        Assert.Equal(plain, ListDigest.Compute("expo-1", 3, policy, tickets, [], []));
        Assert.NotEqual(plain, ListDigest.Compute("expo-1", 3, policy, tickets, [issuer.Dto], []));
        Assert.NotEqual(ListDigest.Compute("expo-1", 3, policy, tickets, [issuer.Dto], []),
            ListDigest.Compute("expo-1", 3, policy, tickets, [issuer.Dto with { Status = SigningKeyDto.Statuses.Revoked }], []));
        Assert.NotEqual(plain, ListDigest.Compute("expo-1", 3, policy, tickets, null, ["c1"]));
    }
}

/// <summary>Kutu: imzalı kod listede olmasa da çevrimdışı doğrulanır; liste ve yerel kurallar yine uygulanır.</summary>
public class SignedQrEdgeTests
{
    private static EdgeConfig Config(SigningKeyDto key, string? db = null) => new()
    {
        DatabasePath = db ?? Path.Combine(Path.GetTempPath(), "turnike-tests", Guid.NewGuid().ToString("N"), "edge.db"),
        Lanes =
        [
            new("G1", "main", Direction.Entry, SensorProfile.None),
            new("V1", "vip", Direction.Entry, SensorProfile.None),
            new("C1", "main", Direction.Exit, SensorProfile.None),
        ],
        StandaloneReentryMode = "Block",
        Extra = new()
        {
            ["Edge:SignedQr:Keys:0:Kid"] = key.Kid,
            ["Edge:SignedQr:Keys:0:Issuer"] = key.Issuer,
            ["Edge:SignedQr:Keys:0:PublicKey"] = key.PublicKey,
            ["Edge:SignedQr:Keys:0:GateGroups:0"] = "main",
        },
    };

    private static async Task<EdgeHost> StartAsync(EdgeConfig config, Microsoft.Extensions.Time.Testing.FakeTimeProvider time,
        string csv = "code;ticket_ref\nLISTE-1;T-LIST\n")
    {
        var host = new EdgeHost(config, time);
        using var admin = host.AdminClient();
        (await admin.PostAsync("/api/admin/lists/csv?activate=true", new StringContent(csv))).EnsureSuccessStatusCode();
        return host;
    }

    [Fact]
    public async Task Signed_code_not_in_list_is_admitted_persisted_and_its_placeholder_cannot_be_scanned()
    {
        using var issuer = new SignedQrVerifierTests.Issuer(groups: ["main"]);
        var config = Config(issuer.Dto);
        var time = TestClock.Create();
        var code = issuer.Sign(issuer.Claims("T-NEW", "c-1", groups: ["main"]));
        await using (var edge = await StartAsync(config, time))
        {
            using var dev = edge.Device();
            var g1 = new VirtualGate(dev, "G1");
            Assert.True((await g1.ScanAsync(code)).Open);
            // Tekrar giriş engelli modda ikinci giriş reddedilir: imzalı bilet de aynı durum kurallarına tabi.
            Assert.Equal(Reason.AlreadyInside, (await g1.ScanAsync(code)).Reason);
            // Yanlış kapı grubu: imzadaki haklar uygulanır.
            Assert.Equal(Reason.WrongGateGroup, (await new VirtualGate(dev, "V1").ScanAsync(code)).Reason);
            // Saklanan yer tutucu kodla giriş yok.
            Assert.Equal(Reason.UnknownCredential, (await g1.ScanAsync("signed:c-1")).Reason);
        }

        // Yeniden başlamada durum korunur, yer tutucu yine aranamaz.
        await using (var again = new EdgeHost(config, time))
        {
            using var dev = again.Device();
            Assert.Equal(Reason.AlreadyInside, (await new VirtualGate(dev, "G1").ScanAsync(code)).Reason);
            Assert.Equal(Reason.UnknownCredential, (await new VirtualGate(dev, "G1").ScanAsync("signed:c-1")).Reason);
            Assert.True((await new VirtualGate(dev, "C1").ScanAsync(code)).Open);
            Assert.True((await new VirtualGate(dev, "G1").ScanAsync(code)).Open);
        }
    }

    [Fact]
    public async Task Invalid_signature_is_denied_at_entry_but_exit_stays_open()
    {
        using var issuer = new SignedQrVerifierTests.Issuer(groups: ["main"]);
        using var stranger = new SignedQrVerifierTests.Issuer(groups: ["main"]);
        await using var edge = await StartAsync(Config(issuer.Dto), TestClock.Create());
        using var dev = edge.Device();
        var forged = SignedQr.Sign(issuer.Claims("T-X", groups: ["main"]), issuer.Dto.Kid, stranger.Key);
        var entry = await new VirtualGate(dev, "G1").ScanAsync(forged);
        Assert.Equal((false, Reason.SignatureInvalid), (entry.Open, entry.Reason));
        var exit = await new VirtualGate(dev, "C1").ScanAsync(forged);
        Assert.True(exit.Open);
        Assert.Contains(Reason.SignatureInvalid, exit.Warnings);

        // Süresi dolmuş imzalı kod: geçerlilik dışı, liste aramasına düşmez.
        var expired = issuer.Sign(issuer.Claims("T-OLD", groups: ["main"], iat: SignedQrVerifierTests.Now.AddDays(-3),
            exp: SignedQrVerifierTests.Now.AddHours(-1)));
        Assert.Equal(Reason.OutsideValidity, (await new VirtualGate(dev, "G1").ScanAsync(expired)).Reason);
    }

    [Fact]
    public async Task Listed_ticket_keeps_list_status_and_rights_are_intersected()
    {
        using var issuer = new SignedQrVerifierTests.Issuer(groups: ["main"]);
        var time = TestClock.Create();
        // Listede ext:R-1 yalnız 16 Aralık geçerli; imza yalnız 15 Aralık diyor: kesişim boş, hiçbir gün geçmez.
        await using var edge = await StartAsync(Config(issuer.Dto), time,
            "code;ticket_ref;valid_days;gate_groups;status\nK1;R-1;2026-12-16;main;\nK2;R-2;;main;\nK3;R-3;;main;iptal\n");
        using var dev = edge.Device();
        var g1 = new VirtualGate(dev, "G1");
        Assert.Equal(Reason.OutsideValidity,
            (await g1.ScanAsync(issuer.Sign(issuer.Claims("ext:R-1", "c-a", days: ["2026-12-15"], groups: ["main"])))).Reason);
        // Listedeki (farklı kodlu) bilet imzayla tanınır; aynı bilet listedeki koduyla artık içeride görünür.
        Assert.True((await g1.ScanAsync(issuer.Sign(issuer.Claims("ext:R-2", "c-b", groups: ["main"])))).Open);
        Assert.Equal(Reason.AlreadyInside, (await g1.ScanAsync("K2")).Reason);
        // Listede iptal edilmiş bilet imzalı kodla da girmez.
        Assert.Equal(Reason.Revoked, (await g1.ScanAsync(issuer.Sign(issuer.Claims("ext:R-3", "c-c", groups: ["main"])))).Reason);
    }
}

/// <summary>Bulut üretir, kutu listeyle anahtarı alır; liste dağıtımından sonra eklenen bilet bağlantısız kutuda doğrulanır.</summary>
public class SignedQrCloudTests : IAsyncLifetime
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
    public async Task Cloud_issues_codes_edges_verify_offline_reissue_and_key_revocation_reach_the_gate()
    {
        Skip.If(_db is null, "PostgreSQL yok (TURNIKE_TEST_PG).");
        await using var cloud = new CloudHost(_db!);
        await cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1", reentryMode: "Off");
        await cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;AAA\n");
        using var admin = await cloud.AsUserAsync("yonetici", Roles.TenantAdmin, CloudHost.TenantA);
        using var op = await cloud.AsUserAsync("operator", Roles.Operator, CloudHost.TenantA);

        // Anahtar yokken kod üretilmez; operatör anahtar oluşturamaz.
        var t1 = (await cloud.TicketsAsync("expo-1")).Single();
        Assert.Equal(HttpStatusCode.Conflict, (await op.PostAsJsonAsync($"/api/exhibitions/expo-1/tickets/{t1.TicketId}/signed-code",
            new SignedCodeRequest(true, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync("/api/signing-keys", new SigningKeyCreateRequest(null, null, null, null))).StatusCode);

        var created = await admin.PostAsJsonAsync("/api/signing-keys", new SigningKeyCreateRequest(null, null, null, "ilk anahtar"));
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var keys = await admin.GetFromJsonAsync<List<SigningKeyView>>("/api/signing-keys", Json.Options);
        var k1 = Assert.Single(keys!);
        Assert.True(k1.Signing);

        // Kutu listeyi (anahtarla) alır, sonra buluttan kopar.
        var network = new NetworkSwitch();
        await using var edge = new EdgeHost(new EdgeConfig(), TestClock.Create(), cloud, network);
        Assert.Null((await edge.Sync.SyncOnceAsync()).Error);
        network.State = NetworkSwitch.Mode.Down;

        // Kopukken buluta yeni bilet eklenir ve imzalı kodu verilir: kutu listede görmese de doğrular.
        await cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;AAA\nR2;BBB\n");
        var t2 = (await cloud.TicketsAsync("expo-1")).Single(t => t.ExternalRef == "R2");
        var issued = await op.PostAsJsonAsync($"/api/exhibitions/expo-1/tickets/{t2.TicketId}/signed-code", new SignedCodeRequest(true, null));
        Assert.True(issued.IsSuccessStatusCode, await issued.Content.ReadAsStringAsync());
        var first = (await issued.Content.ReadFromJsonAsync<SignedCodeResult>(Json.Options))!;
        Assert.Empty(first.RevokedPrevious);
        using var dev = edge.Device();
        var g1 = new VirtualGate(dev, "G1");
        Assert.True((await g1.ScanAsync(first.Code)).Open);

        // Yeniden basım: revokePrevious açıkça seçilmeli; seçilince eski kod bağlantı gelince kapıda geçmez.
        Assert.Equal(HttpStatusCode.BadRequest, (await op.PostAsJsonAsync($"/api/exhibitions/expo-1/tickets/{t2.TicketId}/signed-code",
            new SignedCodeRequest(null, null))).StatusCode);
        var second = (await (await op.PostAsJsonAsync($"/api/exhibitions/expo-1/tickets/{t2.TicketId}/signed-code",
            new SignedCodeRequest(true, null))).Content.ReadFromJsonAsync<SignedCodeResult>(Json.Options))!;
        Assert.Equal([first.CodeId], second.RevokedPrevious);
        network.State = NetworkSwitch.Mode.Up;
        Assert.Null((await edge.Sync.SyncOnceAsync()).Error);
        Assert.Equal(Reason.Revoked, (await g1.ScanAsync(first.Code)).Reason);
        Assert.True((await g1.ScanAsync(second.Code)).Open);

        // Anahtar değişimi: yeni anahtar önce dağıtılır, üretime ayrıca alınır; eski anahtarın kodları geçmeye devam eder.
        var k2 = (await (await admin.PostAsJsonAsync("/api/signing-keys", new SigningKeyCreateRequest(null, null, null, null)))
            .Content.ReadFromJsonAsync<JsonElement>(Json.Options)).GetProperty("key").GetProperty("kid").GetString()!;
        Assert.False((await admin.GetFromJsonAsync<List<SigningKeyView>>("/api/signing-keys", Json.Options))!.Single(k => k.Kid == k2).Signing);
        (await admin.PostAsync($"/api/signing-keys/{k2}/use", null)).EnsureSuccessStatusCode();
        var third = (await (await op.PostAsJsonAsync($"/api/exhibitions/expo-1/tickets/{t1.TicketId}/signed-code",
            new SignedCodeRequest(false, null))).Content.ReadFromJsonAsync<SignedCodeResult>(Json.Options))!;
        Assert.Equal(k2, third.Kid);
        Assert.Null((await edge.Sync.SyncOnceAsync()).Error);
        Assert.True((await g1.ScanAsync(second.Code)).Open); // emekli anahtar
        Assert.True((await g1.ScanAsync(third.Code)).Open);

        // Sızıntı: eski anahtar iptal edilir; onunla imzalı her kod reddedilir, genel aramaya düşmez.
        (await admin.PostAsync($"/api/signing-keys/{k1.Kid}/revoke", null)).EnsureSuccessStatusCode();
        Assert.Null((await edge.Sync.SyncOnceAsync()).Error);
        Assert.Equal(Reason.SignatureInvalid, (await g1.ScanAsync(second.Code)).Reason);
        Assert.True((await g1.ScanAsync(third.Code)).Open);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/signing-keys/{k1.Kid}/use", null)).StatusCode);

        // Liste yanıtı özel anahtar taşımaz; denetim kaydı işlemleri gösterir.
        using var edgeClient = cloud.AsEdge("edge-1");
        var list = await edgeClient.GetStringAsync("/api/edge/exhibitions/expo-1/list");
        Assert.DoesNotContain("private", list, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("signingKeys", list, StringComparison.Ordinal);
        var audit = await admin.GetStringAsync("/api/audit");
        foreach (var action in new[] { "signing_key_created", "signed_code_issued", "signing_key_use", "signing_key_revoke" })
        {
            Assert.Contains(action, audit, StringComparison.Ordinal);
        }
    }

    [SkippableFact]
    public async Task Independent_issuer_needs_narrow_scope_and_expiry_and_cannot_exceed_it()
    {
        Skip.If(_db is null, "PostgreSQL yok (TURNIKE_TEST_PG).");
        await using var cloud = new CloudHost(_db!);
        await cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        await cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;AAA\n");
        using var admin = await cloud.AsUserAsync("yonetici", Roles.TenantAdmin, CloudHost.TenantA);
        using var device = new SignedQrVerifierTests.Issuer("kiosk-cihazi-7", groups: ["main"]);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/signing-keys/import",
            new SigningKeyImportRequest("kiosk-cihazi-7", device.Dto.PublicKey, null, null, null, DateTimeOffset.UtcNow.AddDays(30), null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/signing-keys/import",
            new SigningKeyImportRequest("kiosk-cihazi-7", device.Dto.PublicKey, ["main"], null, null, null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/signing-keys/import",
            new SigningKeyImportRequest("turnike-cloud:tenant-a", device.Dto.PublicKey, ["main"], null, null, DateTimeOffset.UtcNow.AddDays(30), null))).StatusCode);
        var ok = await admin.PostAsJsonAsync("/api/signing-keys/import",
            new SigningKeyImportRequest("kiosk-cihazi-7", device.Dto.PublicKey, ["main"], null, null, new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), null));
        Assert.True(ok.IsSuccessStatusCode, await ok.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/signing-keys/import",
            new SigningKeyImportRequest("kiosk-cihazi-7", device.Dto.PublicKey, ["main"], null, null, new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), null))).StatusCode);

        // Yalnız açık anahtarı olan anahtar üretime alınamaz.
        var kid = SignedQr.KeyIdFor(device.Dto.PublicKey);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/signing-keys/{kid}/use", null)).StatusCode);

        await using var edge = new EdgeHost(new EdgeConfig
        {
            Lanes = [new("G1", "main", Direction.Entry, SensorProfile.None), new("V1", "vip", Direction.Entry, SensorProfile.None)],
        }, TestClock.Create(), cloud);
        Assert.Null((await edge.Sync.SyncOnceAsync()).Error);
        using var dev = edge.Device();
        var kioskCode = device.Sign(device.Claims("kiosk-77", "k-1", groups: ["main"]) with { Issuer = "kiosk-cihazi-7" });
        Assert.True((await new VirtualGate(dev, "G1").ScanAsync(kioskCode)).Open);
        var beyond = device.Sign(device.Claims("kiosk-78", "k-2", groups: ["vip"]) with { Issuer = "kiosk-cihazi-7" });
        Assert.Equal(Reason.SignatureInvalid, (await new VirtualGate(dev, "V1").ScanAsync(beyond)).Reason);
    }
}
