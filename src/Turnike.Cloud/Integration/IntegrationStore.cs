using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using Turnike.Cloud.Data;
using Turnike.Core;
using Turnike.Core.Security;

namespace Turnike.Cloud.Integration;

/// <summary>Doğrulanmış kayıt firması istemcisi. <see cref="Exhibitions"/> null ise firmanın bütün etkinlikleri.</summary>
public sealed record IntegrationIdentity(string ClientId, string TenantId, string KeyId, IReadOnlyList<string>? Exhibitions)
{
    public bool CanAccess(string exhibitionId) => Exhibitions is null || Exhibitions.Contains(exhibitionId, StringComparer.Ordinal);
}

public sealed record IntegrationClientDto(string ClientId, string TenantId, string Name, IReadOnlyList<string>? Exhibitions,
    DateTimeOffset CreatedAt, string? CreatedBy, DateTimeOffset? DisabledAt, IReadOnlyList<IntegrationKeyDto> Keys);

public sealed record IntegrationKeyDto(string KeyId, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, DateTimeOffset? RevokedAt);

public sealed record CreateIntegrationRequest(string ClientId, string Name, List<string>? Exhibitions = null, string? TenantId = null);

/// <summary>Anahtar yalnız oluşturulduğu yanıtta görünür; saklanan biçim özetidir.</summary>
public sealed record IssuedIntegrationKey(string ClientId, string KeyId, string Key);

// ---- Kayıt firması sözleşmesi (Master 13.3) ----

public static class TicketOps
{
    public const string Upsert = "upsert";
    public const string Revoke = "revoke";
    public const string Reinstate = "reinstate";
}

/// <summary>Bilet işlemi sonucu. Durum: created, updated, revoked, reinstated, unchanged, stale, conflict, not_found, invalid.</summary>
public static class TicketOutcomes
{
    public const string Created = "created";
    public const string Updated = "updated";
    public const string Revoked = "revoked";
    public const string Reinstated = "reinstated";

    /// <summary>Aynı revizyon aynı içerikle tekrar geldi (mükerrer).</summary>
    public const string Unchanged = "unchanged";

    /// <summary>Daha eski revizyon: uygulanmadı, güncel revizyon döner.</summary>
    public const string Stale = "stale";

    /// <summary>Aynı revizyon farklı içerikle geldi veya QR kodu başka bilette.</summary>
    public const string Conflict = "conflict";

    public const string NotFound = "not_found";
    public const string Invalid = "invalid";
}

public sealed record TicketItem(
    string Op,
    string ExternalRef,
    long Revision,
    string? Code = null,
    List<string>? ValidDays = null,
    List<string>? GateGroups = null,
    string? Reason = null,
    DateTimeOffset? EffectiveAt = null);

public sealed record TicketBatchRequest(List<TicketItem> Items);

public sealed record TicketWriteResult(string ExternalRef, string Outcome, string? TicketId, long? Revision, string? Status, string? Error);

/// <summary>
/// İşlem sonucu ve dağıtım durumu. Değişiklik kabul edildiğinde yeni liste sürümü kısa bir bekleme ile yayımlanır
/// (<see cref="PendingListVersion"/>); sahaya ulaşıp ulaşmadığı <c>distribution</c> ve bilet sorgusunda ayrıca görünür.
/// </summary>
public sealed record TicketBatchResult(IReadOnlyList<TicketWriteResult> Items, long? PendingListVersion, long PublishedListVersion);

public sealed record TicketStatusDto(
    string ExternalRef,
    string TicketId,
    string Status,
    long? Revision,
    long ListVersion,
    bool Published,
    bool? ReachedAllEdges,
    string Presence,
    string? Evidence,
    int VerifiedEntries,
    int EstimatedEntries,
    int VerifiedExits,
    int EstimatedExits,
    LastDecisionDto? LastDecision,
    DateTimeOffset? LastSiteContact,
    double? DataAgeSeconds,
    DateTimeOffset GeneratedAt);

public sealed record LastDecisionDto(string LaneId, string Direction, string Outcome, string Reason, DateTimeOffset OccurredAt);

public sealed record DistributionDto(string ExhibitionId, long PublishedVersion, DateTimeOffset? PublishedAt, int TicketCount,
    DateTimeOffset? PublishPendingSince, IReadOnlyList<EdgeDistributionDto> Edges, DateTimeOffset GeneratedAt);

