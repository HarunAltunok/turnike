using Npgsql;
using Turnike.Cloud.Data;
using Turnike.Cloud.Security;
using Turnike.Core;

namespace Turnike.Cloud;

public sealed record AuthorityLogEntry(string EdgeId, int Epoch, DateTimeOffset Since, string Source, string Actor, string? Reason);

public sealed record AuthorityView(AuthorityDto? Current, IReadOnlyList<AuthorityLogEntry> History);

public sealed record AssignAuthorityRequest(string EdgeId, string Reason);

/// <summary>
/// Etkinlik başına karar yetkisi ve dönemi (Master 2.2, 15.3). Kural: en yüksek dönem kazanır. Edge her eşitlemede
/// kendi dönemini bildirir; daha yüksek dönemi olan başka kutu varsa "superseded" yanıtı alır ve girişte karar
/// üretmeyi bırakır. Çevrimdışı devralmada yedek kutu daha yüksek dönemle gelir ve yetkiyi kendiliğinden alır;
/// çevrimiçi planlı devirde yetkili kişi yetkiyi yeni kutuya (dönem+1) atar.
/// </summary>
public sealed class AuthorityStore(CloudDb db, IdentityStore identity, TimeProvider time)
{
    /// <returns>Yetki kararı ve kalıcı bir değişiklik (yeni sahip/dönem veya inceleme kaydı) olup olmadığı.</returns>
    public async Task<(AuthorityDto Result, bool Changed)> ClaimAsync(EdgeIdentity edge, string exhibitionId, AuthorityClaim claim, CancellationToken ct)
    {
        var changed = false;
        var epoch = claim.Epoch;
        if (epoch <= 0)
        {
            throw new CloudRequestException(400, "Dönem pozitif olmalı.");
        }

        (string EdgeId, int Epoch)? predecessor = null;
        if (claim.TakeoverFrom is { } from)
        {
            var parts = from.Split(':');
            if (parts.Length != 2 || !int.TryParse(parts[1], out var pe) || pe >= epoch
                || (await identity.EdgesAsync(edge.TenantId, ct)).All(x => x.EdgeId != parts[0]))
            {
                throw new CloudRequestException(400, "Devralınan kutu bilgisi geçersiz.");
            }

            predecessor = (parts[0], pe);
        }

        await using var t = await db.BeginAsync(edge.TenantId, ct);
        await LockExhibitionAsync(t, exhibitionId, ct);
        var current = await CurrentAsync(t, exhibitionId, ct);
        var now = time.GetUtcNow();
        if (predecessor is { } p)
        {
            // Eski kutu buluta hiç ulaşamadıysa dönemi geçmişte yoktur; olaylarının kabulü için kaydedilir.
            await t.ExecAsync("""
                INSERT INTO authority_log(tenant_id, exhibition_id, edge_id, epoch, since, source, actor, reason)
                VALUES($1,$2,$3,$4,$5,'predecessor_reported',$6,NULL) ON CONFLICT(exhibition_id, epoch) DO NOTHING
                """, ct, t.TenantId, exhibitionId, p.EdgeId, p.Epoch, now, "edge:" + edge.EdgeId);
        }

        AuthorityDto result;
        if (current is null || epoch > current.Epoch)
        {
            var source = current is null ? "first_claim" : current.HolderEdgeId == edge.EdgeId ? "epoch_raised" : "takeover_claimed";
            // Çevrimdışı devralmada yetki sahadaki devralma anından başlar (bulutun öğrendiği andan değil); gelecek zaman kabul edilmez.
            var since = claim.TakeoverAt is { } at && at < now && (current is null || at > current.Since) ? at : now;
            await SetAsync(t, exhibitionId, edge.EdgeId, epoch, since, source, "edge:" + edge.EdgeId, null, ct);
            result = new AuthorityDto(exhibitionId, edge.EdgeId, epoch, since, AuthorityVerdicts.Holder);
            changed = true;
        }
        else if (current.HolderEdgeId == edge.EdgeId)
        {
            result = current with { Verdict = epoch == current.Epoch ? AuthorityVerdicts.Holder : AuthorityVerdicts.Adopt };
        }
        else
        {
            // Aynı veya düşük dönemle gelen ikinci kutu: yetki ilk sahibinde kalır (iki kutu aynı anda izin vermez).
            if (epoch == current.Epoch)
            {
                await ReviewAsync(t, exhibitionId, "authority_duplicate_epoch", $"{edge.EdgeId}:{epoch}",
                    $"{edge.EdgeId} kutusu {epoch} dönemiyle yetki istedi; yetki {current.HolderEdgeId} kutusunda.", ct);
                changed = true;
            }

            result = current with { Verdict = AuthorityVerdicts.Superseded };
        }

        await t.CommitAsync(ct);
        return (result, changed);
    }

    public async Task<AuthorityDto> AssignAsync(string tenantId, string exhibitionId, AssignAuthorityRequest r, string actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(r.Reason))
        {
            throw new CloudRequestException(400, "Devir gerekçesi zorunlu.");
        }

        var edges = await identity.EdgesAsync(tenantId, ct);
        if (edges.All(e => e.EdgeId != r.EdgeId || e.Revoked))
        {
            throw new CloudRequestException(400, "Edge bu firmaya kayıtlı ve etkin değil.");
        }

