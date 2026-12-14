using System.Globalization;
using System.Security.Cryptography;
using Npgsql;
using Turnike.Cloud.Data;
using Turnike.Cloud.Integration;
using Turnike.Core;
using Turnike.Core.Security;

namespace Turnike.Cloud;

public sealed record SigningKeyCreateRequest(IReadOnlyList<string>? GateGroups, IReadOnlyList<string>? Days, DateTimeOffset? NotAfter, string? Note);

/// <summary>Bağımsız üretici (ör. buluta bağlı olmayan kayıt cihazı): yalnız açık anahtar kaydedilir, dar kapsam ve süre zorunlu.</summary>
public sealed record SigningKeyImportRequest(string? Issuer, string? PublicKey, IReadOnlyList<string>? GateGroups, IReadOnlyList<string>? Days,
    DateTimeOffset? NotBefore, DateTimeOffset? NotAfter, string? Note);

public sealed record SigningKeyView(string Kid, string Issuer, string Status, bool Signing, bool CloudHeld, IReadOnlyList<string> GateGroups,
    IReadOnlyList<string> Days, DateTimeOffset? NotBefore, DateTimeOffset? NotAfter, string? Note, DateTimeOffset CreatedAt, string? CreatedBy,
    DateTimeOffset? ChangedAt, string? ChangedBy, string PublicKey);

/// <summary>Yeniden basımda eski kodların ne olacağı açıkça seçilir (Master 12.4).</summary>
public sealed record SignedCodeRequest(bool? RevokePrevious, DateTimeOffset? ValidUntil);

public sealed record SignedCodeResult(string Code, string CodeId, string TicketId, string Kid, DateTimeOffset ExpiresAt,
    IReadOnlyList<string> RevokedPrevious, long? ListVersion);

public sealed record SignedCodeView(string CodeId, string TicketId, string Kid, DateTimeOffset IssuedAt, string? IssuedBy, DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt, string? RevokedBy);

/// <summary>
/// İmzalı QR anahtarları ve kodları (Master 12.4). Özel anahtar yalnız bulutta, şifreli durur; kutulara açık anahtarlar
/// listeyle dağıtılır. Anahtar değişiminde önce yeni açık anahtar dağıtılır, kutuların aldığı görülür, sonra üretim
/// yeni anahtara geçirilir (<see cref="UseForSigningAsync"/>). Her anahtar ve kod iptali yeni liste sürümü yayımlar.
/// </summary>
public sealed class SignedCodes(CloudDb db, WebhookSecretProtector protector, TimeProvider time)
{
    private const string Purpose = "turnike-qr-signing-v1";
    private const int MaxDistributedKeys = 32;

    public static string IssuerFor(string tenantId) => "turnike-cloud:" + tenantId;

