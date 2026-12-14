using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Turnike.Cloud.Data;
using Turnike.Cloud.Integration;
using Turnike.Cloud.Security;
using Turnike.Core;

namespace Turnike.Cloud;

/// <summary>İzleme eşikleri (Master 14.2). İlk değerler öneridir, pilotta ayarlanır.</summary>
public sealed class MonitoringOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Alarm değerlendirme aralığı (sn).</summary>
    public int EvaluateSeconds { get; set; } = 5;

    /// <summary>Kutuların beklenen sinyal aralığı (Edge:Cloud:HeartbeatSeconds ile aynı olmalı).</summary>
    public int HeartbeatSeconds { get; set; } = 10;

    /// <summary>Bu kadar ardışık sinyal kaybında "kutu sessiz" alarmı.</summary>
    public int MissedHeartbeats { get; set; } = 3;

    public int MaxClockSkewSeconds { get; set; } = 5;

    /// <summary>Gönderilmeyi bekleyen en eski olay bu kadar dakikadan eskiyse "eşitleme gecikmesi".</summary>
    public int BacklogMinutes { get; set; } = 5;

    /// <summary>Yeni liste yayımlandıktan bu kadar dakika sonra kutu hâlâ eski sürümdeyse "eski liste".</summary>
    public int StaleListMinutes { get; set; } = 3;

    public int MinDiskFreeMb { get; set; } = 1024;

    /// <summary>Edge yanıt süresi p95 hedefi (Master 16.2: yerel karar 50 ms).</summary>
    public double LatencyP95WarnMs { get; set; } = 50;

    /// <summary>Sensörlü hatta son doğrulanmış geçişten beri bu kadar izin süresi dolduysa "sensör şüpheli".</summary>
    public int SensorMissThreshold { get; set; } = 5;

    /// <summary>Kapı komutu sorunu bu süre içinde yeniden görülmezse alarm kapanır.</summary>
    public int LaneCommandWindowMinutes { get; set; } = 5;

    /// <summary>Otomatik yedek aralığının üstüne eklenen tolerans.</summary>
    public int BackupGraceMinutes { get; set; } = 10;
}

public static class AlarmKinds
{
    public const string EdgeMissing = "edge_missing";
    public const string EdgeSilent = "edge_silent";
    public const string EdgeNotReady = "edge_not_ready";
    public const string Storage = "storage";
    public const string Clock = "clock";
    public const string SyncBacklog = "sync_backlog";
    public const string StaleList = "stale_list";
    public const string DiskLow = "disk_low";
    public const string BackupStale = "backup_stale";
    public const string Latency = "latency";
    public const string LaneOffline = "lane_offline";
    public const string LaneCommands = "lane_commands";
    public const string SensorSuspect = "sensor_suspect";
}

public static class AlarmSeverity
{
    public const string Critical = "critical";
    public const string Warning = "warning";
}

public sealed record AlarmCondition(string Kind, string Severity, string? ExhibitionId, string? EdgeId, string? LaneId, string Message,
    object? Details = null)
{
    public (string, string, string, string) Key => (Kind, ExhibitionId ?? "", EdgeId ?? "", LaneId ?? "");
}

public sealed record AlarmDto(long AlarmId, string Kind, string Severity, string? ExhibitionId, string? EdgeId, string? LaneId, string Message,
    JsonElement? Details, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, DateTimeOffset? ClearedAt, DateTimeOffset? AcknowledgedAt,
    string? AcknowledgedBy, string? Note);

public sealed record AckAlarmRequest(string? Note, string? TenantId = null);

public sealed record EdgeHealthDto(string EdgeId, string ExhibitionId, DateTimeOffset ReceivedAt, double AgeSeconds, EdgeHeartbeat Heartbeat);

/// <summary>Değerlendirme girdisi: firmanın bugün etkin etkinlikleri, yetkili kutular ve son sinyaller.</summary>
public sealed record MonitorExhibition(string ExhibitionId, string? HolderEdgeId, long LatestListVersion, DateTimeOffset? LatestListAt);

