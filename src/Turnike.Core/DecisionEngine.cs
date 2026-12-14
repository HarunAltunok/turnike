namespace Turnike.Core;

/// <summary>Bir okutmanın değerlendirilmesi için gereken bütün girdiler. Çekirdek saat okumaz, ağ ve disk kullanmaz.</summary>
public sealed record ScanInput(
    Ticket? Ticket,
    Lane Lane,
    ExhibitionPolicy Policy,
    TicketState State,
    DateTimeOffset Now,
    string NewGrantId,
    bool EdgeReady = true,
    bool ClockTrusted = true,
    bool Authoritative = true,
    bool TakeoverGapUnresolved = false,
    Reason? CredentialError = null);

/// <summary>
/// Saf karar motoru (Master 9.1–9.3). Aynı girdi her zaman aynı kararı üretir.
/// Kalıcılık, sıralama ve süre bütçesi Edge'in işidir.
/// </summary>
public static class DecisionEngine
{
    public static Decision Evaluate(ScanInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return input.Lane.Direction == Direction.Exit ? EvaluateExit(input) : EvaluateEntry(input);
    }

    /// <summary>
    /// Süresi dolmuş bekleyen izni "belirsiz" duruma taşır. Sürenin dolması kişinin geçmediğini kanıtlamaz
    /// (Master 9.3), bu yüzden önceki duruma dönülmez.
    /// </summary>
    public static TicketState Expire(TicketState state, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Pending is null || !IsPendingPresence(state.Presence) || now < state.Pending.ExpiresAt)
        {
            return state;
        }

