using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Turnike.Core;

// Cloud ↔ Edge arasındaki kalıcı sözleşmeler. Alan adları JSON'da camelCase olarak taşınır.
// Bir alanın anlamı değişirse SchemaVersion ana sürümü artar (Master 11.6).

public static class Schema
{
    public const int Version = 1;
}

public sealed record PolicyDto(string TimeZone, IReadOnlyList<string> Days, string ReentryMode, int PendingGrantTimeoutMs)
{
    public ExhibitionPolicy ToPolicy(string exhibitionId) => new(
        exhibitionId,
        TimeZoneInfo.FindSystemTimeZoneById(TimeZone),
        Days.Select(d => DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture)).ToHashSet(),
        Enum.Parse<ReentryMode>(ReentryMode, ignoreCase: true),
        TimeSpan.FromMilliseconds(PendingGrantTimeoutMs));
}

public sealed record TicketDto(
    string TicketId,
    string Code,
    string Status,
    IReadOnlyList<string> ValidDays,
    IReadOnlyList<string> GateGroups,
    string Source)
{
    public Ticket ToTicket() => new(
        TicketId,
        Code,
        Enum.Parse<TicketStatus>(Status, ignoreCase: true),
        ValidDays.Select(d => DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture)).ToHashSet(),
        GateGroups.ToHashSet(StringComparer.Ordinal),
        Enum.Parse<TicketSource>(Source, ignoreCase: true));

    public static TicketDto From(Ticket t) => new(
        t.TicketId,
        t.Code,
        t.Status.ToString(),
        t.ValidDays.Order().Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToList(),
        t.GateGroups.Order(StringComparer.Ordinal).ToList(),
        t.Source.ToString());
}

/// <summary>Buluttan sahaya giden tam liste. Fark paketleri ilk sürümde yok; her zaman tam liste + özet.</summary>
public sealed record ListSnapshotDto(
    int SchemaVersion,
    string TenantId,
    string ExhibitionId,
    long Version,
    string Digest,
    PolicyDto Policy,
    IReadOnlyList<TicketDto> Tickets,
    IReadOnlyList<Security.SigningKeyDto>? SigningKeys = null,
    IReadOnlyList<string>? RevokedCodeIds = null);

/// <summary>Sahadan buluta tek olay. Payload JSON metnidir; aynı olay kimliğiyle farklı içerik çakışmadır.</summary>
public sealed record EdgeEventDto(
    string EventId,
    string EdgeId,
    int Epoch,
    long Seq,
    string Type,
    string ExhibitionId,
    DateTimeOffset OccurredAt,
    string Payload);

public sealed record IngestRequest(int SchemaVersion, string EdgeId, IReadOnlyList<EdgeEventDto> Events);

public static class IngestStatus
{
    public const string Accepted = "accepted";
    public const string Duplicate = "duplicate";
    public const string Conflict = "conflict";
    public const string Rejected = "rejected";
}

public sealed record IngestItemResult(string EventId, long Seq, string Status, string? Message);

public sealed record IngestResponse(IReadOnlyList<IngestItemResult> Results, long ContiguousSeq);

public static class EventTypes
{
    public const string Decision = "decision";
    public const string Passage = "passage";
    public const string GrantCancelled = "grant_cancelled";
    public const string GrantExpired = "grant_expired";
    public const string TicketIssued = "ticket_issued";
    public const string ListActivated = "list_activated";
    public const string GateCommand = "gate_command";
    public const string SignedTicketSeen = "signed_ticket_seen";
}

public static class ListDigest
{
    /// <summary>
    /// Liste içeriğinin kanonik SHA-256 özeti. Biletler kimliğe göre sıralanır, her alan uzunluk önekiyle
    /// yazılır; böylece ayırıcı karakter içeren kodlar da çakışma üretmez.
    /// </summary>
    public static string Compute(ListSnapshotDto s) =>
        Compute(s.ExhibitionId, s.Version, s.Policy, s.Tickets, s.SigningKeys, s.RevokedCodeIds);

    /// <param name="signingKeys">İmzalı QR açık anahtarları. Boşsa özete hiç girmez (eski listelerin özeti değişmez).</param>
    /// <param name="revokedCodeIds">İptal edilmiş imzalı kod kimlikleri (yeniden basımda eski kod). Boşsa özete girmez.</param>
    public static string Compute(string exhibitionId, long version, PolicyDto policy, IEnumerable<TicketDto> tickets,
        IEnumerable<Security.SigningKeyDto>? signingKeys = null, IEnumerable<string>? revokedCodeIds = null)
    {
        var sb = new StringBuilder();
        void W(string s) => sb.Append(s.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(s);

        W(exhibitionId);
        W(version.ToString(CultureInfo.InvariantCulture));
        W(policy.TimeZone);
        W(string.Join(",", policy.Days.Order(StringComparer.Ordinal)));
        W(policy.ReentryMode.ToLowerInvariant());
        W(policy.PendingGrantTimeoutMs.ToString(CultureInfo.InvariantCulture));
        foreach (var t in tickets.OrderBy(t => t.TicketId, StringComparer.Ordinal))
        {
            W(t.TicketId);
            W(t.Code);
            W(t.Status.ToLowerInvariant());
            W(string.Join(",", t.ValidDays.Order(StringComparer.Ordinal)));
            W(string.Join("\u001f", t.GateGroups.Order(StringComparer.Ordinal)));
            W(t.Source.ToLowerInvariant());
        }

        var keys = signingKeys?.OrderBy(k => k.Kid, StringComparer.Ordinal).ToList() ?? [];
        if (keys.Count > 0)
        {
            W("keys");
            foreach (var k in keys)
            {
                W(k.Kid);
                W(k.Issuer);
                W(k.PublicKey);
                W(k.Status);
                W(k.NotBefore?.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) ?? "");
                W(k.NotAfter?.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) ?? "");
                W(string.Join("\u001f", k.GateGroups.Order(StringComparer.Ordinal)));
                W(string.Join(",", k.Days.Order(StringComparer.Ordinal)));
            }
        }