public sealed record MonitorEdge(string EdgeId, DateTimeOffset ReceivedAt, EdgeHeartbeat Heartbeat);

/// <summary>
/// Alarm kuralları (Master 14.2 tablosu). Saf hesap: girdiden açık olması gereken alarmları üretir. Trafik olmaması tek
/// başına arıza sayılmaz; yalnız bağlantı, teyit ve sensör kanıtları kullanılır.
/// </summary>
public sealed class AlarmRules(MonitoringOptions o)
{
    private readonly ConcurrentDictionary<(string Edge, string Lane), (long Count, DateTimeOffset? LastIncrease)> _commandFailures = new();

    public List<AlarmCondition> Evaluate(DateTimeOffset now, IReadOnlyList<MonitorExhibition> exhibitions, IReadOnlyDictionary<string, MonitorEdge> edges)
    {
        var list = new List<AlarmCondition>();
        var silentAfter = TimeSpan.FromSeconds(o.HeartbeatSeconds * Math.Max(1, o.MissedHeartbeats));
        foreach (var ex in exhibitions)
        {
            if (ex.HolderEdgeId is null)
            {
                list.Add(new(AlarmKinds.EdgeMissing, AlarmSeverity.Warning, ex.ExhibitionId, null, null,
                    "Etkinlik günü ama karar yetkisini alan kutu yok (kutu kurulmadı veya buluta hiç bağlanmadı)."));
                continue;
            }

            var edgeId = ex.HolderEdgeId;
            if (!edges.TryGetValue(edgeId, out var e) || now - e.ReceivedAt > silentAfter)
            {
                list.Add(new(AlarmKinds.EdgeSilent, AlarmSeverity.Critical, ex.ExhibitionId, edgeId, null,
                    e is null
                        ? "Kutudan hiç sağlık sinyali gelmedi."
                        : $"Kutudan {Math.Round((now - e.ReceivedAt).TotalSeconds)} sn'dir sinyal yok. WAN mı kutu mu: sahada yerel panel açılıyor mu kontrol edin.",
                    new { lastSeen = e?.ReceivedAt }));
                continue; // eski sinyalin içeriğine göre alarm üretilmez
            }

            var h = e.Heartbeat;
            if (h.ExhibitionId != ex.ExhibitionId)
            {
                continue;
            }

            if (!h.Ready)
            {
                list.Add(new(AlarmKinds.EdgeNotReady, AlarmSeverity.Critical, ex.ExhibitionId, edgeId, null,
                    "Kutu girişe hazır değil (çıkışlar serbest): " + string.Join("; ", h.NotReady), new { reasons = h.NotReady }));
            }

            if (!h.StorageHealthy)
            {
                list.Add(new(AlarmKinds.Storage, AlarmSeverity.Critical, ex.ExhibitionId, edgeId, null,
                    "Kutuda depolama yazılamıyor; yeni giriş izni verilmiyor."));
            }

            var skew = Math.Abs((h.At - e.ReceivedAt).TotalSeconds);
            if (!h.ClockTrusted || skew > o.MaxClockSkewSeconds + o.HeartbeatSeconds)
            {
                list.Add(new(AlarmKinds.Clock, AlarmSeverity.Warning, ex.ExhibitionId, edgeId, null,
                    h.ClockTrusted ? $"Kutu saati bulutla yaklaşık {Math.Round(skew)} sn farklı." : "Kutu saati güvenilmez; girişler görevliye yönlendiriliyor.",
                    new { skewSeconds = Math.Round(skew, 1), h.ClockTrusted }));
            }

            if (h.OutboxPending > 0 && h.OldestPendingAt is { } oldest && now - oldest > TimeSpan.FromMinutes(o.BacklogMinutes))
            {
                list.Add(new(AlarmKinds.SyncBacklog, AlarmSeverity.Warning, ex.ExhibitionId, edgeId, null,
                    $"{h.OutboxPending} olay buluta gönderilemedi; en eskisi {Math.Round((now - oldest).TotalMinutes)} dk önce. Raporlar eksik.",
                    new { h.OutboxPending, oldestPendingAt = oldest, h.LastPushOk }));
            }

            if (h.ListVersion < ex.LatestListVersion && ex.LatestListAt is { } published && now - published > TimeSpan.FromMinutes(o.StaleListMinutes))
            {
                list.Add(new(AlarmKinds.StaleList, AlarmSeverity.Warning, ex.ExhibitionId, edgeId, null,
                    $"Kutu liste sürümü {h.ListVersion}, yayımlanan {ex.LatestListVersion}. Yeni iptaller ve biletler kapıda geçerli değil.",
                    new { edgeVersion = h.ListVersion, latest = ex.LatestListVersion }));
            }

            if (h.DiskFreeBytes is { } free && free < (long)o.MinDiskFreeMb * 1024 * 1024)
            {
                list.Add(new(AlarmKinds.DiskLow, AlarmSeverity.Warning, ex.ExhibitionId, edgeId, null,
                    $"Kutuda boş disk {free / (1024 * 1024)} MB.", new { freeBytes = free }));
            }

            if (h.BackupEnabled && h.BackupIntervalMinutes > 0)
            {
                var limit = TimeSpan.FromMinutes(2 * h.BackupIntervalMinutes + o.BackupGraceMinutes);
                if (h.LastBackupAt is { } lastBackup && now - lastBackup > limit)
                {
                    list.Add(new(AlarmKinds.BackupStale, AlarmSeverity.Warning, ex.ExhibitionId, edgeId, null,
                        $"Son başarılı yedek {Math.Round((now - lastBackup).TotalMinutes)} dk önce.", new { h.LastBackupAt }));
                }
            }

            if (h.LatencyP95Ms > o.LatencyP95WarnMs)
            {
                list.Add(new(AlarmKinds.Latency, AlarmSeverity.Warning, ex.ExhibitionId, edgeId, null,
                    $"Kutu yanıt süresi p95 {h.LatencyP95Ms} ms (hedef {o.LatencyP95WarnMs} ms).", new { h.LatencyP95Ms }));
            }

            foreach (var lane in h.Lanes)
            {
                if (lane.Online == false)
                {
                    list.Add(new(AlarmKinds.LaneOffline, AlarmSeverity.Warning, ex.ExhibitionId, edgeId, lane.LaneId,
                        $"{lane.LaneId} hattının kapı kartı bağlı değil."));
                }

                var key = (edgeId, lane.LaneId);
                var prev = _commandFailures.GetValueOrDefault(key, (lane.CommandFailures, null));
                var lastIncrease = lane.CommandFailures > prev.Count ? now : lane.CommandFailures < prev.Count ? null : prev.LastIncrease;
                _commandFailures[key] = (lane.CommandFailures, lastIncrease);
                if (lastIncrease is { } li && now - li < TimeSpan.FromMinutes(o.LaneCommandWindowMinutes))
                {
                    list.Add(new(AlarmKinds.LaneCommands, AlarmSeverity.Warning, ex.ExhibitionId, edgeId, lane.LaneId,
                        $"{lane.LaneId} hattında kapı komutu teyit edilemiyor veya uygulanmıyor. Test bileti ve cihaz kontrolü.",
                        new { lane.CommandFailures }));
                }

                if (lane.Sensor && lane.ExpiredWithoutPassage >= o.SensorMissThreshold)
                {
                    list.Add(new(AlarmKinds.SensorSuspect, AlarmSeverity.Warning, ex.ExhibitionId, edgeId, lane.LaneId,
                        $"{lane.LaneId} hattında son doğrulanmış geçişten beri {lane.ExpiredWithoutPassage} izin geçişsiz doldu. Sensör veya eşleme bozuk olabilir; kesin sayım askıda.",
                        new { lane.ExpiredWithoutPassage }));
                }
            }
        }

        return list;
    }
}

