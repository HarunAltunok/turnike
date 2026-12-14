using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using Turnike.Cloud.Data;
using Turnike.Core;

namespace Turnike.Cloud;

public sealed class RetentionOptions
{
    /// <summary>Süresi gelen etkinliklerin otomatik silinmesi (saatlik kontrol).</summary>
    public bool AutoPurge { get; set; } = true;

    public int CheckMinutes { get; set; } = 60;
}

public sealed record RetentionRequest(string? PurgeAfter, string? ApprovedBy, string? Note);

public sealed record PurgeRequest(string? Confirm);

public sealed record RetentionView(string ExhibitionId, string? PurgeAfter, string? ApprovedBy, string? Note, string LastDay,
    DateTimeOffset? PurgedAt, string? PurgedBy, JsonElement? Counts);

/// <summary>
/// KVKK veri yaşam döngüsü (Master 12.5). Etkinlik bitince kişiye bağlanabilecek veri silinir veya anonimleştirilir;
/// kimliksiz toplamlar (kapanış raporu) ve tamamlanma kanıtı kalır. Sabit bir yasal süre varsayılmaz: silme tarihi
/// ve onaylayan kişi etkinlik için yetkili tarafından girilir. Silinen veri geri getirilemez.
/// </summary>
public sealed class Retention(CloudDb db, ReportStore reports, TimeProvider time, ILogger<Retention> log)
{
    public const string PurgedMessage = "Bu etkinliğin kişisel verisi saklama süresi sonunda silindi.";

    /// <summary>Olay içeriğinde silmeden sonra kalan alanlar: kimliksiz hareket bilgisi.</summary>
    private static readonly string[] EventKeep =
        ["laneId", "direction", "outcome", "reason", "warnings", "result", "cause", "gateGroup", "onRestart", "outcomeOfCommand", "elapsedMs"];

    public async Task<RetentionView> ViewAsync(string tenantId, string exhibitionId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        await using var cmd = t.Command("""
            SELECT x.purge_after, x.retention_approved_by, x.retention_note, x.days, x.purged_at, x.purged_by, p.counts::text
            FROM exhibitions x LEFT JOIN exhibition_purges p ON p.exhibition_id = x.exhibition_id
            WHERE x.exhibition_id=$1
            """, exhibitionId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
        {
            throw new CloudRequestException(404, "Etkinlik bulunamadı.");
        }

        return new RetentionView(exhibitionId,
            r.IsDBNull(0) ? null : r.GetFieldValue<DateOnly>(0).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetFieldValue<string[]>(3).Max()!,
            r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4), r.IsDBNull(5) ? null : r.GetString(5),
            r.IsDBNull(6) ? null : JsonDocument.Parse(r.GetString(6)).RootElement.Clone());
    }

    /// <summary>Silme tarihi ve onaylayan. Tarih etkinliğin son gününden sonra olmalı.</summary>
    public async Task<RetentionView> SetAsync(string tenantId, string exhibitionId, RetentionRequest r, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(r.PurgeAfter, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new CloudRequestException(400, "purgeAfter yyyy-MM-dd biçiminde olmalı.");
        }

        if (string.IsNullOrWhiteSpace(r.ApprovedBy) || r.ApprovedBy.Length > 200 || r.Note is { Length: > 1000 })
        {
            throw new CloudRequestException(400, "Onaylayan kişi zorunlu (en fazla 200 karakter); not en fazla 1000 karakter.");
        }

        await using (var t = await db.BeginAsync(tenantId, ct))
        {
            await CloudStore.LockExhibitionAsync(t.Connection, t.Transaction, exhibitionId, ct);
            var days = (string[])(await t.ScalarAsync("SELECT days FROM exhibitions WHERE exhibition_id=$1", ct, exhibitionId))!;
            if (date <= DateOnly.ParseExact(days.Max()!, "yyyy-MM-dd", CultureInfo.InvariantCulture))
            {
                throw new CloudRequestException(400, "Silme tarihi etkinliğin son gününden sonra olmalı.");
            }

            await t.ExecAsync("UPDATE exhibitions SET purge_after=$2, retention_approved_by=$3, retention_note=$4 WHERE exhibition_id=$1", ct,
                exhibitionId, date, r.ApprovedBy.Trim(), string.IsNullOrWhiteSpace(r.Note) ? null : r.Note.Trim());
            await t.CommitAsync(ct);
        }

        return await ViewAsync(tenantId, exhibitionId, ct);
    }

    /// <summary>
    /// Kişiye bağlanabilecek veriyi siler, kimliksiz toplamları ve kanıtı bırakır. Etkinliğin son günü (kendi saat
    /// diliminde) bitmeden çalışmaz.
    /// </summary>
    public async Task<RetentionView> PurgeAsync(string tenantId, string exhibitionId, string actor, CancellationToken ct)
    {
        // Rapor silmeden önce, ayrı işlemde üretilir; silme işlemi etkinliği kilitler ve yeni veri kabulünü durdurur.
        var report = await reports.ReportAsync(tenantId, exhibitionId, ct);
        await using var t = await db.BeginAsync(tenantId, ct);
        await CloudStore.LockExhibitionAsync(t.Connection, t.Transaction, exhibitionId, ct);
        string tz;
        string[] days;
        string? approvedBy;
        await using (var cmd = t.Command("SELECT time_zone, days, retention_approved_by FROM exhibitions WHERE exhibition_id=$1", exhibitionId))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            await r.ReadAsync(ct);
            (tz, days, approvedBy) = (r.GetString(0), r.GetFieldValue<string[]>(1), r.IsDBNull(2) ? null : r.GetString(2));
        }

