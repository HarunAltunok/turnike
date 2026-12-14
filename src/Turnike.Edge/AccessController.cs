using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Turnike.Core;
using Turnike.Core.Security;

namespace Turnike.Edge;

public sealed record ScanRequest(string? RequestId, string? Code);

public sealed record ScanResponse(
    bool Open,
    Outcome Outcome,
    Reason Reason,
    IReadOnlyList<Reason> Warnings,
    string? GrantId,
    DateTimeOffset? GrantExpiresAt,
    bool AwaitsSensor,
    string AttemptId,
    bool Replayed,
    string Message,
    long ListVersion);

public sealed record PassageRequest(string? SensorEventId, string? GrantId);

public sealed record PassageResponse(string Result, string? TicketId, bool Replayed);

public sealed record KioskTicketRequest(string? RequestId, List<string>? ValidDays, List<string>? GateGroups);

public sealed record KioskTicketResponse(string TicketId, string Code, bool Replayed);

public enum ActivationStatus
{
    Activated,
    AlreadyActive,
    Rejected,
}

public sealed record ActivationResult(
    ActivationStatus Status,
    long Version,
    int Added,
    int Updated,
    int Unchanged,
    int MissingKept,
    string? Error);

public sealed record RecentDecision(DateTimeOffset At, string LaneId, Outcome Outcome, Reason Reason, IReadOnlyList<Reason> Warnings, string? TicketRef);

/// <summary>Kapıya iletilecek hata (HTTP durum kodu ile).</summary>
public sealed class EdgeRequestException(int statusCode, string error) : Exception(error)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// Edge'in tek yetkili karar noktası. Bütün durum değişiklikleri tek kilit altında sıralanır:
/// bellekte bul → çekirdek karar verir → rezervasyon + karar + gönderim kaydı tek SQLite işleminde kalıcılaşır →
/// ancak sonra bellek güncellenir ve kapıya izin döner (Master 9.1).
/// </summary>
public sealed class AccessController
{
    private const int MaxCodeLength = 4096;
    private const int MaxIdLength = 128;
    private const int RecentLimit = 50;

    private readonly EdgeOptions _options;
    private readonly EdgeStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger<AccessController> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Lane> _lanes;
    private readonly Dictionary<string, LaneOptions> _laneOptions;

