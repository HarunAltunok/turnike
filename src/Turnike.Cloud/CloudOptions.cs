namespace Turnike.Cloud;

public sealed class CloudOptions
{
    public const string Section = "Cloud";

    /// <summary>
    /// Acil durum platform anahtarı (X-Admin-Key). Boşsa bu yol tamamen kapalıdır. Üretimde boş bırakılır;
    /// platform yöneticisi parola ile giriş yapar.
    /// </summary>
    public string? AdminKey { get; set; }

    /// <summary>Başlangıçta kaydedilecek Edge'ler (geliştirme ve test). Üretimde cihazlar API ile kaydedilir.</summary>
    public List<EdgeSeed> Edges { get; set; } = [];

    /// <summary>
    /// Edge'in X-Edge-Id + X-Api-Key ile kimlik doğrulamasına izin verir. Yalnız geliştirme içindir; sahada
    /// karşılıklı TLS kullanılır (Master 12.2).
    /// </summary>
    public bool AllowEdgeApiKeys { get; set; }

    public MtlsOptions Mtls { get; set; } = new();

    public SessionOptions Sessions { get; set; } = new();

    public BootstrapOptions Bootstrap { get; set; } = new();

    /// <summary>Panelin barındırıldığı kökenler. Boşsa CORS kapalıdır (panel aynı kökenden sunulur).</summary>
    public List<string> CorsOrigins { get; set; } = [];
}

public sealed class EdgeSeed
{
    public string EdgeId { get; set; } = "";

    public string TenantId { get; set; } = "";

    public string? Name { get; set; }

    /// <summary>Yalnız <see cref="CloudOptions.AllowEdgeApiKeys"/> açıkken kullanılır; veritabanında özet olarak saklanır.</summary>
    public string? ApiKey { get; set; }

    /// <summary>İsteğe bağlı: bu cihazın istemci sertifikası (PEM dosya yolu).</summary>
    public string? CertificatePath { get; set; }
}

public sealed class MtlsOptions
{
    /// <summary>Cihaz sertifikalarını imzalayan kök (PEM). Boşsa sertifika ile kimlik doğrulama kapalıdır.</summary>
    public string? CaCertificatePath { get; set; }

    /// <summary>
    /// TLS sonlandıran ters vekil arkasında istemci sertifikasının taşındığı başlık (ör. X-Client-Cert).
    /// Yalnız vekil bu başlığı dışarıdan gelen isteklerde siliyorsa açılır.
    /// </summary>
    public string? ForwardedHeader { get; set; }
}

public sealed class SessionOptions
{
    /// <summary>Oturumun mutlak ömrü.</summary>
    public int LifetimeHours { get; set; } = 12;

    /// <summary>Bu kadar süre kullanılmayan oturum düşer.</summary>
    public int IdleMinutes { get; set; } = 120;

    public int MaxFailedLogins { get; set; } = 5;

    public int LockoutMinutes { get; set; } = 5;

    public int PasswordIterations { get; set; } = Core.Security.PasswordHasher.DefaultIterations;

    /// <summary>Aynı IP'den dakikada en çok giriş denemesi.</summary>
    public int LoginPerMinutePerIp { get; set; } = 10;

    public int MinPasswordLength { get; set; } = 10;
}

public sealed class BootstrapOptions
{
    /// <summary>Hiç platform yöneticisi yoksa bu kullanıcı oluşturulur. Parola ilk girişten sonra değiştirilmelidir.</summary>
    public string? AdminUsername { get; set; }

    public string? AdminPassword { get; set; }
}
