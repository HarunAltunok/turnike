using System.Security.Cryptography.X509Certificates;

namespace Turnike.Cloud.Security;

/// <summary>
/// TLS'i sonlandıran vekilin ilettiği istemci sertifikası. nginx <c>$ssl_client_escaped_cert</c> (URL kodlu PEM) ve
/// düz base64 DER desteklenir. Vekil bu başlığı dış isteklerden silmelidir; aksi halde kimlik taklit edilebilir.
/// </summary>
public static class ForwardedCertificate
{
    public static X509Certificate2? Parse(string headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return null;
        }

        var value = headerValue.Contains('%') ? Uri.UnescapeDataString(headerValue) : headerValue;
        return value.Contains("-----BEGIN", StringComparison.Ordinal)
            ? X509Certificate2.CreateFromPem(value)
            : X509CertificateLoader.LoadCertificate(Convert.FromBase64String(value));
    }
}
