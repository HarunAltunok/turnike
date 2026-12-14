using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Turnike.Core;

namespace Turnike.Cloud;

public sealed class CloudOptions
{
    public const string Section = "Cloud";

    /// <summary>Platform operatörü anahtarı (ilk müşteriler elle açılır, Master K13).</summary>
    public string? AdminKey { get; set; }

    /// <summary>Edge cihaz anahtarları. V0.4'te mTLS ile değiştirilecek (Master 6 "Cihaz kimliği").</summary>
    public List<EdgeKey> Edges { get; set; } = [];
}

public sealed class EdgeKey
{
    public string EdgeId { get; set; } = "";

    public string TenantId { get; set; } = "";

    public string ApiKey { get; set; } = "";
}

public sealed record CreateTenantRequest(string TenantId, string Name);

public sealed record CreateExhibitionRequest(
    string TenantId,
    string ExhibitionId,
    string Name,
    string TimeZone,
    List<string> Days,
    string ReentryMode = "Warn",
    int PendingGrantTimeoutMs = 8000);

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
public sealed class CloudStore(NpgsqlDataSource db, TimeProvider time)
{
    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        // Aynı anda başlayan iki süreç şemayı yarışarak kurmasın.
        cmd.CommandText = """
            SELECT pg_advisory_lock(7310001);
            CREATE TABLE IF NOT EXISTS tenants(
                tenant_id text PRIMARY KEY,
                name text NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now());
            CREATE TABLE IF NOT EXISTS exhibitions(
                exhibition_id text PRIMARY KEY,
                tenant_id text NOT NULL REFERENCES tenants(tenant_id),
                name text NOT NULL,
                time_zone text NOT NULL,
                days text[] NOT NULL,
                reentry_mode text NOT NULL,
                pending_grant_timeout_ms int NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now());
            CREATE TABLE IF NOT EXISTS tickets(
                exhibition_id text NOT NULL REFERENCES exhibitions(exhibition_id),
                ticket_id text NOT NULL,
                external_ref text,
                code text NOT NULL,
                status text NOT NULL,
                valid_days text[] NOT NULL,
                gate_groups text[] NOT NULL,
                source text NOT NULL,
                updated_version bigint NOT NULL,
                PRIMARY KEY(exhibition_id, ticket_id),
                CONSTRAINT ux_tickets_code UNIQUE(exhibition_id, code) DEFERRABLE INITIALLY DEFERRED);
            CREATE UNIQUE INDEX IF NOT EXISTS ux_tickets_ref ON tickets(exhibition_id, external_ref) WHERE external_ref IS NOT NULL;
            CREATE TABLE IF NOT EXISTS list_versions(
                exhibition_id text NOT NULL REFERENCES exhibitions(exhibition_id),
                version bigint NOT NULL,
                digest text NOT NULL,
                ticket_count int NOT NULL,
                origin text NOT NULL,
                snapshot text NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY(exhibition_id, version));
            CREATE TABLE IF NOT EXISTS imports(
                exhibition_id text NOT NULL,
                file_sha256 text NOT NULL,
                version bigint,
                result text NOT NULL,
                created_at timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY(exhibition_id, file_sha256));
            CREATE TABLE IF NOT EXISTS events(
                tenant_id text NOT NULL,
                event_id text NOT NULL,
                edge_id text NOT NULL,
                epoch int NOT NULL,
                seq bigint NOT NULL,
                type text NOT NULL,
                exhibition_id text NOT NULL,
                occurred_at timestamptz NOT NULL,
                payload text NOT NULL,
                received_at timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY(tenant_id, event_id),
                UNIQUE(edge_id, epoch, seq));
            CREATE TABLE IF NOT EXISTS event_conflicts(
                id bigserial PRIMARY KEY,
                tenant_id text NOT NULL,
                event_id text NOT NULL,
                edge_id text NOT NULL,
                seq bigint NOT NULL,
                payload text NOT NULL,
                note text NOT NULL,
                received_at timestamptz NOT NULL DEFAULT now());
            CREATE TABLE IF NOT EXISTS edge_streams(
                edge_id text NOT NULL,
                epoch int NOT NULL,
                tenant_id text NOT NULL,
                contiguous_seq bigint NOT NULL DEFAULT 0,
                last_seen timestamptz,
                PRIMARY KEY(edge_id, epoch));
            CREATE TABLE IF NOT EXISTS decisions(
                exhibition_id text NOT NULL,
                attempt_id text NOT NULL,
                lane_id text NOT NULL,
                direction text NOT NULL,
                ticket_id text,
                outcome text NOT NULL,
                reason text NOT NULL,
                occurred_at timestamptz NOT NULL,
                PRIMARY KEY(exhibition_id, attempt_id));
            CREATE TABLE IF NOT EXISTS ticket_state_view(
                exhibition_id text NOT NULL,
                ticket_id text NOT NULL,
                presence text NOT NULL,
                evidence text NOT NULL,
                revision bigint NOT NULL,
                verified_entries int NOT NULL,
                estimated_entries int NOT NULL,
                verified_exits int NOT NULL,
                estimated_exits int NOT NULL,
                PRIMARY KEY(exhibition_id, ticket_id));
            SELECT pg_advisory_unlock(7310001);
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ------------------------------------------------------------ Firma ve etkinlik

    public async Task CreateTenantAsync(CreateTenantRequest r, CancellationToken ct)
    {
        Require(!string.IsNullOrWhiteSpace(r.TenantId) && !string.IsNullOrWhiteSpace(r.Name), "tenantId ve name zorunlu.");
        await using var cmd = db.CreateCommand("INSERT INTO tenants(tenant_id, name) VALUES($1,$2) ON CONFLICT(tenant_id) DO NOTHING");
        cmd.Parameters.AddWithValue(r.TenantId);
        cmd.Parameters.AddWithValue(r.Name);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task CreateExhibitionAsync(CreateExhibitionRequest r, CancellationToken ct)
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
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO exhibitions(exhibition_id, tenant_id, name, time_zone, days, reentry_mode, pending_grant_timeout_ms)
            VALUES($1,$2,$3,$4,$5,$6,$7)
            """, conn);
        cmd.Parameters.AddWithValue(r.ExhibitionId);
        cmd.Parameters.AddWithValue(r.TenantId);
        cmd.Parameters.AddWithValue(r.Name);
        cmd.Parameters.AddWithValue(r.TimeZone);
        cmd.Parameters.AddWithValue(r.Days.Order(StringComparer.Ordinal).ToArray());
        cmd.Parameters.AddWithValue(Enum.Parse<ReentryMode>(r.ReentryMode, true).ToString());
        cmd.Parameters.AddWithValue(r.PendingGrantTimeoutMs);
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new CloudRequestException(409, "Etkinlik zaten var.");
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
    public async Task<ImportResult> ImportCsvAsync(string exhibitionId, string csv, bool dryRun, bool revokeMissing, CancellationToken ct)
    {
        var preview = CsvTicketImport.Parse(csv);
        var fileHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(csv)))
            + (revokeMissing ? ":revoke" : "");

        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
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
        var byRef = existing.Values.Where(t => t.ExternalRef is not null).ToDictionary(t => t.ExternalRef!, StringComparer.Ordinal);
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
            await UpsertTicketsAsync(conn, tx, exhibitionId, changed, version.Value, ct);
            await PublishAsync(conn, tx, exhibitionId, version.Value, "csv", ct);
        }

        var result = new ImportResult(true, false, version, preview.DataLines, added, updated, unchanged, missing.Count, revokedMissing, issues);
        await using (var ins = new NpgsqlCommand("INSERT INTO imports(exhibition_id, file_sha256, version, result) VALUES($1,$2,$3,$4)", conn, tx))
        {
            ins.Parameters.AddWithValue(exhibitionId);
            ins.Parameters.AddWithValue(fileHash);
            ins.Parameters.AddWithValue((object?)version ?? DBNull.Value);
            ins.Parameters.AddWithValue(Json.Serialize(result));
            await ins.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<long> RevokeTicketAsync(string exhibitionId, string ticketId, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await LockExhibitionAsync(conn, tx, exhibitionId, ct);
        var tickets = await LoadTicketsAsync(conn, tx, exhibitionId, ct);
        if (!tickets.TryGetValue(ticketId, out var t))
        {
            throw new CloudRequestException(404, "Bilet bulunamadı.");
        }

        var version = await NextVersionAsync(conn, tx, exhibitionId, ct);
        await UpsertTicketsAsync(conn, tx, exhibitionId, [t with { Status = nameof(TicketStatus.Revoked) }], version, ct);
        await PublishAsync(conn, tx, exhibitionId, version, "revoke", ct);
        await tx.CommitAsync(ct);
        return version;
    }

    /// <summary>Edge için son yayımlanmış tam liste. <paramref name="known"/> aynıysa null (304).</summary>
    public async Task<string?> GetSnapshotAsync(string tenantId, string exhibitionId, long known, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            SELECT lv.version, lv.snapshot FROM list_versions lv
            JOIN exhibitions e ON e.exhibition_id = lv.exhibition_id
            WHERE lv.exhibition_id = $1 AND e.tenant_id = $2
            ORDER BY lv.version DESC LIMIT 1
            """);
        cmd.Parameters.AddWithValue(exhibitionId);
        cmd.Parameters.AddWithValue(tenantId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
        {
            throw new CloudRequestException(404, "Yayımlanmış liste yok.");
        }

        return r.GetInt64(0) == known ? null : r.GetString(1);
    }

    // ------------------------------------------------------------ Olay kabulü

    /// <summary>
    /// İdempotent olay kabulü (Master 11.4). Her olay ayrı kayıt noktasında işlenir; kısmi başarı satır bazında döner.
    /// Yanıt ancak işlem kalıcı olarak işlendikten sonra gider.
    /// </summary>
    public async Task<IngestResponse> IngestAsync(EdgeKey edge, IngestRequest request, CancellationToken ct)
    {
        Require(request.SchemaVersion == Schema.Version, $"Desteklenmeyen şema {request.SchemaVersion}.");
        if (request.EdgeId != edge.EdgeId)
        {
            throw new CloudRequestException(403, "Gönderen Edge kimliği anahtarla eşleşmiyor.");
        }

        var results = new List<IngestItemResult>(request.Events.Count);
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var allowedExhibitions = await TenantExhibitionsAsync(conn, tx, edge.TenantId, ct);
        var publishFor = new HashSet<string>(StringComparer.Ordinal);
        var epochs = new HashSet<int>();

        foreach (var e in request.Events.OrderBy(e => e.Seq))
        {
            if (e.EdgeId != edge.EdgeId || !allowedExhibitions.Contains(e.ExhibitionId) || e.Seq <= 0 || string.IsNullOrEmpty(e.EventId))
            {
                results.Add(new IngestItemResult(e.EventId, e.Seq, IngestStatus.Rejected, "Kapsam dışı veya geçersiz olay."));
                continue;
            }

            epochs.Add(e.Epoch);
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
                }

                results.Add(new IngestItemResult(e.EventId, e.Seq, status, null));
                await using var rel = new NpgsqlCommand("RELEASE SAVEPOINT ev", conn, tx);
                await rel.ExecuteNonQueryAsync(ct);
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
            await PublishAsync(conn, tx, ex, v, "kiosk", ct);
        }

        long contiguous = 0;
        foreach (var epoch in epochs.DefaultIfEmpty(1))
        {
            contiguous = await AdvanceStreamAsync(conn, tx, edge, epoch, ct);
        }

        await tx.CommitAsync(ct);
        return new IngestResponse(results, contiguous);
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
                    INSERT INTO decisions(exhibition_id, attempt_id, lane_id, direction, ticket_id, outcome, reason, occurred_at)
                    VALUES($1,$2,$3,$4,$5,$6,$7,$8) ON CONFLICT DO NOTHING
                    """, conn, tx);
                cmd.Parameters.AddWithValue(e.ExhibitionId);
                cmd.Parameters.AddWithValue(p.GetProperty("attemptId").GetString()!);
                cmd.Parameters.AddWithValue(p.GetProperty("laneId").GetString()!);
                cmd.Parameters.AddWithValue(p.GetProperty("direction").GetString()!);
                cmd.Parameters.AddWithValue((object?)p.GetProperty("ticketId").GetString() ?? DBNull.Value);
                cmd.Parameters.AddWithValue(p.GetProperty("outcome").GetString()!);
                cmd.Parameters.AddWithValue(p.GetProperty("reason").GetString()!);
                cmd.Parameters.AddWithValue(e.OccurredAt.ToUniversalTime());
                await cmd.ExecuteNonQueryAsync(ct);
                await ProjectStateAsync(conn, tx, e.ExhibitionId, p, ct);
                return false;
            }

            case EventTypes.GrantCancelled:
            {
                if (p.TryGetProperty("attemptId", out var a) && a.ValueKind == JsonValueKind.String
                    && p.GetProperty("cause").GetString() == "deadline_exceeded")
                {
                    await using var cmd = new NpgsqlCommand(
                        "UPDATE decisions SET outcome='Deny', reason='DeadlineExceeded' WHERE exhibition_id=$1 AND attempt_id=$2", conn, tx);
                    cmd.Parameters.AddWithValue(e.ExhibitionId);
                    cmd.Parameters.AddWithValue(a.GetString()!);
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                await ProjectStateAsync(conn, tx, e.ExhibitionId, p, ct);
                return false;
            }

            case EventTypes.Passage or EventTypes.GrantExpired:
                await ProjectStateAsync(conn, tx, e.ExhibitionId, p, ct);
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
                    INSERT INTO tickets(exhibition_id, ticket_id, external_ref, code, status, valid_days, gate_groups, source, updated_version)
                    VALUES($1,$2,NULL,$3,$4,$5,$6,$7,0) ON CONFLICT(exhibition_id, ticket_id) DO NOTHING
                    """, conn, tx);
                cmd.Parameters.AddWithValue(e.ExhibitionId);
                cmd.Parameters.AddWithValue(t.TicketId);
                cmd.Parameters.AddWithValue(t.Code);
                cmd.Parameters.AddWithValue(t.Status);
                cmd.Parameters.AddWithValue(t.ValidDays.ToArray());
                cmd.Parameters.AddWithValue(t.GateGroups.ToArray());
                cmd.Parameters.AddWithValue(nameof(TicketSource.Kiosk));
                await cmd.ExecuteNonQueryAsync(ct);
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>Son bilinen durum: yalnız daha yüksek revizyon kazanır (geç veya tekrar gelen olay geri götürmez).</summary>
    private static async Task ProjectStateAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string exhibitionId, JsonElement p, CancellationToken ct)
    {
        if (!p.TryGetProperty("state", out var s) || s.ValueKind != JsonValueKind.Object
            || !p.TryGetProperty("ticketId", out var tid) || tid.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var st = s.Deserialize<TicketStateDto>(Json.Options)!;
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO ticket_state_view(exhibition_id, ticket_id, presence, evidence, revision, verified_entries, estimated_entries, verified_exits, estimated_exits)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9)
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
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Kesintisiz kabul konumunu ilerletir; boşluk varsa orada durur (Master 11.4 "Kayıp onay testi").</summary>
    private async Task<long> AdvanceStreamAsync(NpgsqlConnection conn, NpgsqlTransaction tx, EdgeKey edge, int epoch, CancellationToken ct)
    {
        long contiguous;
        await using (var up = new NpgsqlCommand("""
            INSERT INTO edge_streams(edge_id, epoch, tenant_id, contiguous_seq, last_seen) VALUES($1,$2,$3,0,$4)
            ON CONFLICT(edge_id, epoch) DO UPDATE SET last_seen=excluded.last_seen
            RETURNING contiguous_seq
            """, conn, tx))
        {
            up.Parameters.AddWithValue(edge.EdgeId);
            up.Parameters.AddWithValue(epoch);
            up.Parameters.AddWithValue(edge.TenantId);
            up.Parameters.AddWithValue(time.GetUtcNow());
            contiguous = (long)(await up.ExecuteScalarAsync(ct))!;
        }

        await using (var seqs = new NpgsqlCommand("SELECT seq FROM events WHERE edge_id=$1 AND epoch=$2 AND seq > $3 ORDER BY seq", conn, tx))
        {
            seqs.Parameters.AddWithValue(edge.EdgeId);
            seqs.Parameters.AddWithValue(epoch);
            seqs.Parameters.AddWithValue(contiguous);
            await using var r = await seqs.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct) && r.GetInt64(0) == contiguous + 1)
            {
                contiguous++;
            }
        }

        await using var set = new NpgsqlCommand("UPDATE edge_streams SET contiguous_seq=$3 WHERE edge_id=$1 AND epoch=$2", conn, tx);
        set.Parameters.AddWithValue(edge.EdgeId);
        set.Parameters.AddWithValue(epoch);
        set.Parameters.AddWithValue(contiguous);
        await set.ExecuteNonQueryAsync(ct);
        return contiguous;
    }

    // ------------------------------------------------------------ Rapor

    public async Task<ExhibitionSummary> SummaryAsync(string exhibitionId, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        string tenantId;
        await using (var ex = new NpgsqlCommand("SELECT tenant_id FROM exhibitions WHERE exhibition_id=$1", conn, tx))
        {
            ex.Parameters.AddWithValue(exhibitionId);
            tenantId = await ex.ExecuteScalarAsync(ct) as string ?? throw new CloudRequestException(404, "Etkinlik bulunamadı.");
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

    public async Task<List<CloudTicket>> TicketsAsync(string exhibitionId, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        return [.. (await LoadTicketsAsync(conn, tx, exhibitionId, ct)).Values];
    }

    // ------------------------------------------------------------ Yardımcılar

    private static async Task LockExhibitionAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string exhibitionId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM exhibitions WHERE exhibition_id=$1 FOR UPDATE", conn, tx);
        cmd.Parameters.AddWithValue(exhibitionId);
        if (await cmd.ExecuteScalarAsync(ct) is null)
        {
            throw new CloudRequestException(404, "Etkinlik bulunamadı.");
        }
    }

    private static async Task<HashSet<string>> TenantExhibitionsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string tenantId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT exhibition_id FROM exhibitions WHERE tenant_id=$1", conn, tx);
        cmd.Parameters.AddWithValue(tenantId);
        var set = new HashSet<string>(StringComparer.Ordinal);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            set.Add(r.GetString(0));
        }

        return set;
    }

    private static async Task<Dictionary<string, CloudTicket>> LoadTicketsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string exhibitionId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT ticket_id, external_ref, code, status, valid_days, gate_groups, source FROM tickets WHERE exhibition_id=$1", conn, tx);
        cmd.Parameters.AddWithValue(exhibitionId);
        var map = new Dictionary<string, CloudTicket>(StringComparer.Ordinal);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var t = new CloudTicket(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetString(3),
                r.GetFieldValue<string[]>(4), r.GetFieldValue<string[]>(5), r.GetString(6));
            map[t.TicketId] = t;
        }

        return map;
    }

    private static async Task<long> NextVersionAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string exhibitionId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT COALESCE(MAX(version),0)+1 FROM list_versions WHERE exhibition_id=$1", conn, tx);
        cmd.Parameters.AddWithValue(exhibitionId);
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task UpsertTicketsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string exhibitionId, List<CloudTicket> tickets, long version, CancellationToken ct)
    {
        // Kod tekilliği işlem sonunda denetlenir (DEFERRABLE); kod takası ara adımda çakışma sayılmaz.
        var batch = new NpgsqlBatch(conn, tx);
        foreach (var t in tickets)
        {
            var c = new NpgsqlBatchCommand("""
                INSERT INTO tickets(exhibition_id, ticket_id, external_ref, code, status, valid_days, gate_groups, source, updated_version)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9)
                ON CONFLICT(exhibition_id, ticket_id) DO UPDATE SET code=excluded.code, status=excluded.status, valid_days=excluded.valid_days,
                    gate_groups=excluded.gate_groups, updated_version=excluded.updated_version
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
    private static async Task PublishAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string exhibitionId, long version, string origin, CancellationToken ct)
    {
        string tenantId;
        PolicyDto policy;
        await using (var ex = new NpgsqlCommand(
            "SELECT tenant_id, time_zone, days, reentry_mode, pending_grant_timeout_ms FROM exhibitions WHERE exhibition_id=$1", conn, tx))
        {
            ex.Parameters.AddWithValue(exhibitionId);
            await using var r = await ex.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            tenantId = r.GetString(0);
            policy = new PolicyDto(r.GetString(1), r.GetFieldValue<string[]>(2), r.GetString(3), r.GetInt32(4));
        }

        var tickets = (await LoadTicketsAsync(conn, tx, exhibitionId, ct)).Values
            .OrderBy(t => t.TicketId, StringComparer.Ordinal)
            .Select(t => new TicketDto(t.TicketId, t.Code, t.Status, t.ValidDays, t.GateGroups, t.Source))
            .ToList();
        var digest = ListDigest.Compute(exhibitionId, version, policy, tickets);
        var snapshot = new ListSnapshotDto(Schema.Version, tenantId, exhibitionId, version, digest, policy, tickets);

        await using var ins = new NpgsqlCommand(
            "INSERT INTO list_versions(exhibition_id, version, digest, ticket_count, origin, snapshot) VALUES($1,$2,$3,$4,$5,$6)", conn, tx);
        ins.Parameters.AddWithValue(exhibitionId);
        ins.Parameters.AddWithValue(version);
        ins.Parameters.AddWithValue(digest);
        ins.Parameters.AddWithValue(tickets.Count);
        ins.Parameters.AddWithValue(origin);
        ins.Parameters.AddWithValue(Json.Serialize(snapshot));
        await ins.ExecuteNonQueryAsync(ct);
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
    string Source)
{
    public bool SameContent(CloudTicket o) =>
        Code == o.Code && Status == o.Status && Source == o.Source
        && ValidDays.SequenceEqual(o.ValidDays) && GateGroups.SequenceEqual(o.GateGroups);
}
