using Turnike.Core;

namespace Turnike.Edge;

public sealed class EdgeOptions
{
    public const string Section = "Edge";

    /// <summary>Bu kutunun kalıcı kimliği. Olay akışının kaynağıdır.</summary>
    public string EdgeId { get; set; } = "edge-dev";

    public string TenantId { get; set; } = "tenant-dev";

    public string ExhibitionId { get; set; } = "expo-dev";

    /// <summary>
    /// İlk yetki dönemi. Yalnız yeni veritabanında kullanılır; sonra dönem veritabanında saklanır ve yalnız
    /// devralma (turnike-tool backup restore) veya bulut ataması ile artar (Master 7.1, 15.3).
    /// </summary>
    public int Epoch { get; set; } = 1;

    /// <summary>SQLite dosyası. Ağ paylaşımında olmamalı (Master 15.1).</summary>
    public string DatabasePath { get; set; } = "data/edge.db";

    /// <summary>Kapı cihazlarının kullandığı anahtar. Boşsa kontrol edilmez (yalnız geliştirme).</summary>
    public string? DeviceKey { get; set; }

    /// <summary>Kiosk / görevli ekranının anahtarı. Boşsa kontrol edilmez (yalnız geliştirme).</summary>
    public string? KioskKey { get; set; }

    /// <summary>Yönetim uçları (yerel CSV, saat onayı) anahtarı. Boşsa kontrol edilmez.</summary>
    public string? AdminKey { get; set; }

    public List<LaneOptions> Lanes { get; set; } = [];

    /// <summary>Yerel panel kullanıcıları (parola özetiyle).</summary>
    public List<LocalUserOptions> Users { get; set; } = [];

    /// <summary>true ise /api/status girişsiz okunabilir (yalnız geliştirme veya kapalı görevli ağı).</summary>
    public bool AllowAnonymousStatus { get; set; }

    public int SessionHours { get; set; } = 12;

    public int MaxFailedLogins { get; set; } = 5;

    /// <summary>
    /// true ise cihaz, kiosk ve yönetim anahtarlarından biri boşsa hizmet başlamaz. Geliştirmede kapatılabilir;
    /// boş anahtar o uç için denetimsiz erişim demektir.
    /// </summary>
    public bool RequireKeys { get; set; } = true;

    public CloudOptions Cloud { get; set; } = new();

    /// <summary>İsteğe bağlı MQTT: buluttan "değişiklik var" haberi alır (hemen eşitler), telemetri yayımlar.</summary>
    public Turnike.Core.Messaging.MqttOptions Mqtt { get; set; } = new();

    public int TelemetryIntervalSeconds { get; set; } = 30;

    public Recovery.BackupOptions Backup { get; set; } = new();

    /// <summary>İmzalı QR profili (Master 12.4). Anahtarlar normalde buluttan listeyle gelir; burada yalnız bağımsız
    /// üreticiler (ör. buluta bağlı olmayan kayıt cihazı) için sabit açık anahtar tanımlanır.</summary>
    public SignedQrOptions SignedQr { get; set; } = new();

    /// <summary>Bulut yoksa (tek başına çalışma) yerel CSV ile etkinleştirilen listenin politikası.</summary>
    public PolicyOptions StandalonePolicy { get; set; } = new();

    /// <summary>İşletim sistemi saati son güvenilir zamandan bu kadar gerideyse saat güvenilmez sayılır.</summary>
    public int ClockBackwardToleranceSeconds { get; set; } = 120;

    /// <summary>Bekleyen izinlerin süresini kontrol eden tarama aralığı.</summary>
    public int SweepIntervalMs { get; set; } = 500;

    /// <summary>Cihaz bekleme sınırını bildirirse (X-Client-Timeout-Ms) karar bütçesinden düşülecek ağ ve gönderim payı.</summary>
    public int ClientBudgetMarginMs { get; set; } = 150;

    /// <summary>
    /// Edge içine gömülü MQTT aracısı (ESP32 gibi kapı cihazları için). Ayrı Mosquitto kurulumu gerekmez; Edge kapanınca
    /// aracı da kapanır. HTTP cihaz yolu ile aynı karar çekirdeğini kullanır.
    /// </summary>
    public Devices.DeviceBrokerOptions DeviceBroker { get; set; } = new();
}

public sealed class LaneOptions
{
    public string LaneId { get; set; } = "";

    public string GateGroup { get; set; } = "main";

    public Direction Direction { get; set; } = Direction.Entry;

    public SensorProfile Sensor { get; set; } = SensorProfile.None;

    /// <summary>Cihazın yanıt için beklediği süre eksi ağ payı. Bu süre aşılırsa açma gönderilmez (Master 10.3).</summary>
    public int DeadlineMs { get; set; } = 1500;

    /// <summary>
    /// Cihaz aynı izin kimliğini ikinci kez uygulamıyorsa (belgeli tekilleştirme) true. Aksi halde tekrar gelen
    /// istek kayıtlı kararı görür ama kapıyı yeniden açtırmaz (Master 10.3, T05).
    /// </summary>
    public bool ReplayOpensGate { get; set; }

    /// <summary>Bu hatta ayrı cihaz anahtarı. Doluysa genel DeviceKey bu hat için geçmez (cihaz yalnız kendi hattına okutur).</summary>
    public string? DeviceKey { get; set; }