        var revoked = revokedCodeIds?.Order(StringComparer.Ordinal).ToList() ?? [];
        if (revoked.Count > 0)
        {
            W("revoked-codes");
            foreach (var r in revoked)
            {
                W(r);
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}

public static class CodeHash
{
    /// <summary>
    /// Ham QR değeri günlüğe yazılmaz (MIMARI-v0.1 §6). Olaylarda kısa özet taşınır.
    /// Not: kısa ve tahmin edilebilir kodlarda düz özet tam koruma sağlamaz (Master 7.2); anahtarlı özet V0.4.
    /// </summary>
    public static string Of(string code) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)))[..16];
}

/// <summary>Olaylarla taşınan bilet durumu. Bulut her bilet için en yüksek revizyonu tutar (son bilinen görünüm).</summary>
public sealed record TicketStateDto(
    Presence Presence,
    Evidence Evidence,
    long Revision,
    int VerifiedEntries,
    int EstimatedEntries,
    int VerifiedExits,
    int EstimatedExits)
{
    public static TicketStateDto From(TicketState s) => new(
        s.Presence, s.Evidence, s.Revision, s.VerifiedEntries, s.EstimatedEntries, s.VerifiedExits, s.EstimatedExits);
}

/// <summary>Edge'in buluta bildirdiği yetki dönemi.</summary>
/// <param name="TakeoverFrom">Devralan kutuda "eskiKutu:dönem" (geri yüklenen yedeğin sahibi).</param>
/// <param name="TakeoverAt">Devralmanın sahadaki zamanı; çevrimdışı devirde yetki bu andan itibaren yeni kutudadır.</param>
/// <summary>
/// Kutunun sağlık sinyali (Master 14.2): HTTPS ile düzenli aralıkla. Bulut, kayıp sinyalden ve içerikten alarm üretir.
/// Eşitlemeden bağımsız gönderilir; büyük liste indirme sürerken de sinyal kesilmez.
/// </summary>
public sealed record EdgeHeartbeat(
    string EdgeId,
    string ExhibitionId,
    DateTimeOffset At,
    string Version,
    bool Ready,
    IReadOnlyList<string> NotReady,
    bool ClockTrusted,
    bool StorageHealthy,
    int Epoch,
    bool Fenced,
    long ListVersion,
    int OutboxPending,
    DateTimeOffset? OldestPendingAt,
    DateTimeOffset? LastPushOk,
    bool BackupEnabled,
    DateTimeOffset? LastBackupAt,
    int BackupIntervalMinutes,
    long? DiskFreeBytes,
    double LatencyP95Ms,
    IReadOnlyList<LaneHeartbeat> Lanes);

/// <param name="ExpiredWithoutPassage">Sensörlü hatta son doğrulanmış geçişten beri süresi dolan izin sayısı.
/// Sürekli artıyorsa sensör veya eşleme bozulmuş olabilir (Master 14.2).</param>
public sealed record LaneHeartbeat(string LaneId, bool Sensor, DateTimeOffset? LastContact, bool? Online, long CommandFailures,
    long AuthFailures, int ExpiredWithoutPassage);

public sealed record HeartbeatResponse(DateTimeOffset ServerTime);

public sealed record AuthorityClaim(int Epoch, string? TakeoverFrom = null, DateTimeOffset? TakeoverAt = null);

/// <summary>
/// Bulutun etkinlik için bildiği karar yetkisi (Master 2.2, 15.3). Dönem, etkinlik başına yalnız artan bir
/// "çit" numarasıdır: daha yüksek dönemi bilinen başka kutu varsa düşük dönemli kutu giriş izni üretmez.
/// </summary>
public sealed record AuthorityDto(string ExhibitionId, string HolderEdgeId, int Epoch, DateTimeOffset Since, string Verdict);

public static class AuthorityVerdicts
{
    /// <summary>Çağıran kutu yetkili; dönem aynı.</summary>
    public const string Holder = "holder";

    /// <summary>Çağıran kutu yetkili ama daha yüksek bir dönem atandı (planlı devir); kutu bu döneme geçer.</summary>
    public const string Adopt = "adopt";

    /// <summary>Başka kutu daha yüksek veya aynı dönemle yetkili; çağıran kutu girişte karar üretmez.</summary>
    public const string Superseded = "superseded";
}
