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
        catch (Exception e) when (e is ArgumentException or IOException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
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
            if (two is "ca init" or "ca issue-edge" or "ca issue-server" or "cert show" or "backup verify" or "backup restore" or "takeover prepare")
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
