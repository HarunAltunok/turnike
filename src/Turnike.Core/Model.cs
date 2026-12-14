namespace Turnike.Core;

/// <summary>Bir hattın yönü. Bilinmeyen yön varsayılan giriş veya çıkışa çevrilmez (Master 9.1).</summary>
public enum Direction
{
    Entry,
    Exit,
}

/// <summary>Tekrar giriş kontrolü modu (Master 9.3).</summary>
public enum ReentryMode
{
    /// <summary>İçeride görünen bilet yeniden sunulursa diğer kurallar uygunsa kabul.</summary>
    Off,

    /// <summary>Uyarı üret ama kabul et. İlk pilotun varsayılanı (K11).</summary>
    Warn,

    /// <summary>Güvenilir içeride durumunda reddet, belirsiz durumda görevli incelemesi iste.</summary>
    Block,
}

/// <summary>Hattın fiziksel geçiş geri bildirimi yeteneği (Master 10.2).</summary>
public enum SensorProfile
{
    /// <summary>Sensör yok. Durum izinden tahmin edilir.</summary>
    None,

    /// <summary>Belirli bir izne bağlanabilen dönüş sensörü var.</summary>
    Correlated,
}

/// <summary>Bir biletin karar alanındaki son bilinen konumu (Master 9.2).</summary>
public enum Presence
{
    Outside,
    EntryPending,
    Inside,
    ExitPending,

    /// <summary>İzin verildi ama uygulanıp uygulanmadığı bilinmiyor. Otomatik ikinci izin yok.</summary>
    Uncertain,
}

/// <summary>Durumun kanıt düzeyi. Doğrulanmış ve tahmini sayılar asla toplanmaz.</summary>
public enum Evidence
{
    None,
    Estimated,
    Verified,
}

public enum Outcome
{
    Allow,
    Deny,

    /// <summary>Görevli incelemesi. Kapı açılmaz.</summary>
    Review,
}

/// <summary>Asgari gerekçe sözlüğü (Master 9.4). Birincil gerekçe raporda tek kez sayılır.</summary>
public enum Reason
{
    Allowed,
    UnknownCredential,
    AmbiguousCredential,
    Revoked,
    OutsideValidity,
    WrongGateGroup,
    AlreadyInside,
    PendingPassage,
    PassageUncertain,
    AlreadyOutside,
    ClockUntrusted,
    NotReady,
    StorageFailure,
    DeadlineExceeded,

    /// <summary>Bu kutu etkinlik için karar yetkisini kaybetti (daha yüksek dönemli başka kutu devraldı, Master 15.3).</summary>
    NotAuthoritative,

    /// <summary>Devralmadan sonra son yedekle bulut arasındaki boşluk henüz onaylanmadı; kesin tekrar engeli askıda.</summary>
    TakeoverGapUnresolved,

    /// <summary>Karar izin verdi ama ayrı kapı komutu (röle/denetleyici) uygulanmadı; kapı açılmadı (Master 10.3).</summary>
    GateCommandFailed,

    /// <summary>İmzalı QR profiline ait ama imza, anahtar, veren, hedef veya kapsam doğrulanamadı (Master 12.4).
    /// Genel kod aramasına düşmez.</summary>
    SignatureInvalid,
}

public enum TicketStatus
{
    Active,
    Revoked,
}

/// <summary>Biletin nereden geldiği. Yerel kiosk biletleri tam listeyle ezilmez (Master 13.2).</summary>
public enum TicketSource
{
    List,
    Kiosk,

    /// <summary>Kayıt firması API'si (kaynak: entegrasyon istemcisi).</summary>
    Api,

    /// <summary>Listede olmayan, imzası kutuda doğrulanmış bilet (Master 12.3). Kodu saklanmaz; ham kodla aranamaz,
    /// her okutmada imza yeniden doğrulanır.</summary>
    Signed,
}