        await using var t = await db.BeginAsync(tenantId, ct);
        await LockExhibitionAsync(t, exhibitionId, ct);
        var current = await CurrentAsync(t, exhibitionId, ct);
        var epoch = (current?.Epoch ?? 0) + 1;
        var now = time.GetUtcNow();
        await SetAsync(t, exhibitionId, r.EdgeId, epoch, now, "assigned", actor, r.Reason, ct);
        await t.CommitAsync(ct);
        return new AuthorityDto(exhibitionId, r.EdgeId, epoch, now, AuthorityVerdicts.Holder);
    }

    public async Task<AuthorityView> ViewAsync(string tenantId, string exhibitionId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        await LockExhibitionAsync(t, exhibitionId, ct, forUpdate: false);
        var current = await CurrentAsync(t, exhibitionId, ct);
        var history = new List<AuthorityLogEntry>();
        await using var cmd = t.Command(
            "SELECT edge_id, epoch, since, source, actor, reason FROM authority_log WHERE exhibition_id=$1 ORDER BY epoch", exhibitionId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            history.Add(new AuthorityLogEntry(r.GetString(0), r.GetInt32(1), r.GetFieldValue<DateTimeOffset>(2), r.GetString(3), r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5)));
        }

        return new AuthorityView(current, history);
    }

    /// <summary>İşlem içinde etkinliğin yetki geçmişi (dönem → (kutu, başlangıç)).</summary>
    internal static async Task<SortedList<int, (string EdgeId, DateTimeOffset Since)>> HistoryAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, string exhibitionId, CancellationToken ct)
    {
        var list = new SortedList<int, (string, DateTimeOffset)>();
        await using var cmd = new NpgsqlCommand("SELECT epoch, edge_id, since FROM authority_log WHERE exhibition_id=$1", conn, tx);
        cmd.Parameters.AddWithValue(exhibitionId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list[r.GetInt32(0)] = (r.GetString(1), r.GetFieldValue<DateTimeOffset>(2));
        }

        return list;
    }

    internal static async Task ReviewAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, string exhibitionId, string kind,
        string? reference, string detail, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO review_items(tenant_id, exhibition_id, kind, ref, detail) VALUES($1,$2,$3,$4,$5)
            ON CONFLICT(exhibition_id, kind, ref) DO NOTHING
            """, conn, tx);
        cmd.Parameters.AddWithValue(tenantId);
        cmd.Parameters.AddWithValue(exhibitionId);
        cmd.Parameters.AddWithValue(kind);
        cmd.Parameters.AddWithValue((object?)reference ?? DBNull.Value);
        cmd.Parameters.AddWithValue(detail);
        if (await cmd.ExecuteNonQueryAsync(ct) == 1)
        {
            await Integration.WebhookOutbox.EnqueueOnceAsync(conn, tx, tenantId, "review.created", exhibitionId,
                new { kind, @ref = reference, detail }, DateTimeOffset.UtcNow, ct);
        }
    }

    private static Task ReviewAsync(TenantTx t, string exhibitionId, string kind, string? reference, string detail, CancellationToken ct) =>
        ReviewAsync(t.Connection, t.Transaction, t.TenantId, exhibitionId, kind, reference, detail, ct);

    private static async Task<AuthorityDto?> CurrentAsync(TenantTx t, string exhibitionId, CancellationToken ct)
    {
        await using var cmd = t.Command("SELECT edge_id, epoch, since FROM exhibition_authority WHERE exhibition_id=$1", exhibitionId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)
            ? new AuthorityDto(exhibitionId, r.GetString(0), r.GetInt32(1), r.GetFieldValue<DateTimeOffset>(2), AuthorityVerdicts.Holder)
            : null;
    }

    private static async Task SetAsync(TenantTx t, string exhibitionId, string edgeId, int epoch, DateTimeOffset now, string source,
        string actor, string? reason, CancellationToken ct)
    {
        await t.ExecAsync("""
            INSERT INTO exhibition_authority(tenant_id, exhibition_id, edge_id, epoch, since, source) VALUES($1,$2,$3,$4,$5,$6)
            ON CONFLICT(exhibition_id) DO UPDATE SET edge_id=excluded.edge_id, epoch=excluded.epoch, since=excluded.since, source=excluded.source
            """, ct, t.TenantId, exhibitionId, edgeId, epoch, now, source);
        await t.ExecAsync("""
            INSERT INTO authority_log(tenant_id, exhibition_id, edge_id, epoch, since, source, actor, reason) VALUES($1,$2,$3,$4,$5,$6,$7,$8)
            """, ct, t.TenantId, exhibitionId, edgeId, epoch, now, source, actor, reason);
        await Integration.WebhookOutbox.EnqueueOnceAsync(t.Connection, t.Transaction, t.TenantId, "authority.changed", exhibitionId,
            new { edgeId, epoch, since = now, source, reason }, now, ct);
    }

    private static async Task LockExhibitionAsync(TenantTx t, string exhibitionId, CancellationToken ct, bool forUpdate = true)
    {
        var sql = "SELECT 1 FROM exhibitions WHERE exhibition_id=$1" + (forUpdate ? " FOR UPDATE" : "");
        if (await t.ScalarAsync(sql, ct, exhibitionId) is null)
        {
            throw new CloudRequestException(404, "Etkinlik bulunamadı.");
        }
    }
}