    private Dictionary<string, Ticket> _byCode = new(StringComparer.Ordinal);
    private Dictionary<string, Ticket> _byId = new(StringComparer.Ordinal);
    private Dictionary<string, TicketState> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GrantRow> _openGrants = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Outcome, string Reason), int> _decisionCounts = [];
    private readonly Dictionary<string, int> _anonymousPassages = new(StringComparer.Ordinal);
    private readonly Queue<RecentDecision> _recent = new();

    private ExhibitionPolicy? _policy;
    private PolicyDto? _policyDto;
    private long _listVersion;
    private string? _listDigest;
    private volatile bool _storageHealthy = true;
    private volatile bool _clockTrusted = true;
    private string? _startupError;
    private bool _initialized;
    private int _epoch;
    private FenceInfo? _fence;
    private bool _gapUnresolved;
    private string? _takeoverFrom;
    private DateTimeOffset? _takeoverAt;
    private List<SigningKeyDto> _listKeys = [];
    private HashSet<string> _revokedCodeIds = new(StringComparer.Ordinal);
    private SignedQr.Verifier _verifier;

    public AccessController(IOptions<EdgeOptions> options, EdgeStore store, TimeProvider time, ILogger<AccessController> log)
    {
        _options = options.Value;
        _store = store;
        _time = time;
        _log = log;
        var duplicate = _options.Lanes.GroupBy(l => l.LaneId, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1 || string.IsNullOrEmpty(g.Key));
        if (duplicate is not null)
        {
            throw new InvalidOperationException($"Hat yapılandırması hatalı: '{duplicate.Key}' boş veya tekrarlı.");
        }

        if (_options.Lanes.FirstOrDefault(l => l.Shadow && l.Command is not null) is { } bad)
        {
            throw new InvalidOperationException($"Gölge hattı '{bad.LaneId}' kapı komutu taşıyamaz (Master 19.1 adım 3).");
        }

        _laneOptions = _options.Lanes.ToDictionary(l => l.LaneId, StringComparer.Ordinal);
        _lanes = _options.Lanes.ToDictionary(l => l.LaneId, l => l.ToLane(), StringComparer.Ordinal);
        Metrics = new LatencyRecorder();
        _verifier = BuildVerifier([]);
    }

    /// <summary>Yapılandırmadaki sabit anahtarlar + listeyle gelenler. Aynı kid iptal edilmişse iptal kazanır.</summary>
    private SignedQr.Verifier BuildVerifier(IEnumerable<SigningKeyDto> listKeys) => new(
        _options.SignedQr.Keys.Select(k => k.ToDto()).Concat(listKeys),
        _options.SignedQr.Audience,
        TimeSpan.FromSeconds(Math.Max(0, _options.SignedQr.MaxClockSkewSeconds)));

    /// <summary>Kutunun bildiği imzalı QR anahtarları (durum ekranı için; özel anahtar yok).</summary>
    public IReadOnlyCollection<SigningKeyDto> SigningKeys
    {
        get
        {
            _gate.Wait();
            try
            {
                return _verifier.Keys;
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    public LatencyRecorder Metrics { get; }

    public bool Ready => _initialized && _policy is not null && _storageHealthy && _startupError is null && _fence is null;

    public bool ClockTrusted => _clockTrusted;

    public bool StorageHealthy => _storageHealthy;

    public long ListVersion => _listVersion;

    /// <summary>Bu kutunun geçerli yetki dönemi (veritabanında saklanır).</summary>
    public int Epoch => _epoch;

    /// <summary>Bu veritabanı yedekten devralındıysa eski sahibi ("kutu:dönem").</summary>
    public string? TakeoverFrom => _takeoverFrom;

    public DateTimeOffset? TakeoverAt => _takeoverAt;

    /// <summary>Kutu başka bir kutu tarafından devralındıysa nedeni; giriş kararı üretilmez.</summary>
    public FenceInfo? Fence => _fence;

    // ---------------------------------------------------------------- Başlangıç

    /// <summary>
    /// SQLite'tan liste, durumlar, açık izinler ve sayaçlar yüklenir. Kontroller bitene kadar giriş hazır sayılmaz
    /// (MIMARI-v0.1 §5). Yeniden başlamada bekleyen izinler belirsize çekilir: eski monoton değerle karar alınmaz
    /// (Master 8.4).
    /// </summary>
    public void Initialize()
    {
        _gate.Wait();
        try
        {
            var check = _store.QuickCheck();
            if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
            {
                _startupError = $"SQLite quick_check: {check}";
                _log.LogCritical("Veritabanı bütünlük kontrolü başarısız: {Check}", check);
                return;
            }

            var identity = _store.BindIdentity(_options.EdgeId, _options.Epoch);
            if (identity.EdgeId != _options.EdgeId)
            {
                // Başka kutunun veritabanı elle kopyalanmış: devralma aracı kullanılmadan karar verilmez (Master 15.3).
                _startupError = $"Veritabanı '{identity.EdgeId}' kutusuna ait, bu kutu '{_options.EdgeId}'. Devralma için turnike-tool backup restore kullanın.";
                _log.LogCritical("{Error}", _startupError);
                return;
            }

            _epoch = identity.Epoch;
            _fence = identity.Fence is null ? null : Json.Deserialize<FenceInfo>(identity.Fence);
            _gapUnresolved = identity.GapUnresolved;
            _takeoverFrom = identity.TakeoverFrom;
            _takeoverAt = identity.TakeoverAt;
            if (_fence is not null)
            {
                _log.LogCritical("Bu kutunun yetkisi {Holder} (dönem {Epoch}) tarafından devralınmış; girişte karar üretilmeyecek.",
                    _fence.HolderEdgeId, _fence.HolderEpoch);
            }

            var loaded = _store.Load();
            if (loaded.ExhibitionId is null)
            {
                _store.BindExhibition(_options.ExhibitionId);
            }
            else if (loaded.ExhibitionId != _options.ExhibitionId)
            {
                _startupError = $"Veritabanı '{loaded.ExhibitionId}' etkinliğine ait, yapılandırma '{_options.ExhibitionId}'.";
                _log.LogCritical("{Error}", _startupError);
                return;
            }

            foreach (var t in loaded.Tickets)
            {
                _byId[t.TicketId] = t;
                if (t.Source != TicketSource.Signed)
                {
                    // İmzalı biletin saklanan "kodu" yer tutucudur; ham değerle aranırsa sahte QR'la giriş olurdu.
                    _byCode[t.Code] = t;
                }
            }

            _listKeys = loaded.SigningKeys;
            _revokedCodeIds = loaded.RevokedCodeIds.ToHashSet(StringComparer.Ordinal);
            _verifier.Dispose();
            _verifier = BuildVerifier(_listKeys);

            _states = loaded.States;
            foreach (var g in loaded.OpenGrants.Values)
            {
                _openGrants[g.GrantId] = g;
            }

            foreach (var kv in loaded.DecisionCounts)
            {
                _decisionCounts[kv.Key] = kv.Value;
            }

            foreach (var kv in loaded.AnonymousPassages)
            {
                _anonymousPassages[kv.Key] = kv.Value;
            }

            _listVersion = loaded.ListVersion;
            _listDigest = loaded.ListDigest;
            if (loaded.Policy is not null)
            {
                _policyDto = loaded.Policy;
                _policy = loaded.Policy.ToPolicy(_options.ExhibitionId);
            }

            var now = _time.GetUtcNow();
            if (loaded.LastTrustedTime is { } last && now < last - TimeSpan.FromSeconds(_options.ClockBackwardToleranceSeconds))
            {
                _clockTrusted = false;
                _log.LogError("Sistem saati son güvenilir zamandan geride: {Now} < {Last}. Girişler görevliye yönlendirilecek.", now, last);
            }

            _initialized = true;
            ExpireOpenGrants(now, onRestart: true);
            _log.LogInformation("Edge hazır: liste {Version}, {Tickets} bilet, {States} durum, {Grants} açık izin",
                _listVersion, _byId.Count, _states.Count, _openGrants.Count);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------- Okutma

    /// <param name="deadlineMs">Cihazın bildirdiği bekleme sınırından türetilmiş bütçe; hattın sınırından büyükse hattınki geçerlidir.</param>
    /// <param name="deferredCommand">Açma kararı ayrı bir yolla (ör. MQTT cihaz teyidi) sonradan teyit edilecek; sonuç
    /// <see cref="ResolveCommandAsync"/> ile bildirilir.</param>
    public async Task<ScanResponse> ScanAsync(string laneId, ScanRequest request, long arrivalTimestamp, CancellationToken ct = default,
        int? deadlineMs = null, bool deferredCommand = false)
    {
        if (!_lanes.TryGetValue(laneId, out var lane))
        {
            throw new EdgeRequestException(404, $"Bilinmeyen hat '{laneId}'.");
        }

        var laneOpt = _laneOptions[laneId];
        if (string.IsNullOrEmpty(request.RequestId) || request.RequestId.Length > MaxIdLength)
        {
            throw new EdgeRequestException(400, "requestId zorunlu ve en fazla 128 karakter.");
        }

        if (request.Code is null || request.Code.Length == 0 || request.Code.Length > MaxCodeLength)
        {
            throw new EdgeRequestException(400, "code zorunlu ve en fazla 4096 karakter.");
        }

        var codeHash = CodeHash.Of(request.Code);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var budget = Math.Max(1, Math.Min(laneOpt.DeadlineMs, deadlineMs ?? int.MaxValue));
            var response = ScanLocked(lane, laneOpt, request.RequestId, request.Code, codeHash, arrivalTimestamp, budget, deferredCommand);
            Metrics.Record(_time.GetElapsedTime(arrivalTimestamp));
            return response;
        }
        finally
        {
            _gate.Release();
        }
    }

    private ScanResponse ScanLocked(Lane lane, LaneOptions laneOpt, string requestId, string code, string codeHash, long arrivalTs, int budgetMs,
        bool deferredCommand)
    {
        var now = _time.GetUtcNow();

        // Aynı cihaz isteğinin tekrarı yeni hak doğurmaz (Master 8.2, T04/T05).
        var existing = SafeFindAttempt(lane.LaneId, requestId);
        if (existing is not null)
        {
            if (existing.CodeHash != codeHash)
            {
                throw new EdgeRequestException(409, "Aynı requestId farklı içerikle geldi (Master 10.3).");
            }

            var stored = Json.Deserialize<ScanResponse>(existing.ResponseJson);
            var stillValid = stored.GrantId is not null && stored.GrantExpiresAt > now
                && _openGrants.TryGetValue(stored.GrantId, out var g) && g.Status == GrantStatus.Pending;
            var reopen = stored.Open && laneOpt.ReplayOpensGate && (stillValid || (!stored.AwaitsSensor && stored.GrantExpiresAt > now));
            return stored with { Open = reopen, Replayed = true };
        }

        var (ticket, credentialError, signedNew, signed) = Resolve(code, now);
        var before = ticket is null ? TicketState.Initial : _states.GetValueOrDefault(ticket.TicketId, TicketState.Initial);
        var policy = _policy ?? FallbackPolicy();
        var grantId = NewId();
        var attemptId = NewId();
        var decision = DecisionEngine.Evaluate(new ScanInput(ticket, lane, policy, before, now, grantId, Ready, _clockTrusted,
            Authoritative: _fence is null, TakeoverGapUnresolved: _gapUnresolved, CredentialError: credentialError));

        if (laneOpt.Shadow)
        {
            // Gölge: karar kaydedilir, durum ve izin oluşmaz; yanıt açma değildir.
            decision = decision with { NewState = null, Grant = null };
            signedNew = null;
        }

        // Süre bütçesi: kalıcı yazmadan önce aşılmışsa izin üretme.
        var deadline = TimeSpan.FromMilliseconds(budgetMs);
        if (decision.OpensGate && !laneOpt.Shadow && _time.GetElapsedTime(arrivalTs) > deadline)
        {
            decision = new Decision(Outcome.Deny, Reason.DeadlineExceeded, decision.Warnings,
                decision.NewState is { } ns && ns.Presence == Presence.Uncertain && before.Presence != Presence.Uncertain ? ns : null, null);
        }

        // Bekleyen iznin süresi bu okutmada doldu mu? Çekirdek durum önerdiyse bu öneri süresi dolmuş durumdan türemiştir.
        var expired = decision.NewState is not null && before.Pending is not null
            && before.Presence is Presence.EntryPending or Presence.ExitPending
            && DecisionEngine.Expire(before, now).Presence == Presence.Uncertain;
        var supersededGrant = decision.Grant is not null && before.Pending is not null ? before.Pending.GrantId : null;

        var response = new ScanResponse(
            decision.OpensGate && !laneOpt.Shadow, decision.Outcome, decision.Reason, decision.Warnings,
            decision.Grant?.GrantId, decision.Grant?.ExpiresAt, decision.Grant?.AwaitsSensor ?? false,
            attemptId, false, Display(decision), _listVersion);

        var newGrant = decision.Grant is { } gp && ticket is not null
            ? new GrantRow(gp.GrantId, ticket.TicketId, lane.LaneId, lane.Direction, gp.ExpiresAt, gp.AwaitsSensor,
                gp.AwaitsSensor ? GrantStatus.Pending : GrantStatus.Delivered, now)
            : null;

        var stateChanged = ticket is not null && decision.NewState is not null && decision.NewState != before;
        var storeSigned = signedNew is not null && stateChanged;
        try
        {
            _store.Write(b =>
            {
                if (storeSigned)
                {
                    // Listede olmayan imzalı bilet, durumu ilk kez değişirken kalıcı olur (izin vermeden önce, Master 9.1).
                    b.Ticket(signedNew!, _listVersion);
                    b.Outbox(Event(EventTypes.SignedTicketSeen, now, new
                    {
                        ticketId = signedNew!.TicketId,
                        codeId = signed!.Claims!.CodeId,
                        kid = signed.Key!.Kid,
                        issuer = signed.Claims.Issuer,
                        validDays = signed.Claims.Days,
                        gateGroups = signed.Claims.Groups,
                        expiresAt = DateTimeOffset.FromUnixTimeSeconds(signed.Claims.Expires),
                    }));
                }

                b.Attempt(new AttemptRow(lane.LaneId, requestId, attemptId, codeHash, decision.Outcome.ToString(),
                    decision.Reason.ToString(), Json.Serialize(response), now));
                if (stateChanged)
                {
                    b.State(ticket!.TicketId, decision.NewState!);
                }

                if (expired)
                {
                    b.GrantStatus(before.Pending!.GrantId, GrantStatus.Expired);
                    b.Outbox(Event(EventTypes.GrantExpired, now, new
                    {
                        grantId = before.Pending.GrantId,
                        ticketId = ticket!.TicketId,
                        state = TicketStateDto.From(DecisionEngine.Expire(before, now)),
                    }));
                }

                if (supersededGrant is not null)
                {
                    b.GrantStatus(supersededGrant, GrantStatus.Superseded);
                }

                if (newGrant is not null)
                {
                    b.Grant(newGrant);
                }

                b.Outbox(DecisionEvent(now, attemptId, requestId, lane, ticket, codeHash, decision, signed, laneOpt.Shadow));
                b.Meta("last_trusted_ms", now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
            });
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            return StorageFailed(e, lane, decision, attemptId);
        }

        // Kalıcı işlem başarılı: belleği güncelle.
        if (storeSigned)
        {
            _byId[signedNew!.TicketId] = signedNew;
        }

        if (stateChanged)
        {
            _states[ticket!.TicketId] = decision.NewState!;
        }

        if (expired && _openGrants.TryGetValue(before.Pending!.GrantId, out var eg))
        {
            _openGrants[eg.GrantId] = eg with { Status = GrantStatus.Expired };
        }

        if (supersededGrant is not null)
        {
            _openGrants.Remove(supersededGrant);
        }

        if (newGrant is { AwaitsSensor: true })
        {
            _openGrants[newGrant.GrantId] = newGrant;
        }

        Count(decision.Outcome, decision.Reason);
        Remember(now, lane.LaneId, decision, ticket);

        // Kalıcı yazma sırasında süre dolduysa açma gönderilmez; teslim edilmediği ayrı kayda bağlanır (Master 9.1 adım 8).
        if (decision.OpensGate && !laneOpt.Shadow && _time.GetElapsedTime(arrivalTs) > deadline)
        {
            return UndoGrant(lane, requestId, ticket, before, decision.NewState, newGrant, response, now,
                "deadline_exceeded", Reason.DeadlineExceeded, "Süre doldu, tekrar okutun");
        }

        // Ayrı kapı komutu olan hatta karar henüz uygulanmadı; komut sonucu gelene kadar geri alma bilgisi tutulur.
        if (decision.OpensGate && !laneOpt.Shadow && (laneOpt.Command is not null || deferredCommand))
        {
            PruneUndoable(now);
            _undoable[attemptId] = new Undoable(lane, requestId, ticket, before, decision.NewState, newGrant, response, now);
        }

        return response;
    }

    // Sensörlü hatta son doğrulanmış geçişten beri süresi dolan izinler (yalnız bellekte; sağlık sinyali için).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _expiredStreak = new(StringComparer.Ordinal);

    public int ExpiredWithoutPassage(string laneId) => _expiredStreak.GetValueOrDefault(laneId);

    private sealed record Undoable(Lane Lane, string RequestId, Ticket? Ticket, TicketState Before, TicketState? After, GrantRow? Grant,
        ScanResponse Response, DateTimeOffset At);

    private readonly Dictionary<string, Undoable> _undoable = new(StringComparer.Ordinal);

    private void PruneUndoable(DateTimeOffset now)
    {
        if (_undoable.Count < 256)
        {
            return;
        }

        foreach (var k in _undoable.Where(kv => now - kv.Value.At > TimeSpan.FromMinutes(1)).Select(kv => kv.Key).ToList())
        {
            _undoable.Remove(k);
        }
    }

    /// <summary>
    /// Ayrı kapı komutunun sonucunu kaydeder. Komut uygulanmadıysa (cihaz reddetti, bağlanılamadı, bütçe doldu) izin geri
    /// alınır: kapı açılmadığı kesindir, bilet önceki durumuna döner. Sonuç bilinmiyorsa izin yerinde kalır (kapı açılmış
    /// olabilir) ve olay incelemeye düşer. Yanıt cihaza gidecek son halidir.
    /// </summary>
    public async Task<ScanResponse> ResolveCommandAsync(ScanResponse response, Devices.CommandResult result, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_undoable.Remove(response.AttemptId, out var u))
            {
                return response;
            }

            var now = _time.GetUtcNow();
            var record = new
            {
                attemptId = response.AttemptId,
                grantId = response.GrantId,
                laneId = u.Lane.LaneId,
                outcome = result.Outcome.ToString(),
                statusCode = result.StatusCode,
                error = result.Error,
                attempts = result.Attempts,
                elapsedMs = Math.Round(result.ElapsedMs, 1),
            };

            switch (result.Outcome)
            {
                case Devices.CommandOutcome.Delivered:
                    TryPersist(b => b.Outbox(Event(EventTypes.GateCommand, now, record)));
                    return response;

                case Devices.CommandOutcome.Unknown:
                {
                    var unknown = response with { Message = "Kapı komutu teyit edilemedi, görevli kontrol etsin" };
                    TryPersist(b =>
                    {
                        b.UpdateAttempt(u.Lane.LaneId, u.RequestId, response.Outcome.ToString(), response.Reason.ToString(), Json.Serialize(unknown));
                        b.Outbox(Event(EventTypes.GateCommand, now, record));
                    });
                    return unknown;
                }

                default:
                {
                    // Karar sonrası bilet başka bir işlemle değiştiyse durum geri alınmaz (yalnız izin kapanır).
                    var current = u.Ticket is null ? null : _states.GetValueOrDefault(u.Ticket.TicketId);
                    var after = u.After is not null && ReferenceEquals(current, u.After) ? u.After : null;
                    TryPersist(b => b.Outbox(Event(EventTypes.GateCommand, now, record)));
                    return UndoGrant(u.Lane, u.RequestId, u.Ticket, u.Before, after, u.Grant, response, now,
                        "command_not_applied", Reason.GateCommandFailed, "Kapı açılamadı, tekrar okutun");
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void TryPersist(Action<EdgeStore.WriteBatch> write)
    {
        try
        {
            _store.Write(write);
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            MarkStorageFailed(e);
        }
    }

    private ScanResponse UndoGrant(Lane lane, string requestId, Ticket? ticket, TicketState before, TicketState? after,
        GrantRow? grant, ScanResponse original, DateTimeOffset now, string cause, Reason reason, string message)
    {
        var late = original with { Open = false, Outcome = Outcome.Deny, Reason = reason, Message = message };
        var anchor = DecisionEngine.Expire(before, now);
        TicketState? undone = ticket is not null && after is not null
            ? DecisionEngine.UndoUndeliveredGrant(anchor, after)
            : null;
        try
        {
            _store.Write(b =>
            {
                b.UpdateAttempt(lane.LaneId, requestId, Outcome.Deny.ToString(), reason.ToString(), Json.Serialize(late));
                if (grant is not null)
                {
                    b.GrantStatus(grant.GrantId, GrantStatus.Undelivered);
                    b.Outbox(Event(EventTypes.GrantCancelled, now, new
                    {
                        grantId = grant.GrantId,
                        ticketId = grant.TicketId,
                        attemptId = original.AttemptId,
                        cause,
                        state = undone is null ? null : TicketStateDto.From(undone),
                    }));
                }

                if (undone is not null)
                {
                    b.State(ticket!.TicketId, undone);
                }
            });
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            // İzin kalıcı ama teslim edilmedi. Durum tahmini olarak kalır; kapı açılmaz. Görevli incelemesi gerekir.
            MarkStorageFailed(e);
            return late;
        }

        if (grant is not null)
        {
            _openGrants.Remove(grant.GrantId);
        }

        if (undone is not null)
        {
            _states[ticket!.TicketId] = undone;
        }

        Uncount(original.Outcome, original.Reason);
        Count(Outcome.Deny, reason);
        return late;
    }

    private ScanResponse StorageFailed(Exception e, Lane lane, Decision decision, string attemptId)
    {
        MarkStorageFailed(e);

        // Kalıcılaşmayan giriş izni yok (Master 15.1). Çıkış yine de engellenmez.
        if (lane.Direction == Direction.Exit)
        {
            var warnings = decision.Warnings.Append(Reason.StorageFailure).ToList();
            return new ScanResponse(true, Outcome.Allow, Reason.Allowed, warnings, null, null, false, attemptId, false,
                "Çıkış serbest", _listVersion);
        }

        return new ScanResponse(false, Outcome.Deny, Reason.StorageFailure, [], null, null, false, attemptId, false,
            "Sistem sorunu, görevliye başvurun", _listVersion);
    }

    // ---------------------------------------------------------------- Fiziksel geçiş

    public async Task<PassageResponse> PassageAsync(string laneId, PassageRequest request, CancellationToken ct = default)
    {
        if (!_lanes.TryGetValue(laneId, out var lane))
        {
            throw new EdgeRequestException(404, $"Bilinmeyen hat '{laneId}'.");
        }

        if (string.IsNullOrEmpty(request.SensorEventId) || request.SensorEventId.Length > MaxIdLength)
        {
            throw new EdgeRequestException(400, "sensorEventId zorunlu ve en fazla 128 karakter.");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow();
            var previous = _store.FindSensorEvent(laneId, request.SensorEventId);
            if (previous is not null)
            {
                return new PassageResponse(previous, null, Replayed: true);
            }

            if (request.GrantId is null)
            {
                // Kimliksiz geçiş: bilet durumu değişmez, yalnız anonim akış sayılır (Master 9.2).
                PersistOrThrow(b =>
                {
                    b.SensorEvent(laneId, request.SensorEventId, null, "Anonymous", now);
                    b.Outbox(Event(EventTypes.Passage, now, new { laneId, direction = lane.Direction, sensorEventId = request.SensorEventId, result = "Anonymous" }));
                });
                _anonymousPassages[laneId] = _anonymousPassages.GetValueOrDefault(laneId) + 1;
                return new PassageResponse("Anonymous", null, false);
            }

            var grant = _openGrants.GetValueOrDefault(request.GrantId) ?? _store.FindGrant(request.GrantId);
            if (grant is null || grant.LaneId != laneId)
            {
                // Eşleşmeyen dönüş en yakın okutmaya zorla bağlanmaz (Master 9.2).
                PersistOrThrow(b =>
                {
                    b.SensorEvent(laneId, request.SensorEventId, request.GrantId, nameof(PassageResult.Unmatched), now);
                    b.Outbox(Event(EventTypes.Passage, now, new
                    {
                        laneId,
                        direction = lane.Direction,
                        sensorEventId = request.SensorEventId,
                        grantId = request.GrantId,
                        result = nameof(PassageResult.Unmatched),
                    }));
                });
                return new PassageResponse(nameof(PassageResult.Unmatched), null, false);
            }

            var state = _states.GetValueOrDefault(grant.TicketId, TicketState.Initial);
            var (result, next) = DecisionEngine.ApplyPassage(state, grant.GrantId, grant.Direction, grant.Status == GrantStatus.Passed);
            PersistOrThrow(b =>
            {
                b.SensorEvent(laneId, request.SensorEventId, grant.GrantId, result.ToString(), now);
                if (result != PassageResult.Duplicate)
                {
                    b.State(grant.TicketId, next);
                    b.GrantStatus(grant.GrantId, GrantStatus.Passed);
                }

                b.Outbox(Event(EventTypes.Passage, now, new
                {
                    laneId,
                    direction = grant.Direction,
                    sensorEventId = request.SensorEventId,
                    grantId = grant.GrantId,
                    ticketId = grant.TicketId,
                    result = result.ToString(),
                    state = TicketStateDto.From(next),
                }));
            });

            if (result != PassageResult.Duplicate)
            {
                _states[grant.TicketId] = next;
                _openGrants.Remove(grant.GrantId);
                _expiredStreak[laneId] = 0;
            }

            return new PassageResponse(result.ToString(), grant.TicketId, false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Cihaz iznin uygulanmadığını teyit etti. Bekleyen veya süresi dolmuş izin geri alınır, önceki durum döner.
    /// Sensörsüz hatlarda teslim edilmiş izin bu yolla geri alınamaz; görevli düzeltmesi gerekir.
    /// </summary>
    public async Task<string> GrantNotAppliedAsync(string laneId, string grantId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow();
            var grant = _openGrants.GetValueOrDefault(grantId) ?? _store.FindGrant(grantId);
            if (grant is null || grant.LaneId != laneId)
            {
                throw new EdgeRequestException(404, "İzin bu hatta bulunamadı.");
            }

            switch (grant.Status)
            {
                case GrantStatus.Cancelled:
                    return GrantStatus.Cancelled;
                case GrantStatus.Pending or GrantStatus.Expired:
                    break;
                default:
                    throw new EdgeRequestException(409, $"İzin durumu '{grant.Status}', geri alınamaz.");
            }

            var state = _states.GetValueOrDefault(grant.TicketId, TicketState.Initial);
            var next = DecisionEngine.CancelGrant(state, grantId);
            PersistOrThrow(b =>
            {
                b.GrantStatus(grantId, GrantStatus.Cancelled);
                if (next != state)
                {
                    b.State(grant.TicketId, next);
                }

                b.Outbox(Event(EventTypes.GrantCancelled, now, new { grantId, ticketId = grant.TicketId, cause = "not_applied", state = TicketStateDto.From(next) }));
            });
            _states[grant.TicketId] = next;
            _openGrants.Remove(grantId);
            return GrantStatus.Cancelled;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------- Süre dolumu ve sağlık

    /// <summary>Süresi dolan bekleyen izinleri belirsiz duruma taşır ve kalıcılaştırır.</summary>
    public async Task<int> SweepAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_storageHealthy)
            {
                TryRecoverStorage();
            }

            return _initialized && _storageHealthy ? ExpireOpenGrants(_time.GetUtcNow(), onRestart: false) : 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    private int ExpireOpenGrants(DateTimeOffset now, bool onRestart)
    {
        var due = _openGrants.Values
            .Where(g => g.Status == GrantStatus.Pending && (onRestart || g.ExpiresAt <= now))
            .ToList();
        if (due.Count == 0)
        {
            return 0;
        }

        var changes = new List<(GrantRow Grant, TicketState State)>();
        foreach (var g in due)
        {
            var state = _states.GetValueOrDefault(g.TicketId, TicketState.Initial);
            var next = state.Pending?.GrantId != g.GrantId
                ? state
                : DecisionEngine.Expire(state, onRestart ? DateTimeOffset.MaxValue : now);
            changes.Add((g, next));
        }

        try
        {
            _store.Write(b =>
            {
                foreach (var (g, s) in changes)
                {
                    b.GrantStatus(g.GrantId, GrantStatus.Expired);
                    if (!ReferenceEquals(s, _states.GetValueOrDefault(g.TicketId)))
                    {
                        b.State(g.TicketId, s);
                    }

                    b.Outbox(Event(EventTypes.GrantExpired, now, new { grantId = g.GrantId, ticketId = g.TicketId, onRestart, state = TicketStateDto.From(s) }));
                }
            });
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            MarkStorageFailed(e);
            return 0;
        }

        foreach (var (g, s) in changes)
        {
            _openGrants[g.GrantId] = g with { Status = GrantStatus.Expired };
            _states[g.TicketId] = s;
            if (!onRestart)
            {
                _expiredStreak.AddOrUpdate(g.LaneId, 1, (_, n) => n + 1);
            }
        }

        return changes.Count;
    }

    private void TryRecoverStorage()
    {
        try
        {
            _store.Write(b => b.Meta("storage_probe_ms", _time.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)));
            _storageHealthy = true;
            _log.LogWarning("Depolama yeniden yazılabilir, Edge tekrar hazır.");
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            // Hâlâ yazılamıyor; hazır değil.
        }
    }

    public async Task ConfirmClockAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow();
            PersistOrThrow(b => b.Meta("last_trusted_ms", now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)));
            _clockTrusted = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------- Kiosk

    /// <summary>
    /// İnternetsiz yerel bilet üretimi (Master 13.2). Aynı istek kimliği aynı bileti döndürür; farklı içerik çakışmadır.
    /// Bilet, istek sonucu ve gönderim kaydı aynı işlemde kalıcılaşır; ancak sonra QR döner.
    /// </summary>
    public async Task<KioskTicketResponse> IssueKioskTicketAsync(KioskTicketRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(request.RequestId) || request.RequestId.Length > MaxIdLength)
        {
            throw new EdgeRequestException(400, "requestId zorunlu ve en fazla 128 karakter.");
        }

        var days = new SortedSet<DateOnly>();
        foreach (var d in request.ValidDays ?? [])
        {
            if (!DateOnly.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                throw new EdgeRequestException(400, $"Geçersiz gün '{d}'.");
            }

            days.Add(day);
        }

        var groups = new SortedSet<string>(request.GateGroups ?? [], StringComparer.Ordinal);
        var payloadHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join(",", days.Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))) + "|" + string.Join("\u001f", groups))));

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existing = _store.FindKioskRequest(request.RequestId);
            if (existing is { } ex)
            {
                if (ex.PayloadHash != payloadHash)
                {
                    throw new EdgeRequestException(409, "Aynı kayıt isteği farklı içerikle geldi.");
                }

                var t = _byId[ex.TicketId];
                return new KioskTicketResponse(t.TicketId, t.Code, Replayed: true);
            }

            if (!Ready)
            {
                throw new EdgeRequestException(503, "Edge hazır değil; bağlı görevli masasına yönlendirin.");
            }

            if (_policy!.Days.Count > 0 && days.Any(d => !_policy.Days.Contains(d)))
            {
                throw new EdgeRequestException(400, "Gün etkinlik günleri dışında.");
            }

            string code;
            do
            {
                code = NewKioskCode();
            }
            while (_byCode.ContainsKey(code));

            var now = _time.GetUtcNow();
            var ticket = new Ticket(Guid.NewGuid().ToString(), code, TicketStatus.Active, days, groups, TicketSource.Kiosk);
            PersistOrThrow(b =>
            {
                b.Ticket(ticket, _listVersion);
                b.KioskRequest(request.RequestId, payloadHash, ticket.TicketId, now);
                b.Outbox(Event(EventTypes.TicketIssued, now, new { kioskRequestId = request.RequestId, ticket = TicketDto.From(ticket) }));
            });
            _byId[ticket.TicketId] = ticket;
            _byCode[ticket.Code] = ticket;
            return new KioskTicketResponse(ticket.TicketId, ticket.Code, false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------------------------------------------------------- Liste etkinleştirme

    /// <summary>
    /// Tam liste etkinleştirme (Master 11.2). Bütünlük doğrulanmadan çalışan liste değişmez. Yerel kiosk biletleri,
    /// iptaller ve içeride durumları korunur. Listede görünmeyen bilet kendiliğinden iptal edilmez (Master 13.1 adım 5).
    /// </summary>
    public async Task<ActivationResult> ActivateAsync(ListSnapshotDto snapshot, CancellationToken ct = default)
    {
        var (validated, error) = Validate(snapshot);
        if (error is not null)
        {
            _log.LogError("Liste {Version} reddedildi: {Error}", snapshot.Version, error);
            return new ActivationResult(ActivationStatus.Rejected, snapshot.Version, 0, 0, 0, 0, error);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_startupError is not null)
            {
                return new ActivationResult(ActivationStatus.Rejected, snapshot.Version, 0, 0, 0, 0, _startupError);
            }

            if (snapshot.Version < _listVersion)
            {
                return new ActivationResult(ActivationStatus.Rejected, snapshot.Version, 0, 0, 0, 0,
                    $"Eski sürüm ({snapshot.Version} < etkin {_listVersion}).");
            }

            if (snapshot.Version == _listVersion)
            {
                return snapshot.Digest == _listDigest
                    ? new ActivationResult(ActivationStatus.AlreadyActive, snapshot.Version, 0, 0, 0, 0, null)
                    : new ActivationResult(ActivationStatus.Rejected, snapshot.Version, 0, 0, 0, 0,
                        "Aynı sürüm farklı içerik özetiyle geldi; etkinleştirme durduruldu (Master 11.3).");
            }

            var nextById = new Dictionary<string, Ticket>(_byId, StringComparer.Ordinal);
            var changed = new List<Ticket>();
            int added = 0, updated = 0, unchanged = 0;
            foreach (var t in validated)
            {
                if (nextById.TryGetValue(t.TicketId, out var current))
                {
                    if (SameTicket(current, t))
                    {
                        unchanged++;
                        continue;
                    }

                    updated++;
                }
                else
                {
                    added++;
                }

                nextById[t.TicketId] = t;
                changed.Add(t);
            }

            var snapshotIds = validated.Select(t => t.TicketId).ToHashSet(StringComparer.Ordinal);
            var missingKept = _byId.Values.Count(t => t.Source is not (TicketSource.Kiosk or TicketSource.Signed) && !snapshotIds.Contains(t.TicketId));

            var nextByCode = new Dictionary<string, Ticket>(nextById.Count, StringComparer.Ordinal);
            foreach (var t in nextById.Values)
            {
                if (t.Source == TicketSource.Signed)
                {
                    continue;
                }

                if (!nextByCode.TryAdd(t.Code, t))
                {
                    return new ActivationResult(ActivationStatus.Rejected, snapshot.Version, 0, 0, 0, 0,
                        $"Kod çakışması: iki farklı bilet aynı koda sahip ({CodeHash.Of(t.Code)}). Yerel bilet korunuyor.");
                }
            }

            var now = _time.GetUtcNow();
            var policyJson = Json.Serialize(snapshot.Policy);
            PersistOrThrow(b =>
            {
                b.Tickets(changed, snapshot.Version);
                b.Meta("list_version", snapshot.Version.ToString(CultureInfo.InvariantCulture));
                b.Meta("list_digest", snapshot.Digest);
                b.Meta("policy", policyJson);
                if (snapshot.SigningKeys is not null)
                {
                    b.Meta("signing_keys", Json.Serialize(snapshot.SigningKeys));
                }

                if (snapshot.RevokedCodeIds is not null)
                {
                    b.Meta("revoked_code_ids", Json.Serialize(snapshot.RevokedCodeIds));
                }

                b.Outbox(Event(EventTypes.ListActivated, now, new
                {
                    version = snapshot.Version,
                    digest = snapshot.Digest,
                    ticketCount = snapshot.Tickets.Count,
                    added,
                    updated,
                    unchanged,
                    missingKept,
                }));
            });

            _byId = nextById;
            _byCode = nextByCode;
            _policyDto = snapshot.Policy;
            _policy = snapshot.Policy.ToPolicy(_options.ExhibitionId);
            _listVersion = snapshot.Version;
            _listDigest = snapshot.Digest;
            // Yerel dosyadan gelen listede anahtar alanı yoktur (null): buluttan gelmiş anahtarlar korunur.
            if (snapshot.SigningKeys is not null)
            {
                _listKeys = [.. snapshot.SigningKeys];
                _verifier.Dispose();
                _verifier = BuildVerifier(_listKeys);
            }

            if (snapshot.RevokedCodeIds is not null)
            {
                _revokedCodeIds = snapshot.RevokedCodeIds.ToHashSet(StringComparer.Ordinal);
            }

            _log.LogInformation("Liste {Version} etkin: +{Added} ~{Updated} ={Unchanged}, listede olmayan {Missing} bilet korundu",
                snapshot.Version, added, updated, unchanged, missingKept);
            return new ActivationResult(ActivationStatus.Activated, snapshot.Version, added, updated, unchanged, missingKept, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    private (List<Ticket> Tickets, string? Error) Validate(ListSnapshotDto s)
    {
        if (s.SchemaVersion != Schema.Version)
        {
            return ([], $"Desteklenmeyen şema sürümü {s.SchemaVersion}.");
        }

        if (s.ExhibitionId != _options.ExhibitionId || s.TenantId != _options.TenantId)
        {
            return ([], "Liste başka bir firma veya etkinliğe ait.");
        }

        var digest = ListDigest.Compute(s);
        if (!string.Equals(digest, s.Digest, StringComparison.Ordinal))
        {
            return ([], "İçerik özeti tutmuyor; liste bozuk veya yarım.");
        }

        try
        {
            _ = s.Policy.ToPolicy(s.ExhibitionId);
            if (s.SigningKeys is { } keys)
            {
                // Bozuk anahtar çalışan listeyi değiştirmez.
                using var probe = new SignedQr.Verifier(keys);
            }

            var tickets = s.Tickets.Select(t => t.ToTicket()).ToList();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var codes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in tickets)
            {
                if (!ids.Add(t.TicketId))
                {
                    return ([], $"Listede tekrarlı bilet kimliği {t.TicketId}.");
                }

                if (t.Code.Length == 0 || !codes.Add(t.Code))
                {
                    return ([], $"Listede boş veya tekrarlı kod ({t.TicketId}).");
                }
            }

            return (tickets, null);
        }
        catch (Exception e) when (e is FormatException or ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException or CryptographicException)
        {
            return ([], $"Liste alanı çözümlenemedi: {e.Message}");
        }
    }

    /// <summary>
    /// Bulutsuz (tek başına) kurulum için yerel CSV. Bilet kimliği dış referanstan türetilir, böylece aynı dosyanın
    /// yeniden yüklenmesi yeni bilet yaratmaz ve içeride durumu korunur.
    /// </summary>
    public Task<(ImportPreview Preview, ActivationResult? Activation)> ImportCsvAsync(string csv, bool activate, CancellationToken ct = default) =>
        ImportAsync(CsvTicketImport.Parse(csv), activate, ct);

    /// <summary>CSV veya xlsx önizlemesini (bkz. <see cref="TicketImport"/>) yerel liste olarak etkinleştirir.</summary>
    public async Task<(ImportPreview Preview, ActivationResult? Activation)> ImportAsync(ImportPreview preview, bool activate, CancellationToken ct = default)
    {
        if (!activate || !preview.CanActivate)
        {
            return (preview, null);
        }

        if (!string.IsNullOrEmpty(_options.Cloud.BaseUrl))
        {
            throw new EdgeRequestException(409, "Bu Edge listeyi buluttan alıyor; yerel dosya yalnız önizleme için.");
        }

        var policy = _policyDto ?? _options.StandalonePolicy.ToDto();
        var tickets = preview.Rows.Select(r => new TicketDto(
            "ext:" + r.ExternalRef, r.Code, r.Status.ToString(),
            r.ValidDays.Order().Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToList(),
            r.GateGroups.Order(StringComparer.Ordinal).ToList(), nameof(TicketSource.List))).ToList();
        var version = _listVersion + 1;
        var snapshot = new ListSnapshotDto(Schema.Version, _options.TenantId, _options.ExhibitionId, version,
            ListDigest.Compute(_options.ExhibitionId, version, policy, tickets), policy, tickets);
        return (preview, await ActivateAsync(snapshot, ct).ConfigureAwait(false));
    }

    // ---------------------------------------------------------------- Durum

    public EdgeStatus Status()
    {
        // Kuyruk sayımı ayrı okuma bağlantısıyla, karar kilidi dışında yapılır; panel sorgusu okutmaları bekletmesin.
        var outbox = _store.OutboxCounts();
        _gate.Wait();
        try
        {
            int ve = 0, ee = 0, vx = 0, exits = 0, unique = 0, insideV = 0, insideE = 0, uncertain = 0, pending = 0;
            foreach (var s in _states.Values)
            {
                ve += s.VerifiedEntries;
                ee += s.EstimatedEntries;
                vx += s.VerifiedExits;
                exits += s.EstimatedExits;
                if (s.HasEntered)
                {
                    unique++;
                }

                switch (s.Presence)
                {
                    case Presence.Inside when s.Evidence == Evidence.Verified:
                        insideV++;
                        break;
                    case Presence.Inside:
                        insideE++;
                        break;
                    case Presence.Uncertain:
                        uncertain++;
                        break;
                    case Presence.EntryPending or Presence.ExitPending:
                        pending++;
                        break;
                }
            }

            return new EdgeStatus(
                _options.EdgeId, _options.ExhibitionId, Ready, NotReadyReasons(), _clockTrusted, _storageHealthy,
                _listVersion, _listDigest, _byId.Count, _byId.Values.Count(t => t.Source == TicketSource.Kiosk),
                _policyDto,
                new PassageCounts(ve, ee, vx, exits, unique, insideV, insideE, uncertain, pending,
                    _anonymousPassages.Values.Sum()),
                _decisionCounts.Select(kv => new DecisionCount(kv.Key.Outcome, kv.Key.Reason, kv.Value))
                    .OrderBy(c => c.Outcome).ThenBy(c => c.Reason).ToList(),
                new OutboxStatus(outbox.Pending, outbox.Acked, outbox.Conflict, outbox.MaxSeq),
                Metrics.Snapshot(),
                [.. _recent.Reverse()],
                _options.Lanes.Select(l => new LaneStatus(l.LaneId, l.GateGroup, l.Direction, l.Sensor, l.DeadlineMs)).ToList(),
                _time.GetUtcNow())
            {
                Authority = new AuthorityStatus(_epoch, _fence, _takeoverFrom, _takeoverAt, _gapUnresolved),
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Buluttan öğrenilen yetki bilgisini uygular. Başka kutu yetkiliyse kutu kalıcı olarak çitlenir (yeniden
    /// başlatmada da sürer); aynı kutuya daha yüksek dönem atandıysa o döneme geçilir ve çit kalkar.
    /// </summary>
    public async Task<string> ApplyAuthorityAsync(AuthorityDto authority, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (authority.HolderEdgeId == _options.EdgeId && authority.Epoch >= _epoch)
            {
                if (authority.Epoch > _epoch || _fence is not null)
                {
                    _store.AdoptEpoch(authority.Epoch);
                    _log.LogWarning("Yetki dönemi {Old} → {New} (bulut ataması).", _epoch, authority.Epoch);
                    _epoch = authority.Epoch;
                    _fence = null;
                    return AuthorityVerdicts.Adopt;
                }

                return AuthorityVerdicts.Holder;
            }

            if (authority.Verdict == AuthorityVerdicts.Superseded)
            {
                var fence = new FenceInfo(authority.HolderEdgeId, authority.Epoch, _time.GetUtcNow(), "cloud");
                if (_fence is null || _fence.HolderEpoch != fence.HolderEpoch || _fence.HolderEdgeId != fence.HolderEdgeId)
                {
                    _store.SetMeta("fence", Json.Serialize(fence));
                    _fence = fence;
                    _log.LogCritical("Yetki {Holder} kutusuna geçti (dönem {Epoch}); bu kutu girişte karar üretmeyecek.",
                        authority.HolderEdgeId, authority.Epoch);
                }

                return AuthorityVerdicts.Superseded;
            }

            return authority.Verdict;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Karar kilidi verilen sürede alınabiliyor mu (bekçi için; disk veya ağ kullanmaz).</summary>
    public bool Ping(TimeSpan timeout)
    {
        if (!_gate.Wait(timeout))
        {
            return false;
        }

        _gate.Release();
        return true;
    }

    /// <summary>Saha sorumlusu devralma boşluğunu inceledi; kesin tekrar engeli yeniden uygulanır.</summary>
    public async Task ConfirmTakeoverGapAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _store.SetMeta("gap_unresolved", null);
            _gapUnresolved = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public TicketState? StateOfCode(string code)
    {
        _gate.Wait();
        try
        {
            return _byCode.TryGetValue(code, out var t) ? _states.GetValueOrDefault(t.TicketId, TicketState.Initial) : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<string> NotReadyReasons()
    {
        var reasons = new List<string>();
        if (_startupError is not null)
        {
            reasons.Add(_startupError);
        }

        if (!_initialized)
        {
            reasons.Add("Başlatılmadı");
        }

        if (_policy is null)
        {
            reasons.Add("Etkin bilet listesi yok");
        }

        if (!_storageHealthy)
        {
            reasons.Add("Depolama yazılamıyor");
        }

        if (_fence is not null)
        {
            reasons.Add($"Yetki {_fence.HolderEdgeId} kutusunda (dönem {_fence.HolderEpoch})");
        }

        return reasons;
    }

    // ---------------------------------------------------------------- Yardımcılar

    private void PersistOrThrow(Action<EdgeStore.WriteBatch> build)
    {
        try
        {
            _store.Write(build);
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            MarkStorageFailed(e);
            throw new EdgeRequestException(503, "Kalıcı kayıt yapılamadı; işlem uygulanmadı.");
        }
    }

    private AttemptRow? SafeFindAttempt(string laneId, string requestId)
    {
        try
        {
            return _store.FindAttempt(laneId, requestId);
        }
        catch (Microsoft.Data.Sqlite.SqliteException e)
        {
            MarkStorageFailed(e);
            return null;
        }
    }

    private void MarkStorageFailed(Exception e)
    {
        if (_storageHealthy)
        {
            _log.LogCritical(e, "Kalıcı yazma başarısız. Yeni giriş izni verilmeyecek, çıkışlar serbest.");
        }

        _storageHealthy = false;
    }

    private OutboxEvent Event(string type, DateTimeOffset at, object payload) =>
        new(Guid.NewGuid().ToString(), type, at, Json.Serialize(payload));

    /// <summary>
    /// Okunan değerden bileti bulur. İmzalı profile ait kod liste aramasına hiç düşmez (Master 12.4); imza geçerliyse
    /// bilet kimliğiyle listedeki bilet, yoksa imzadaki haklarla yeni bilet kullanılır. Listedeki bilette iptal ve
    /// durum listeden gelir, haklar iki kaynağın kesişimidir.
    /// </summary>
    private (Ticket? Ticket, Reason? Error, Ticket? SignedNew, SignedQrResult? Signed) Resolve(string code, DateTimeOffset now)
    {
        var sq = _verifier.Verify(code, _options.TenantId, _options.ExhibitionId, now);
        switch (sq.Status)
        {
            case SignedQrStatus.NotSigned:
                return (_byCode.GetValueOrDefault(code), null, null, null);
            case SignedQrStatus.Invalid:
                _log.LogWarning("İmzalı QR reddedildi: {Error} (anahtar {Kid})", sq.Error, sq.Key?.Kid);
                return (null, Reason.SignatureInvalid, null, sq);
            case SignedQrStatus.OutsideValidity:
                return (_byId.GetValueOrDefault(sq.Claims!.TicketId), Reason.OutsideValidity, null, sq);
        }

        var c = sq.Claims!;
        var known = _byId.GetValueOrDefault(c.TicketId);
        if (_revokedCodeIds.Contains(c.CodeId))
        {
            // Yeniden basımda eski kod: bilet geçerli olabilir ama bu kod değil.
            return (known, Reason.Revoked, null, sq);
        }

        var days = c.Days.Select(d => DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture)).ToHashSet();
        var groups = c.Groups.ToHashSet(StringComparer.Ordinal);
        if (known is null)
        {
            var created = new Ticket(c.TicketId, "signed:" + c.CodeId, TicketStatus.Active, days, groups, TicketSource.Signed);
            return (created, null, created, sq);
        }

        if (known.Source == TicketSource.Signed)
        {
            // Daha önce görülmüş imzalı bilet: bu kodun hakları geçerli (kod yeniden basılmış olabilir).
            return (known with { ValidDays = days, GateGroups = groups }, null, null, sq);
        }

        return (known with { ValidDays = Intersect(known.ValidDays, days, DateOnly.MinValue), GateGroups = Intersect(known.GateGroups, groups, "\u0000none") }, null, null, sq);
    }

    /// <summary>Boş küme "hepsi" demektir; kesişim bu anlamı korur. Kesişim boşalırsa hiçbir hat/güne uymayan
    /// tek değerli küme döner (ör. imza yalnız 2. gün, liste yalnız 1. gün diyorsa hiçbir gün geçmez).</summary>
    private static IReadOnlySet<T> Intersect<T>(IReadOnlySet<T> a, IReadOnlySet<T> b, T none)
    {
        if (a.Count == 0)
        {
            return b;
        }

        if (b.Count == 0)
        {
            return a;
        }

        var r = a.Where(b.Contains).ToHashSet();
        return r.Count > 0 ? r : new HashSet<T> { none };
    }

    private OutboxEvent DecisionEvent(DateTimeOffset now, string attemptId, string requestId, Lane lane, Ticket? ticket,
        string codeHash, Decision d, SignedQrResult? signed = null, bool shadow = false) => Event(EventTypes.Decision, now, new
        {
            shadow,
            signed = signed is null ? null : new
            {
                status = signed.Status.ToString(),
                error = signed.Error,
                kid = signed.Key?.Kid,
                codeId = signed.Claims?.CodeId,
            },
            attemptId,
            requestId,
            laneId = lane.LaneId,
            direction = lane.Direction,
            ticketId = ticket?.TicketId,
            codeHash = ticket is null ? codeHash : null,
            outcome = d.Outcome,
            reason = d.Reason,
            warnings = d.Warnings,
            grantId = d.Grant?.GrantId,
            awaitsSensor = d.Grant?.AwaitsSensor ?? false,
            listVersion = _listVersion,
            state = ticket is null || d.NewState is null ? null : TicketStateDto.From(d.NewState),
        });

    private void Count(Outcome o, Reason r)
    {
        var key = (o.ToString(), r.ToString());
        _decisionCounts[key] = _decisionCounts.GetValueOrDefault(key) + 1;
    }

    private void Uncount(Outcome o, Reason r)
    {
        var key = (o.ToString(), r.ToString());
        if (_decisionCounts.TryGetValue(key, out var c))
        {
            if (c <= 1)
            {
                _decisionCounts.Remove(key);
            }
            else
            {
                _decisionCounts[key] = c - 1;
            }
        }
    }

    private void Remember(DateTimeOffset at, string laneId, Decision d, Ticket? t)
    {
        _recent.Enqueue(new RecentDecision(at, laneId, d.Outcome, d.Reason, d.Warnings, t is null ? null : Mask(t.TicketId)));
        while (_recent.Count > RecentLimit)
        {
            _recent.Dequeue();
        }
    }

    private static string Mask(string id) => id.Length <= 6 ? id : "…" + id[^6..];

    private ExhibitionPolicy FallbackPolicy() => _options.StandalonePolicy.ToDto().ToPolicy(_options.ExhibitionId);

    private static bool SameTicket(Ticket a, Ticket b) =>
        a.Code == b.Code && a.Status == b.Status && a.Source == b.Source
        && a.ValidDays.SetEquals(b.ValidDays) && a.GateGroups.SetEquals(b.GateGroups);

    private static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>Tahmin edilemeyen kiosk kodu: "K" + 80 bit rastgele Crockford base32 (karışan harfler yok).</summary>
    private static string NewKioskCode()
    {
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        Span<byte> bytes = stackalloc byte[10];
        RandomNumberGenerator.Fill(bytes);
        var sb = new StringBuilder("K", 17);
        ulong buffer = 0;
        var bits = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(alphabet[(int)((buffer >> (bits - 5)) & 31)]);
                bits -= 5;
            }
        }

        return sb.ToString();
    }

    private static string Display(Decision d) => d.Outcome switch
    {
        Outcome.Allow => "Geçebilirsiniz",
        Outcome.Review => "Görevliye başvurun",
        _ => d.Reason switch
        {
            Reason.UnknownCredential => "Bilet bulunamadı, kayıt masasına",
            Reason.Revoked => "Bilet geçersiz",
            Reason.OutsideValidity => "Bilet bugün geçerli değil",
            Reason.WrongGateGroup => "Bu kapıdan giriş yok",
            Reason.AlreadyInside => "Bilet içeride görünüyor",
            Reason.PendingPassage => "Önceki geçiş tamamlanmadı",
            Reason.NotReady => "Sistem hazır değil, görevliye başvurun",
            _ => "Görevliye başvurun",
        },
    };
}

public sealed record PassageCounts(
    int VerifiedEntries,
    int EstimatedEntries,
    int VerifiedExits,
    int EstimatedExits,
    int UniqueTicketsEntered,
    int InsideVerified,
    int InsideEstimated,
    int Uncertain,
    int Pending,
    int AnonymousPassages);

public sealed record DecisionCount(string Outcome, string Reason, int Count);

public sealed record OutboxStatus(int Pending, int Acked, int Conflict, long LastSeq);

public sealed record LaneStatus(string LaneId, string GateGroup, Direction Direction, SensorProfile Sensor, int DeadlineMs);

public sealed record EdgeStatus(
    string EdgeId,
    string ExhibitionId,
    bool Ready,
    IReadOnlyList<string> NotReadyReasons,
    bool ClockTrusted,
    bool StorageHealthy,
    long ListVersion,
    string? ListDigest,
    int TicketCount,
    int KioskTicketCount,
    PolicyDto? Policy,
    PassageCounts Passages,
    IReadOnlyList<DecisionCount> Decisions,
    OutboxStatus Outbox,
    LatencySnapshot Latency,
    IReadOnlyList<RecentDecision> Recent,
    IReadOnlyList<LaneStatus> Lanes,
    DateTimeOffset GeneratedAt)
{
    public SyncStatus? Sync { get; init; }

    public AuthorityStatus? Authority { get; init; }

    public Recovery.BackupStatus? Backup { get; init; }

    public IReadOnlyList<Devices.LaneDeviceStatus>? Devices { get; init; }

    public MqttStatus? Mqtt { get; init; }

    public Devices.DeviceBrokerStatus? DeviceBroker { get; init; }

    public CloudLiveStatus? CloudLive { get; init; }

    public HeartbeatStatus? Heartbeat { get; init; }
}

public sealed record FenceInfo(string HolderEdgeId, int HolderEpoch, DateTimeOffset At, string Source);

public sealed record AuthorityStatus(int Epoch, FenceInfo? Fence, string? TakeoverFrom, DateTimeOffset? TakeoverAt, bool GapUnresolved);