public sealed record EdgeDistributionDto(string EdgeId, long AppliedVersion, long DownloadedVersion, DateTimeOffset LastContact, double AgeSeconds, bool UpToDate);

public sealed record PassDto(long Seq, string EventId, string Type, string EdgeId, string? LaneId, string? Direction, string? TicketId,
    string? ExternalRef, string? Outcome, string? Reason, string? Result, DateTimeOffset OccurredAt, DateTimeOffset ReceivedAt);

public sealed record IncompleteStreamDto(string EdgeId, int Epoch, long ContiguousSeq, long MaxSeq);

/// <summary>
/// Geçişleri çekme sayfası. <see cref="Next"/> bir sonraki istekte <c>after</c> olarak verilir; kabul sırası işlem bitiş
/// sırasıyla aynı olduğundan geç işlenen olay atlanmaz. <see cref="IncompleteStreams"/> sahadan henüz ulaşmamış
/// olay aralığı olduğunu gösterir (veri eksikse sessizce tamam sayılmaz).
/// </summary>
public sealed record PassPage(IReadOnlyList<PassDto> Items, long Next, bool HasMore, IReadOnlyList<IncompleteStreamDto> IncompleteStreams);

/// <summary>Kayıt firması entegrasyonu: kimlik, tekrar güvenli bilet işlemleri ve sorgular (Master 13.3).</summary>
public sealed class IntegrationStore(CloudDb db, IOptions<CloudOptions> options, TimeProvider time)
{
    private const int MaxRefLength = 200;
    private const int MaxCodeLength = 512;
    private readonly IntegrationOptions _o = options.Value.Integration;

    // ------------------------------------------------------------ İstemci ve anahtar (firma yöneticisi)

    public async Task<(IntegrationClientDto Client, IssuedIntegrationKey Key)> CreateClientAsync(string tenantId, CreateIntegrationRequest r, string actor,
        CancellationToken ct)
    {
        Require(!string.IsNullOrWhiteSpace(r.ClientId) && r.ClientId.Length <= 64
            && r.ClientId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'), "clientId 1-64 karakter; harf, rakam, '-' veya '_' olmalı.");
        Require(!string.IsNullOrWhiteSpace(r.Name), "name zorunlu.");
        await using (var t = await db.BeginAsync(tenantId, ct))
        {
            foreach (var ex in r.Exhibitions ?? [])
            {
                Require(await t.ScalarAsync<long>("SELECT count(*) FROM exhibitions WHERE exhibition_id=$1", ct, ex) == 1, $"Etkinlik bulunamadı: {ex}");
            }
        }

        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO integration_clients(client_id, tenant_id, name, exhibitions, created_by) VALUES($1,$2,$3,$4,$5)", conn);
        cmd.Parameters.AddWithValue(r.ClientId);
        cmd.Parameters.AddWithValue(tenantId);
        cmd.Parameters.AddWithValue(r.Name);
        cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text,
            r.Exhibitions is { Count: > 0 } ? r.Exhibitions.ToArray() : DBNull.Value);
        cmd.Parameters.AddWithValue(actor);
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new CloudRequestException(409, "clientId kullanımda.");
        }

