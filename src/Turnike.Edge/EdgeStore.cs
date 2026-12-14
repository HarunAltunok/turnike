using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Turnike.Core;

namespace Turnike.Edge;

/// <summary>Kalıcı yazılacak tek giden olay. Sıra numarasını SQLite verir.</summary>
public sealed record OutboxEvent(string EventId, string Type, DateTimeOffset OccurredAt, string Payload);

public sealed record GrantRow(
    string GrantId,
    string TicketId,
    string LaneId,
    Direction Direction,
    DateTimeOffset ExpiresAt,
    bool AwaitsSensor,
    string Status,
    DateTimeOffset CreatedAt);

public static class GrantStatus
{
    public const string Pending = "pending";
    public const string Delivered = "delivered";   // sensörsüz hatta izin kalıcılaştı ve yanıt verildi
    public const string Passed = "passed";
    public const string Expired = "expired";
    public const string Cancelled = "cancelled";
    public const string Superseded = "superseded";
    public const string Undelivered = "undelivered";
}

public sealed record AttemptRow(
    string LaneId,
    string RequestId,
    string AttemptId,
    string CodeHash,
    string Outcome,
    string Reason,
    string ResponseJson,
    DateTimeOffset CreatedAt);

/// <summary>
/// Gönderilmeyi bekleyen olay. <see cref="Seq"/> yerel satır numarasıdır; bulut kimliği (<see cref="EdgeId"/>,
/// <see cref="Epoch"/>, <see cref="StreamSeq"/>) olay yazılırken sabitlenir. Devralan kutu eski kutunun olaylarını
/// özgün kimlikleriyle gönderir (Master 15.3 adım 5).
/// </summary>
public sealed record StoredOutbox(long Seq, string EventId, string Type, DateTimeOffset OccurredAt, string Payload, string EdgeId, int Epoch, long StreamSeq);

/// <summary>Kutu kimliği ve yetki durumu (meta tablosunda).</summary>
public sealed record StoredIdentity(string? EdgeId, int Epoch, string? Fence, string? TakeoverFrom, DateTimeOffset? TakeoverAt, bool GapUnresolved);

public sealed record LoadedState(
    string? ExhibitionId,
    long ListVersion,
    string? ListDigest,
    PolicyDto? Policy,
    DateTimeOffset? LastTrustedTime,
    List<Ticket> Tickets,
    Dictionary<string, TicketState> States,
    Dictionary<string, GrantRow> OpenGrants,
    Dictionary<(string Outcome, string Reason), int> DecisionCounts,
    Dictionary<string, int> AnonymousPassages)
{
    /// <summary>Son listeyle gelen imzalı QR açık anahtarları.</summary>
    public List<Turnike.Core.Security.SigningKeyDto> SigningKeys { get; init; } = [];

    /// <summary>Son listeyle gelen iptal edilmiş imzalı kod kimlikleri.</summary>
    public List<string> RevokedCodeIds { get; init; } = [];
}

/// <summary>Testlerde disk hatası taklidi için kanca.</summary>
public sealed class StorageFaultInjector
{
    public volatile bool FailWrites;

    /// <summary>Kalıcı işlem onaylanmadan hemen önce çağrılır (yavaş disk taklidi).</summary>
    public Action? BeforeCommit { get; set; }
}

/// <summary>
/// Edge'in SQLite deposu. Bütün yazmalar <see cref="AccessController"/> kilidi altında tek bağlantıdan yapılır
/// (SQLite tek yazıcı). Okuyan arka plan işleri ayrı bağlantı açar; WAL buna izin verir.
/// </summary>
public sealed class EdgeStore : IDisposable
{
    private readonly SqliteConnection _write;
    private readonly string _connectionString;
    private readonly StorageFaultInjector _faults;