/// <summary>Sağlık sinyalleri ve alarm kayıtları.</summary>
public sealed class MonitoringStore(CloudDb db, LiveNotifier live, TimeProvider time, ILogger<MonitoringStore> log)
{
    public async Task<HeartbeatResponse> RecordHeartbeatAsync(string tenantId, string edgeId, EdgeHeartbeat h, CancellationToken ct)
    {
        if (h.EdgeId != edgeId)
        {
            throw new CloudRequestException(400, "Sinyaldeki kutu kimliği bağlantı kimliğiyle aynı olmalı.");
        }

        var now = time.GetUtcNow();
        await using var t = await db.BeginAsync(tenantId, ct);
        // Kutu başka firmanın etkinliğini bildiremez (RLS: etkinlik görünmez).
        if (await t.ScalarAsync("SELECT 1 FROM exhibitions WHERE exhibition_id=$1", ct, h.ExhibitionId) is null)
        {
            throw new CloudRequestException(404, "Etkinlik bulunamadı.");
        }

        await using (var cmd = t.Command("""
            INSERT INTO edge_health(tenant_id, edge_id, exhibition_id, received_at, edge_time, payload) VALUES($1,$2,$3,$4,$5,$6)
            ON CONFLICT(edge_id) DO UPDATE SET exhibition_id=excluded.exhibition_id, received_at=excluded.received_at,
                edge_time=excluded.edge_time, payload=excluded.payload
            """, tenantId, edgeId, h.ExhibitionId, now, h.At))
        {
            cmd.Parameters.Add(new NpgsqlParameter { Value = JsonSerializer.Serialize(h, Json.Options), NpgsqlDbType = NpgsqlDbType.Jsonb });
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await t.CommitAsync(ct);
        return new HeartbeatResponse(now);
    }

    public async Task<List<EdgeHealthDto>> HealthAsync(string tenantId, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var t = await db.BeginAsync(tenantId, ct);
        await using var cmd = t.Command("SELECT edge_id, exhibition_id, received_at, payload::text FROM edge_health ORDER BY edge_id");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<EdgeHealthDto>();
        while (await r.ReadAsync(ct))
        {
            var at = r.GetFieldValue<DateTimeOffset>(2);
            list.Add(new(r.GetString(0), r.GetString(1), at, Math.Round((now - at).TotalSeconds, 1), Json.Deserialize<EdgeHeartbeat>(r.GetString(3))));
        }

        return list;
    }

    /// <summary>Firmanın bugün etkin etkinlikleri (etkinliğin kendi saat dilimindeki gün) ve son sinyaller.</summary>
    public async Task<(List<MonitorExhibition> Exhibitions, Dictionary<string, MonitorEdge> Edges)> ContextAsync(string tenantId, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var exhibitions = new List<MonitorExhibition>();
        var edges = new Dictionary<string, MonitorEdge>(StringComparer.Ordinal);
        await using var t = await db.BeginAsync(tenantId, ct);
        await using (var cmd = t.Command("""
            SELECT x.exhibition_id, x.time_zone, x.days, a.edge_id, lv.version, lv.created_at
            FROM exhibitions x
            LEFT JOIN exhibition_authority a ON a.exhibition_id = x.exhibition_id
            LEFT JOIN LATERAL (SELECT version, created_at FROM list_versions v WHERE v.exhibition_id = x.exhibition_id
                               ORDER BY version DESC LIMIT 1) lv ON true
            """))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                TimeZoneInfo tz;
                try
                {
                    tz = TimeZoneInfo.FindSystemTimeZoneById(r.GetString(1));
                }
                catch (TimeZoneNotFoundException)
                {
                    continue;
                }

                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, tz).DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (!r.GetFieldValue<string[]>(2).Contains(today, StringComparer.Ordinal))
                {
                    continue;
                }

                exhibitions.Add(new(r.GetString(0), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? 0 : r.GetInt64(4),
                    r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5)));
            }
        }

        await using (var cmd = t.Command("SELECT edge_id, received_at, payload::text FROM edge_health"))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                edges[r.GetString(0)] = new(r.GetString(0), r.GetFieldValue<DateTimeOffset>(1), Json.Deserialize<EdgeHeartbeat>(r.GetString(2)));
            }
        }

        return (exhibitions, edges);
    }

    /// <summary>
    /// Açık alarmları koşullarla eşitler: yeni koşul açılır, süren koşulun son görülmesi güncellenir, kaybolan koşul
    /// kapanır. Açılış ve kapanış webhook (alarm.raised / alarm.cleared) ve canlı bildirim üretir.
    /// </summary>
    public async Task<(int Raised, int Cleared)> SyncAsync(string tenantId, IReadOnlyList<AlarmCondition> conditions, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var t = await db.BeginAsync(tenantId, ct);
        var open = new Dictionary<(string, string, string, string), (long Id, string? Ex)>();
        await using (var cmd = t.Command("SELECT alarm_id, kind, exhibition_id, edge_id, lane_id FROM alarms WHERE cleared_at IS NULL FOR UPDATE"))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var ex = r.IsDBNull(2) ? null : r.GetString(2);
                open[(r.GetString(1), ex ?? "", r.IsDBNull(3) ? "" : r.GetString(3), r.IsDBNull(4) ? "" : r.GetString(4))] = (r.GetInt64(0), ex);
            }
        }

        var outbox = await WebhookOutbox.LoadAsync(t.Connection, t.Transaction, tenantId, ct);
        var touched = new HashSet<string>(StringComparer.Ordinal);
        int raised = 0, cleared = 0;
        foreach (var c in conditions.DistinctBy(c => c.Key))
        {
            var details = c.Details is null ? null : JsonSerializer.Serialize(c.Details, Json.Options);
            if (open.Remove(c.Key, out var existing))
            {
                await using var upd = t.Command("UPDATE alarms SET last_seen=$2, message=$3, severity=$4, details=$5::jsonb WHERE alarm_id=$1",
                    existing.Id, now, c.Message, c.Severity, details);
                await upd.ExecuteNonQueryAsync(ct);
                continue;
            }

            var id = await t.ScalarAsync<long>("""
                INSERT INTO alarms(tenant_id, exhibition_id, edge_id, lane_id, kind, severity, message, details, first_seen, last_seen)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8::jsonb,$9,$9) RETURNING alarm_id
                """, ct, tenantId, c.ExhibitionId, c.EdgeId, c.LaneId, c.Kind, c.Severity, c.Message, details, now);
            await outbox.EnqueueAsync(t.Connection, t.Transaction, "alarm.raised", c.ExhibitionId, new
            {
                alarmId = id, c.Kind, c.Severity, c.EdgeId, c.LaneId, c.Message, firstSeen = now,
            }, now, ct);
            raised++;
            if (c.ExhibitionId is not null)
            {
                touched.Add(c.ExhibitionId);
            }

            log.LogWarning("Alarm açıldı [{Tenant}] {Kind} {Edge}/{Lane}: {Message}", tenantId, c.Kind, c.EdgeId, c.LaneId, c.Message);
        }

        foreach (var ((kind, _, edge, lane), (id, ex)) in open)
        {
            await t.ExecAsync("UPDATE alarms SET cleared_at=$2 WHERE alarm_id=$1", ct, id, now);
            await outbox.EnqueueAsync(t.Connection, t.Transaction, "alarm.cleared", ex, new
            {
                alarmId = id, kind, edgeId = edge.Length == 0 ? null : edge, laneId = lane.Length == 0 ? null : lane, clearedAt = now,
            }, now, ct);
            cleared++;
            if (ex is not null)
            {
                touched.Add(ex);
            }
        }

        await t.CommitAsync(ct);
        foreach (var ex in touched)
        {
            live.Notify(tenantId, ex, LiveKinds.Alarms);
        }

        return (raised, cleared);
    }

    public async Task<List<AlarmDto>> ListAsync(string tenantId, bool openOnly, string? exhibitionId, int limit, CancellationToken ct)
    {
        await using var t = await db.BeginAsync(tenantId, ct);
        await using var cmd = t.Command("""
            SELECT alarm_id, kind, severity, exhibition_id, edge_id, lane_id, message, details::text, first_seen, last_seen, cleared_at,
                   acknowledged_at, acknowledged_by, note
            FROM alarms
            WHERE (NOT $1 OR cleared_at IS NULL) AND ($2::text IS NULL OR exhibition_id = $2)
            ORDER BY cleared_at IS NULL DESC, CASE severity WHEN 'critical' THEN 0 ELSE 1 END, first_seen DESC
            LIMIT $3
            """, openOnly, exhibitionId, Math.Clamp(limit, 1, 500));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<AlarmDto>();
        while (await r.ReadAsync(ct))
        {
            list.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), Str(r, 3), Str(r, 4), Str(r, 5), r.GetString(6),
                r.IsDBNull(7) ? null : JsonDocument.Parse(r.GetString(7)).RootElement.Clone(), r.GetFieldValue<DateTimeOffset>(8),
                r.GetFieldValue<DateTimeOffset>(9), Ts(r, 10), Ts(r, 11), Str(r, 12), Str(r, 13)));
        }

        return list;
    }

    /// <summary>Sorumlu alarmı üstlenir ve aldığı aksiyonu yazar. Alarm koşul sürdükçe açık kalır.</summary>
    public async Task<AlarmDto> AcknowledgeAsync(string tenantId, long alarmId, string actor, string? note, CancellationToken ct)
    {
        if (note is { Length: > 1000 })
        {
            throw new CloudRequestException(400, "Not en fazla 1000 karakter.");
        }

        var now = time.GetUtcNow();
        string? exhibition;
        await using (var t = await db.BeginAsync(tenantId, ct))
        {
            exhibition = await t.ScalarAsync<string>("""
                UPDATE alarms SET acknowledged_at=COALESCE(acknowledged_at, $2), acknowledged_by=COALESCE(acknowledged_by, $3),
                    note=CASE WHEN $4::text IS NULL OR $4 = '' THEN note ELSE $4 END
                WHERE alarm_id=$1 RETURNING COALESCE(exhibition_id, '')
                """, ct, alarmId, now, actor, note);
            if (exhibition is null)
            {
                throw new CloudRequestException(404, "Alarm bulunamadı.");
            }

            await t.CommitAsync(ct);
        }

        if (exhibition.Length > 0)
        {
            live.Notify(tenantId, exhibition, LiveKinds.Alarms);
        }

        return (await ListAsync(tenantId, false, null, 500, ct)).First(a => a.AlarmId == alarmId);
    }

    private static string? Str(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static DateTimeOffset? Ts(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetFieldValue<DateTimeOffset>(i);
}

/// <summary>Bulut gözlemcisi: düzenli aralıkla her firmanın alarmlarını değerlendirir.</summary>
public sealed class AlarmMonitor(CloudDb db, MonitoringStore store, IOptions<CloudOptions> options, TimeProvider time,
    ILogger<AlarmMonitor> log) : BackgroundService
{
    private readonly MonitoringOptions _o = options.Value.Monitoring;
    private readonly AlarmRules _rules = new(options.Value.Monitoring);

    public async Task EvaluateOnceAsync(CancellationToken ct)
    {
        var tenants = new List<string>();
        await using (var conn = await db.OpenDirectoryAsync(ct))
        await using (var cmd = new NpgsqlCommand("SELECT tenant_id FROM tenants WHERE disabled_at IS NULL ORDER BY tenant_id", conn))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                tenants.Add(r.GetString(0));
            }
        }

        foreach (var tenant in tenants)
        {
            try
            {
                var (exhibitions, edges) = await store.ContextAsync(tenant, ct);
                var conditions = _rules.Evaluate(time.GetUtcNow(), exhibitions, edges);
                await store.SyncAsync(tenant, conditions, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogError(e, "Alarm değerlendirmesi başarısız ({Tenant}).", tenant);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_o.Enabled)
        {
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Max(1, _o.EvaluateSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, time, stoppingToken);
                await EvaluateOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
