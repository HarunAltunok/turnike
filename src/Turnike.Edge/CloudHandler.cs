using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Turnike.Core.Security;

namespace Turnike.Edge;

/// <summary>
/// Buluta giden HTTPS bağlantısı: cihaz istemci sertifikası (karşılıklı TLS) ve isteğe bağlı özel kök sabitlemesi
/// (Master 12.2). Sertifika yoksa geliştirme anahtarıyla çalışılır.
/// </summary>
public static class CloudHandler
{
    public static HttpMessageHandler Create(EdgeOptions o)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromMilliseconds(Math.Min(o.Cloud.RequestTimeoutMs, 10_000)),
        };

        if (!string.IsNullOrEmpty(o.Cloud.ClientCertificatePath))
        {
            var cert = DeviceCertificates.Load(o.Cloud.ClientCertificatePath, o.Cloud.ClientCertificatePassword, o.Cloud.ClientKeyPath);
            if (!cert.HasPrivateKey)
            {
                throw new InvalidOperationException("İstemci sertifikasının özel anahtarı yok.");
            }

            var certId = DeviceCertificates.EdgeIdOf(cert);
            if (certId != o.EdgeId)
            {
                throw new InvalidOperationException($"İstemci sertifikasındaki Edge kimliği ({certId}) yapılandırmayla ({o.EdgeId}) eşleşmiyor.");
            }

            handler.SslOptions.ClientCertificates = [cert];
            handler.SslOptions.LocalCertificateSelectionCallback = (_, _, _, _, _) => cert;
        }

        if (!string.IsNullOrEmpty(o.Cloud.ServerCaPath))
        {
            var root = X509Certificate2.CreateFromPem(File.ReadAllText(o.Cloud.ServerCaPath));
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                certificate is not null && ValidateAgainstRoot(new X509Certificate2(certificate), root, errors);
        }

        return handler;
    }

    /// <summary>Canlı kanal WebSocket'i: eşitlemeyle aynı istemci sertifikası ve sunucu kökü sabitlemesi.</summary>
    public static void ConfigureWebSocket(System.Net.WebSockets.ClientWebSocketOptions ws, EdgeOptions o)
    {
        if (!string.IsNullOrEmpty(o.Cloud.ClientCertificatePath))
        {
            ws.ClientCertificates = [DeviceCertificates.Load(o.Cloud.ClientCertificatePath, o.Cloud.ClientCertificatePassword, o.Cloud.ClientKeyPath)];
        }

        if (!string.IsNullOrEmpty(o.Cloud.ServerCaPath))
        {
            var root = X509Certificate2.CreateFromPem(File.ReadAllText(o.Cloud.ServerCaPath));
            ws.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                certificate is not null && ValidateAgainstRoot(new X509Certificate2(certificate), root, errors);
        }
    }

    /// <summary>Sunucu sertifikası yalnız verilen kökten zincirlenirse ve ad eşleşirse kabul edilir.</summary>
    public static bool ValidateAgainstRoot(X509Certificate2 server, X509Certificate2 root, SslPolicyErrors errors)
    {
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
        {
            return false;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid(DeviceCertificates.ServerAuthOid));
        return chain.Build(server);
    }
}