    public EdgeStore(string path, StorageFaultInjector faults)
    {
        _faults = faults;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 5,
        }.ToString();
        _write = new SqliteConnection(_connectionString);
        _write.Open();
        Exec(_write, "PRAGMA journal_mode=WAL;");
        Exec(_write, "PRAGMA synchronous=FULL;");
        Exec(_write, "PRAGMA foreign_keys=ON;");
        Exec(_write, "PRAGMA busy_timeout=5000;");
        CreateSchema();
        Migrate();
    }

    /// <summary>Şema sürümü (PRAGMA user_version). 2: olay akış kimliği olaya yazılır.</summary>
    public const int SchemaVersion = 2;

    private string? _streamEdge;
    private int _streamEpoch;

    /// <summary>Yeni olayların yazılacağı akış. Kimlik bağlanmadan olay yazılamaz.</summary>
    public (string? EdgeId, int Epoch) Stream => (_streamEdge, _streamEpoch);

    private void Migrate()
    {
        using var v = _write.CreateCommand();
        v.CommandText = "PRAGMA user_version";
        var version = Convert.ToInt32(v.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version < 2)
        {
            using var tx = _write.BeginTransaction();
            var cols = new HashSet<string>(StringComparer.Ordinal);
            using (var c = _write.CreateCommand())
            {
                c.Transaction = tx;
                c.CommandText = "SELECT name FROM pragma_table_info('outbox')";
                using var r = c.ExecuteReader();
                while (r.Read())
                {
                    cols.Add(r.GetString(0));
                }
            }

            if (!cols.Contains("edge_id"))
            {
                Cmd(tx, "ALTER TABLE outbox ADD COLUMN edge_id TEXT");
                Cmd(tx, "ALTER TABLE outbox ADD COLUMN epoch INTEGER");
                Cmd(tx, "ALTER TABLE outbox ADD COLUMN stream_seq INTEGER");
            }

            Cmd(tx, "CREATE UNIQUE INDEX IF NOT EXISTS ux_outbox_stream ON outbox(edge_id, epoch, stream_seq) WHERE edge_id IS NOT NULL");
            Cmd(tx, "PRAGMA user_version = 2");
            tx.Commit();
        }
    }

    public StoredIdentity ReadIdentity()
    {
        var meta = ReadMeta(_write);
        return new StoredIdentity(
            meta.GetValueOrDefault("edge_id"),
            meta.TryGetValue("epoch", out var e) ? int.Parse(e, CultureInfo.InvariantCulture) : 0,
            meta.GetValueOrDefault("fence"),
            meta.GetValueOrDefault("takeover_from"),
            meta.TryGetValue("takeover_at", out var t) ? DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(t, CultureInfo.InvariantCulture)) : null,
            meta.GetValueOrDefault("gap_unresolved") == "1");
    }

    /// <summary>
    /// Kutu kimliğini bağlar. İlk açılışta yapılandırmadaki kimlik ve dönem yazılır; önceki sürümden kalan kimliksiz
    /// olaylar bu akışa, yerel sıralarıyla atanır. Sonraki açılışlarda veritabanındaki dönem geçerlidir.
    /// </summary>
    public StoredIdentity BindIdentity(string edgeId, int initialEpoch)
    {
        var current = ReadIdentity();
        if (current.EdgeId is null)
        {
            using var tx = _write.BeginTransaction();
            UpsertMeta(tx, "edge_id", edgeId);
            UpsertMeta(tx, "epoch", Math.Max(1, initialEpoch).ToString(CultureInfo.InvariantCulture));
            Cmd(tx, "UPDATE outbox SET edge_id=$e, epoch=$p, stream_seq=seq WHERE edge_id IS NULL",
                ("$e", edgeId), ("$p", Math.Max(1, initialEpoch)));
            tx.Commit();
            current = ReadIdentity();
        }

        if (current.EdgeId == edgeId)
        {
            _streamEdge = edgeId;
            _streamEpoch = current.Epoch;
        }

        return current;
    }

    /// <summary>Yeni yetki dönemine geçiş: sonraki olaylar (kimlik, yeni dönem, 1'den başlayan sıra) akışına yazılır.</summary>
    public void AdoptEpoch(int epoch)
    {
        using var tx = _write.BeginTransaction();
        UpsertMeta(tx, "epoch", epoch.ToString(CultureInfo.InvariantCulture));
        DeleteMeta(tx, "fence");
        tx.Commit();
        _streamEpoch = epoch;
    }

    public void SetMeta(string key, string? value)
    {
        using var tx = _write.BeginTransaction();
        if (value is null)
        {
            DeleteMeta(tx, key);
        }
        else
        {
            UpsertMeta(tx, key, value);
        }

        tx.Commit();
    }

    private static Dictionary<string, string> ReadMeta(SqliteConnection conn)
    {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM meta";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            meta[r.GetString(0)] = r.GetString(1);
        }

        return meta;
    }

    public string QuickCheck()
    {
        using var cmd = _write.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check;";
        return Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "unknown";
    }

    private void CreateSchema()
    {
        Exec(_write, """
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS tickets(
                ticket_id TEXT PRIMARY KEY,
                code TEXT NOT NULL UNIQUE,
                status TEXT NOT NULL,
                valid_days TEXT NOT NULL,
                gate_groups TEXT NOT NULL,
                source TEXT NOT NULL,
                list_version INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS ticket_state(
                ticket_id TEXT PRIMARY KEY,
                presence TEXT NOT NULL,
                evidence TEXT NOT NULL,
                revision INTEGER NOT NULL,
                pending_grant_id TEXT,
                pending_lane TEXT,
                pending_direction TEXT,
                pending_expires_ms INTEGER,
                before_presence TEXT NOT NULL,
                before_evidence TEXT NOT NULL,
                verified_entries INTEGER NOT NULL,
                estimated_entries INTEGER NOT NULL,
                verified_exits INTEGER NOT NULL,
                estimated_exits INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS grants(
                grant_id TEXT PRIMARY KEY,
                ticket_id TEXT NOT NULL,
                lane_id TEXT NOT NULL,
                direction TEXT NOT NULL,
                expires_ms INTEGER NOT NULL,
                awaits_sensor INTEGER NOT NULL,
                status TEXT NOT NULL,
                created_ms INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_grants_status ON grants(status);
            CREATE TABLE IF NOT EXISTS attempts(
                lane_id TEXT NOT NULL,
                request_id TEXT NOT NULL,
                attempt_id TEXT NOT NULL UNIQUE,
                code_hash TEXT NOT NULL,
                outcome TEXT NOT NULL,
                reason TEXT NOT NULL,
                response_json TEXT NOT NULL,
                created_ms INTEGER NOT NULL,
                PRIMARY KEY(lane_id, request_id));
            CREATE TABLE IF NOT EXISTS kiosk_requests(
                request_id TEXT PRIMARY KEY,
                payload_hash TEXT NOT NULL,
                ticket_id TEXT NOT NULL,
                created_ms INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS sensor_events(
                lane_id TEXT NOT NULL,
                sensor_event_id TEXT NOT NULL,
                grant_id TEXT,
                result TEXT NOT NULL,
                created_ms INTEGER NOT NULL,
                PRIMARY KEY(lane_id, sensor_event_id));
            CREATE TABLE IF NOT EXISTS outbox(
                seq INTEGER PRIMARY KEY AUTOINCREMENT,
                event_id TEXT NOT NULL UNIQUE,
                type TEXT NOT NULL,
                occurred_ms INTEGER NOT NULL,
                payload TEXT NOT NULL,
                status INTEGER NOT NULL DEFAULT 0,
                acked_ms INTEGER);
            CREATE INDEX IF NOT EXISTS ix_outbox_status ON outbox(status, seq);
            """);
    }

    // ---------- Yükleme ----------

    public LoadedState Load()
    {
        var meta = new Dictionary<string, string>();
        using (var cmd = _write.CreateCommand())
        {
            cmd.CommandText = "SELECT key, value FROM meta";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                meta[r.GetString(0)] = r.GetString(1);
            }
        }

        var tickets = new List<Ticket>();
        using (var cmd = _write.CreateCommand())
        {
            cmd.CommandText = "SELECT ticket_id, code, status, valid_days, gate_groups, source FROM tickets";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                tickets.Add(new TicketDto(r.GetString(0), r.GetString(1), r.GetString(2),
                    Split(r.GetString(3)), JsonSerializer.Deserialize<List<string>>(r.GetString(4))!, r.GetString(5)).ToTicket());
            }
        }

        var states = new Dictionary<string, TicketState>(StringComparer.Ordinal);
        using (var cmd = _write.CreateCommand())
        {
            cmd.CommandText = """
                SELECT ticket_id, presence, evidence, revision, pending_grant_id, pending_lane, pending_direction,
                       pending_expires_ms, before_presence, before_evidence, verified_entries, estimated_entries,
                       verified_exits, estimated_exits FROM ticket_state
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                PendingGrant? pending = r.IsDBNull(4)
                    ? null
                    : new PendingGrant(r.GetString(4), r.GetString(5), Enum.Parse<Direction>(r.GetString(6)),
                        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(7)));
                states[r.GetString(0)] = new TicketState(
                    Enum.Parse<Presence>(r.GetString(1)), Enum.Parse<Evidence>(r.GetString(2)), r.GetInt64(3), pending,
                    Enum.Parse<Presence>(r.GetString(8)), Enum.Parse<Evidence>(r.GetString(9)),
                    r.GetInt32(10), r.GetInt32(11), r.GetInt32(12), r.GetInt32(13));
            }
        }

        var grants = new Dictionary<string, GrantRow>(StringComparer.Ordinal);
        using (var cmd = _write.CreateCommand())
        {
            cmd.CommandText = "SELECT grant_id, ticket_id, lane_id, direction, expires_ms, awaits_sensor, status, created_ms FROM grants WHERE status IN ('pending','expired')";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var g = ReadGrant(r);
                grants[g.GrantId] = g;
            }
        }

        var counts = new Dictionary<(string, string), int>();
        using (var cmd = _write.CreateCommand())
        {
            cmd.CommandText = "SELECT outcome, reason, COUNT(*) FROM attempts GROUP BY outcome, reason";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                counts[(r.GetString(0), r.GetString(1))] = r.GetInt32(2);
            }
        }

        var anonymous = new Dictionary<string, int>(StringComparer.Ordinal);
        using (var cmd = _write.CreateCommand())
        {
            cmd.CommandText = "SELECT lane_id, COUNT(*) FROM sensor_events WHERE result = 'Anonymous' GROUP BY lane_id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                anonymous[r.GetString(0)] = r.GetInt32(1);
            }
        }

        return new LoadedState(
            meta.GetValueOrDefault("exhibition_id"),
            meta.TryGetValue("list_version", out var v) ? long.Parse(v, CultureInfo.InvariantCulture) : 0,
            meta.GetValueOrDefault("list_digest"),
            meta.TryGetValue("policy", out var p) ? Json.Deserialize<PolicyDto>(p) : null,
            meta.TryGetValue("last_trusted_ms", out var t) ? DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(t, CultureInfo.InvariantCulture)) : null,
            tickets, states, grants, counts, anonymous)
        {
            SigningKeys = meta.TryGetValue("signing_keys", out var sk) ? Json.Deserialize<List<Turnike.Core.Security.SigningKeyDto>>(sk) : [],
            RevokedCodeIds = meta.TryGetValue("revoked_code_ids", out var rc) ? Json.Deserialize<List<string>>(rc) : [],
        };
    }

    public void BindExhibition(string exhibitionId)
    {
        using var tx = _write.BeginTransaction();
        UpsertMeta(tx, "exhibition_id", exhibitionId);
        tx.Commit();
    }

    public GrantRow? FindGrant(string grantId)
    {
        using var cmd = _write.CreateCommand();
        cmd.CommandText = "SELECT grant_id, ticket_id, lane_id, direction, expires_ms, awaits_sensor, status, created_ms FROM grants WHERE grant_id = $id";
        cmd.Parameters.AddWithValue("$id", grantId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadGrant(r) : null;
    }

    public AttemptRow? FindAttempt(string laneId, string requestId)
    {
        using var cmd = _write.CreateCommand();
        cmd.CommandText = "SELECT lane_id, request_id, attempt_id, code_hash, outcome, reason, response_json, created_ms FROM attempts WHERE lane_id = $l AND request_id = $r";
        cmd.Parameters.AddWithValue("$l", laneId);
        cmd.Parameters.AddWithValue("$r", requestId);
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new AttemptRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6),
                DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(7)))
            : null;
    }

    public (string PayloadHash, string TicketId)? FindKioskRequest(string requestId)
    {
        using var cmd = _write.CreateCommand();
        cmd.CommandText = "SELECT payload_hash, ticket_id FROM kiosk_requests WHERE request_id = $r";
        cmd.Parameters.AddWithValue("$r", requestId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.GetString(1)) : null;
    }

    public string? FindSensorEvent(string laneId, string sensorEventId)
    {
        using var cmd = _write.CreateCommand();
        cmd.CommandText = "SELECT result FROM sensor_events WHERE lane_id = $l AND sensor_event_id = $s";
        cmd.Parameters.AddWithValue("$l", laneId);
        cmd.Parameters.AddWithValue("$s", sensorEventId);
        return cmd.ExecuteScalar() as string;
    }

    // ---------- Yazma: her çağrı tek kalıcı işlemdir ----------

    /// <summary>Bir yazma işlemi. Hata olursa hiçbir parçası kalıcı olmaz.</summary>
    public long[] Write(Action<WriteBatch> build)
    {
        if (_faults.FailWrites)
        {
            throw new IOException("Simulated storage failure");
        }

        using var tx = _write.BeginTransaction();
        var batch = new WriteBatch(this, tx);
        build(batch);
        _faults.BeforeCommit?.Invoke();
        tx.Commit();
        return [.. batch.Seqs];
    }

    public sealed class WriteBatch
    {
        private readonly EdgeStore _store;
        private readonly SqliteTransaction _tx;

        internal WriteBatch(EdgeStore store, SqliteTransaction tx)
        {
            _store = store;
            _tx = tx;
        }

        internal List<long> Seqs { get; } = [];

        public void Attempt(AttemptRow a) => _store.Cmd(_tx, """
            INSERT INTO attempts(lane_id, request_id, attempt_id, code_hash, outcome, reason, response_json, created_ms)
            VALUES($l,$r,$a,$h,$o,$re,$j,$c)
            """, ("$l", a.LaneId), ("$r", a.RequestId), ("$a", a.AttemptId), ("$h", a.CodeHash), ("$o", a.Outcome),
            ("$re", a.Reason), ("$j", a.ResponseJson), ("$c", a.CreatedAt.ToUnixTimeMilliseconds()));

        public void UpdateAttempt(string laneId, string requestId, string outcome, string reason, string responseJson) => _store.Cmd(_tx,
            "UPDATE attempts SET outcome=$o, reason=$re, response_json=$j WHERE lane_id=$l AND request_id=$r",
            ("$o", outcome), ("$re", reason), ("$j", responseJson), ("$l", laneId), ("$r", requestId));

        public void State(string ticketId, TicketState s) => _store.Cmd(_tx, """
            INSERT INTO ticket_state(ticket_id, presence, evidence, revision, pending_grant_id, pending_lane, pending_direction,
                pending_expires_ms, before_presence, before_evidence, verified_entries, estimated_entries, verified_exits, estimated_exits)
            VALUES($t,$p,$e,$rev,$pg,$pl,$pd,$px,$bp,$be,$ve,$ee,$vx,$ex)
            ON CONFLICT(ticket_id) DO UPDATE SET presence=excluded.presence, evidence=excluded.evidence, revision=excluded.revision,
                pending_grant_id=excluded.pending_grant_id, pending_lane=excluded.pending_lane, pending_direction=excluded.pending_direction,
                pending_expires_ms=excluded.pending_expires_ms, before_presence=excluded.before_presence, before_evidence=excluded.before_evidence,
                verified_entries=excluded.verified_entries, estimated_entries=excluded.estimated_entries,
                verified_exits=excluded.verified_exits, estimated_exits=excluded.estimated_exits
            """,
            ("$t", ticketId), ("$p", s.Presence.ToString()), ("$e", s.Evidence.ToString()), ("$rev", s.Revision),
            ("$pg", s.Pending?.GrantId), ("$pl", s.Pending?.LaneId), ("$pd", s.Pending?.Direction.ToString()),
            ("$px", s.Pending?.ExpiresAt.ToUnixTimeMilliseconds()), ("$bp", s.PresenceBeforePending.ToString()),
            ("$be", s.EvidenceBeforePending.ToString()), ("$ve", s.VerifiedEntries), ("$ee", s.EstimatedEntries),
            ("$vx", s.VerifiedExits), ("$ex", s.EstimatedExits));

        public void Grant(GrantRow g) => _store.Cmd(_tx, """
            INSERT INTO grants(grant_id, ticket_id, lane_id, direction, expires_ms, awaits_sensor, status, created_ms)
            VALUES($g,$t,$l,$d,$x,$a,$s,$c)
            """, ("$g", g.GrantId), ("$t", g.TicketId), ("$l", g.LaneId), ("$d", g.Direction.ToString()),
            ("$x", g.ExpiresAt.ToUnixTimeMilliseconds()), ("$a", g.AwaitsSensor ? 1 : 0), ("$s", g.Status), ("$c", g.CreatedAt.ToUnixTimeMilliseconds()));

        public void GrantStatus(string grantId, string status) =>
            _store.Cmd(_tx, "UPDATE grants SET status=$s WHERE grant_id=$g", ("$s", status), ("$g", grantId));

        public void SensorEvent(string laneId, string sensorEventId, string? grantId, string result, DateTimeOffset at) => _store.Cmd(_tx,
            "INSERT INTO sensor_events(lane_id, sensor_event_id, grant_id, result, created_ms) VALUES($l,$s,$g,$r,$c)",
            ("$l", laneId), ("$s", sensorEventId), ("$g", grantId), ("$r", result), ("$c", at.ToUnixTimeMilliseconds()));

        public void Ticket(Ticket t, long listVersion) => Tickets([t], listVersion);

        /// <summary>Toplu bilet yazımı: tek hazırlanmış komut, parametreler yeniden kullanılır.</summary>
        public void Tickets(IEnumerable<Ticket> tickets, long listVersion)
        {
            using var cmd = _store._write.CreateCommand();
            cmd.Transaction = _tx;
            cmd.CommandText = """
                INSERT INTO tickets(ticket_id, code, status, valid_days, gate_groups, source, list_version)
                VALUES($id,$c,$s,$d,$g,$src,$v)
                ON CONFLICT(ticket_id) DO UPDATE SET code=excluded.code, status=excluded.status, valid_days=excluded.valid_days,
                    gate_groups=excluded.gate_groups, source=excluded.source, list_version=excluded.list_version
                """;
            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            var pC = cmd.Parameters.Add("$c", SqliteType.Text);
            var pS = cmd.Parameters.Add("$s", SqliteType.Text);
            var pD = cmd.Parameters.Add("$d", SqliteType.Text);
            var pG = cmd.Parameters.Add("$g", SqliteType.Text);
            var pSrc = cmd.Parameters.Add("$src", SqliteType.Text);
            cmd.Parameters.AddWithValue("$v", listVersion);
            cmd.Prepare();
            foreach (var t in tickets)
            {
                var dto = TicketDto.From(t);
                pId.Value = dto.TicketId;
                pC.Value = dto.Code;
                pS.Value = dto.Status;
                pD.Value = string.Join(",", dto.ValidDays);
                pG.Value = JsonSerializer.Serialize(dto.GateGroups);
                pSrc.Value = dto.Source;
                cmd.ExecuteNonQuery();
            }
        }

        public void KioskRequest(string requestId, string payloadHash, string ticketId, DateTimeOffset at) => _store.Cmd(_tx,
            "INSERT INTO kiosk_requests(request_id, payload_hash, ticket_id, created_ms) VALUES($r,$h,$t,$c)",
            ("$r", requestId), ("$h", payloadHash), ("$t", ticketId), ("$c", at.ToUnixTimeMilliseconds()));

        public void Meta(string key, string value) => _store.UpsertMeta(_tx, key, value);

        public long Outbox(OutboxEvent e)
        {
            var (edge, epoch) = _store.Stream;
            if (edge is null)
            {
                throw new InvalidOperationException("Kutu kimliği bağlanmadan olay yazılamaz.");
            }

            _store.Cmd(_tx, """
                INSERT INTO outbox(event_id, type, occurred_ms, payload, edge_id, epoch, stream_seq)
                VALUES($e,$t,$o,$p,$edge,$epoch,
                    (SELECT COALESCE(MAX(stream_seq),0)+1 FROM outbox WHERE edge_id=$edge AND epoch=$epoch))
                """,
                ("$e", e.EventId), ("$t", e.Type), ("$o", e.OccurredAt.ToUnixTimeMilliseconds()), ("$p", e.Payload),
                ("$edge", edge), ("$epoch", epoch));
            using var cmd = _store._write.CreateCommand();
            cmd.Transaction = _tx;
            cmd.CommandText = "SELECT last_insert_rowid()";
            var seq = (long)cmd.ExecuteScalar()!;
            Seqs.Add(seq);
            return seq;
        }
    }

    // ---------- Gönderim kuyruğu ----------

    /// <summary>Ayrı okuma bağlantısıyla bekleyen olaylar. Yazma kilidini tutmaz.</summary>
    public List<StoredOutbox> ReadPendingOutbox(int limit)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT seq, event_id, type, occurred_ms, payload, edge_id, epoch, stream_seq FROM outbox WHERE status = 0 ORDER BY seq LIMIT $n";
        cmd.Parameters.AddWithValue("$n", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<StoredOutbox>();
        while (r.Read())
        {
            list.Add(new StoredOutbox(r.GetInt64(0), r.GetString(1), r.GetString(2),
                DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3)), r.GetString(4), r.GetString(5), r.GetInt32(6), r.GetInt64(7)));
        }

        return list;
    }

    public (int Pending, int Acked, int Conflict, long MaxSeq) OutboxCounts()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(SUM(status=0),0), COALESCE(SUM(status=1),0), COALESCE(SUM(status=2),0), COALESCE(MAX(seq),0) FROM outbox";
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt64(3));
    }

    /// <summary>Yalnız bulutun kalıcı kabulünden sonra çağrılır. Satırlar silinmez, yerel günlük olarak kalır.</summary>
    public void MarkOutbox(IEnumerable<long> seqs, int status, DateTimeOffset at)
    {
        if (_faults.FailWrites)
        {
            throw new IOException("Simulated storage failure");
        }

        using var tx = _write.BeginTransaction();
        foreach (var s in seqs)
        {
            Cmd(tx, "UPDATE outbox SET status=$st, acked_ms=$a WHERE seq=$s AND status=0", ("$st", status), ("$a", at.ToUnixTimeMilliseconds()), ("$s", s));
        }

        tx.Commit();
    }

    /// <summary>
    /// Çevrimiçi yedek (Master 15.3 adım 2). WAL etkin veritabanının yalnız ana dosyası kopyalanmaz;
    /// SQLite yedekleme API'si tutarlı bir kopya üretir.
    /// </summary>
    public void BackupTo(string path)
    {
        // Kaynak ayrı bağlantı: yazma bağlantısı karar kilidi altında kullanılır ve iş parçacığı güvenli değildir.
        // WAL'da okuyucu bağlantı tutarlı bir anlık görüntü verir; yedekleme kararları durdurmaz.
        using var source = new SqliteConnection(_connectionString);
        source.Open();
        using var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        dest.Open();
        source.BackupDatabase(dest);
    }

    // ---------- Yardımcılar ----------

    private void DeleteMeta(SqliteTransaction tx, string key) => Cmd(tx, "DELETE FROM meta WHERE key=$k", ("$k", key));

    private void UpsertMeta(SqliteTransaction tx, string key, string value) =>
        Cmd(tx, "INSERT INTO meta(key, value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value", ("$k", key), ("$v", value));

    private void Cmd(SqliteTransaction tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = _write.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        cmd.ExecuteNonQuery();
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static GrantRow ReadGrant(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), Enum.Parse<Direction>(r.GetString(3)),
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(4)), r.GetInt64(5) == 1, r.GetString(6),
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(7)));

    private static List<string> Split(string s) => s.Length == 0 ? [] : [.. s.Split(',')];

    public void Dispose()
    {
        _write.Dispose();
    }
}
