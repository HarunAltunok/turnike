using System.Security.Cryptography.X509Certificates;
using Turnike.Core.Security;

namespace Turnike.Tool;

/// <summary>
/// Kurulum ve bakım aracı: cihaz kök sertifikası, Edge/sunucu sertifikası, parola özeti. Sahada internet gerekmez.
/// Özel anahtar dosyaları yalnız sahibince okunabilir (0600) yazılır.
/// </summary>
public static class Cli
{
    public const string Usage = """
        turnike-tool <komut> [seçenekler]

          ca init --out <dizin> [--name "Turnike Device CA"] [--years 10]
              Cihaz kökü oluşturur: ca.crt.pem (bulutta Cloud:Mtls:CaCertificatePath), ca.key.pem (çevrimdışı saklayın).

          ca issue-edge --ca <dizin> --edge-id <kimlik> --out <dizin> [--days 400] [--pfx-password <parola>]
              Edge istemci sertifikası: <kimlik>.crt.pem, <kimlik>.key.pem ve <kimlik>.pfx. Parmak izini yazdırır.

          ca issue-server --ca <dizin> --host <ad|ip> [--host ...] --out <dizin> [--days 400]
              HTTPS sunucu sertifikası: server.crt.pem, server.key.pem (Kestrel Certificate:Path / KeyPath).

          cert show <dosya>
              Sertifikanın kimliğini, parmak izini ve geçerlilik süresini gösterir.

          backup keygen --out <dosya>
              Yedek şifreleme anahtarı (32 bayt, base64). Edge:Backup:EncryptionKeyPath. Kutudan ayrı da saklayın.

          backup verify <yedek> [--key <anahtar>]
              Yedeği çözer, SQLite bütünlüğünü ve özetini (kutu, dönem, liste, bilet, kuyruk) gösterir.

          backup restore <yedek> --db <hedef.db> --edge-id <yeni-kutu> --confirm-old-isolated [--key <anahtar>] [--epoch N] [--force]
              Soğuk yedeğe devralma: yeni kimlik ve daha yüksek dönemle geri yükler. Eski kutunun karar yolu
              kesildiği doğrulanmadan çalışmaz.

          device simulate --lane <hat> --key <anahtar> --code <kod> [--code ...] [--host 127.0.0.1] [--port 1883]
                          [--sensor] [--timeout-ms 1500] [--tls]
              Sanal ESP32: Edge'in gömülü MQTT aracısına bağlanır, kodları okutur, açma iznini kurala göre uygular
              (süresi geçmiş veya tekrar eden izni uygulamaz), teyit ve isteğe bağlı geçiş gönderir.

          edge wipe --db <edge.db> [--backups <dizin>] [--force-unsynced]
              Etkinlik sonrası kutudaki yerel kopyayı siler (KVKK, Master 12.5): veritabanı, WAL/SHM ve istenirse yedekler.
              Buluta gönderilmemiş veya çakışmalı olay varsa çalışmaz. Silinenlerin özetini kanıt olarak yazdırır.
              Hizmet durdurulmuş olmalı.

          qr keygen --out <dizin>
              Bağımsız QR üreticisi için P-256 anahtar çifti: qr-signing.key (özel, 0600, cihazda kalır) ve açık anahtar.
              Açık anahtarı ve kid'i yazdırır; bulutta POST /api/signing-keys/import ile dar kapsam ve süreyle kaydedin.

          qr sign --key <qr-signing.key> --issuer <ad> --tenant <firma> --exhibition <etkinlik> --ticket <bilet-kimliği>
                  [--code-id <kimlik>] [--day YYYY-AA-GG ...] [--group <kapı-grubu> ...] [--hours 24]
              İmzalı QR (Master 12.4) üretir ve yazdırır. Saha denemesi ve bağımsız üretici içindir; kişisel veri koymaz.

          shadow replay --legacy <eski.csv> --tickets <liste.csv|xlsx> --lane <hat>=<grup>:<entry|exit> [--lane ...]
                        --days 2026-12-15,2026-12-16 [--tz Europe/Istanbul] [--reentry Off|Warn|Block] [--map "Kapı 1=G1" ...]
                        [--out rapor.md] [--json rapor.json]
              Geriye dönük tekrar (Master 19.1, 19.2): eski sistemin denemelerini bizim çekirdekten geçirir, karar farkı raporu yazar.

          shadow compare --legacy <eski.csv> --edge-db <golge-edge.db> [--tz Europe/Istanbul] [--window-ms 3000]
                         [--map "Kapı 1=G1" ...] [--out rapor.md] [--json rapor.json]
              Canlı gölge: gölge kutusunun kayıtlarını eski sistemle işlem kimliği veya hat + kod + zamanla eşler.

          new-key
              Rastgele erişim anahtarı yazdırır (Edge:DeviceKey, KioskKey, AdminKey, entegrasyon anahtarları).

          hash-password [--iterations N]
              Standart girdiden parolayı okur, PBKDF2 özetini yazar (Edge:Users:N:PasswordHash için).
        """;

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, TextReader input)
    {
        try
        {
            var a = new Args(args);
            switch (a.Command)
            {
                case "ca init":
                    return CaInit(a, output);
                case "ca issue-edge":
                    return IssueEdge(a, output);
                case "ca issue-server":
                    return IssueServer(a, output);
                case "cert show":
                    return Show(a, output);
                case "backup keygen":
                {
                    var path = a.Required("out");
                    WriteSecret(path, Convert.ToBase64String(Turnike.Edge.Recovery.BackupCrypto.NewKey()));
                    output.WriteLine($"Anahtar yazıldı: {path} (kaybolursa şifreli yedekler açılamaz)");
                    return 0;
                }

                case "backup verify":
                    return Verify(a, output);
                case "backup restore":
                    return RestoreCmd(a, output);
                case "device simulate":
                    return await VirtualDevice.RunAsync(a.Optional("host") ?? "127.0.0.1", a.Int("port", 1883), a.Required("lane"),
                        a.Required("key"), a.All("code") is { Count: > 0 } codes ? codes : throw new ArgumentException("--code gerekli."),
                        a.Optional("sensor") == "true", a.Int("timeout-ms", 1500), a.Optional("tls") == "true", output);
                case "edge wipe":
                    return EdgeWipe(a, output);
                case "qr keygen":
                {
                    var dir = a.Required("out");
                    Directory.CreateDirectory(dir);
                    var keyPath = Path.Combine(dir, "qr-signing.key");
                    if (File.Exists(keyPath))
                    {
                        throw new IOException($"{keyPath} zaten var; mevcut anahtarı ezmem.");
                    }

                    var (pub, priv) = SignedQr.NewKeyPair();
                    WriteSecret(keyPath, priv);
                    output.WriteLine($"Özel anahtar: {keyPath} (cihazdan çıkmamalı)");
                    output.WriteLine($"kid: {SignedQr.KeyIdFor(pub)}");
                    output.WriteLine($"publicKey: {pub}");
                    return 0;
                }

                case "qr sign":
                {
                    using var key = SignedQr.ImportPrivateKey(File.ReadAllText(a.Required("key")).Trim());
                    var pub = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
                    var now = DateTimeOffset.UtcNow;
                    var claims = new SignedTicketClaims(SignedQr.ProfileVersion, a.Required("issuer"), SignedQr.DefaultAudience,
                        a.Required("tenant"), a.Required("exhibition"), a.Required("ticket"),
                        a.Optional("code-id") ?? Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(10)),
                        now.ToUnixTimeSeconds(), now.ToUnixTimeSeconds() - 60, now.AddHours(a.Int("hours", 24)).ToUnixTimeSeconds(),
                        a.All("day"), a.All("group"));
                    output.WriteLine(SignedQr.Sign(claims, SignedQr.KeyIdFor(pub), key));
                    return 0;
                }

                case "shadow replay":
                    return ShadowCommands.Replay(a.Required("legacy"), a.Required("tickets"), a.All("lane"), a.All("map"),
                        a.Optional("tz") ?? "Europe/Istanbul", a.All("days"), a.Optional("reentry") ?? "Warn", a.Optional("out"), a.Optional("json"), output);
                case "shadow compare":
                    return ShadowCommands.Compare(a.Required("legacy"), a.Required("edge-db"), a.All("map"), a.Optional("tz") ?? "Europe/Istanbul",
                        a.Int("window-ms", 3000), a.Optional("out"), a.Optional("json"), output);
                case "new-key":
                    output.WriteLine(Secrets.NewToken());
                    return 0;
                case "hash-password":
                {
                    var password = (await input.ReadLineAsync())?.TrimEnd('\r', '\n');
                    if (string.IsNullOrEmpty(password))
                    {
                        throw new ArgumentException("Parola standart girdiden okunamadı.");
                    }

                    output.WriteLine(PasswordHasher.Hash(password, a.Int("iterations", PasswordHasher.DefaultIterations)));
                    return 0;
                }

                default:
                    error.WriteLine(Usage);
                    return 2;
            }
        }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidOperationException or InvalidDataException
            or System.Security.Cryptography.CryptographicException or FormatException)
        {
            error.WriteLine("Hata: " + e.Message);
            return 1;
        }
    }

    private static int CaInit(Args a, TextWriter o)
    {
        var dir = a.Required("out");
        Directory.CreateDirectory(dir);
        var certPath = Path.Combine(dir, "ca.crt.pem");
        if (File.Exists(certPath))
        {
            throw new IOException($"{certPath} zaten var; mevcut kökü ezmem.");
        }

        using var ca = DeviceCertificates.CreateAuthority(a.Optional("name") ?? "Turnike Device CA", a.Int("years", 10));
        File.WriteAllText(certPath, DeviceCertificates.ExportCertificatePem(ca));
        WriteSecret(Path.Combine(dir, "ca.key.pem"), DeviceCertificates.ExportPrivateKeyPem(ca));
        o.WriteLine($"Kök oluşturuldu: {certPath}");
        o.WriteLine($"SHA-256: {DeviceCertificates.Thumbprint(ca)}");
        o.WriteLine("ca.key.pem dosyasını çevrimdışı ve şifreli saklayın; sahadaki kutulara kopyalamayın.");
        return 0;
    }

    private static int IssueEdge(Args a, TextWriter o)
    {
        using var ca = LoadCa(a.Required("ca"));
        var edgeId = a.Required("edge-id");
        var dir = a.Required("out");
        Directory.CreateDirectory(dir);
        using var cert = DeviceCertificates.IssueEdge(ca, edgeId, a.Int("days", 400));
        File.WriteAllText(Path.Combine(dir, edgeId + ".crt.pem"), DeviceCertificates.ExportCertificatePem(cert));
        WriteSecret(Path.Combine(dir, edgeId + ".key.pem"), DeviceCertificates.ExportPrivateKeyPem(cert));
        WriteSecret(Path.Combine(dir, edgeId + ".pfx"), DeviceCertificates.ExportPfx(cert, a.Optional("pfx-password")));
        o.WriteLine($"Edge sertifikası: {edgeId}");
        o.WriteLine($"SHA-256: {DeviceCertificates.Thumbprint(cert)}");
        o.WriteLine($"Geçerlilik: {cert.NotBefore:u} – {cert.NotAfter:u}");
        o.WriteLine($"Bulutta kaydedin: POST /api/edges {{ edgeId, tenantId, certificatePem: <{edgeId}.crt.pem> }}");
        return 0;
    }

    private static int IssueServer(Args a, TextWriter o)
    {
        using var ca = LoadCa(a.Required("ca"));
        var hosts = a.All("host");
        if (hosts.Count == 0)
        {
            throw new ArgumentException("En az bir --host gerekli.");
        }

        var dir = a.Required("out");
        Directory.CreateDirectory(dir);
        using var cert = DeviceCertificates.IssueServer(ca, hosts, a.Int("days", 400));
        File.WriteAllText(Path.Combine(dir, "server.crt.pem"), DeviceCertificates.ExportCertificatePem(cert));
        WriteSecret(Path.Combine(dir, "server.key.pem"), DeviceCertificates.ExportPrivateKeyPem(cert));
        o.WriteLine($"Sunucu sertifikası: {string.Join(", ", hosts)}");
        o.WriteLine($"SHA-256: {DeviceCertificates.Thumbprint(cert)}");
        return 0;
    }

    private static int Show(Args a, TextWriter o)
    {
        var path = a.Positional(0) ?? throw new ArgumentException("Dosya yolu gerekli.");
        using var cert = path.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase)
            ? DeviceCertificates.Load(path, a.Optional("pfx-password"))
            : X509Certificate2.CreateFromPem(File.ReadAllText(path));
        o.WriteLine($"Konu: {cert.Subject}");
        o.WriteLine($"Veren: {cert.Issuer}");
        o.WriteLine($"Edge kimliği: {DeviceCertificates.EdgeIdOf(cert)}");
        o.WriteLine($"SHA-256: {DeviceCertificates.Thumbprint(cert)}");
        o.WriteLine($"Geçerlilik: {cert.NotBefore:u} – {cert.NotAfter:u}");
        return 0;
    }

    private static int Verify(Args a, TextWriter o)
    {
        var path = a.Positional(0) ?? throw new ArgumentException("Yedek dosyası gerekli.");
        var manifestPath = Path.ChangeExtension(path, ".json");
        if (File.Exists(manifestPath))
        {
            var m = Turnike.Core.Json.Deserialize<Turnike.Edge.Recovery.BackupManifest>(File.ReadAllText(manifestPath));
            var actual = Turnike.Edge.Recovery.BackupInspector.Sha256Of(path);
            o.WriteLine(string.Equals(actual, m.Sha256, StringComparison.OrdinalIgnoreCase)
                ? $"Özet eşleşiyor ({m.CreatedAt:u})"
                : throw new InvalidDataException("Yedek dosyası özetle eşleşmiyor."));
        }

        var work = Path.Combine(Path.GetTempPath(), "turnike-verify-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            if (Turnike.Edge.Recovery.BackupCrypto.IsEncrypted(path))
            {
                Turnike.Edge.Recovery.BackupCrypto.Decrypt(path, work,
                    Turnike.Edge.Recovery.BackupCrypto.LoadKey(a.Optional("key") ?? throw new ArgumentException("Yedek şifreli; --key gerekli.")));
            }
            else
            {
                File.Copy(path, work);
            }

            var c = Turnike.Edge.Recovery.BackupInspector.Inspect(work);
            o.WriteLine($"Bütünlük: {c.QuickCheck}");
            o.WriteLine($"Kutu: {c.EdgeId}  dönem: {c.Epoch}  etkinlik: {c.ExhibitionId}");
            o.WriteLine($"Liste sürümü: {c.ListVersion}  bilet: {c.Tickets} (kiosk {c.KioskTickets})  durum: {c.States}  açık izin: {c.OpenGrants}");
            o.WriteLine($"Kuyruk: son sıra {c.OutboxMaxSeq}, gönderilmemiş {c.OutboxPending}, son olay {c.LastEventAt:u}");
            return string.Equals(c.QuickCheck, "ok", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        }
        finally
        {
            if (File.Exists(work))
            {
                File.Delete(work);
            }
        }
    }

    private static int EdgeWipe(Args a, TextWriter o)
    {
        var db = Path.GetFullPath(a.Required("db"));
        if (!File.Exists(db))
        {
            throw new FileNotFoundException("Veritabanı bulunamadı.", db);
        }

        long pending, conflict, tickets, events;
        string? edgeId;
        var cs = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = db, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(cs))
        {
            conn.Open();
            long Count(string sql)
            {
                using var c = conn.CreateCommand();
                c.CommandText = sql;
                return Convert.ToInt64(c.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            }

            pending = Count("SELECT count(*) FROM outbox WHERE status = 0");
            conflict = Count("SELECT count(*) FROM outbox WHERE status = 2");
            tickets = Count("SELECT count(*) FROM tickets");
            events = Count("SELECT count(*) FROM outbox");
            using var m = conn.CreateCommand();
            m.CommandText = "SELECT value FROM meta WHERE key = 'edge_id'";
            edgeId = m.ExecuteScalar() as string;
        }

        if ((pending > 0 || conflict > 0) && a.Optional("force-unsynced") != "true")
        {
            throw new InvalidOperationException(
                $"Buluta ulaşmamış {pending} olay ve {conflict} çakışmalı olay var. Önce eşitleyin ve çakışmaları inceleyin " +
                "(bilerek kaybetmek için --force-unsynced).");
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var removed = new List<string>();
        foreach (var f in new[] { db, db + "-wal", db + "-shm", db + "-journal" })
        {
            if (File.Exists(f))
            {
                File.Delete(f);
                removed.Add(f);
            }
        }

        if (a.Optional("backups") is { } dir && Directory.Exists(dir))
        {
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                File.Delete(f);
                removed.Add(f);
            }
        }

        o.WriteLine($"Kutu {edgeId ?? "?"} yerel verisi silindi · {DateTimeOffset.UtcNow:u}");
        o.WriteLine($"Bilet {tickets}, olay {events} (gönderilmemiş {pending}, çakışmalı {conflict})");
        foreach (var f in removed)
        {
            o.WriteLine("  silindi: " + f);
        }

        o.WriteLine("Not: SSD'de dosya silme fiziksel imha değildir; disk şifrelemesi veya cihaz imhası ayrıca değerlendirilir.");
        return 0;
    }

    private static int RestoreCmd(Args a, TextWriter o)
    {
        var r = Turnike.Edge.Recovery.Restore.Run(new Turnike.Edge.Recovery.RestoreRequest(
            a.Positional(0) ?? throw new ArgumentException("Yedek dosyası gerekli."),
            a.Required("db"),
            a.Required("edge-id"),
            a.Optional("key"),
            a.Optional("epoch") is { } e ? int.Parse(e, System.Globalization.CultureInfo.InvariantCulture) : null,
            a.Optional("confirm-old-isolated") == "true",
            a.Optional("force") == "true"), TimeProvider.System);
        o.WriteLine($"Geri yüklendi: {r.TargetDatabasePath}");
        o.WriteLine($"Devralınan: {r.FromEdgeId} (dönem {r.FromEpoch}) → {r.NewEdgeId} (dönem {r.NewEpoch})");
        o.WriteLine($"Bilet {r.Contents.Tickets} (kiosk {r.Contents.KioskTickets}), gönderilmemiş olay {r.Contents.OutboxPending}, son olay {r.Contents.LastEventAt:u}");
        if (r.ReplacedFile is not null)
        {
            o.WriteLine($"Önceki veritabanı kenara alındı: {r.ReplacedFile}");
        }

        o.WriteLine("Son yedekten sonraki kayıtlar bu kutuda yok. Bulut ve bağımsız kayıtlarla karşılaştırıp panelden boşluğu onaylayana kadar");
        o.WriteLine("kesin tekrar engeli (Block) uyarıya düşer. Edge'i yeni kimlikle (Edge:EdgeId) ve kendi sertifikasıyla başlatın.");
        return 0;
    }

    private static X509Certificate2 LoadCa(string dir) =>
        DeviceCertificates.Load(Path.Combine(dir, "ca.crt.pem"), null, Path.Combine(dir, "ca.key.pem"));

    private static void WriteSecret(string path, string content) => WriteSecret(path, System.Text.Encoding.UTF8.GetBytes(content));

    private static void WriteSecret(string path, byte[] content)
    {
        if (File.Exists(path))
        {
            throw new IOException($"{path} zaten var; ezmem.");
        }

        var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var fs = new FileStream(path, opts);
        fs.Write(content);
    }

    private sealed class Args
    {
        private readonly Dictionary<string, List<string>> _named = new(StringComparer.Ordinal);
        private readonly List<string> _positional = [];

        public Args(string[] args)
        {
            var words = new List<string>();
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i].StartsWith("--", StringComparison.Ordinal))
                {
                    var key = args[i][2..];
                    var value = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "true";
                    if (!_named.TryGetValue(key, out var l))
                    {
                        _named[key] = l = [];
                    }

                    l.Add(value);
                }
                else
                {
                    words.Add(args[i]);
                }
            }

            var two = words.Count >= 2 ? words[0] + " " + words[1] : null;
            if (two is "ca init" or "ca issue-edge" or "ca issue-server" or "cert show" or "backup verify" or "backup restore" or "backup keygen" or "device simulate" or "edge wipe" or "qr keygen" or "qr sign" or "shadow replay" or "shadow compare")
            {
                Command = two;
                _positional.AddRange(words.Skip(2));
            }
            else
            {
                Command = words.Count > 0 ? words[0] : "";
                _positional.AddRange(words.Skip(1));
            }
        }

        public string Command { get; }

        public string Required(string name) => Optional(name) ?? throw new ArgumentException($"--{name} gerekli.");

        public string? Optional(string name) => _named.TryGetValue(name, out var l) ? l[^1] : null;

        public List<string> All(string name) => _named.TryGetValue(name, out var l) ? l : [];

        public int Int(string name, int fallback) =>
            Optional(name) is { } v ? int.Parse(v, System.Globalization.CultureInfo.InvariantCulture) : fallback;

        public string? Positional(int i) => i < _positional.Count ? _positional[i] : null;
    }
}
