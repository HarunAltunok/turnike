using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Turnike.Cloud.Data;
using Turnike.Cloud.Security;
using Turnike.Core;

namespace Turnike.Cloud;

public sealed record CreateTenantRequest(string TenantId, string Name);

/// <summary>Firma, çağıranın kimliğinden çözülür; <see cref="TenantId"/> yalnız platform yöneticisi için okunur.</summary>
public sealed record CreateExhibitionRequest(
    string ExhibitionId,
    string Name,
    string TimeZone,
    List<string> Days,
    string ReentryMode = "Warn",
    int PendingGrantTimeoutMs = 8000,
    string? TenantId = null);

public sealed record ExhibitionDto(string ExhibitionId, string Name, string TimeZone, IReadOnlyList<string> Days, string ReentryMode,
    int PendingGrantTimeoutMs, long ListVersion, DateTimeOffset CreatedAt);

public sealed record ImportResult(
    bool Applied,
    bool DuplicateFile,
    long? Version,
    int DataLines,
    int Added,
    int Updated,
    int Unchanged,
    int Missing,
    int RevokedMissing,
    IReadOnlyList<ImportIssue> Issues);

public sealed record ExhibitionSummary(
    string ExhibitionId,
    long ListVersion,
    int Tickets,
    int KioskTickets,
    int RevokedTickets,
    int VerifiedEntries,
    int EstimatedEntries,
    int VerifiedExits,
    int EstimatedExits,
    int UniqueTicketsEntered,
    int InsideVerified,
    int InsideEstimated,
    int Uncertain,
    int Pending,
    IReadOnlyList<DecisionCountDto> Decisions,
    IReadOnlyList<EdgeStreamDto> Edges,
    DateTimeOffset GeneratedAt);

public sealed record TicketListItem(string TicketId, string? ExternalRef, string Status, string Source, string? SourceRef,
    IReadOnlyList<string> ValidDays, IReadOnlyList<string> GateGroups, string CodeHint);

public sealed record TicketPage(int Total, IReadOnlyList<TicketListItem> Items);

public sealed record ReviewItemDto(long Id, string Kind, string? Ref, string Detail, DateTimeOffset CreatedAt, DateTimeOffset? ResolvedAt, string? ResolvedBy);

public sealed record DecisionCountDto(string Outcome, string Reason, int Count);

public sealed record EdgeStreamDto(string EdgeId, int Epoch, long ContiguousSeq, long MaxSeq, long Received, DateTimeOffset? LastSeen, DateTimeOffset? LastEventAt);

public sealed class CloudRequestException(int statusCode, string error) : Exception(error)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// Bulut veri katmanı (PostgreSQL, ham SQL). İlk sürüm: firma, etkinlik, sürümlü tam liste, idempotent olay kabulü
/// ve olaylardan türeyen son bilinen bilet durumu. Panelin ve Edge'in veritabanına doğrudan erişimi yoktur.
/// </summary>
public sealed class CloudStore(CloudDb db, TimeProvider time)
{
    // ------------------------------------------------------------ Firma ve etkinlik