        var now = time.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(tz)).DateTime);
        if (today <= DateOnly.ParseExact(days.Max()!, "yyyy-MM-dd", CultureInfo.InvariantCulture))
        {
            throw new CloudRequestException(409, "Etkinlik bitmeden veri silinemez.");
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        async Task Run(string name, string sql)
        {
            counts[name] = await t.ExecAsync(sql, ct, exhibitionId);
        }

        await Run("ticketsDeleted", "DELETE FROM tickets WHERE exhibition_id=$1");
        await Run("ticketStatesDeleted", "DELETE FROM ticket_state_view WHERE exhibition_id=$1");
        await Run("signedCodesDeleted", "DELETE FROM signed_codes WHERE exhibition_id=$1");
        await Run("listSnapshotsCleared", "UPDATE list_versions SET snapshot='' WHERE exhibition_id=$1");
        await Run("importsCleared", "UPDATE imports SET result='{\"purged\":true}' WHERE exhibition_id=$1");
        await Run("decisionsUnlinked", "UPDATE decisions SET ticket_id=NULL WHERE exhibition_id=$1 AND ticket_id IS NOT NULL");
        await Run("reviewsCleared", "UPDATE review_items SET ref=NULL, detail='' WHERE exhibition_id=$1");
        await Run("eventConflictsDeleted",
            "DELETE FROM event_conflicts c USING events e WHERE e.event_id = c.event_id AND e.tenant_id = c.tenant_id AND e.exhibition_id=$1");
        await using (var cmd = t.Command("""
            UPDATE events SET payload = COALESCE((SELECT jsonb_object_agg(k, v) FROM jsonb_each(payload::jsonb) AS j(k, v) WHERE k = ANY($2)), '{}'::jsonb)::text
            WHERE exhibition_id=$1
            """, exhibitionId, EventKeep))
        {
            counts["eventsAnonymized"] = await cmd.ExecuteNonQueryAsync(ct);
        }

        await Run("webhookDeliveriesDeleted", "DELETE FROM webhook_deliveries WHERE exhibition_id=$1");
        await t.ExecAsync("UPDATE exhibitions SET purged_at=$2, purged_by=$3 WHERE exhibition_id=$1", ct, exhibitionId, now, actor);
        await t.ExecAsync("""
            INSERT INTO exhibition_purges(tenant_id, exhibition_id, purged_at, purged_by, approved_by, counts, report)
            VALUES($1,$2,$3,$4,$5,$6::jsonb,$7::jsonb)
            """, ct, tenantId, exhibitionId, now, actor, approvedBy, JsonSerializer.Serialize(counts, Json.Options),
            JsonSerializer.Serialize(report, Json.Options));
        await t.CommitAsync(ct);
        log.LogWarning("Etkinlik verisi silindi [{Tenant}] {Exhibition} ({Actor}): {Counts}", tenantId, exhibitionId, actor,
            JsonSerializer.Serialize(counts));
        return await ViewAsync(tenantId, exhibitionId, ct);
    }

    /// <summary>Silinmiş etkinliğin saklanan kapanış raporu (kimliksiz toplamlar).</summary>
    public async Task<string?> StoredReportAsync(string tenantId, string exhibitionId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        return await t.ScalarAsync<string>("SELECT report::text FROM exhibition_purges WHERE exhibition_id=$1", ct, exhibitionId);
    }

    /// <summary>Silme tarihi gelmiş etkinlikler (tüm firmalar).</summary>
    public async Task<int> PurgeDueAsync(CancellationToken ct)
    {
        var tenants = new List<string>();
        await using (var conn = await db.OpenDirectoryAsync(ct))
        await using (var cmd = new NpgsqlCommand("SELECT tenant_id FROM tenants ORDER BY tenant_id", conn))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                tenants.Add(r.GetString(0));
            }
        }

        var done = 0;
        foreach (var tenant in tenants)
        {
            var due = new List<(string Id, string Tz, DateOnly After)>();
            await using (var t = await db.BeginAsync(tenant, ct))
            await using (var cmd = t.Command("SELECT exhibition_id, time_zone, purge_after FROM exhibitions WHERE purge_after IS NOT NULL AND purged_at IS NULL"))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                while (await r.ReadAsync(ct))
                {
                    due.Add((r.GetString(0), r.GetString(1), r.GetFieldValue<DateOnly>(2)));
                }
            }

            foreach (var (id, tz, after) in due)
            {
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), TimeZoneInfo.FindSystemTimeZoneById(tz)).DateTime);
                if (today < after)
                {
                    continue;
                }

                try
                {
                    await PurgeAsync(tenant, id, "system:retention", ct);
                    done++;
                }
                catch (CloudRequestException e)
                {
                    log.LogError("Süresi gelen etkinlik silinemedi [{Tenant}] {Exhibition}: {Error}", tenant, id, e.Message);
                }
            }
        }

        return done;
    }
}

public sealed class RetentionService(Retention retention, IOptions<CloudOptions> options, TimeProvider time, ILogger<RetentionService> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value.Retention;
        if (!o.AutoPurge)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await retention.PurgeDueAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromMinutes(Math.Max(1, o.CheckMinutes)), time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                log.LogError(e, "Saklama süresi kontrolü başarısız.");
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(5), time, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}
