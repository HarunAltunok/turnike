using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Turnike.Core.Security;

/// <summary>
/// Parola özeti: PBKDF2-HMAC-SHA256, kullanıcı başına 16 bayt tuz. Biçim <c>pbkdf2-sha256$iter$tuz$özet</c>
/// (base64). Yineleme sayısı özetin içinde saklanır; varsayılan artırılsa bile eski özetler doğrulanır ve
/// <see cref="NeedsRehash"/> ile yeniden özetlenebilir. Varsayılan 600.000 (OWASP 2023 önerisi).
/// </summary>
public static class PasswordHasher
{
    public const int DefaultIterations = 600_000;
    private const string Prefix = "pbkdf2-sha256";
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    public static string Hash(string password, int iterations = DefaultIterations)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, 1000);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, HashBytes);
        return string.Join('$', Prefix, iterations.ToString(CultureInfo.InvariantCulture), Convert.ToBase64String(salt), Convert.ToBase64String(hash));
    }

    public static bool Verify(string password, string? stored)
    {
        if (string.IsNullOrEmpty(password) || !TryParse(stored, out var iterations, out var salt, out var expected))
        {
            return false;
        }

        var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public static bool NeedsRehash(string stored, int iterations = DefaultIterations) =>
        !TryParse(stored, out var it, out _, out _) || it < iterations;

    /// <summary>Kullanıcı yokken de aynı süreyi harcamak için (kullanıcı adı tahminini zorlaştırır).</summary>
    public static void BurnEquivalentTime(int iterations = DefaultIterations) =>
        _ = Rfc2898DeriveBytes.Pbkdf2("x"u8, new byte[SaltBytes], iterations, HashAlgorithmName.SHA256, HashBytes);

    private static bool TryParse(string? stored, out int iterations, out byte[] salt, out byte[] hash)
    {
        iterations = 0;
        salt = hash = [];
        var parts = stored?.Split('$');
        if (parts is not { Length: 4 } || parts[0] != Prefix
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out iterations) || iterations < 1000)
        {
            return false;
        }

        try
        {
            salt = Convert.FromBase64String(parts[2]);
            hash = Convert.FromBase64String(parts[3]);
            return salt.Length >= 8 && hash.Length >= 16;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>Oturum ve API anahtarları için rastgele gizli değer üretimi ve saklama özeti.</summary>
public static class Secrets
{
    /// <summary>256 bit rastgele değer, URL güvenli base64.</summary>
    public static string NewToken(int bytes = 32) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Saklanan biçim: SHA-256 (hex). Yüksek entropili gizli değerler için yeterli; parolalar için değil.</summary>
    public static string HashToken(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static bool FixedEquals(string? given, string? expected) =>
        expected is not null && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(given ?? ""), Encoding.UTF8.GetBytes(expected));
}

/// <summary>Panel ve API rolleri (Master 12.1). Müşterinin serbest rol tasarımı V1 kapsamında değil.</summary>
public static class Roles
{
    /// <summary>Platform operatörü: firma açar, Edge kaydeder. Firma verisine yalnız seçili firma kapsamında erişir.</summary>
    public const string PlatformAdmin = "platform_admin";

    /// <summary>Firma yöneticisi: kendi etkinlikleri, kullanıcıları, entegrasyonları ve raporları.</summary>
    public const string TenantAdmin = "tenant_admin";

    /// <summary>Saha sorumlusu: liste yükler, bilet iptal eder, saat onaylar, eşitleme ve yedek başlatır.</summary>
    public const string Operator = "operator";

    /// <summary>Hat görevlisi / izleyici: durum ve raporları görür; QR kodlarını ve toplu dışa aktarımı göremez.</summary>
    public const string Viewer = "viewer";

    public static readonly IReadOnlyList<string> TenantRoles = [TenantAdmin, Operator, Viewer];

    public static bool IsKnown(string role) => role is PlatformAdmin or TenantAdmin or Operator or Viewer;

    /// <summary>Rol sıralaması: yüksek rol alttakilerin yapabildiği her şeyi yapar.</summary>
    public static int Rank(string? role) => role switch
    {
        PlatformAdmin => 4,
        TenantAdmin => 3,
        Operator => 2,
        Viewer => 1,
        _ => 0,
    };

    public static bool AtLeast(string? role, string required) => Rank(role) >= Rank(required) && Rank(required) > 0;
}