        var key = await IssueKeyAsync(tenantId, r.ClientId, ct);
        return ((await ClientsAsync(tenantId, ct)).Single(c => c.ClientId == r.ClientId), key);
    }

    /// <summary>Yeni anahtar (yenileme için eski anahtar ayrıca iptal edilene kadar ikisi de geçerlidir).</summary>
    public async Task<IssuedIntegrationKey> IssueKeyAsync(string tenantId, string clientId, CancellationToken ct)
    {
        await using var conn = await db.OpenDirectoryAsync(ct);
        await EnsureClientAsync(conn, tenantId, clientId, ct);
        var keyId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        var secret = Secrets.NewToken();
        await using var cmd = new NpgsqlCommand("INSERT INTO integration_keys(key_id, client_id, key_hash) VALUES($1,$2,$3)", conn);
        cmd.Parameters.AddWithValue(keyId);
        cmd.Parameters.AddWithValue(clientId);
        cmd.Parameters.AddWithValue(Secrets.HashToken(secret));
        await cmd.ExecuteNonQueryAsync(ct);
        return new IssuedIntegrationKey(clientId, keyId, $"tki_{keyId}_{secret}");
    }

    public async Task RevokeKeyAsync(string tenantId, string clientId, string keyId, CancellationToken ct)
    {
        await using var conn = await db.OpenDirectoryAsync(ct);
        await EnsureClientAsync(conn, tenantId, clientId, ct);
        await using var cmd = new NpgsqlCommand(
            "UPDATE integration_keys SET revoked_at=COALESCE(revoked_at, now()) WHERE key_id=$1 AND client_id=$2", conn);
        cmd.Parameters.AddWithValue(keyId);
        cmd.Parameters.AddWithValue(clientId);
        if (await cmd.ExecuteNonQueryAsync(ct) == 0)
        {
            throw new CloudRequestException(404, "Anahtar bulunamadı.");
        }
    }

    public async Task SetDisabledAsync(string tenantId, string clientId, bool disabled, CancellationToken ct)
    {
        await using var conn = await db.OpenDirectoryAsync(ct);
        await EnsureClientAsync(conn, tenantId, clientId, ct);
        await using var cmd = new NpgsqlCommand(
            "UPDATE integration_clients SET disabled_at = CASE WHEN $2 THEN COALESCE(disabled_at, now()) ELSE NULL END WHERE client_id=$1", conn);
        cmd.Parameters.AddWithValue(clientId);
        cmd.Parameters.AddWithValue(disabled);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<IntegrationClientDto>> ClientsAsync(string tenantId, CancellationToken ct)
    {
        await using var conn = await db.OpenDirectoryAsync(ct);
        var keys = new Dictionary<string, List<IntegrationKeyDto>>(StringComparer.Ordinal);
        await using (var k = new NpgsqlCommand("""
            SELECT k.client_id, k.key_id, k.created_at, k.last_used_at, k.revoked_at FROM integration_keys k
            JOIN integration_clients c ON c.client_id = k.client_id WHERE c.tenant_id=$1 ORDER BY k.created_at
            """, conn))
        {
            k.Parameters.AddWithValue(tenantId);
            await using var r = await k.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                (keys.TryGetValue(r.GetString(0), out var l) ? l : keys[r.GetString(0)] = []).Add(new IntegrationKeyDto(r.GetString(1),
                    r.GetFieldValue<DateTimeOffset>(2), r.IsDBNull(3) ? null : r.GetFieldValue<DateTimeOffset>(3),
                    r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4)));
            }
        }

        await using var cmd = new NpgsqlCommand("""
            SELECT client_id, tenant_id, name, exhibitions, created_at, created_by, disabled_at FROM integration_clients
            WHERE tenant_id=$1 ORDER BY client_id
            """, conn);
        cmd.Parameters.AddWithValue(tenantId);
        var list = new List<IntegrationClientDto>();
        await using var rr = await cmd.ExecuteReaderAsync(ct);
        while (await rr.ReadAsync(ct))
        {
            list.Add(new IntegrationClientDto(rr.GetString(0), rr.GetString(1), rr.GetString(2), rr.IsDBNull(3) ? null : rr.GetFieldValue<string[]>(3),
                rr.GetFieldValue<DateTimeOffset>(4), rr.IsDBNull(5) ? null : rr.GetString(5), rr.IsDBNull(6) ? null : rr.GetFieldValue<DateTimeOffset>(6),
                keys.GetValueOrDefault(rr.GetString(0)) ?? []));
        }

        return list;
    }

    /// <summary>Anahtar biçimi <c>tki_&lt;anahtar kimliği&gt;_&lt;gizli değer&gt;</c>. İptal edilmiş anahtar, kapalı istemci veya firma reddedilir.</summary>
    public async Task<IntegrationIdentity?> FindByKeyAsync(string? key, CancellationToken ct)
    {
        if (key is null || !key.StartsWith("tki_", StringComparison.Ordinal))
        {
            return null;
        }

        var rest = key[4..];
        var sep = rest.IndexOf('_', StringComparison.Ordinal);
        if (sep != 12)
        {
            return null;
        }

        var (keyId, secret) = (rest[..sep], rest[(sep + 1)..]);
        await using var conn = await db.OpenDirectoryAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT k.key_hash, c.client_id, c.tenant_id, c.exhibitions FROM integration_keys k
            JOIN integration_clients c ON c.client_id = k.client_id JOIN tenants t ON t.tenant_id = c.tenant_id
            WHERE k.key_id=$1 AND k.revoked_at IS NULL AND c.disabled_at IS NULL AND t.disabled_at IS NULL
            """, conn);
        cmd.Parameters.AddWithValue(keyId);
        IntegrationIdentity? identity = null;
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct) || !Secrets.FixedEquals(Secrets.HashToken(secret), r.GetString(0)))
            {
                return null;
            }

            identity = new IntegrationIdentity(r.GetString(1), r.GetString(2), keyId, r.IsDBNull(3) ? null : r.GetFieldValue<string[]>(3));
        }

        await using var touch = new NpgsqlCommand(
            "UPDATE integration_keys SET last_used_at=now() WHERE key_id=$1 AND (last_used_at IS NULL OR last_used_at < now() - interval '1 minute')", conn);
        touch.Parameters.AddWithValue(keyId);
        await touch.ExecuteNonQueryAsync(ct);
        return identity;
    }

    private static async Task EnsureClientAsync(NpgsqlConnection conn, string tenantId, string clientId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM integration_clients WHERE client_id=$1 AND tenant_id=$2", conn);
        cmd.Parameters.AddWithValue(clientId);
        cmd.Parameters.AddWithValue(tenantId);
        if (await cmd.ExecuteScalarAsync(ct) is null)
        {
            throw new CloudRequestException(404, "Entegrasyon bulunamadı.");
        }
    }

    // ------------------------------------------------------------ Tekrar güvenli yazma

    /// <summary>
    /// Aynı istek anahtarıyla aynı istek önceki sonucu alır; farklı içerik 409 üretir (Master 13.3). Anahtar satırı
    /// işlemin ilk adımında yazıldığından eşzamanlı ikinci istek birincinin bitmesini bekler ve onun sonucunu alır.
    /// </summary>
    public async Task<(int Status, string Body, bool Replayed)> IdempotentAsync(IntegrationIdentity who, string idempotencyKey, string requestHash,
        Func<TenantTx, Task<(int Status, object Body)>> action, CancellationToken ct)
    {
        Require(!string.IsNullOrWhiteSpace(idempotencyKey) && idempotencyKey.Length <= 200, "Idempotency-Key başlığı zorunlu (en çok 200 karakter).");
        await using var t = await db.BeginAsync(who.TenantId, ct);
        var inserted = await t.ExecAsync("""
            INSERT INTO integration_requests(tenant_id, client_id, idempotency_key, request_hash, status_code, response)
            VALUES($1,$2,$3,$4,0,'') ON CONFLICT(client_id, idempotency_key) DO NOTHING
            """, ct, who.TenantId, who.ClientId, idempotencyKey, requestHash);
        if (inserted == 0)
        {
            await using var q = t.Command("""
                SELECT request_hash, status_code, response, created_at FROM integration_requests WHERE client_id=$1 AND idempotency_key=$2
                """, who.ClientId, idempotencyKey);
            await using var r = await q.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            var expired = r.GetFieldValue<DateTimeOffset>(3) < time.GetUtcNow().AddHours(-_o.IdempotencyHours);
            if (!expired)
            {
                if (r.GetString(0) != requestHash)
                {
                    throw new CloudRequestException(409, "Bu Idempotency-Key farklı içerikli bir istekte kullanıldı.");
                }

                return (r.GetInt32(1), r.GetString(2), true);
            }

            await r.DisposeAsync();
            await t.ExecAsync("""
                UPDATE integration_requests SET request_hash=$3, status_code=0, response='', created_at=now()
                WHERE client_id=$1 AND idempotency_key=$2
                """, ct, who.ClientId, idempotencyKey, requestHash);
        }

        var (status, body) = await action(t);
        var json = JsonSerializer.Serialize(body, Json.Options);
        await t.ExecAsync("UPDATE integration_requests SET status_code=$3, response=$4 WHERE client_id=$1 AND idempotency_key=$2",
            ct, who.ClientId, idempotencyKey, status, json);
        await t.CommitAsync(ct);
        return (status, json, false);
    }

    public static string RequestHash(string method, string path, ReadOnlySpan<byte> body)
    {
        var head = Encoding.UTF8.GetBytes(method + " " + path + "\n");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(head);
        sha.AppendData(body);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    /// <summary>
    /// Bilet işlemlerini sırayla, tek işlemde uygular. Revizyon kuralları: yüksek revizyon uygulanır; aynı revizyon aynı
    /// içerikle mükerrerdir, farklı içerikle çakışmadır; düşük revizyon eskidir ve uygulanmaz. İptal edilmiş bilet
    /// güncellemeyle canlanmaz, açık "reinstate" gerekir. Dosyadan veya kiosktan gelen biletlere dokunulmaz.
    /// </summary>
    public async Task<TicketBatchResult> ApplyAsync(TenantTx t, IntegrationIdentity who, string exhibitionId, IReadOnlyList<TicketItem> items,
        CancellationToken ct)
    {
        Require(items.Count is > 0 && items.Count <= _o.MaxBatchSize, $"items 1-{_o.MaxBatchSize} öğe olmalı.");
        var (conn, tx) = (t.Connection, t.Transaction);
        await CloudStore.LockExhibitionAsync(conn, tx, exhibitionId, ct);
        var days = (await t.ScalarAsync<string[]>("SELECT days FROM exhibitions WHERE exhibition_id=$1", ct, exhibitionId))!.ToHashSet(StringComparer.Ordinal);
        var published = await t.ScalarAsync<long?>("SELECT max(version) FROM list_versions WHERE exhibition_id=$1", ct, exhibitionId) ?? 0;
        var pending = published + 1;
        var results = new List<TicketWriteResult>(items.Count);
        var changed = false;
        var now = time.GetUtcNow();

        foreach (var item in items)
        {
            var invalid = Validate(item, days, now);
            if (invalid is not null)
            {
                results.Add(new TicketWriteResult(item.ExternalRef ?? "", TicketOutcomes.Invalid, null, null, null, invalid));
                continue;
            }

            var current = await FindApiTicketAsync(t, who.ClientId, exhibitionId, item.ExternalRef!, ct);
            var result = await ApplyOneAsync(t, who, exhibitionId, item, current, pending, ct);
            changed |= result.Outcome is TicketOutcomes.Created or TicketOutcomes.Updated or TicketOutcomes.Revoked or TicketOutcomes.Reinstated;
            results.Add(result);
        }

        if (changed)
        {
            await t.ExecAsync("UPDATE exhibition_directory SET publish_requested_at = COALESCE(publish_requested_at, now()) WHERE exhibition_id=$1",
                ct, exhibitionId);
        }

        return new TicketBatchResult(results, changed ? pending : null, published);
    }

    private async Task<TicketWriteResult> ApplyOneAsync(TenantTx t, IntegrationIdentity who, string exhibitionId, TicketItem item, CloudTicket? cur,
        long pending, CancellationToken ct)
    {
        var (conn, tx) = (t.Connection, t.Transaction);
        TicketWriteResult Result(string outcome, CloudTicket? x, string? error = null) =>
            new(item.ExternalRef, outcome, x?.TicketId, x?.SourceRevision, x?.Status, error);

        if (cur is null)
        {
            if (item.Op != TicketOps.Upsert)
            {
                return Result(TicketOutcomes.NotFound, null, "Bu kaynakta böyle bir bilet yok.");
            }

            if (await CodeOwnerAsync(t, exhibitionId, item.Code!, null, ct) is not null)
            {
                return Result(TicketOutcomes.Conflict, null, "QR kodu bu etkinlikte başka bir bilette kullanılıyor.");
            }

            var created = new CloudTicket(Guid.NewGuid().ToString(), item.ExternalRef, item.Code!, nameof(TicketStatus.Active),
                SortedDays(item.ValidDays), SortedGroups(item.GateGroups), nameof(TicketSource.Api), who.ClientId, item.Revision);
            await CloudStore.UpsertTicketsAsync(conn, tx, who.TenantId, exhibitionId, [created], pending, ct);
            return Result(TicketOutcomes.Created, created);
        }

        var next = item.Op switch
        {
            TicketOps.Upsert => cur with { Code = item.Code!, ValidDays = SortedDays(item.ValidDays), GateGroups = SortedGroups(item.GateGroups) },
            TicketOps.Revoke => cur with { Status = nameof(TicketStatus.Revoked) },
            _ => cur with { Status = nameof(TicketStatus.Active) },
        };

        var revision = cur.SourceRevision ?? 0;
        if (item.Revision < revision)
        {
            return Result(TicketOutcomes.Stale, cur, $"Güncel revizyon {revision}.");
        }

        if (item.Revision == revision)
        {
            return next.SameContent(cur)
                ? Result(TicketOutcomes.Unchanged, cur)
                : Result(TicketOutcomes.Conflict, cur, $"Revizyon {revision} farklı içerikle zaten kullanıldı.");
        }

        if (next.Code != cur.Code && await CodeOwnerAsync(t, exhibitionId, next.Code, cur.TicketId, ct) is not null)
        {
            return Result(TicketOutcomes.Conflict, cur, "QR kodu bu etkinlikte başka bir bilette kullanılıyor.");
        }

        next = next with { SourceRevision = item.Revision };
        if (next.SameContent(cur))
        {
            // Yalnız revizyon ilerler; liste içeriği değişmediği için yeni sürüm gerekmez.
            await t.ExecAsync("UPDATE tickets SET source_revision=$3 WHERE exhibition_id=$1 AND ticket_id=$2", ct, exhibitionId, cur.TicketId, item.Revision);
            return Result(TicketOutcomes.Unchanged, next);
        }

        await CloudStore.UpsertTicketsAsync(conn, tx, who.TenantId, exhibitionId, [next], pending, ct);
        var outcome = item.Op switch
        {
            TicketOps.Revoke => TicketOutcomes.Revoked,
            TicketOps.Reinstate => TicketOutcomes.Reinstated,
            _ => TicketOutcomes.Updated,
        };
        return Result(outcome, next);
    }

    private string? Validate(TicketItem item, HashSet<string> exhibitionDays, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(item.ExternalRef) || item.ExternalRef.Length > MaxRefLength || item.ExternalRef.Any(char.IsControl))
        {
            return $"externalRef 1-{MaxRefLength} karakter olmalı ve kontrol karakteri içermemeli.";
        }

        if (item.Revision <= 0)
        {
            return "revision pozitif tam sayı olmalı (kaynak sistemin artan revizyonu).";
        }

        switch (item.Op)
        {
            case TicketOps.Upsert:
                if (string.IsNullOrEmpty(item.Code) || item.Code.Length > MaxCodeLength || item.Code.Any(char.IsControl))
                {
                    return $"code 1-{MaxCodeLength} karakter olmalı ve kontrol karakteri içermemeli.";
                }

                foreach (var d in item.ValidDays ?? [])
                {
                    if (!DateOnly.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    {
                        return $"'{d}' YYYY-AA-GG biçiminde değil.";
                    }

                    if (!exhibitionDays.Contains(d))
                    {
                        return $"'{d}' etkinlik günlerinden biri değil.";
                    }
                }

                if ((item.GateGroups?.Count ?? 0) > 32 || (item.GateGroups ?? []).Any(g => string.IsNullOrWhiteSpace(g) || g.Length > 64))
                {
                    return "gateGroups en çok 32 öğe, her biri 1-64 karakter olmalı.";
                }

                return null;
            case TicketOps.Revoke or TicketOps.Reinstate:
                if (string.IsNullOrWhiteSpace(item.Reason) || item.Reason.Length > 500)
                {
                    return "reason zorunlu (en çok 500 karakter).";
                }

                if (item.EffectiveAt is { } at && at > now.AddMinutes(1))
                {
                    return "İleri tarihli iptal V1'de desteklenmiyor; iptal anında yürürlüğe girer.";
                }

                return null;
            default:
                return "op 'upsert', 'revoke' veya 'reinstate' olmalı.";
        }
    }

    private static string[] SortedDays(List<string>? d) => (d ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static string[] SortedGroups(List<string>? g) => (g ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static async Task<CloudTicket?> FindApiTicketAsync(TenantTx t, string clientId, string exhibitionId, string externalRef, CancellationToken ct)
    {
        await using var cmd = t.Command("""
            SELECT ticket_id, external_ref, code, status, valid_days, gate_groups, source, source_ref, source_revision FROM tickets
            WHERE exhibition_id=$1 AND source='Api' AND source_ref=$2 AND external_ref=$3
            """, exhibitionId, clientId, externalRef);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)
            ? new CloudTicket(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetFieldValue<string[]>(4),
                r.GetFieldValue<string[]>(5), r.GetString(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetInt64(8))
            : null;
    }

    private static async Task<string?> CodeOwnerAsync(TenantTx t, string exhibitionId, string code, string? exceptTicketId, CancellationToken ct) =>
        (string?)await t.ScalarAsync("SELECT ticket_id FROM tickets WHERE exhibition_id=$1 AND code=$2 AND ticket_id IS DISTINCT FROM $3",
            ct, exhibitionId, code, (object?)exceptTicketId ?? DBNull.Value);

    // ------------------------------------------------------------ Sorgular

    public async Task<List<ExhibitionDto>> ExhibitionsAsync(IntegrationIdentity who, CloudStore store, CancellationToken ct) =>
        (await store.ExhibitionsAsync(who.TenantId, ct)).Where(e => who.CanAccess(e.ExhibitionId)).ToList();

    /// <summary>Son bilinen durum ve verinin yaşı (Master 13.3 "Örnek bulut cevabının anlamı").</summary>
    public async Task<TicketStatusDto> TicketAsync(IntegrationIdentity who, string exhibitionId, string externalRef, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(who.TenantId, ct);
        var ticket = await FindApiTicketAsync(t, who.ClientId, exhibitionId, externalRef, ct)
            ?? throw new CloudRequestException(404, "Bu kaynakta böyle bir bilet yok.");
        var listVersion = await t.ScalarAsync<long>("SELECT updated_version FROM tickets WHERE exhibition_id=$1 AND ticket_id=$2", ct,
            exhibitionId, ticket.TicketId);
        var published = await t.ScalarAsync<long?>("SELECT max(version) FROM list_versions WHERE exhibition_id=$1", ct, exhibitionId) ?? 0;

        string presence = "Unknown";
        string? evidence = null;
        int ve = 0, ee = 0, vx = 0, ex = 0;
        await using (var s = t.Command("""
            SELECT presence, evidence, verified_entries, estimated_entries, verified_exits, estimated_exits FROM ticket_state_view
            WHERE exhibition_id=$1 AND ticket_id=$2
            """, exhibitionId, ticket.TicketId))
        await using (var r = await s.ExecuteReaderAsync(ct))
        {
            if (await r.ReadAsync(ct))
            {
                (presence, evidence, ve, ee, vx, ex) = (r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5));
            }
            else
            {
                presence = nameof(Presence.Outside);
            }
        }

        LastDecisionDto? last = null;
        await using (var d = t.Command("""
            SELECT lane_id, direction, outcome, reason, occurred_at FROM decisions WHERE exhibition_id=$1 AND ticket_id=$2
            ORDER BY occurred_at DESC LIMIT 1
            """, exhibitionId, ticket.TicketId))
        await using (var r = await d.ExecuteReaderAsync(ct))
        {
            if (await r.ReadAsync(ct))
            {
                last = new LastDecisionDto(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetFieldValue<DateTimeOffset>(4));
            }
        }

        var edges = await EdgeStatusAsync(t, exhibitionId, ct);
        var lastContact = edges.Count == 0 ? (DateTimeOffset?)null : edges.Max(e => e.LastContact);
        var now = time.GetUtcNow();
        return new TicketStatusDto(ticket.ExternalRef!, ticket.TicketId, ticket.Status, ticket.SourceRevision, listVersion,
            published >= listVersion, edges.Count == 0 ? null : edges.All(e => e.AppliedVersion >= listVersion),
            presence, evidence, ve, ee, vx, ex, last, lastContact, lastContact is null ? null : (now - lastContact.Value).TotalSeconds, now);
    }

    public async Task<DistributionDto> DistributionAsync(IntegrationIdentity? who, string tenantId, string exhibitionId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        await EnsureExhibitionAsync(t, exhibitionId, ct);
        long version = 0;
        DateTimeOffset? at = null;
        var count = 0;
        await using (var v = t.Command("SELECT version, created_at, ticket_count FROM list_versions WHERE exhibition_id=$1 ORDER BY version DESC LIMIT 1",
            exhibitionId))
        await using (var r = await v.ExecuteReaderAsync(ct))
        {
            if (await r.ReadAsync(ct))
            {
                (version, at, count) = (r.GetInt64(0), r.GetFieldValue<DateTimeOffset>(1), r.GetInt32(2));
            }
        }

        var pendingSince = await t.ScalarAsync<DateTime?>("SELECT publish_requested_at FROM exhibition_directory WHERE exhibition_id=$1", ct, exhibitionId);
        var edges = await EdgeStatusAsync(t, exhibitionId, ct);
        var now = time.GetUtcNow();
        return new DistributionDto(exhibitionId, version, at, count, pendingSince is { } p ? new DateTimeOffset(p, TimeSpan.Zero) : null,
            edges.Select(e => e with { UpToDate = e.AppliedVersion >= version, AgeSeconds = (now - e.LastContact).TotalSeconds }).ToList(), now);
    }

    private static async Task<List<EdgeDistributionDto>> EdgeStatusAsync(TenantTx t, string exhibitionId, CancellationToken ct)
    {
        await using var cmd = t.Command("""
            SELECT edge_id, applied_version, downloaded_version, last_contact FROM edge_list_status WHERE exhibition_id=$1 ORDER BY edge_id
            """, exhibitionId);
        var list = new List<EdgeDistributionDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new EdgeDistributionDto(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetFieldValue<DateTimeOffset>(3), 0, false));
        }

        return list;
    }

    /// <summary>Geçişleri kabul sırasıyla çeker. Dış referans yalnız bu kaynağın biletleri için döner.</summary>
    public async Task<PassPage> PassesAsync(IntegrationIdentity who, string exhibitionId, long after, int limit, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, _o.MaxPassPage);
        await using var t = await db.BeginAsync(who.TenantId, ct);
        await EnsureExhibitionAsync(t, exhibitionId, ct);
        var items = new List<PassDto>();
        await using (var cmd = t.Command("""
            SELECT e.accept_seq, e.event_id, e.type, e.edge_id, e.occurred_at, e.received_at, e.payload,
                   CASE WHEN tk.source='Api' AND tk.source_ref=$4 THEN tk.external_ref END
            FROM events e
            LEFT JOIN tickets tk ON tk.exhibition_id = e.exhibition_id AND tk.ticket_id = (e.payload::jsonb ->> 'ticketId')
            WHERE e.exhibition_id=$1 AND e.accept_seq > $2 AND e.type IN ('decision','passage')
            ORDER BY e.accept_seq LIMIT $3
            """, exhibitionId, after, limit + 1, who.ClientId))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                using var doc = JsonDocument.Parse(r.GetString(6));
                var p = doc.RootElement;
                string? S(string n) => p.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                items.Add(new PassDto(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), S("laneId"), S("direction"), S("ticketId"),
                    r.IsDBNull(7) ? null : r.GetString(7), S("outcome"), S("reason"), S("result"),
                    r.GetFieldValue<DateTimeOffset>(4), r.GetFieldValue<DateTimeOffset>(5)));
            }
        }

        var hasMore = items.Count > limit;
        if (hasMore)
        {
            items.RemoveAt(items.Count - 1);
        }

        var gaps = new List<IncompleteStreamDto>();
        await using (var g = t.Command("""
            SELECT s.edge_id, s.epoch, s.contiguous_seq, max(e.seq) FROM edge_streams s
            JOIN events e ON e.edge_id = s.edge_id AND e.epoch = s.epoch
            WHERE e.exhibition_id=$1
            GROUP BY s.edge_id, s.epoch, s.contiguous_seq HAVING max(e.seq) > s.contiguous_seq
            """, exhibitionId))
        await using (var r = await g.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                gaps.Add(new IncompleteStreamDto(r.GetString(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3)));
            }
        }

        return new PassPage(items, items.Count > 0 ? items[^1].Seq : after, hasMore, gaps);
    }

    private static async Task EnsureExhibitionAsync(TenantTx t, string exhibitionId, CancellationToken ct)
    {
        if (await t.ScalarAsync("SELECT 1 FROM exhibitions WHERE exhibition_id=$1", ct, exhibitionId) is null)
        {
            throw new CloudRequestException(404, "Etkinlik bulunamadı.");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new CloudRequestException(400, message);
        }
    }
}