    public async Task CreateExhibitionAsync(string tenantId, CreateExhibitionRequest r, CancellationToken ct)
    {
        Require(!string.IsNullOrWhiteSpace(r.ExhibitionId), "exhibitionId zorunlu.");
        // Politika Edge'de çözümlenebilmeli; geçersiz saat dilimi veya gün burada reddedilir.
        var policy = new PolicyDto(r.TimeZone, r.Days, r.ReentryMode, r.PendingGrantTimeoutMs);
        try
        {
            _ = policy.ToPolicy(r.ExhibitionId);
        }
        catch (Exception e) when (e is FormatException or ArgumentException or TimeZoneNotFoundException)
        {
            throw new CloudRequestException(400, "Geçersiz politika: " + e.Message);
        }

        Require(r.PendingGrantTimeoutMs is >= 500 and <= 120_000, "pendingGrantTimeoutMs 500–120000 arası olmalı.");
        Require(r.ExhibitionId.Length <= 64 && r.ExhibitionId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'),
            "exhibitionId 1-64 karakter; harf, rakam, '-', '_' veya '.' olmalı.");
        await using var t = await db.BeginAsync(tenantId, ct);
        var conn = t.Connection;
        await using var cmd = new NpgsqlCommand("""
            WITH dir AS (INSERT INTO exhibition_directory(exhibition_id, tenant_id) VALUES($1,$2) RETURNING tenant_id, exhibition_id)
            INSERT INTO exhibitions(exhibition_id, tenant_id, name, time_zone, days, reentry_mode, pending_grant_timeout_ms)
            SELECT exhibition_id, tenant_id, $3,$4,$5,$6,$7 FROM dir
            """, conn, t.Transaction);
        cmd.Parameters.AddWithValue(r.ExhibitionId);
        cmd.Parameters.AddWithValue(tenantId);
        cmd.Parameters.AddWithValue(r.Name);
        cmd.Parameters.AddWithValue(r.TimeZone);
        cmd.Parameters.AddWithValue(r.Days.Order(StringComparer.Ordinal).ToArray());
        cmd.Parameters.AddWithValue(Enum.Parse<ReentryMode>(r.ReentryMode, true).ToString());
        cmd.Parameters.AddWithValue(r.PendingGrantTimeoutMs);
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
            await t.CommitAsync(ct);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new CloudRequestException(409, "Etkinlik kimliği kullanımda.");
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw new CloudRequestException(400, "Firma bulunamadı.");
        }
    }

    // ------------------------------------------------------------ Liste içe aktarma ve yayımlama

    /// <summary>
    /// CSV'den liste (Master 13.1). Dış referans kalıcı anahtardır; aynı referans aynı iç kimliği korur.
    /// Dosyada olmayan bilet ancak <paramref name="revokeMissing"/> açıkça verilirse iptal edilir.
    /// Aynı dosyanın yeniden yüklenmesi yeni sürüm veya bilet yaratmaz.
    /// </summary>
    public Task<ImportResult> ImportCsvAsync(string tenantId, string exhibitionId, string csv, bool dryRun, bool revokeMissing, string? actor, CancellationToken ct) =>
        ImportAsync(tenantId, exhibitionId, CsvTicketImport.Parse(csv), Encoding.UTF8.GetBytes(csv), dryRun, revokeMissing, actor, ct);

    /// <summary>Ayrıştırılmış önizlemeyi (CSV veya xlsx) uygular. Dosya özeti aynı dosyanın tekrarını tanır.</summary>
    public async Task<ImportResult> ImportAsync(string tenantId, string exhibitionId, ImportPreview preview, byte[] fileBytes, bool dryRun,
        bool revokeMissing, string? actor, CancellationToken ct)
    {
        var fileHash = Convert.ToHexStringLower(SHA256.HashData(fileBytes)) + (revokeMissing ? ":revoke" : "");

        await using var scope = await db.BeginAsync(tenantId, ct);
        var (conn, tx) = (scope.Connection, scope.Transaction);
        await LockExhibitionAsync(conn, tx, exhibitionId, ct);

        if (!dryRun)
        {
            await using var prev = new NpgsqlCommand("SELECT result FROM imports WHERE exhibition_id=$1 AND file_sha256=$2", conn, tx);
            prev.Parameters.AddWithValue(exhibitionId);
            prev.Parameters.AddWithValue(fileHash);
            if (await prev.ExecuteScalarAsync(ct) is string stored)
            {
                return Json.Deserialize<ImportResult>(stored) with { Applied = false, DuplicateFile = true };
            }
        }

        var existing = await LoadTicketsAsync(conn, tx, exhibitionId, ct);
        // Dosya yalnız kendi kaynağının (liste) biletlerini günceller; API ve kiosk kayıtları korunur (Master 13.1 adım 5).
        var byRef = existing.Values.Where(t => t.ExternalRef is not null && t.Source == nameof(TicketSource.List))
            .ToDictionary(t => t.ExternalRef!, StringComparer.Ordinal);
        var issues = preview.Issues.ToList();
        var final = new Dictionary<string, CloudTicket>(existing, StringComparer.Ordinal);
        var changed = new List<CloudTicket>();
        int added = 0, updated = 0, unchanged = 0;
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var row in preview.Rows)
        {
            var days = row.ValidDays.Order().Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();
            var groups = row.GateGroups.Order(StringComparer.Ordinal).ToArray();
            if (byRef.TryGetValue(row.ExternalRef, out var cur))
            {
                var next = cur with { Code = row.Code, Status = row.Status.ToString(), ValidDays = days, GateGroups = groups };
                seenIds.Add(cur.TicketId);
                if (next.SameContent(cur))
                {
                    unchanged++;
                    continue;
                }

                updated++;
                final[cur.TicketId] = next;
                changed.Add(next);
            }
            else
            {
                var t = new CloudTicket(Guid.NewGuid().ToString(), row.ExternalRef, row.Code, row.Status.ToString(), days, groups,
                    nameof(TicketSource.List));
                added++;
                final[t.TicketId] = t;
                changed.Add(t);
                seenIds.Add(t.TicketId);
            }
        }

        var missing = existing.Values.Where(t => t.Source == nameof(TicketSource.List) && !seenIds.Contains(t.TicketId)).ToList();
        var revokedMissing = 0;
        if (revokeMissing)
        {
            foreach (var m in missing.Where(m => m.Status != nameof(TicketStatus.Revoked)))
            {
                var r = m with { Status = nameof(TicketStatus.Revoked) };
                final[m.TicketId] = r;
                changed.Add(r);
                revokedMissing++;
            }
        }

        // Kod tekilliği bütün etkinlikte (kiosk biletleri dahil) korunmalı.
        var codes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in final.Values)
        {
            if (!codes.TryAdd(t.Code, t.TicketId))
            {
                issues.Add(new ImportIssue(0, IssueSeverity.Error, "CODE_CONFLICT_EXISTING",
                    $"Kod başka bir mevcut biletle çakışıyor (ref {t.ExternalRef ?? t.TicketId})."));
            }
        }

        var canApply = issues.All(i => i.Severity != IssueSeverity.Error) && preview.Rows.Count > 0;
        if (dryRun || !canApply)
        {
            return new ImportResult(false, false, null, preview.DataLines, added, updated, unchanged, missing.Count, revokedMissing, issues);
        }

        long? version = null;
        if (changed.Count > 0)
        {
            version = await NextVersionAsync(conn, tx, exhibitionId, ct);
            await UpsertTicketsAsync(conn, tx, tenantId, exhibitionId, changed, version.Value, ct);
            await PublishAsync(conn, tx, tenantId, exhibitionId, version.Value, preview.Format, time.GetUtcNow(), ct);
        }

        var result = new ImportResult(true, false, version, preview.DataLines, added, updated, unchanged, missing.Count, revokedMissing, issues);
        await using (var ins = new NpgsqlCommand(
            "INSERT INTO imports(tenant_id, exhibition_id, file_sha256, version, result, created_by) VALUES($5,$1,$2,$3,$4,$6)", conn, tx))
        {
            ins.Parameters.AddWithValue(exhibitionId);
            ins.Parameters.AddWithValue(fileHash);
            ins.Parameters.AddWithValue((object?)version ?? DBNull.Value);
            ins.Parameters.AddWithValue(Json.Serialize(result));
            ins.Parameters.AddWithValue(tenantId);
            ins.Parameters.AddWithValue((object?)actor ?? DBNull.Value);
            await ins.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<long> RevokeTicketAsync(string tenantId, string exhibitionId, string ticketId, CancellationToken ct)
    {
        await using var t0 = await db.BeginAsync(tenantId, ct);
        var (conn, tx) = (t0.Connection, t0.Transaction);
        await LockExhibitionAsync(conn, tx, exhibitionId, ct);
        var tickets = await LoadTicketsAsync(conn, tx, exhibitionId, ct);
        if (!tickets.TryGetValue(ticketId, out var t))
        {
            throw new CloudRequestException(404, "Bilet bulunamadı.");
        }

        var version = await NextVersionAsync(conn, tx, exhibitionId, ct);
        await UpsertTicketsAsync(conn, tx, tenantId, exhibitionId, [t with { Status = nameof(TicketStatus.Revoked) }], version, ct);
        await PublishAsync(conn, tx, tenantId, exhibitionId, version, "revoke", time.GetUtcNow(), ct);
        await Integration.WebhookOutbox.EnqueueOnceAsync(conn, tx, tenantId, "ticket.revoked", exhibitionId,
            new { ticketId, externalRef = t.ExternalRef, source = t.Source, version }, time.GetUtcNow(), ct);
        await tx.CommitAsync(ct);
        return version;
    }

    /// <summary>
    /// Edge için son yayımlanmış tam liste. <paramref name="known"/> aynıysa null (304). Edge'in bildirdiği sürüm
    /// uyguladığı sürümdür; dağıtım durumu (yayımlanan / indirilen / uygulanan) buradan izlenir (Master 13.1 adım 6).
    /// </summary>
    public async Task<string?> GetSnapshotAsync(string tenantId, string exhibitionId, long known, CancellationToken ct, string? edgeId = null)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        long version;
        string snapshot;
        await using (var cmd = t.Command("""
            SELECT version, snapshot FROM list_versions
            WHERE exhibition_id = $1 AND tenant_id = $2
            ORDER BY version DESC LIMIT 1
            """, exhibitionId, tenantId))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct))
            {
                throw new CloudRequestException(404, "Yayımlanmış liste yok.");
            }

            (version, snapshot) = (r.GetInt64(0), r.GetString(1));
            if (snapshot.Length == 0)
            {
                throw new CloudRequestException(410, Retention.PurgedMessage);
            }
        }

        if (edgeId is not null)
        {
            await t.ExecAsync("""
                INSERT INTO edge_list_status(tenant_id, edge_id, exhibition_id, applied_version, downloaded_version, last_contact)
                VALUES($1,$2,$3,$4,$5,$6)
                ON CONFLICT(edge_id, exhibition_id) DO UPDATE SET applied_version=excluded.applied_version,
                    downloaded_version=excluded.downloaded_version, last_contact=excluded.last_contact
                """, ct, tenantId, edgeId, exhibitionId, Math.Max(known, 0), version, time.GetUtcNow());
            await t.CommitAsync(ct);
        }

        return version == known ? null : snapshot;
    }

    // ------------------------------------------------------------ Olay kabulü

    /// <summary>
    /// İdempotent olay kabulü (Master 11.4). Her olay ayrı kayıt noktasında işlenir; kısmi başarı satır bazında döner.
    /// Yanıt ancak işlem kalıcı olarak işlendikten sonra gider.
    /// </summary>
    public async Task<IngestResponse> IngestAsync(EdgeIdentity edge, IngestRequest request, CancellationToken ct)
    {
        Require(request.SchemaVersion == Schema.Version, $"Desteklenmeyen şema {request.SchemaVersion}.");
        if (request.EdgeId != edge.EdgeId)
        {
            throw new CloudRequestException(403, "Gönderen Edge kimliği anahtarla eşleşmiyor.");
        }

        var results = new List<IngestItemResult>(request.Events.Count);
        await using var t = await db.BeginAsync(edge.TenantId, ct);
        var (conn, tx) = (t.Connection, t.Transaction);
        var allowedExhibitions = await TenantExhibitionsAsync(conn, tx, edge.TenantId, ct);
        var publishFor = new HashSet<string>(StringComparer.Ordinal);
        var streams = new HashSet<(string EdgeId, int Epoch)>();
        var histories = new Dictionary<string, SortedList<int, (string EdgeId, DateTimeOffset Since)>>(StringComparer.Ordinal);
        var outbox = await Integration.WebhookOutbox.LoadAsync(conn, tx, edge.TenantId, ct);
        var accepted = new List<string>();

        async Task<SortedList<int, (string EdgeId, DateTimeOffset Since)>> History(string exhibitionId)
        {
            if (!histories.TryGetValue(exhibitionId, out var h))
            {
                histories[exhibitionId] = h = await AuthorityStore.HistoryAsync(conn, tx, exhibitionId, ct);
            }

            return h;
        }

        foreach (var e in request.Events.OrderBy(e => e.EdgeId, StringComparer.Ordinal).ThenBy(e => e.Epoch).ThenBy(e => e.Seq))
        {
            if (!allowedExhibitions.Contains(e.ExhibitionId) || e.Seq <= 0 || e.Epoch <= 0 || string.IsNullOrEmpty(e.EventId))
            {
                results.Add(new IngestItemResult(e.EventId, e.Seq, IngestStatus.Rejected, "Kapsam dışı veya geçersiz olay."));
                continue;
            }

            var history = await History(e.ExhibitionId);
            if (e.EdgeId != edge.EdgeId)
            {
                // Başka kutunun olayı yalnız onu devralan güncel yetkili tarafından, özgün kimliğiyle iletilebilir.
                var relay = history.Count > 0 && history.Values[^1].EdgeId == edge.EdgeId && history.Keys[^1] > e.Epoch
                    && history.TryGetValue(e.Epoch, out var src) && src.EdgeId == e.EdgeId;
                if (!relay)
                {
                    results.Add(new IngestItemResult(e.EventId, e.Seq, IngestStatus.Rejected, "Başka kutunun olayı; devralma kaydı yok."));
                    continue;
                }
            }

            if (e.Type == EventTypes.Decision && history.Count > 0 && e.Epoch < history.Keys[^1])
            {
                // Yetki devrinden sonra eski dönemde verilmiş karar: gerçekleşmiş olay olarak kabul, ama incelemeye.
                var next = history.Keys.FirstOrDefault(k => k > e.Epoch);
                if (next > 0 && e.OccurredAt > history[next].Since)
                {
                    await AuthorityStore.ReviewAsync(conn, tx, edge.TenantId, e.ExhibitionId, "authority_overlap", $"{e.EdgeId}:{e.Epoch}",
                        $"{e.EdgeId} kutusu {e.Epoch}. dönemde, yetki {history[next].EdgeId} kutusuna geçtikten sonra ({history[next].Since:u}) karar verdi; ilk örnek {e.OccurredAt:u}.", ct);
                }
            }

            streams.Add((e.EdgeId, e.Epoch));
            await using (var sp = new NpgsqlCommand("SAVEPOINT ev", conn, tx))
            {
                await sp.ExecuteNonQueryAsync(ct);
            }

            try
            {
                var status = await InsertEventAsync(conn, tx, edge.TenantId, e, ct);
                if (status == IngestStatus.Accepted)
                {
                    if (await ProjectAsync(conn, tx, edge.TenantId, e, ct))
                    {
                        publishFor.Add(e.ExhibitionId);
                    }

                    if (!outbox.IsEmpty)
                    {
                        await EnqueueEventWebhookAsync(outbox, conn, tx, e, ct);
                    }
                }

                results.Add(new IngestItemResult(e.EventId, e.Seq, status, null));
                await using var rel = new NpgsqlCommand("RELEASE SAVEPOINT ev", conn, tx);
                await rel.ExecuteNonQueryAsync(ct);
                if (status == IngestStatus.Accepted)
                {
                    accepted.Add(e.EventId);
                }
            }
            catch (Exception ex) when (ex is PostgresException or JsonException or FormatException or KeyNotFoundException)
            {
                await using var rb = new NpgsqlCommand("ROLLBACK TO SAVEPOINT ev", conn, tx);
                await rb.ExecuteNonQueryAsync(ct);
                results.Add(new IngestItemResult(e.EventId, e.Seq, IngestStatus.Rejected, ex.Message));
            }
        }

        // Çevrimdışı oluşturulan kiosk biletleri bir sonraki sürümde dağıtıma girer (Master 11.3 K17 örneği).
        foreach (var ex in publishFor)
        {
            await LockExhibitionAsync(conn, tx, ex, ct);
            var v = await NextVersionAsync(conn, tx, ex, ct);
            await PublishAsync(conn, tx, edge.TenantId, ex, v, "kiosk", time.GetUtcNow(), ct);
        }

        long contiguous = 0;
        foreach (var (streamEdge, epoch) in streams.OrderBy(x => x.EdgeId == edge.EdgeId).ThenBy(x => x.Epoch))
        {
            // Dönen değer çağıranın en yüksek dönemli kendi akışınındır (sıralamada sonda).
            contiguous = await AdvanceStreamAsync(conn, tx, edge.TenantId, streamEdge, epoch, ct);
        }

        // Kabul sırası en sonda, sayaç satırı kilitlenerek verilir: sıra işlem bitiş sırasıyla aynıdır, böylece
        // geçişleri çeken istemcinin devam konumu sonradan işlenen bir olayı atlamaz (Master 13.3).
        if (accepted.Count > 0)
        {
            await AssignAcceptOrderAsync(conn, tx, edge.TenantId, accepted, ct);
        }

        await tx.CommitAsync(ct);
        return new IngestResponse(results, contiguous);
    }

    private static async Task AssignAcceptOrderAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, List<string> eventIds, CancellationToken ct)
    {
        long last;
        await using (var counter = new NpgsqlCommand("""
            INSERT INTO accept_counters(tenant_id, last_seq) VALUES($1,$2)
            ON CONFLICT(tenant_id) DO UPDATE SET last_seq = accept_counters.last_seq + excluded.last_seq
            RETURNING last_seq
            """, conn, tx))
        {
            counter.Parameters.AddWithValue(tenantId);
            counter.Parameters.AddWithValue((long)eventIds.Count);
            last = (long)(await counter.ExecuteScalarAsync(ct))!;
        }

        await using var set = new NpgsqlCommand("""
            UPDATE events e SET accept_seq = $2 + o.ord
            FROM unnest($3::text[]) WITH ORDINALITY AS o(id, ord)
            WHERE e.tenant_id = $1 AND e.event_id = o.id
            """, conn, tx);
        set.Parameters.AddWithValue(tenantId);
        set.Parameters.AddWithValue(last - eventIds.Count);
        set.Parameters.AddWithValue(eventIds.ToArray());
        await set.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Kabul edilen saha olayından dış bildirim: geçiş kararı, fiziksel geçiş ve kioskta üretilen bilet.</summary>
    private static async Task EnqueueEventWebhookAsync(Integration.WebhookOutbox outbox, NpgsqlConnection conn, NpgsqlTransaction tx, EdgeEventDto e,
        CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(e.Payload);
        var p = doc.RootElement;
        string? Str(string name) => p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        async Task<string?> ExternalRef(string? ticketId)
        {
            if (ticketId is null)
            {
                return null;
            }

            await using var q = new NpgsqlCommand("SELECT external_ref FROM tickets WHERE exhibition_id=$1 AND ticket_id=$2", conn, tx);
            q.Parameters.AddWithValue(e.ExhibitionId);
            q.Parameters.AddWithValue(ticketId);
            return await q.ExecuteScalarAsync(ct) as string;
        }

        switch (e.Type)
        {
            case EventTypes.Decision:
                await outbox.EnqueueAsync(conn, tx, "pass.decision", e.ExhibitionId, new
                {
                    eventId = e.EventId, edgeId = e.EdgeId, laneId = Str("laneId"), direction = Str("direction"), ticketId = Str("ticketId"),
                    externalRef = await ExternalRef(Str("ticketId")), outcome = Str("outcome"), reason = Str("reason"), occurredAt = e.OccurredAt,
                }, e.OccurredAt, ct);
                break;
            case EventTypes.Passage:
                await outbox.EnqueueAsync(conn, tx, "pass.passage", e.ExhibitionId, new
                {
                    eventId = e.EventId, edgeId = e.EdgeId, laneId = Str("laneId"), direction = Str("direction"), ticketId = Str("ticketId"),
                    externalRef = await ExternalRef(Str("ticketId")), result = Str("result"), occurredAt = e.OccurredAt,
                }, e.OccurredAt, ct);
                break;
            case EventTypes.TicketIssued:
                var t = p.GetProperty("ticket").Deserialize<TicketDto>(Json.Options)!;
                // Kod yalnız kioskta üretilen bilet için kayıt firmasına iletilir (eşleme ve baskı için gerekli).
                await outbox.EnqueueAsync(conn, tx, "ticket.issued", e.ExhibitionId, new
                {
                    eventId = e.EventId, edgeId = e.EdgeId, ticketId = t.TicketId, code = t.Code, validDays = t.ValidDays, gateGroups = t.GateGroups,
                    source = t.Source, occurredAt = e.OccurredAt,
                }, e.OccurredAt, ct);
                break;
        }
    }

    private async Task<string> InsertEventAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, EdgeEventDto e, CancellationToken ct)
    {
        await using (var ins = new NpgsqlCommand("""
            INSERT INTO events(tenant_id, event_id, edge_id, epoch, seq, type, exhibition_id, occurred_at, payload)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9) ON CONFLICT DO NOTHING
            """, conn, tx))
        {
            ins.Parameters.AddWithValue(tenantId);
            ins.Parameters.AddWithValue(e.EventId);
            ins.Parameters.AddWithValue(e.EdgeId);
            ins.Parameters.AddWithValue(e.Epoch);
            ins.Parameters.AddWithValue(e.Seq);
            ins.Parameters.AddWithValue(e.Type);
            ins.Parameters.AddWithValue(e.ExhibitionId);
            ins.Parameters.AddWithValue(e.OccurredAt.ToUniversalTime());
            ins.Parameters.AddWithValue(e.Payload);
            if (await ins.ExecuteNonQueryAsync(ct) == 1)
            {
                return IngestStatus.Accepted;
            }
        }

        // Aynı kimlik veya aynı (edge, dönem, sıra) zaten var: içerik aynıysa tekrar, değilse çakışma.
        await using var sel = new NpgsqlCommand("""
            SELECT event_id, seq, type, payload, edge_id FROM events
            WHERE (tenant_id=$1 AND event_id=$2) OR (edge_id=$3 AND epoch=$4 AND seq=$5)
            """, conn, tx);
        sel.Parameters.AddWithValue(tenantId);
        sel.Parameters.AddWithValue(e.EventId);
        sel.Parameters.AddWithValue(e.EdgeId);
        sel.Parameters.AddWithValue(e.Epoch);
        sel.Parameters.AddWithValue(e.Seq);
        var same = true;
        var found = false;
        await using (var r = await sel.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                found = true;
                same &= r.GetString(0) == e.EventId && r.GetInt64(1) == e.Seq && r.GetString(2) == e.Type
                    && r.GetString(3) == e.Payload && r.GetString(4) == e.EdgeId;
            }
        }

        if (found && same)
        {
            return IngestStatus.Duplicate;
        }

        await using var conflict = new NpgsqlCommand(
            "INSERT INTO event_conflicts(tenant_id, event_id, edge_id, seq, payload, note) VALUES($1,$2,$3,$4,$5,$6)", conn, tx);
        conflict.Parameters.AddWithValue(tenantId);
        conflict.Parameters.AddWithValue(e.EventId);
        conflict.Parameters.AddWithValue(e.EdgeId);
        conflict.Parameters.AddWithValue(e.Seq);
        conflict.Parameters.AddWithValue(e.Payload);
        conflict.Parameters.AddWithValue("Aynı olay kimliği veya sırası farklı içerikle geldi; önceki kayıt korunuyor.");
        await conflict.ExecuteNonQueryAsync(ct);
        return IngestStatus.Conflict;
    }

    /// <summary>Kabul edilen olaydan okuma modellerini günceller. Kiosk bileti eklendiyse true döner.</summary>
    private static async Task<bool> ProjectAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, EdgeEventDto e, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(e.Payload);
        var p = doc.RootElement;
        switch (e.Type)
        {
            case EventTypes.Decision:
            {
                await using var cmd = new NpgsqlCommand("""
                    INSERT INTO decisions(tenant_id, exhibition_id, attempt_id, lane_id, direction, ticket_id, outcome, reason, occurred_at)
                    VALUES($9,$1,$2,$3,$4,$5,$6,$7,$8) ON CONFLICT DO NOTHING
                    """, conn, tx);
                cmd.Parameters.AddWithValue(e.ExhibitionId);
                cmd.Parameters.AddWithValue(p.GetProperty("attemptId").GetString()!);
                cmd.Parameters.AddWithValue(p.GetProperty("laneId").GetString()!);
                cmd.Parameters.AddWithValue(p.GetProperty("direction").GetString()!);
                cmd.Parameters.AddWithValue((object?)p.GetProperty("ticketId").GetString() ?? DBNull.Value);
                cmd.Parameters.AddWithValue(p.GetProperty("outcome").GetString()!);
                cmd.Parameters.AddWithValue(p.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString()! : "Unspecified");
                cmd.Parameters.AddWithValue(e.OccurredAt.ToUniversalTime());
                cmd.Parameters.AddWithValue(tenantId);
                await cmd.ExecuteNonQueryAsync(ct);
                await ProjectStateAsync(conn, tx, tenantId, e.ExhibitionId, p, ct);
                return false;
            }

            case EventTypes.GrantCancelled:
            {
                if (p.TryGetProperty("attemptId", out var a) && a.ValueKind == JsonValueKind.String
                    && p.GetProperty("cause").GetString() is "deadline_exceeded" or "command_not_applied")
                {
                    // İzin kapıya ulaşmadı: karar sayımı Edge'deki son halle aynı olsun.
                    await using var cmd = new NpgsqlCommand(
                        "UPDATE decisions SET outcome='Deny', reason=$3 WHERE exhibition_id=$1 AND attempt_id=$2", conn, tx);
                    cmd.Parameters.AddWithValue(e.ExhibitionId);
                    cmd.Parameters.AddWithValue(a.GetString()!);
                    cmd.Parameters.AddWithValue(p.GetProperty("cause").GetString() == "deadline_exceeded"
                        ? nameof(Reason.DeadlineExceeded) : nameof(Reason.GateCommandFailed));
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                await ProjectStateAsync(conn, tx, tenantId, e.ExhibitionId, p, ct);
                return false;
            }

            case EventTypes.Passage or EventTypes.GrantExpired:
                await ProjectStateAsync(conn, tx, tenantId, e.ExhibitionId, p, ct);
                return false;

            case EventTypes.TicketIssued:
            {
                var t = p.GetProperty("ticket").Deserialize<TicketDto>(Json.Options)!;
                await using (var clash = new NpgsqlCommand(
                    "SELECT ticket_id FROM tickets WHERE exhibition_id=$1 AND code=$2 AND ticket_id<>$3", conn, tx))
                {
                    clash.Parameters.AddWithValue(e.ExhibitionId);
                    clash.Parameters.AddWithValue(t.Code);
                    clash.Parameters.AddWithValue(t.TicketId);
                    if (await clash.ExecuteScalarAsync(ct) is string other)
                    {
                        // Olay kabul edilir (kuyruk tıkanmasın) ama bilet dağıtıma girmez; çakışma incelemeye düşer.
                        await using var c = new NpgsqlCommand(
                            "INSERT INTO event_conflicts(tenant_id, event_id, edge_id, seq, payload, note) VALUES($1,$2,$3,$4,$5,$6)", conn, tx);
                        c.Parameters.AddWithValue(tenantId);
                        c.Parameters.AddWithValue(e.EventId);
                        c.Parameters.AddWithValue(e.EdgeId);
                        c.Parameters.AddWithValue(e.Seq);
                        c.Parameters.AddWithValue(e.Payload);
                        c.Parameters.AddWithValue($"Kiosk bileti kodu mevcut {other} biletiyle çakışıyor.");
                        await c.ExecuteNonQueryAsync(ct);
                        return false;
                    }
                }

                await using var cmd = new NpgsqlCommand("""
                    INSERT INTO tickets(tenant_id, exhibition_id, ticket_id, external_ref, code, status, valid_days, gate_groups, source, updated_version)
                    VALUES($8,$1,$2,NULL,$3,$4,$5,$6,$7,0) ON CONFLICT(exhibition_id, ticket_id) DO NOTHING
                    """, conn, tx);
                cmd.Parameters.AddWithValue(e.ExhibitionId);
                cmd.Parameters.AddWithValue(t.TicketId);
                cmd.Parameters.AddWithValue(t.Code);
                cmd.Parameters.AddWithValue(t.Status);
                cmd.Parameters.AddWithValue(t.ValidDays.ToArray());
                cmd.Parameters.AddWithValue(t.GateGroups.ToArray());
                cmd.Parameters.AddWithValue(nameof(TicketSource.Kiosk));
                cmd.Parameters.AddWithValue(tenantId);
                await cmd.ExecuteNonQueryAsync(ct);
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>Son bilinen durum: yalnız daha yüksek revizyon kazanır (geç veya tekrar gelen olay geri götürmez).</summary>
    private static async Task ProjectStateAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, string exhibitionId, JsonElement p, CancellationToken ct)
    {
        if (!p.TryGetProperty("state", out var s) || s.ValueKind != JsonValueKind.Object
            || !p.TryGetProperty("ticketId", out var tid) || tid.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var st = s.Deserialize<TicketStateDto>(Json.Options)!;
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO ticket_state_view(tenant_id, exhibition_id, ticket_id, presence, evidence, revision, verified_entries, estimated_entries, verified_exits, estimated_exits)
            VALUES($10,$1,$2,$3,$4,$5,$6,$7,$8,$9)
            ON CONFLICT(exhibition_id, ticket_id) DO UPDATE SET presence=excluded.presence, evidence=excluded.evidence, revision=excluded.revision,
                verified_entries=excluded.verified_entries, estimated_entries=excluded.estimated_entries,
                verified_exits=excluded.verified_exits, estimated_exits=excluded.estimated_exits
            WHERE ticket_state_view.revision < excluded.revision
            """, conn, tx);
        cmd.Parameters.AddWithValue(exhibitionId);
        cmd.Parameters.AddWithValue(tid.GetString()!);
        cmd.Parameters.AddWithValue(st.Presence.ToString());
        cmd.Parameters.AddWithValue(st.Evidence.ToString());
        cmd.Parameters.AddWithValue(st.Revision);
        cmd.Parameters.AddWithValue(st.VerifiedEntries);
        cmd.Parameters.AddWithValue(st.EstimatedEntries);
        cmd.Parameters.AddWithValue(st.VerifiedExits);
        cmd.Parameters.AddWithValue(st.EstimatedExits);
        cmd.Parameters.AddWithValue(tenantId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Kesintisiz kabul konumunu ilerletir; boşluk varsa orada durur (Master 11.4 "Kayıp onay testi").</summary>
    private async Task<long> AdvanceStreamAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, string edgeId, int epoch, CancellationToken ct)
    {
        long contiguous;
        await using (var up = new NpgsqlCommand("""
            INSERT INTO edge_streams(edge_id, epoch, tenant_id, contiguous_seq, last_seen) VALUES($1,$2,$3,0,$4)
            ON CONFLICT(edge_id, epoch) DO UPDATE SET last_seen=excluded.last_seen
            RETURNING contiguous_seq
            """, conn, tx))
        {
            up.Parameters.AddWithValue(edgeId);
            up.Parameters.AddWithValue(epoch);
            up.Parameters.AddWithValue(tenantId);
            up.Parameters.AddWithValue(time.GetUtcNow());
            contiguous = (long)(await up.ExecuteScalarAsync(ct))!;
        }

        await using (var seqs = new NpgsqlCommand("SELECT seq FROM events WHERE edge_id=$1 AND epoch=$2 AND seq > $3 ORDER BY seq", conn, tx))
        {
            seqs.Parameters.AddWithValue(edgeId);
            seqs.Parameters.AddWithValue(epoch);
            seqs.Parameters.AddWithValue(contiguous);
            await using var r = await seqs.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct) && r.GetInt64(0) == contiguous + 1)
            {
                contiguous++;
            }
        }

        await using var set = new NpgsqlCommand("UPDATE edge_streams SET contiguous_seq=$3 WHERE edge_id=$1 AND epoch=$2", conn, tx);
        set.Parameters.AddWithValue(edgeId);
        set.Parameters.AddWithValue(epoch);
        set.Parameters.AddWithValue(contiguous);
        await set.ExecuteNonQueryAsync(ct);
        return contiguous;
    }

    // ------------------------------------------------------------ Rapor

    public async Task<ExhibitionSummary> SummaryAsync(string tenantId, string exhibitionId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct, System.Data.IsolationLevel.RepeatableRead);
        var (conn, tx) = (t.Connection, t.Transaction);
        await using (var ex = new NpgsqlCommand("SELECT 1 FROM exhibitions WHERE exhibition_id=$1", conn, tx))
        {
            ex.Parameters.AddWithValue(exhibitionId);
            _ = await ex.ExecuteScalarAsync(ct) ?? throw new CloudRequestException(404, "Etkinlik bulunamadı.");
        }

        long version = 0;
        int tickets = 0, kiosk = 0, revoked = 0;
        await using (var c = new NpgsqlCommand("""
            SELECT COALESCE((SELECT MAX(version) FROM list_versions WHERE exhibition_id=$1),0),
                   COUNT(*), COUNT(*) FILTER (WHERE source='Kiosk'), COUNT(*) FILTER (WHERE status='Revoked')
            FROM tickets WHERE exhibition_id=$1
            """, conn, tx))
        {
            c.Parameters.AddWithValue(exhibitionId);
            await using var r = await c.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            (version, tickets, kiosk, revoked) = (r.GetInt64(0), (int)r.GetInt64(1), (int)r.GetInt64(2), (int)r.GetInt64(3));
        }

        int ve, ee, vx, exx, unique, insideV, insideE, uncertain, pending;
        await using (var c = new NpgsqlCommand("""
            SELECT COALESCE(SUM(verified_entries),0), COALESCE(SUM(estimated_entries),0), COALESCE(SUM(verified_exits),0),
                   COALESCE(SUM(estimated_exits),0), COUNT(*) FILTER (WHERE verified_entries + estimated_entries > 0),
                   COUNT(*) FILTER (WHERE presence='Inside' AND evidence='Verified'),
                   COUNT(*) FILTER (WHERE presence='Inside' AND evidence<>'Verified'),
                   COUNT(*) FILTER (WHERE presence='Uncertain'),
                   COUNT(*) FILTER (WHERE presence IN ('EntryPending','ExitPending'))
            FROM ticket_state_view WHERE exhibition_id=$1
            """, conn, tx))
        {
            c.Parameters.AddWithValue(exhibitionId);
            await using var r = await c.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            ve = (int)r.GetInt64(0);
            ee = (int)r.GetInt64(1);
            vx = (int)r.GetInt64(2);
            exx = (int)r.GetInt64(3);
            unique = (int)r.GetInt64(4);
            insideV = (int)r.GetInt64(5);
            insideE = (int)r.GetInt64(6);
            uncertain = (int)r.GetInt64(7);
            pending = (int)r.GetInt64(8);
        }

        var decisions = new List<DecisionCountDto>();
        await using (var c = new NpgsqlCommand(
            "SELECT outcome, reason, COUNT(*) FROM decisions WHERE exhibition_id=$1 GROUP BY outcome, reason ORDER BY outcome, reason", conn, tx))
        {
            c.Parameters.AddWithValue(exhibitionId);
            await using var r = await c.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                decisions.Add(new DecisionCountDto(r.GetString(0), r.GetString(1), (int)r.GetInt64(2)));
            }
        }

        var edges = new List<EdgeStreamDto>();
        await using (var c = new NpgsqlCommand("""
            SELECT s.edge_id, s.epoch, s.contiguous_seq, COALESCE(MAX(e.seq),0), COUNT(e.seq), s.last_seen, MAX(e.occurred_at)
            FROM edge_streams s LEFT JOIN events e ON e.edge_id = s.edge_id AND e.epoch = s.epoch AND e.exhibition_id = $1
            WHERE s.tenant_id = $2
            GROUP BY s.edge_id, s.epoch, s.contiguous_seq, s.last_seen ORDER BY s.edge_id, s.epoch
            """, conn, tx))
        {
            c.Parameters.AddWithValue(exhibitionId);
            c.Parameters.AddWithValue(tenantId);
            await using var r = await c.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                edges.Add(new EdgeStreamDto(r.GetString(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4),
                    r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5), r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6)));
            }
        }

        return new ExhibitionSummary(exhibitionId, version, tickets, kiosk, revoked, ve, ee, vx, exx, unique, insideV, insideE, uncertain, pending,
            decisions, edges, time.GetUtcNow());
    }

    public async Task<List<CloudTicket>> TicketsAsync(string tenantId, string exhibitionId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        return [.. (await LoadTicketsAsync(t.Connection, t.Transaction, exhibitionId, ct)).Values];
    }

    public async Task<List<ExhibitionDto>> ExhibitionsAsync(string tenantId, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        await using var cmd = t.Command("""
            SELECT e.exhibition_id, e.name, e.time_zone, e.days, e.reentry_mode, e.pending_grant_timeout_ms,
                   COALESCE((SELECT MAX(version) FROM list_versions v WHERE v.exhibition_id = e.exhibition_id), 0), e.created_at
            FROM exhibitions e ORDER BY e.created_at, e.exhibition_id
            """);
        var list = new List<ExhibitionDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new ExhibitionDto(r.GetString(0), r.GetString(1), r.GetString(2), r.GetFieldValue<string[]>(3), r.GetString(4),
                r.GetInt32(5), r.GetInt64(6), r.GetFieldValue<DateTimeOffset>(7)));
        }

        return list;
    }

    public async Task<List<ReviewItemDto>> ReviewsAsync(string tenantId, string exhibitionId, bool openOnly, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        await using var cmd = t.Command("""
            SELECT id, kind, ref, detail, created_at, resolved_at, resolved_by FROM review_items
            WHERE exhibition_id=$1 AND ($2 = false OR resolved_at IS NULL) ORDER BY id
            """, exhibitionId, openOnly);
        var list = new List<ReviewItemDto>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new ReviewItemDto(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3),
                r.GetFieldValue<DateTimeOffset>(4), r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5), r.IsDBNull(6) ? null : r.GetString(6)));
        }

        return list;
    }

    public async Task ResolveReviewAsync(string tenantId, string exhibitionId, long id, string actor, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        var n = await t.ExecAsync("UPDATE review_items SET resolved_at=$3, resolved_by=$4 WHERE exhibition_id=$1 AND id=$2 AND resolved_at IS NULL",
            ct, exhibitionId, id, time.GetUtcNow(), actor);
        if (n == 0)
        {
            throw new CloudRequestException(404, "Açık inceleme kaydı bulunamadı.");
        }

        await t.CommitAsync(ct);
    }

    // ------------------------------------------------------------ Yardımcılar

    internal static async Task LockExhibitionAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string exhibitionId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT purged_at IS NOT NULL FROM exhibitions WHERE exhibition_id=$1 FOR UPDATE", conn, tx);
        cmd.Parameters.AddWithValue(exhibitionId);
        switch (await cmd.ExecuteScalarAsync(ct))
        {
            case null:
                throw new CloudRequestException(404, "Etkinlik bulunamadı.");
            case true:
                throw new CloudRequestException(409, Retention.PurgedMessage);
        }
    }

    private static async Task<HashSet<string>> TenantExhibitionsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, CancellationToken ct)
    {
        // Verisi silinmiş etkinliğe yeni olay kabul edilmez (kutuda kalır, inceleme gerektirir).
        await using var cmd = new NpgsqlCommand("SELECT exhibition_id FROM exhibitions WHERE tenant_id=$1 AND purged_at IS NULL", conn, tx);
        cmd.Parameters.AddWithValue(tenantId);
        var set = new HashSet<string>(StringComparer.Ordinal);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            set.Add(r.GetString(0));
        }

        return set;
    }

    internal static async Task<Dictionary<string, CloudTicket>> LoadTicketsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string exhibitionId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT ticket_id, external_ref, code, status, valid_days, gate_groups, source, source_ref, source_revision FROM tickets WHERE exhibition_id=$1", conn, tx);
        cmd.Parameters.AddWithValue(exhibitionId);
        var map = new Dictionary<string, CloudTicket>(StringComparer.Ordinal);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var t = new CloudTicket(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetFieldValue<string[]>(4), r.GetFieldValue<string[]>(5), r.GetString(6),
                r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetInt64(8));
            map[t.TicketId] = t;
        }

        return map;
    }

    internal static async Task<long> NextVersionAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string exhibitionId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT COALESCE(MAX(version),0)+1 FROM list_versions WHERE exhibition_id=$1", conn, tx);
        cmd.Parameters.AddWithValue(exhibitionId);
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    internal static async Task UpsertTicketsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, string exhibitionId, List<CloudTicket> tickets, long version, CancellationToken ct)
    {
        // Kod tekilliği işlem sonunda denetlenir (DEFERRABLE); kod takası ara adımda çakışma sayılmaz.
        var batch = new NpgsqlBatch(conn, tx);
        foreach (var t in tickets)
        {
            var c = new NpgsqlBatchCommand("""
                INSERT INTO tickets(tenant_id, exhibition_id, ticket_id, external_ref, code, status, valid_days, gate_groups, source, updated_version,
                    source_ref, source_revision)
                VALUES($10,$1,$2,$3,$4,$5,$6,$7,$8,$9,$11,$12)
                ON CONFLICT(exhibition_id, ticket_id) DO UPDATE SET code=excluded.code, status=excluded.status, valid_days=excluded.valid_days,
                    gate_groups=excluded.gate_groups, updated_version=excluded.updated_version, source_revision=excluded.source_revision
                """);
            c.Parameters.AddWithValue(exhibitionId);
            c.Parameters.AddWithValue(t.TicketId);
            c.Parameters.AddWithValue((object?)t.ExternalRef ?? DBNull.Value);
            c.Parameters.AddWithValue(t.Code);
            c.Parameters.AddWithValue(t.Status);
            c.Parameters.AddWithValue(t.ValidDays);
            c.Parameters.AddWithValue(t.GateGroups);
            c.Parameters.AddWithValue(t.Source);
            c.Parameters.AddWithValue(version);
            c.Parameters.AddWithValue(tenantId);
            c.Parameters.AddWithValue((object?)t.SourceRef ?? DBNull.Value);
            c.Parameters.AddWithValue((object?)t.SourceRevision ?? DBNull.Value);
            batch.BatchCommands.Add(c);
            if (batch.BatchCommands.Count >= 1000)
            {
                await batch.ExecuteNonQueryAsync(ct);
                await batch.DisposeAsync();
                batch = new NpgsqlBatch(conn, tx);
            }
        }

        if (batch.BatchCommands.Count > 0)
        {
            await batch.ExecuteNonQueryAsync(ct);
        }

        await batch.DisposeAsync();
    }

    /// <summary>Etkinliğin bütün biletlerinden değişmez bir tam liste anlık görüntüsü üretir ve saklar.</summary>
    internal static async Task PublishAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, string exhibitionId, long version, string origin,
        DateTimeOffset now, CancellationToken ct)
    {
        PolicyDto policy;
        await using (var ex = new NpgsqlCommand(
            "SELECT time_zone, days, reentry_mode, pending_grant_timeout_ms FROM exhibitions WHERE exhibition_id=$1", conn, tx))
        {
            ex.Parameters.AddWithValue(exhibitionId);
            await using var r = await ex.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
            {
                throw new CloudRequestException(404, "Etkinlik bulunamadı.");
            }

            policy = new PolicyDto(r.GetString(0), r.GetFieldValue<string[]>(1), r.GetString(2), r.GetInt32(3));
        }

        var tickets = (await LoadTicketsAsync(conn, tx, exhibitionId, ct)).Values
            .OrderBy(t => t.TicketId, StringComparer.Ordinal)
            .Select(t => new TicketDto(t.TicketId, t.Code, t.Status, t.ValidDays, t.GateGroups, t.Source))
            .ToList();
        var (keys, revokedCodes) = await SignedCodes.ForSnapshotAsync(conn, tx, exhibitionId, now, ct);
        var digest = ListDigest.Compute(exhibitionId, version, policy, tickets, keys, revokedCodes);
        var snapshot = new ListSnapshotDto(Schema.Version, tenantId, exhibitionId, version, digest, policy, tickets, keys, revokedCodes);

        await using var ins = new NpgsqlCommand(
            "INSERT INTO list_versions(tenant_id, exhibition_id, version, digest, ticket_count, origin, snapshot) VALUES($7,$1,$2,$3,$4,$5,$6)", conn, tx);
        ins.Parameters.AddWithValue(exhibitionId);
        ins.Parameters.AddWithValue(version);
        ins.Parameters.AddWithValue(digest);
        ins.Parameters.AddWithValue(tickets.Count);
        ins.Parameters.AddWithValue(origin);
        ins.Parameters.AddWithValue(Json.Serialize(snapshot));
        ins.Parameters.AddWithValue(tenantId);
        await ins.ExecuteNonQueryAsync(ct);

        // Bu yayın, bekleyen API değişikliklerini de içerir (anlık görüntü bütün biletlerden üretilir).
        await using (var clear = new NpgsqlCommand("UPDATE exhibition_directory SET publish_requested_at=NULL WHERE exhibition_id=$1", conn, tx))
        {
            clear.Parameters.AddWithValue(exhibitionId);
            await clear.ExecuteNonQueryAsync(ct);
        }

        await Integration.WebhookOutbox.EnqueueOnceAsync(conn, tx, tenantId, "list.published", exhibitionId,
            new { version, digest, ticketCount = tickets.Count, origin }, now, ct);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new CloudRequestException(400, message);
        }
    }
}

public sealed record CloudTicket(
    string TicketId,
    string? ExternalRef,
    string Code,
    string Status,
    string[] ValidDays,
    string[] GateGroups,
    string Source,
    string? SourceRef = null,
    long? SourceRevision = null)
{
    public bool SameContent(CloudTicket o) =>
        Code == o.Code && Status == o.Status && Source == o.Source
        && ValidDays.SequenceEqual(o.ValidDays) && GateGroups.SequenceEqual(o.GateGroups);
}