        return state with
        {
            Presence = Presence.Uncertain,
            Evidence = Evidence.None,
            Revision = state.Revision + 1,
        };
    }

    /// <summary>
    /// Kapının izni uygulamadığı güvenilir biçimde doğrulandı (iptal teyidi veya hiç teslim edilmedi).
    /// Önceki duruma dönülür, yeniden denemek mümkün olur (Master 9.2).
    /// </summary>
    public static TicketState CancelGrant(TicketState state, string grantId)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Pending?.GrantId != grantId)
        {
            return state;
        }

        return state with
        {
            Presence = state.PresenceBeforePending,
            Evidence = state.EvidenceBeforePending,
            Pending = null,
            Revision = state.Revision + 1,
        };
    }

    /// <summary>
    /// Kalıcılaştırılmış ama kapıya hiç teslim edilmemiş izni geri alır (ör. süre bütçesi aşıldı).
    /// Kapı açılmadığı kesin olduğundan izinden önceki durum ve sayaçlar geri gelir, revizyon ilerler
    /// (Master 9.1 adım 8, 9.2 "Teslim hatası öğrenilirse tahmin düzeltilir").
    /// </summary>
    public static TicketState UndoUndeliveredGrant(TicketState before, TicketState after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        return before with { Revision = after.Revision + 1 };
    }

    /// <summary>
    /// İlişkili sensör olayı. Aynı izin için ikinci sensör sayılmaz. Daha yeni bir izinle değiştirilmiş
    /// iznin geç sensörü fiziksel geçiş olarak sayılır ama güncel durumu bozmaz.
    /// </summary>
    public static (PassageResult Result, TicketState State) ApplyPassage(
        TicketState state, string grantId, Direction direction, bool grantAlreadyPassed)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (grantAlreadyPassed)
        {
            return (PassageResult.Duplicate, state);
        }

        if (state.Pending?.GrantId == grantId)
        {
            var late = state.Presence == Presence.Uncertain;
            var next = direction == Direction.Entry
                ? state with
                {
                    Presence = Presence.Inside,
                    Evidence = Evidence.Verified,
                    VerifiedEntries = state.VerifiedEntries + 1,
                }
                : state with
                {
                    Presence = Presence.Outside,
                    Evidence = Evidence.Verified,
                    VerifiedExits = state.VerifiedExits + 1,
                };
            next = next with { Pending = null, Revision = state.Revision + 1 };
            return (late ? PassageResult.VerifiedLate : PassageResult.Verified, next);
        }

        var counted = direction == Direction.Entry
            ? state with { VerifiedEntries = state.VerifiedEntries + 1 }
            : state with { VerifiedExits = state.VerifiedExits + 1 };
        return (PassageResult.VerifiedSuperseded, counted with { Revision = state.Revision + 1 });
    }

    private static Decision EvaluateEntry(ScanInput input)
    {
        if (!input.Authoritative)
        {
            // İki kutu aynı anda giriş izni vermez: yetkisini kaybeden kutu girişte karar üretmez.
            return Reject(Outcome.Deny, Reason.NotAuthoritative);
        }

        if (!input.EdgeReady)
        {
            return Reject(Outcome.Deny, Reason.NotReady);
        }

        if (input.CredentialError is { } credentialError)
        {
            // İmzalı kod doğrulanamadı veya süresi dışında: liste araması yapılmadan reddedilir.
            return Reject(Outcome.Deny, credentialError);
        }

        var ticket = input.Ticket;
        if (ticket is null)
        {
            return Reject(Outcome.Deny, Reason.UnknownCredential);
        }

        if (ticket.Status == TicketStatus.Revoked)
        {
            return Reject(Outcome.Deny, Reason.Revoked);
        }

        if (!input.ClockTrusted)
        {
            return Reject(Outcome.Review, Reason.ClockUntrusted);
        }

        var day = input.Policy.LocalDay(input.Now);
        var exhibitionDay = input.Policy.Days.Count == 0 || input.Policy.Days.Contains(day);
        if (!exhibitionDay || !ticket.ValidOn(day))
        {
            return Reject(Outcome.Deny, Reason.OutsideValidity);
        }

        if (!ticket.AllowedAt(input.Lane.GateGroup))
        {
            return Reject(Outcome.Deny, Reason.WrongGateGroup);
        }

        var state = Expire(input.State, input.Now);
        var warnings = new List<Reason>();
        var mode = input.Policy.ReentryMode;
        if (input.TakeoverGapUnresolved && mode == ReentryMode.Block)
        {
            // Yedekten sonraki geçişler bilinmiyor: "içeride" bilgisi eksik olabilir, kesin engel uygulanmaz (Master 15.3 adım 6).
            mode = ReentryMode.Warn;
            warnings.Add(Reason.TakeoverGapUnresolved);
        }

        // Açık izin varken yeni bağımsız açma verilmez; bu kural tekrar giriş modundan bağımsızdır
        // (MIMARI-v0.1 §4 "Yan kapıda tekrar okutuldu").
        if (IsPendingPresence(state.Presence))
        {
            return Reject(Outcome.Deny, Reason.PendingPassage, state);
        }

        switch (state.Presence)
        {
            case Presence.Uncertain:
                if (mode == ReentryMode.Block)
                {
                    return Reject(Outcome.Review, Reason.PassageUncertain, state);
                }

                warnings.Add(Reason.PassageUncertain);
                break;

            case Presence.Inside:
                if (mode == ReentryMode.Block)
                {
                    return Reject(Outcome.Deny, Reason.AlreadyInside, state);
                }

                if (mode == ReentryMode.Warn)
                {
                    warnings.Add(Reason.AlreadyInside);
                }

                break;
        }

        return Grant(input, state, warnings);
    }

    private static Decision EvaluateExit(ScanInput input)
    {
        // Çıkış hiçbir koşulda engellenmez (Master 1.3/3, 9.5). Sorunlar yalnız uyarı olarak kaydedilir.
        var warnings = new List<Reason>();
        if (!input.EdgeReady)
        {
            warnings.Add(Reason.NotReady);
        }

        if (!input.Authoritative)
        {
            warnings.Add(Reason.NotAuthoritative);
        }

        if (input.CredentialError is { } credentialError)
        {
            warnings.Add(credentialError);
        }

        var ticket = input.Ticket;
        if (ticket is null)
        {
            if (input.CredentialError is null)
            {
                warnings.Add(Reason.UnknownCredential);
            }

            return new Decision(Outcome.Allow, Reason.Allowed, warnings, null, null);
        }

        if (ticket.Status == TicketStatus.Revoked)
        {
            warnings.Add(Reason.Revoked);
        }

        if (!ticket.AllowedAt(input.Lane.GateGroup))
        {
            warnings.Add(Reason.WrongGateGroup);
        }

        var state = Expire(input.State, input.Now);
        if (state.Presence == Presence.Outside)
        {
            // Negatif kişi sayısı üretilmez; tutarsızlık işaretlenir (Master 9.2).
            warnings.Add(Reason.AlreadyOutside);
        }
        else if (state.Presence == Presence.Uncertain)
        {
            warnings.Add(Reason.PassageUncertain);
        }

        return Grant(input, state, warnings);
    }

    private static Decision Grant(ScanInput input, TicketState state, List<Reason> warnings)
    {
        var lane = input.Lane;
        var expires = input.Now + input.Policy.PendingGrantTimeout;
        var awaitsSensor = lane.Sensor == SensorProfile.Correlated;
        var grant = new GrantProposal(input.NewGrantId, lane.LaneId, lane.Direction, expires, awaitsSensor);

        TicketState next;
        if (awaitsSensor)
        {
            var anchorPresence = IsPendingPresence(state.Presence) ? state.PresenceBeforePending : state.Presence;
            var anchorEvidence = IsPendingPresence(state.Presence) ? state.EvidenceBeforePending : state.Evidence;
            next = state with
            {
                Presence = lane.Direction == Direction.Entry ? Presence.EntryPending : Presence.ExitPending,
                Pending = new PendingGrant(grant.GrantId, lane.LaneId, lane.Direction, expires),
                PresenceBeforePending = anchorPresence,
                EvidenceBeforePending = anchorEvidence,
            };
        }
        else if (lane.Direction == Direction.Entry)
        {
            next = state with
            {
                Presence = Presence.Inside,
                Evidence = Evidence.Estimated,
                Pending = null,
                EstimatedEntries = state.EstimatedEntries + 1,
            };
        }
        else
        {
            next = state with
            {
                Presence = Presence.Outside,
                Evidence = Evidence.Estimated,
                Pending = null,
                EstimatedExits = state.EstimatedExits + 1,
            };
        }

        next = next with { Revision = state.Revision + 1 };
        return new Decision(Outcome.Allow, Reason.Allowed, warnings, next, grant);
    }

    private static Decision Reject(Outcome outcome, Reason reason, TicketState? expiredState = null) =>
        new(outcome, reason, [], expiredState, null);

    private static bool IsPendingPresence(Presence p) => p is Presence.EntryPending or Presence.ExitPending;
}