    public async Task<IReadOnlyList<SigningKeyView>> ListKeysAsync(string tenantId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        await using var cmd = t.Command("""
            SELECT kid, issuer, status, is_signing, private_key IS NOT NULL, gate_groups, days, not_before, not_after, note,
                   created_at, created_by, changed_at, changed_by, public_key
            FROM signing_keys ORDER BY created_at DESC
            """);
        var list = new List<SigningKeyView>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new SigningKeyView(r.GetString(0), r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetBoolean(4),
                r.GetFieldValue<string[]>(5), r.GetFieldValue<string[]>(6), Ts(r, 7), Ts(r, 8), r.IsDBNull(9) ? null : r.GetString(9),
                r.GetFieldValue<DateTimeOffset>(10), r.IsDBNull(11) ? null : r.GetString(11), Ts(r, 12), r.IsDBNull(13) ? null : r.GetString(13),
                r.GetString(14)));
        }

        return list;
    }

    /// <summary>
    /// Bulutun tuttuğu yeni anahtar. Firmanın üretimde kullanılan anahtarı yoksa hemen üretime girer; varsa yalnız dağıtılır
    /// ve kutular aldıktan sonra <see cref="UseForSigningAsync"/> ile üretime alınır.
    /// </summary>
    public async Task<(SigningKeyView Key, IReadOnlyDictionary<string, long> Versions)> CreateKeyAsync(string tenantId, SigningKeyCreateRequest r,
        string actor, CancellationToken ct)
    {
        var (pub, priv) = SignedQr.NewKeyPair();
        var kid = SignedQr.KeyIdFor(pub);
        var now = time.GetUtcNow();
        if (r.NotAfter is { } na && na <= now)
        {
            throw new CloudRequestException(400, "notAfter gelecekte olmalı.");
        }

        await using var t = await db.BeginAsync(tenantId, ct);
        await LockTenantKeysAsync(t, ct);
        var signing = await t.ScalarAsync("SELECT kid FROM signing_keys WHERE is_signing", ct) is string;
        await t.ExecAsync("""
            INSERT INTO signing_keys(tenant_id, kid, issuer, public_key, private_key, status, is_signing, gate_groups, days, not_before, not_after,
                note, created_at, created_by)
            VALUES($1,$2,$3,$4,$5,'active',$6,$7,$8,$9,$10,$11,$9,$12)
            """, ct, tenantId, kid, IssuerFor(tenantId), pub, protector.Protect(priv, Purpose), !signing,
            Clean(r.GateGroups), CleanDays(r.Days), now, r.NotAfter?.ToUniversalTime(), Note(r.Note), actor);
        var versions = await RepublishAllAsync(t, tenantId, "signing-key", ct);
        await t.CommitAsync(ct);
        return ((await ListKeysAsync(tenantId, ct)).Single(k => k.Kid == kid), versions);
    }

    public async Task<(SigningKeyView Key, IReadOnlyDictionary<string, long> Versions)> ImportKeyAsync(string tenantId, SigningKeyImportRequest r,
        string actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(r.Issuer) || r.Issuer.Length > 128 || r.Issuer.StartsWith("turnike-cloud:", StringComparison.Ordinal))
        {
            throw new CloudRequestException(400, "issuer zorunlu (en fazla 128 karakter) ve 'turnike-cloud:' ile başlayamaz.");
        }

        if (string.IsNullOrWhiteSpace(r.PublicKey))
        {
            throw new CloudRequestException(400, "publicKey (base64 SPKI, P-256) zorunlu.");
        }

        // Bağımsız üreticinin anahtarı dar kapsamlı ve süreli olmalı (Master 12.4).
        if (r.NotAfter is null || r.NotAfter <= time.GetUtcNow())
        {
            throw new CloudRequestException(400, "Bağımsız üretici anahtarı için gelecekte bir notAfter zorunlu.");
        }

        if (Clean(r.GateGroups).Length == 0 && CleanDays(r.Days).Length == 0)
        {
            throw new CloudRequestException(400, "Bağımsız üretici anahtarı en az kapı grubu veya gün ile sınırlanmalı.");
        }

        var pub = r.PublicKey.Trim();
        try
        {
            using var probe = new SignedQr.Verifier([new SigningKeyDto("probe", r.Issuer, pub, SigningKeyDto.Statuses.Active, null, null, [], [])]);
        }
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentException)
        {
            throw new CloudRequestException(400, "publicKey geçerli bir P-256 SPKI anahtarı değil.");
        }

        var kid = SignedQr.KeyIdFor(pub);
        await using var t = await db.BeginAsync(tenantId, ct);
        await LockTenantKeysAsync(t, ct);
        try
        {
            await t.ExecAsync("""
                INSERT INTO signing_keys(tenant_id, kid, issuer, public_key, private_key, status, is_signing, gate_groups, days, not_before, not_after,
                    note, created_at, created_by)
                VALUES($1,$2,$3,$4,NULL,'active',false,$5,$6,$7,$8,$9,$10,$11)
                """, ct, tenantId, kid, r.Issuer.Trim(), pub, Clean(r.GateGroups), CleanDays(r.Days), r.NotBefore?.ToUniversalTime(), r.NotAfter?.ToUniversalTime(), Note(r.Note),
                time.GetUtcNow(), actor);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new CloudRequestException(409, $"Bu açık anahtar zaten kayıtlı ({kid}).");
        }

        var versions = await RepublishAllAsync(t, tenantId, "signing-key", ct);
        await t.CommitAsync(ct);
        return ((await ListKeysAsync(tenantId, ct)).Single(k => k.Kid == kid), versions);
    }

    /// <summary>Üretimi bu anahtara geçirir; önceki üretim anahtarı emekli olur (mevcut kodları doğrulamaya devam eder).</summary>
    public async Task<IReadOnlyDictionary<string, long>> UseForSigningAsync(string tenantId, string kid, string actor, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        await LockTenantKeysAsync(t, ct);
        var row = await KeyRowAsync(t, kid, ct);
        if (row.Status != SigningKeyDto.Statuses.Active || !row.CloudHeld)
        {
            throw new CloudRequestException(409, "Yalnız bulutun tuttuğu etkin anahtar üretime alınabilir.");
        }

        if (row.Signing)
        {
            return new Dictionary<string, long>();
        }

        var now = time.GetUtcNow();
        await t.ExecAsync("UPDATE signing_keys SET is_signing=false, status='retired', changed_at=$1, changed_by=$2 WHERE is_signing", ct, now, actor);
        await t.ExecAsync("UPDATE signing_keys SET is_signing=true, changed_at=$2, changed_by=$3 WHERE kid=$1", ct, kid, now, actor);
        var versions = await RepublishAllAsync(t, tenantId, "signing-key", ct);
        await t.CommitAsync(ct);
        return versions;
    }

    /// <summary>
    /// <paramref name="revoke"/> false: emekli (yeni kod üretmez, mevcutlar geçerli). true: iptal (anahtarla imzalı hiçbir kod
    /// geçmez; sızıntı halinde, olağan geçiş beklenmez).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, long>> ChangeStatusAsync(string tenantId, string kid, bool revoke, string actor, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        await LockTenantKeysAsync(t, ct);
        var row = await KeyRowAsync(t, kid, ct);
        var target = revoke ? SigningKeyDto.Statuses.Revoked : SigningKeyDto.Statuses.Retired;
        if (row.Status == SigningKeyDto.Statuses.Revoked || row.Status == target)
        {
            return new Dictionary<string, long>();
        }

        // İptal edilen anahtarın özel kısmı da silinir: geri dönüşü yok.
        await t.ExecAsync($"""
            UPDATE signing_keys SET status=$2, is_signing=false, changed_at=$3, changed_by=$4{(revoke ? ", private_key=NULL" : "")} WHERE kid=$1
            """, ct, kid, target, time.GetUtcNow(), actor);
        var versions = await RepublishAllAsync(t, tenantId, revoke ? "signing-key-revoked" : "signing-key", ct);
        await t.CommitAsync(ct);
        return versions;
    }

    /// <summary>Biletin imzalı QR'ını üretir. Bilet listede etkin olmalı; haklar biletinkilerdir ve anahtarın kapsamını aşamaz.</summary>
    public async Task<SignedCodeResult> IssueAsync(string tenantId, string exhibitionId, string ticketId, SignedCodeRequest r, string actor,
        CancellationToken ct)
    {
        if (r.RevokePrevious is null)
        {
            throw new CloudRequestException(400,
                "revokePrevious zorunlu: yeniden basımda bu biletin önceki imzalı kodları geçersiz mi olsun (true), geçerli mi kalsın (false)?");
        }

        await using var t = await db.BeginAsync(tenantId, ct);
        await CloudStore.LockExhibitionAsync(t.Connection, t.Transaction, exhibitionId, ct);
        var tickets = await CloudStore.LoadTicketsAsync(t.Connection, t.Transaction, exhibitionId, ct);
        if (!tickets.TryGetValue(ticketId, out var ticket))
        {
            throw new CloudRequestException(404, "Bilet bulunamadı.");
        }

        if (ticket.Status != nameof(TicketStatus.Active))
        {
            throw new CloudRequestException(409, "İptal edilmiş bilete imzalı kod üretilmez.");
        }

        string kid, issuer, privateKey;
        string[] keyGroups, keyDays;
        await using (var k = t.Command("SELECT kid, issuer, private_key, gate_groups, days, not_after FROM signing_keys WHERE is_signing"))
        await using (var kr = await k.ExecuteReaderAsync(ct))
        {
            if (!await kr.ReadAsync(ct))
            {
                throw new CloudRequestException(409, "Bu firmanın üretimde kullanılan imza anahtarı yok. Önce anahtar oluşturun.");
            }

            (kid, issuer, privateKey, keyGroups, keyDays) = (kr.GetString(0), kr.GetString(1), kr.GetString(2), kr.GetFieldValue<string[]>(3),
                kr.GetFieldValue<string[]>(4));
            if (!kr.IsDBNull(5) && kr.GetFieldValue<DateTimeOffset>(5) <= time.GetUtcNow())
            {
                throw new CloudRequestException(409, "Üretim anahtarının süresi dolmuş; yeni anahtar oluşturup üretime alın.");
            }
        }

        if (keyGroups.Length > 0 && (ticket.GateGroups.Length == 0 || ticket.GateGroups.Any(g => !keyGroups.Contains(g))))
        {
            throw new CloudRequestException(409, "Biletin kapı grupları anahtarın kapsamını aşıyor.");
        }

        if (keyDays.Length > 0 && (ticket.ValidDays.Length == 0 || ticket.ValidDays.Any(d => !keyDays.Contains(d))))
        {
            throw new CloudRequestException(409, "Biletin günleri anahtarın kapsamını aşıyor.");
        }

        // Geçerlilik sonu: etkinliğin (veya biletin) son gününün bitişi, etkinliğin saat diliminde.
        string tz;
        string[] exDays;
        await using (var e = t.Command("SELECT time_zone, days FROM exhibitions WHERE exhibition_id=$1", exhibitionId))
        await using (var er = await e.ExecuteReaderAsync(ct))
        {
            await er.ReadAsync(ct);
            (tz, exDays) = (er.GetString(0), er.GetFieldValue<string[]>(1));
        }

        var lastDay = DateOnly.ParseExact((ticket.ValidDays.Length > 0 ? ticket.ValidDays : exDays).Max()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(tz);
        var endLocal = lastDay.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var end = new DateTimeOffset(endLocal, zone.GetUtcOffset(endLocal)).ToUniversalTime();
        var now = time.GetUtcNow();
        if (r.ValidUntil is { } vu)
        {
            if (vu <= now)
            {
                throw new CloudRequestException(400, "validUntil gelecekte olmalı.");
            }

            end = vu < end ? vu.ToUniversalTime() : end;
        }

        if (end <= now)
        {
            throw new CloudRequestException(409, "Biletin geçerli günü kalmadı.");
        }

        var revoked = new List<string>();
        if (r.RevokePrevious.Value)
        {
            await using var rv = t.Command("""
                UPDATE signed_codes SET revoked_at=$3, revoked_by=$4
                WHERE exhibition_id=$1 AND ticket_id=$2 AND revoked_at IS NULL AND expires_at > $3 RETURNING code_id
                """, exhibitionId, ticketId, now, actor);
            await using var rr = await rv.ExecuteReaderAsync(ct);
            while (await rr.ReadAsync(ct))
            {
                revoked.Add(rr.GetString(0));
            }
        }

        var codeId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(10));
        var claims = new SignedTicketClaims(SignedQr.ProfileVersion, issuer, SignedQr.DefaultAudience, tenantId, exhibitionId, ticketId, codeId,
            now.ToUnixTimeSeconds(), now.ToUnixTimeSeconds() - 60, end.ToUnixTimeSeconds(), ticket.ValidDays, ticket.GateGroups);
        string code;
        using (var ecdsa = SignedQr.ImportPrivateKey(protector.Unprotect(privateKey, Purpose)))
        {
            code = SignedQr.Sign(claims, kid, ecdsa);
        }

        await t.ExecAsync("""
            INSERT INTO signed_codes(tenant_id, code_id, exhibition_id, ticket_id, kid, issued_at, issued_by, expires_at)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8)
            """, ct, tenantId, codeId, exhibitionId, ticketId, kid, now, actor, end);

        long? version = null;
        if (revoked.Count > 0)
        {
            version = await CloudStore.NextVersionAsync(t.Connection, t.Transaction, exhibitionId, ct);
            await CloudStore.PublishAsync(t.Connection, t.Transaction, tenantId, exhibitionId, version.Value, "signed-code-reissue", now, ct);
        }

        await t.CommitAsync(ct);
        return new SignedCodeResult(code, codeId, ticketId, kid, end, revoked, version);
    }

    public async Task<IReadOnlyList<SignedCodeView>> ListCodesAsync(string tenantId, string exhibitionId, string ticketId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        await using var cmd = t.Command("""
            SELECT code_id, ticket_id, kid, issued_at, issued_by, expires_at, revoked_at, revoked_by FROM signed_codes
            WHERE exhibition_id=$1 AND ticket_id=$2 ORDER BY issued_at DESC
            """, exhibitionId, ticketId);
        var list = new List<SignedCodeView>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new SignedCodeView(r.GetString(0), r.GetString(1), r.GetString(2), r.GetFieldValue<DateTimeOffset>(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.GetFieldValue<DateTimeOffset>(5), Ts(r, 6), r.IsDBNull(7) ? null : r.GetString(7)));
        }

        return list;
    }

    /// <summary>Tek kodu iptal eder (bilet geçerli kalır). Yeni liste sürümüyle kutulara ulaşır.</summary>
    public async Task<long> RevokeCodeAsync(string tenantId, string exhibitionId, string codeId, string actor, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        await CloudStore.LockExhibitionAsync(t.Connection, t.Transaction, exhibitionId, ct);
        var now = time.GetUtcNow();
        var n = await t.ExecAsync("UPDATE signed_codes SET revoked_at=$3, revoked_by=$4 WHERE exhibition_id=$1 AND code_id=$2 AND revoked_at IS NULL",
            ct, exhibitionId, codeId, now, actor);
        if (n == 0)
        {
            throw new CloudRequestException(404, "Kod bulunamadı veya zaten iptal edilmiş.");
        }

        var version = await CloudStore.NextVersionAsync(t.Connection, t.Transaction, exhibitionId, ct);
        await CloudStore.PublishAsync(t.Connection, t.Transaction, tenantId, exhibitionId, version, "signed-code-revoke", now, ct);
        await t.CommitAsync(ct);
        return version;
    }

    /// <summary>Liste anlık görüntüsüne girecek açık anahtarlar (özel anahtar asla) ve etkinliğin iptal edilmiş kod kimlikleri.</summary>
    internal static async Task<(List<SigningKeyDto> Keys, List<string> RevokedCodes)> ForSnapshotAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        string exhibitionId, DateTimeOffset now, CancellationToken ct)
    {
        var keys = new List<SigningKeyDto>();
        // Süresi bitmiş anahtarlar yayından düşer, ama iptal edilmişler her zaman gider (sabit yapılandırmadaki aynı anahtarı da kapatır).
        await using (var cmd = new NpgsqlCommand("""
            SELECT kid, issuer, public_key, status, not_before, not_after, gate_groups, days FROM signing_keys
            WHERE status='revoked' OR not_after IS NULL OR not_after > $1 - interval '30 days'
            ORDER BY kid LIMIT $2
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue(now);
            cmd.Parameters.AddWithValue(MaxDistributedKeys);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                keys.Add(new SigningKeyDto(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), Ts(r, 4), Ts(r, 5),
                    r.GetFieldValue<string[]>(6), r.GetFieldValue<string[]>(7)));
            }
        }

        var revoked = new List<string>();
        await using (var cmd = new NpgsqlCommand(
            "SELECT code_id FROM signed_codes WHERE exhibition_id=$1 AND revoked_at IS NOT NULL AND expires_at > $2 ORDER BY code_id", conn, tx))
        {
            cmd.Parameters.AddWithValue(exhibitionId);
            cmd.Parameters.AddWithValue(now);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                revoked.Add(r.GetString(0));
            }
        }

        return (keys, revoked);
    }

    /// <summary>Anahtar değişikliği firmanın silinmemiş ve listesi olan bütün etkinliklerine yeni sürüm olarak gider.</summary>
    private async Task<IReadOnlyDictionary<string, long>> RepublishAllAsync(TenantTx t, string tenantId, string origin, CancellationToken ct)
    {
        var exhibitions = new List<string>();
        await using (var cmd = t.Command("""
            SELECT x.exhibition_id FROM exhibitions x
            WHERE x.purged_at IS NULL AND EXISTS (SELECT 1 FROM list_versions v WHERE v.exhibition_id = x.exhibition_id)
            ORDER BY x.exhibition_id
            """))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                exhibitions.Add(r.GetString(0));
            }
        }

        var versions = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var ex in exhibitions)
        {
            await CloudStore.LockExhibitionAsync(t.Connection, t.Transaction, ex, ct);
            var v = await CloudStore.NextVersionAsync(t.Connection, t.Transaction, ex, ct);
            await CloudStore.PublishAsync(t.Connection, t.Transaction, tenantId, ex, v, origin, time.GetUtcNow(), ct);
            versions[ex] = v;
        }

        return versions;
    }

    private static Task LockTenantKeysAsync(TenantTx t, CancellationToken ct) =>
        // Aynı firmada eşzamanlı anahtar değişiklikleri sıraya girer (tek üretim anahtarı kuralı).
        t.ScalarAsync("SELECT pg_advisory_xact_lock(hashtext('signing_keys:' || current_setting('turnike.tenant_id', true)))", ct);

    private static async Task<(string Status, bool Signing, bool CloudHeld)> KeyRowAsync(TenantTx t, string kid, CancellationToken ct)
    {
        await using var cmd = t.Command("SELECT status, is_signing, private_key IS NOT NULL FROM signing_keys WHERE kid=$1 FOR UPDATE", kid);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
        {
            throw new CloudRequestException(404, "Anahtar bulunamadı.");
        }

        return (r.GetString(0), r.GetBoolean(1), r.GetBoolean(2));
    }

    private static string[] Clean(IReadOnlyList<string>? values) =>
        (values ?? []).Select(v => v.Trim()).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static string[] CleanDays(IReadOnlyList<string>? values)
    {
        var days = Clean(values);
        foreach (var d in days)
        {
            if (!DateOnly.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                throw new CloudRequestException(400, $"'{d}' YYYY-AA-GG biçiminde değil.");
            }
        }

        return days;
    }

    private static string? Note(string? note) => string.IsNullOrWhiteSpace(note) ? null : note.Trim()[..Math.Min(note.Trim().Length, 500)];

    private static DateTimeOffset? Ts(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetFieldValue<DateTimeOffset>(i);
}
