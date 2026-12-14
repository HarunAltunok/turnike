using System.Formats.Asn1;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Turnike.Core.Security;

/// <summary>
/// Cihaz kimliği için küçük, kendi kendine yeten sertifika otoritesi (Master 12.2). Her Edge kendi anahtar çiftini
/// ve istemci sertifikasını taşır; bulut zinciri yalnız bu kök ile doğrular, ayrıca parmak izini kayıtlı cihazla
/// eşler. Anahtarlar ECDSA P-256. Özel anahtarlar günlüğe, kurulum paketine ve veri yedeğine girmez.
/// </summary>
public static class DeviceCertificates
{
    public const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";
    public const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    public const string EdgeUriPrefix = "urn:turnike:edge:";

    public static X509Certificate2 CreateAuthority(string name, int years = 10, DateTimeOffset? now = null)
    {
        var start = (now ?? DateTimeOffset.UtcNow).AddMinutes(-5);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(new X500DistinguishedName($"CN={Escape(name)}, O=Turnike"), key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        using var cert = req.CreateSelfSigned(start, start.AddYears(years));
        return Persist(cert);
    }

    /// <summary>Edge istemci sertifikası. Kimlik hem CN hem de SAN URI (<c>urn:turnike:edge:{id}</c>) içinde taşınır.</summary>
    public static X509Certificate2 IssueEdge(X509Certificate2 authority, string edgeId, int days = 400, DateTimeOffset? now = null)
    {
        ValidateEdgeId(edgeId);
        var san = new SubjectAlternativeNameBuilder();
        san.AddUri(new Uri(EdgeUriPrefix + edgeId));
        return Issue(authority, $"CN={edgeId}, OU=Edge, O=Turnike", san, ClientAuthOid, days, now);
    }

    /// <summary>Bulut veya yerel Edge HTTPS sunucu sertifikası.</summary>
    public static X509Certificate2 IssueServer(X509Certificate2 authority, IEnumerable<string> hosts, int days = 400, DateTimeOffset? now = null)
    {
        var san = new SubjectAlternativeNameBuilder();
        string? first = null;
        foreach (var h in hosts)
        {
            first ??= h;
            if (IPAddress.TryParse(h, out var ip))
            {
                san.AddIpAddress(ip);
            }
            else
            {
                san.AddDnsName(h);
            }
        }

        if (first is null)
        {
            throw new ArgumentException("En az bir sunucu adı gerekir.", nameof(hosts));
        }

        return Issue(authority, $"CN={Escape(first)}, O=Turnike", san, ServerAuthOid, days, now);
    }

    /// <summary>Kayıtta kullanılan kimlik: DER baytlarının SHA-256 özeti (büyük harf hex).</summary>
    public static string Thumbprint(X509Certificate2 cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);

    /// <summary>Sertifikadaki Edge kimliği: önce SAN URI, yoksa CN.</summary>
    public static string? EdgeIdOf(X509Certificate2 cert)
    {
        foreach (var ext in cert.Extensions)
        {
            if (ext is X509SubjectAlternativeNameExtension san)
            {
                foreach (var uri in ReadUris(san))
                {
                    if (uri.StartsWith(EdgeUriPrefix, StringComparison.Ordinal))
                    {
                        return uri[EdgeUriPrefix.Length..];
                    }
                }
            }
        }

        var cn = cert.GetNameInfo(X509NameType.SimpleName, false);
        return string.IsNullOrEmpty(cn) ? null : cn;
    }

    public static string ExportCertificatePem(X509Certificate2 cert) => cert.ExportCertificatePem();

    public static string ExportPrivateKeyPem(X509Certificate2 cert) =>
        (cert.GetECDsaPrivateKey() ?? throw new InvalidOperationException("Sertifikada özel anahtar yok.")).ExportPkcs8PrivateKeyPem();

    public static byte[] ExportPfx(X509Certificate2 cert, string? password) => cert.Export(X509ContentType.Pkcs12, password);

    /// <summary>PFX (.pfx/.p12) veya PEM sertifika (+ ayrı ya da aynı dosyada PEM anahtar) yükler.</summary>
    public static X509Certificate2 Load(string path, string? password = null, string? keyPath = null)
    {
        if (path.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".p12", StringComparison.OrdinalIgnoreCase))
        {
            return X509CertificateLoader.LoadPkcs12FromFile(path, password, X509KeyStorageFlags.Exportable);
        }

        var certPem = File.ReadAllText(path);
        var keyPem = keyPath is null ? null : File.ReadAllText(keyPath);
        if (keyPem is null && !certPem.Contains("PRIVATE KEY", StringComparison.Ordinal))
        {
            return X509Certificate2.CreateFromPem(certPem);
        }

        using var withKey = X509Certificate2.CreateFromPem(certPem, keyPem ?? certPem);
        return Persist(withKey);
    }

    public static X509Certificate2 LoadPublic(string pemOrDer) =>
        pemOrDer.Contains("-----BEGIN", StringComparison.Ordinal)
            ? X509Certificate2.CreateFromPem(pemOrDer)
            : X509CertificateLoader.LoadCertificate(Convert.FromBase64String(pemOrDer));

    public static void ValidateEdgeId(string edgeId)
    {
        if (string.IsNullOrEmpty(edgeId) || edgeId.Length > 64
            || !edgeId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
        {
            throw new ArgumentException("Edge kimliği 1-64 karakter; harf, rakam, '-', '_' veya '.' olmalı.", nameof(edgeId));
        }
    }

    private static X509Certificate2 Issue(X509Certificate2 authority, string subject, SubjectAlternativeNameBuilder san, string eku, int days, DateTimeOffset? now)
    {
        using var caKey = authority.GetECDsaPrivateKey() ?? throw new InvalidOperationException("Kök sertifikanın özel anahtarı yok.");
        var start = (now ?? DateTimeOffset.UtcNow).AddMinutes(-5);
        var end = start.AddDays(days);
        if (end > authority.NotAfter)
        {
            end = authority.NotAfter;
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(new X500DistinguishedName(subject), key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(eku)], false));
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        using var pub = req.Create(authority.SubjectName, X509SignatureGenerator.CreateForECDsa(caKey), start, end, serial);
        using var full = pub.CopyWithPrivateKey(key);
        return Persist(full);
    }

    /// <summary>
    /// Geçici anahtarlı sertifikayı PKCS#12 üzerinden yeniden yükler; Windows'ta TLS yığını geçici anahtarı kabul etmez.
    /// </summary>
    private static X509Certificate2 Persist(X509Certificate2 cert)
    {
        var pfx = cert.Export(X509ContentType.Pkcs12, (string?)null);
        return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
    }

    private static IEnumerable<string> ReadUris(X509SubjectAlternativeNameExtension san)
    {
        var reader = new AsnReader(san.RawData, AsnEncodingRules.DER).ReadSequence();
        var uriTag = new Asn1Tag(TagClass.ContextSpecific, 6);
        while (reader.HasData)
        {
            var tag = reader.PeekTag();
            if (tag == uriTag)
            {
                yield return reader.ReadCharacterString(UniversalTagNumber.IA5String, uriTag);
            }
            else
            {
                reader.ReadEncodedValue();
            }
        }
    }

    private static string Escape(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is ',' or '+' or '"' or '\\' or '<' or '>' or ';' or '=')
            {
                sb.Append('\\');
            }

            sb.Append(c);
        }

        return sb.ToString();
    }
}