    /// <summary>İstek kimliği göndermeyen cihazlarda aynı kodun tekrar sayılacağı pencere (ms). 0 kapatır.</summary>
    public int DuplicateSuppressMs { get; set; } = 1500;

    /// <summary>Hat başına saniyede en fazla istek; aşan istek 429 alır (takılı kalmış cihaz diğer hatları yavaşlatmasın).</summary>
    public int MaxRequestsPerSecond { get; set; } = 50;

    /// <summary>Okuyucu kendisi açamıyorsa kararı uygulayan ayrı HTTP komutu. Boşsa okuyucunun yanıtı açma işlevi görür.</summary>
    public Devices.GateCommandOptions? Command { get; set; }

    public Devices.SimpleReaderOptions SimpleReader { get; set; } = new();

    /// <summary>
    /// Gölge hattı (Master 19.1): eski sistem kararı vermeye devam eder, bu hat yalnız aynı okutmanın kopyasını alır.
    /// Karar hesaplanır ve kaydedilir ama yanıt hiçbir zaman açma değildir, izin ve durum değişmez (kendi iznini geçiş
    /// saymaz). Komut tanımlı olamaz.
    /// </summary>
    public bool Shadow { get; set; }

    public Lane ToLane() => new(LaneId, GateGroup, Direction, Sensor);
}

public sealed class CloudOptions
{
    /// <summary>Boşsa Edge tek başına çalışır ve listeyi yerel CSV'den alır.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Yalnız geliştirme: bulutta AllowEdgeApiKeys açıksa X-Api-Key ile kimlik. Sahada istemci sertifikası kullanılır.</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Cihaz istemci sertifikası (.pfx/.p12 veya PEM). Özel anahtar bu kutudan çıkmaz; dosya yalnız hizmet
    /// kullanıcısınca okunabilir olmalıdır (0600). Yedeğe ve destek paketine girmez.
    /// </summary>
    public string? ClientCertificatePath { get; set; }

    /// <summary>PEM sertifikanın ayrı anahtar dosyası (isteğe bağlı).</summary>
    public string? ClientKeyPath { get; set; }

    /// <summary>PFX parolası. Ortam değişkeninden verilmesi önerilir (Edge__Cloud__ClientCertificatePassword).</summary>
    public string? ClientCertificatePassword { get; set; }

    /// <summary>
    /// Bulut sunucu sertifikasını doğrulayacak özel kök (PEM). Boşsa işletim sisteminin güven deposu kullanılır.
    /// Doluysa yalnız bu kökten zincirlenen sunucu sertifikası kabul edilir (sabitleme).
    /// </summary>
    public string? ServerCaPath { get; set; }

    /// <summary>false ise arka plan eşitlemesi çalışmaz (testler SyncOnceAsync çağırır).</summary>
    public bool BackgroundSync { get; set; } = true;

    public int IntervalMs { get; set; } = 2000;

    public int BatchSize { get; set; } = 500;

    public int MaxBackoffMs { get; set; } = 30000;

    public int RequestTimeoutMs { get; set; } = 10000;

    /// <summary>
    /// Buluta SignalR canlı kanalı (/hubs/edge): liste veya yetki değişince eşitleme hemen başlar. Kapalıysa yalnız
    /// periyodik eşitleme çalışır (sonuç aynı, yalnız gecikme <see cref="IntervalMs"/> kadar).
    /// </summary>
    public bool Live { get; set; } = true;

    /// <summary>Buluta sağlık sinyali aralığı (sn). 0 kapatır. Bulut üç ardışık kayıpta alarm üretir (Master 14.2).</summary>
    public int HeartbeatSeconds { get; set; } = 10;
}

public sealed class PolicyOptions
{
    public string TimeZone { get; set; } = "Europe/Istanbul";

    public List<string> Days { get; set; } = [];

    public ReentryMode ReentryMode { get; set; } = ReentryMode.Warn;

    public int PendingGrantTimeoutMs { get; set; } = 8000;

    public PolicyDto ToDto() => new(TimeZone, Days, ReentryMode.ToString(), PendingGrantTimeoutMs);
}

public sealed class SignedQrOptions
{
    /// <summary>İmzalı biletin hedefi (aud). Başka uygulama için üretilmiş imzalı kod kabul edilmez.</summary>
    public string Audience { get; set; } = Turnike.Core.Security.SignedQr.DefaultAudience;

    /// <summary>nbf/exp/iat için kabul edilen saat sapması.</summary>
    public int MaxClockSkewSeconds { get; set; } = 120;

    public List<StaticSigningKey> Keys { get; set; } = [];
}

/// <summary>Yapılandırmadan gelen açık anahtar. Listeyle aynı kid gelirse ve iptal edilmişse liste kazanır.</summary>
public sealed class StaticSigningKey
{
    public string Kid { get; set; } = "";

    public string Issuer { get; set; } = "";

    /// <summary>base64 SPKI (DER) P-256 açık anahtarı.</summary>
    public string PublicKey { get; set; } = "";

    public string Status { get; set; } = Turnike.Core.Security.SigningKeyDto.Statuses.Active;

    public DateTimeOffset? NotBefore { get; set; }

    public DateTimeOffset? NotAfter { get; set; }

    public List<string> GateGroups { get; set; } = [];

    public List<string> Days { get; set; } = [];

    public Turnike.Core.Security.SigningKeyDto ToDto() => new(Kid, Issuer, PublicKey, Status, NotBefore, NotAfter, GateGroups, Days);
}
