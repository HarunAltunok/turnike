using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Turnike.Core.Security;

/// <summary>
/// Dış bildirim imzası (Master 13.3 "Webhook"). Alıcı tarafın da kullanabileceği, bağımlılıksız uygulama.
/// <para>
/// Başlık: <c>Turnike-Signature: t=&lt;unix saniye&gt;,v1=&lt;hex&gt;[,v1=&lt;hex&gt;]</c>. İmza
/// HMAC-SHA256(gizli anahtar, "&lt;t&gt;.&lt;gövde&gt;") olup zamanı gövdeye bağlar. Anahtar yenilemede geçiş süresince
/// hem yeni hem eski anahtarla imza gönderilir; alıcı bildiği herhangi bir anahtarla doğrularsa kabul eder.
/// Alıcı ayrıca zaman aralığını (varsayılan 5 dk) ve <c>Turnike-Delivery</c> tekrarını denetlemelidir.
/// </para>
/// </summary>
public static class WebhookSignature
{
    public const string Header = "Turnike-Signature";
    public const string DeliveryHeader = "Turnike-Delivery";
    public const string EventHeader = "Turnike-Event";
    public const string CategoryHeader = "Turnike-Category";
    public const string KeyVersionHeader = "Turnike-Key-Version";

    public static readonly TimeSpan DefaultTolerance = TimeSpan.FromMinutes(5);

    public static string Compute(string secret, long timestamp, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.UTF8.GetBytes(timestamp.ToString(CultureInfo.InvariantCulture) + ".");
        var data = new byte[prefix.Length + body.Length];
        prefix.CopyTo(data, 0);
        body.CopyTo(data.AsSpan(prefix.Length));
        return Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), data));
    }

    /// <summary>Gönderilecek başlık değeri. İlk gizli anahtar güncel olandır; sonrakiler geçiş süresindeki eskilerdir.</summary>
    public static string HeaderValue(long timestamp, ReadOnlySpan<byte> body, params string[] secrets)
    {
        var sb = new StringBuilder("t=").Append(timestamp.ToString(CultureInfo.InvariantCulture));
        foreach (var s in secrets)
        {
            sb.Append(",v1=").Append(Compute(s, timestamp, body));
        }

        return sb.ToString();
    }

    /// <summary>Alıcı doğrulaması: biçim, zaman aralığı ve en az bir imzanın sabit sürede eşleşmesi.</summary>
    public static bool Verify(string? headerValue, ReadOnlySpan<byte> body, IEnumerable<string> secrets, DateTimeOffset now, TimeSpan? tolerance = null)
    {
        if (string.IsNullOrEmpty(headerValue))
        {
            return false;
        }

        long? timestamp = null;
        var signatures = new List<byte[]>();
        foreach (var part in headerValue.Split(',', StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                return false;
            }

            var (key, value) = (part[..eq], part[(eq + 1)..]);
            if (key == "t" && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var t))
            {
                timestamp = t;
            }
            else if (key == "v1" && value.Length == 64)
            {
                try
                {
                    signatures.Add(Convert.FromHexString(value));
                }
                catch (FormatException)
                {
                    return false;
                }
            }
        }

        if (timestamp is not { } ts || signatures.Count == 0)
        {
            return false;
        }

        var age = now - DateTimeOffset.FromUnixTimeSeconds(ts);
        if (age.Duration() > (tolerance ?? DefaultTolerance))
        {
            return false;
        }

        var ok = false;
        foreach (var secret in secrets)
        {
            var expected = Convert.FromHexString(Compute(secret, ts, body));
            foreach (var given in signatures)
            {
                ok |= CryptographicOperations.FixedTimeEquals(expected, given);
            }
        }

        return ok;
    }
}
