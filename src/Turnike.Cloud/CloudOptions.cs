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

    public IntegrationOptions Integration { get; set; } = new();

    public WebhookOptions Webhooks { get; set; } = new();

    /// <summary>İsteğe bağlı MQTT: Edge'lere "değişiklik var" haberi, Edge/cihaz telemetrisi. HTTPS asıl kaynak kalır.</summary>
    public Turnike.Core.Messaging.MqttOptions Mqtt { get; set; } = new();

    /// <summary>Kutu sağlık sinyali ve alarm eşikleri (Master 14.2).</summary>
    public MonitoringOptions Monitoring { get; set; } = new();

    /// <summary>KVKK saklama: süresi gelen etkinlik verisinin silinmesi (Master 12.5).</summary>
    public RetentionOptions Retention { get; set; } = new();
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

/// <summary>Kayıt firması API'si (Master 13.3).</summary>
public sealed class IntegrationOptions
{
    /// <summary>API değişikliklerinden sonra yeni liste sürümü yayımlanmadan önce beklenen süre (birikenler tek sürümde).</summary>
    public int PublishDelayMs { get; set; } = 2000;

    /// <summary>Aynı istek anahtarının aynı sonucu döndürdüğü süre.</summary>
    public int IdempotencyHours { get; set; } = 72;

    public int MaxBatchSize { get; set; } = 1000;

    public int MaxPassPage { get; set; } = 1000;

    /// <summary>İstemci başına dakikadaki istek sınırı.</summary>
    public int RequestsPerMinute { get; set; } = 600;
}

/// <summary>İmzalı dış bildirimler (Master 13.3 "Webhook").</summary>
public sealed class WebhookOptions
{
    /// <summary>
    /// Webhook gizli anahtarlarını veritabanında şifrelemek için 32 baytlık anahtar (base64) içeren dosya.
    /// Boşsa geliştirme dışında açılışta reddedilir (bkz. <see cref="AllowPlaintextSecrets"/>).
    /// </summary>
    public string? SecretKeyPath { get; set; }

    /// <summary>Yalnız geliştirme/test: gizli anahtarlar şifresiz saklanır.</summary>
    public bool AllowPlaintextSecrets { get; set; }

    /// <summary>Yalnız geliştirme/test: http:// hedeflere izin.</summary>
    public bool AllowInsecureUrls { get; set; }

    /// <summary>Yalnız geliştirme/test: özel, döngü ve yerel ağ adreslerine teslim (SSRF koruması kapanır).</summary>
    public bool AllowPrivateNetworks { get; set; }

    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>Bu kadar başarısız denemeden sonra teslimat "dead" olur; yetkili yeniden teslim edebilir.</summary>
    public int MaxAttempts { get; set; } = 10;

    public int PollMilliseconds { get; set; } = 1000;

    /// <summary>Tekrar aralıkları (saniye). Boşsa: 10 sn, 30 sn, 2 dk, 5 dk, 15 dk, 30 dk, 1 sa, 2 sa, 4 sa.</summary>
    public int[]? BackoffSeconds { get; set; }

    /// <summary>Anahtar yenilemeden sonra eski anahtarla da imzalanan süre.</summary>
    public int PreviousSecretGraceHours { get; set; } = 24;

    public int RetentionDays { get; set; } = 30;
}
