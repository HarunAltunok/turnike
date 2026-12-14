using Turnike.Core.Security;
using Turnike.Edge;
using Turnike.Tests.Infrastructure;
using Turnike.Tool;

namespace Turnike.Tests.Recovery;

/// <summary>Kurulum aracı: sertifika üretimi, parola özeti, yedek doğrulama ve geri yükleme komutları.</summary>
public sealed class ToolTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("turnike-tool-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static async Task<(int Code, string Out, string Err)> Run(string stdin, params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = await Cli.RunAsync(args, o, e, new StringReader(stdin));
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public async Task Certificates_and_password_hash_are_produced_with_private_files_protected()
    {
        var ca = Path.Combine(_dir, "ca");
        Assert.Equal(0, (await Run("", "ca", "init", "--out", ca)).Code);
        Assert.Equal(1, (await Run("", "ca", "init", "--out", ca)).Code); // mevcut kök ezilmez
        var issued = await Run("", "ca", "issue-edge", "--ca", ca, "--edge-id", "kutu-1", "--out", Path.Combine(_dir, "edge"));
        Assert.Equal(0, issued.Code);
        using var cert = DeviceCertificates.Load(Path.Combine(_dir, "edge", "kutu-1.pfx"));
        Assert.Equal("kutu-1", DeviceCertificates.EdgeIdOf(cert));
        Assert.Contains(DeviceCertificates.Thumbprint(cert), issued.Out, StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(ca, "ca.key.pem")));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_dir, "edge", "kutu-1.key.pem")));
        }

        Assert.Equal(0, (await Run("", "ca", "issue-server", "--ca", ca, "--host", "edge.local", "--host", "10.0.0.5", "--out", Path.Combine(_dir, "srv"))).Code);
        Assert.Equal(1, (await Run("", "ca", "issue-edge", "--ca", ca, "--edge-id", "bad id!", "--out", _dir)).Code);

        var hash = await Run("a-strong-password\n", "hash-password", "--iterations", "1000");
        Assert.True(PasswordHasher.Verify("a-strong-password", hash.Out.Trim()));
        Assert.Equal(2, (await Run("", "nonsense")).Code);
    }

    [Fact]
    public async Task Backup_verify_and_restore_commands_work_on_an_encrypted_backup()
    {
        var key = Path.Combine(_dir, "k.key");
        Assert.Equal(0, (await Run("", "backup", "keygen", "--out", key)).Code);
        var db = Path.Combine(_dir, "edge.db");
        string backup;
        await using (var host = new EdgeHost(new EdgeConfig
        {
            DatabasePath = db,
            Extra = new() { ["Edge:Backup:EncryptionKeyPath"] = key, ["Edge:Backup:Directory"] = Path.Combine(_dir, "b"), ["Edge:Backup:IntervalMinutes"] = "0" },
        }, TestClock.Create()))
        {
            using var admin = host.AdminClient();
            (await admin.PostAsync("/api/admin/lists/csv?activate=true", new StringContent("code\nA\nB\n"))).EnsureSuccessStatusCode();
            backup = (await admin.PostAsync("/api/admin/backup", null).OkAsync<System.Text.Json.JsonElement>()).GetProperty("path").GetString()!;
        }

        var verify = await Run("", "backup", "verify", backup, "--key", key);
        Assert.Equal(0, verify.Code);
        Assert.Contains("Bütünlük: ok", verify.Out, StringComparison.Ordinal);
        Assert.Contains("bilet: 2", verify.Out, StringComparison.Ordinal);
        Assert.Equal(1, (await Run("", "backup", "verify", backup)).Code); // anahtar yok

        var target = Path.Combine(_dir, "standby", "edge.db");
        Assert.Equal(1, (await Run("", "backup", "restore", backup, "--db", target, "--edge-id", "edge-9", "--key", key)).Code);
        var restored = await Run("", "backup", "restore", backup, "--db", target, "--edge-id", "edge-9", "--key", key, "--confirm-old-isolated");
        Assert.Equal(0, restored.Code);
        Assert.Contains("edge-1 (dönem 1) → edge-9 (dönem 2)", restored.Out, StringComparison.Ordinal);

        // Bozulan yedek özetle yakalanır.
        var bytes = File.ReadAllBytes(backup);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(backup, bytes);
        Assert.Equal(1, (await Run("", "backup", "verify", backup, "--key", key)).Code);
    }

    [Fact]
    public async Task Qr_keygen_and_sign_produce_a_code_the_edge_verifier_accepts()
    {
        var dir = Path.Combine(_dir, "qr");
        var gen = await Run("", "qr", "keygen", "--out", dir);
        Assert.Equal(0, gen.Code);
        Assert.Equal(1, (await Run("", "qr", "keygen", "--out", dir)).Code); // mevcut anahtar ezilmez
        var pub = gen.Out.Split('\n').Single(l => l.StartsWith("publicKey: ", StringComparison.Ordinal))["publicKey: ".Length..].Trim();
        var kid = gen.Out.Split('\n').Single(l => l.StartsWith("kid: ", StringComparison.Ordinal))["kid: ".Length..].Trim();
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(dir, "qr-signing.key")));
        }

        var signed = await Run("", "qr", "sign", "--key", Path.Combine(dir, "qr-signing.key"), "--issuer", "kiosk-7", "--tenant", "tenant-a",
            "--exhibition", "expo-1", "--ticket", "K-1", "--group", "main", "--day", "2026-12-15");
        Assert.Equal(0, signed.Code);
        using var v = new SignedQr.Verifier([new SigningKeyDto(kid, "kiosk-7", pub, SigningKeyDto.Statuses.Active, null, null, ["main"], [])]);
        var r = v.Verify(signed.Out.Trim(), "tenant-a", "expo-1", DateTimeOffset.UtcNow);
        Assert.Equal(SignedQrStatus.Valid, r.Status);
        Assert.Equal(("K-1", "2026-12-15"), (r.Claims!.TicketId, r.Claims.Days.Single()));
    }
}