/// <summary>
/// Bir bilet. <see cref="Code"/> okuyucudan gelen metnin birebir karşılığıdır: baştaki sıfırlar,
/// harf büyüklüğü ve boşluklar anlamlıdır (Master 7.2).
/// </summary>
public sealed record Ticket(
    string TicketId,
    string Code,
    TicketStatus Status,
    IReadOnlySet<DateOnly> ValidDays,
    IReadOnlySet<string> GateGroups,
    TicketSource Source = TicketSource.List)
{
    /// <summary>Boş küme: etkinliğin bütün günleri geçerli.</summary>
    public bool ValidOn(DateOnly day) => ValidDays.Count == 0 || ValidDays.Contains(day);

    /// <summary>Boş küme: bütün kapı grupları geçerli.</summary>
    public bool AllowedAt(string gateGroup) => GateGroups.Count == 0 || GateGroups.Contains(gateGroup);
}

/// <summary>Etkinlik politikası. Zaman ve politika çekirdeğe girdi olarak verilir (Master 6.1).</summary>
public sealed record ExhibitionPolicy(
    string ExhibitionId,
    TimeZoneInfo TimeZone,
    IReadOnlySet<DateOnly> Days,
    ReentryMode ReentryMode,
    TimeSpan PendingGrantTimeout)
{
    public DateOnly LocalDay(DateTimeOffset utcNow) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, TimeZone).DateTime);
}

/// <summary>Fiziksel geçiş yolu. Kapı adı, cihaz ve yön ayrı değerlerdir (Master 7.1).</summary>
public sealed record Lane(string LaneId, string GateGroup, Direction Direction, SensorProfile Sensor);

/// <summary>Bekleyen (henüz fiziksel geçişle doğrulanmamış) izin.</summary>
public sealed record PendingGrant(string GrantId, string LaneId, Direction Direction, DateTimeOffset ExpiresAt);

/// <summary>Biletin anlık durumu. Değişmez kayıt; çekirdek yeni bir kopya önerir, Edge kalıcılaştırır.</summary>
public sealed record TicketState(
    Presence Presence,
    Evidence Evidence,
    long Revision,
    PendingGrant? Pending,
    Presence PresenceBeforePending,
    Evidence EvidenceBeforePending,
    int VerifiedEntries,
    int EstimatedEntries,
    int VerifiedExits,
    int EstimatedExits)
{
    public static readonly TicketState Initial =
        new(Presence.Outside, Evidence.None, 0, null, Presence.Outside, Evidence.None, 0, 0, 0, 0);

    public bool HasEntered => VerifiedEntries + EstimatedEntries > 0;
}

/// <summary>Çekirdeğin önerdiği izin. Edge kalıcı yazmadan önce kapıya iletmez.</summary>
public sealed record GrantProposal(string GrantId, string LaneId, Direction Direction, DateTimeOffset ExpiresAt, bool AwaitsSensor);

/// <summary>Bir okutmanın sonucu ve önerilen durum değişimi.</summary>
public sealed record Decision(
    Outcome Outcome,
    Reason Reason,
    IReadOnlyList<Reason> Warnings,
    TicketState? NewState,
    GrantProposal? Grant)
{
    public bool OpensGate => Outcome == Outcome.Allow;
}

/// <summary>Bir sensör/geçiş olayının çekirdekteki sonucu.</summary>
public enum PassageResult
{
    /// <summary>Bekleyen izinle eşleşti, durum doğrulandı.</summary>
    Verified,

    /// <summary>İzin artık bekleyen değil (süresi dolmuş/belirsiz) ama geç sensör geldi; durum doğrulandı.</summary>
    VerifiedLate,

    /// <summary>İzin daha yeni bir izinle değiştirilmiş. Geçiş sayılır ama mevcut durum değişmez.</summary>
    VerifiedSuperseded,

    /// <summary>Aynı izin için ikinci sensör. Sayılmaz.</summary>
    Duplicate,

    /// <summary>Bilinmeyen izin. Zorla en yakın okutmaya bağlanmaz.</summary>
    Unmatched,
}
