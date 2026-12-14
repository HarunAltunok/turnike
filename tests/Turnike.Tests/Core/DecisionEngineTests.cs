using Turnike.Core;

namespace Turnike.Tests.Core;

public class DecisionEngineTests
{
    private static readonly TimeZoneInfo Istanbul = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");
    private static readonly DateOnly Day1 = new(2026, 12, 15);
    private static readonly DateOnly Day2 = new(2026, 12, 16);

    // 2026-12-15 10:00 İstanbul = 07:00 UTC
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 7, 0, 0, TimeSpan.Zero);

    private static readonly Lane EntryNoSensor = new("G1", "main", Direction.Entry, SensorProfile.None);
    private static readonly Lane EntrySensor = new("G2", "main", Direction.Entry, SensorProfile.Correlated);
    private static readonly Lane EntrySensorOther = new("G3", "main", Direction.Entry, SensorProfile.Correlated);
    private static readonly Lane VipEntry = new("V1", "vip", Direction.Entry, SensorProfile.None);
    private static readonly Lane ExitNoSensor = new("C1", "main", Direction.Exit, SensorProfile.None);
    private static readonly Lane ExitSensor = new("C2", "main", Direction.Exit, SensorProfile.Correlated);

    private static ExhibitionPolicy Policy(ReentryMode mode = ReentryMode.Warn) =>
        new("EXPO", Istanbul, new HashSet<DateOnly> { Day1, Day2 }, mode, TimeSpan.FromSeconds(8));

    private static Ticket T(string code = "00042", TicketStatus status = TicketStatus.Active,
        DateOnly[]? days = null, string[]? groups = null) =>
        new("t-" + code, code, status, new HashSet<DateOnly>(days ?? []), new HashSet<string>(groups ?? []));

    private static Decision Scan(Ticket? ticket, Lane lane, TicketState? state = null, ReentryMode mode = ReentryMode.Warn,
        DateTimeOffset? now = null, bool ready = true, bool clock = true, string grantId = "g1") =>
        DecisionEngine.Evaluate(new ScanInput(ticket, lane, Policy(mode), state ?? TicketState.Initial, now ?? Now, grantId, ready, clock));

    [Fact]
    public void Valid_ticket_without_sensor_enters_as_estimated()
    {
        var d = Scan(T(), EntryNoSensor);
        Assert.Equal(Outcome.Allow, d.Outcome);
        Assert.Equal(Reason.Allowed, d.Reason);
        Assert.Empty(d.Warnings);
        Assert.Equal(Presence.Inside, d.NewState!.Presence);
        Assert.Equal(Evidence.Estimated, d.NewState.Evidence);
        Assert.Equal(1, d.NewState.EstimatedEntries);
        Assert.Equal(0, d.NewState.VerifiedEntries);
        Assert.False(d.Grant!.AwaitsSensor);
        Assert.Equal(1, d.NewState.Revision);
    }

    [Fact]
    public void Valid_ticket_with_sensor_creates_pending_grant_without_counting()
    {
        var d = Scan(T(), EntrySensor);
        Assert.Equal(Outcome.Allow, d.Outcome);
        Assert.Equal(Presence.EntryPending, d.NewState!.Presence);
        Assert.Equal(0, d.NewState.VerifiedEntries + d.NewState.EstimatedEntries);
        Assert.Equal("g1", d.NewState.Pending!.GrantId);
        Assert.Equal(Now.AddSeconds(8), d.NewState.Pending.ExpiresAt);
        Assert.True(d.Grant!.AwaitsSensor);
        Assert.Equal(Presence.Outside, d.NewState.PresenceBeforePending);
    }

    [Fact]
    public void Unknown_credential_is_denied_without_state()
    {
        var d = Scan(null, EntryNoSensor);
        Assert.Equal(Outcome.Deny, d.Outcome);
        Assert.Equal(Reason.UnknownCredential, d.Reason);
        Assert.Null(d.NewState);
        Assert.Null(d.Grant);
    }

    [Fact]
    public void Revoked_ticket_is_denied()
    {
        var d = Scan(T(status: TicketStatus.Revoked), EntryNoSensor);
        Assert.Equal((Outcome.Deny, Reason.Revoked), (d.Outcome, d.Reason));
    }

    [Fact]
    public void Not_ready_edge_denies_entry()
    {
        var d = Scan(T(), EntryNoSensor, ready: false);
        Assert.Equal((Outcome.Deny, Reason.NotReady), (d.Outcome, d.Reason));
    }

    [Fact]
    public void Untrusted_clock_sends_entry_to_review()
    {
        var d = Scan(T(), EntryNoSensor, clock: false);
        Assert.Equal((Outcome.Review, Reason.ClockUntrusted), (d.Outcome, d.Reason));
        Assert.False(d.OpensGate);
    }

    [Fact]
    public void Day_outside_exhibition_is_denied()
    {
        var d = Scan(T(), EntryNoSensor, now: new DateTimeOffset(2026, 12, 17, 7, 0, 0, TimeSpan.Zero));
        Assert.Equal((Outcome.Deny, Reason.OutsideValidity), (d.Outcome, d.Reason));
    }

    [Fact]
    public void Ticket_valid_only_on_day2_is_denied_on_day1_and_allowed_on_day2()
    {
        var ticket = T(days: [Day2]);
        Assert.Equal(Reason.OutsideValidity, Scan(ticket, EntryNoSensor).Reason);
        var d2 = Scan(ticket, EntryNoSensor, now: new DateTimeOffset(2026, 12, 16, 7, 0, 0, TimeSpan.Zero));
        Assert.Equal(Outcome.Allow, d2.Outcome);
    }

    [Fact]
    public void Local_day_uses_exhibition_time_zone_not_utc()
    {
        // 2026-12-15 22:30 UTC = 2026-12-16 01:30 İstanbul → Day2
        var lateUtc = new DateTimeOffset(2026, 12, 15, 22, 30, 0, TimeSpan.Zero);
        var ticket = T(days: [Day1]);
        Assert.Equal(Reason.OutsideValidity, Scan(ticket, EntryNoSensor, now: lateUtc).Reason);
        Assert.Equal(Outcome.Allow, Scan(T(days: [Day2]), EntryNoSensor, now: lateUtc).Outcome);
    }

    [Fact]
    public void Midnight_boundary_start_inclusive()
    {
        // 2026-12-15 00:00:00 İstanbul = 2026-12-14 21:00 UTC → Day1 başlar
        var start = new DateTimeOffset(2026, 12, 14, 21, 0, 0, TimeSpan.Zero);
        Assert.Equal(Outcome.Allow, Scan(T(days: [Day1]), EntryNoSensor, now: start).Outcome);
        Assert.Equal(Reason.OutsideValidity, Scan(T(days: [Day1]), EntryNoSensor, now: start.AddTicks(-1)).Reason);
    }

    [Fact]
    public void Wrong_gate_group_is_denied()
    {
        var d = Scan(T(groups: ["main"]), VipEntry);
        Assert.Equal((Outcome.Deny, Reason.WrongGateGroup), (d.Outcome, d.Reason));
        Assert.Equal(Outcome.Allow, Scan(T(groups: ["main", "vip"]), VipEntry).Outcome);
        Assert.Equal(Outcome.Allow, Scan(T(groups: []), VipEntry).Outcome);
    }

    [Theory]
    [InlineData(ReentryMode.Off, Outcome.Allow, false)]
    [InlineData(ReentryMode.Warn, Outcome.Allow, true)]
    [InlineData(ReentryMode.Block, Outcome.Deny, false)]
    public void Reentry_while_inside_follows_mode(ReentryMode mode, Outcome expected, bool warning)
    {
        var inside = Scan(T(), EntryNoSensor, mode: mode).NewState!;
        var d = Scan(T(), EntryNoSensor, inside, mode, grantId: "g2");
        Assert.Equal(expected, d.Outcome);
        Assert.Equal(warning, d.Warnings.Contains(Reason.AlreadyInside));
        if (expected == Outcome.Deny)
        {
            Assert.Equal(Reason.AlreadyInside, d.Reason);
        }
        else
        {
            Assert.Equal(2, d.NewState!.EstimatedEntries);
        }
    }

    [Theory]
    [InlineData(ReentryMode.Off)]
    [InlineData(ReentryMode.Warn)]
    [InlineData(ReentryMode.Block)]
    public void Active_pending_grant_blocks_second_grant_in_every_mode(ReentryMode mode)
    {
        var pending = Scan(T(), EntrySensor, mode: mode).NewState!;
        var d = Scan(T(), EntrySensorOther, pending, mode, now: Now.AddSeconds(3), grantId: "g2");
        Assert.Equal((Outcome.Deny, Reason.PendingPassage), (d.Outcome, d.Reason));
        Assert.Null(d.Grant);
    }

    [Fact]
    public void Expired_pending_becomes_uncertain_not_outside()
    {
        var pending = Scan(T(), EntrySensor).NewState!;
        var expired = DecisionEngine.Expire(pending, Now.AddSeconds(8));
        Assert.Equal(Presence.Uncertain, expired.Presence);
        Assert.Equal(pending.Revision + 1, expired.Revision);
        Assert.Equal("g1", expired.Pending!.GrantId);

        Assert.Same(pending, DecisionEngine.Expire(pending, Now.AddSeconds(7.999)));
    }

    [Theory]
    [InlineData(ReentryMode.Off, Outcome.Allow)]
    [InlineData(ReentryMode.Warn, Outcome.Allow)]
    [InlineData(ReentryMode.Block, Outcome.Review)]
    public void Uncertain_state_follows_mode(ReentryMode mode, Outcome expected)
    {
        var pending = Scan(T(), EntrySensor, mode: mode).NewState!;
        var d = Scan(T(), EntrySensorOther, pending, mode, now: Now.AddSeconds(20), grantId: "g2");
        Assert.Equal(expected, d.Outcome);
        if (expected == Outcome.Review)
        {
            Assert.Equal(Reason.PassageUncertain, d.Reason);
            Assert.Equal(Presence.Uncertain, d.NewState!.Presence); // süresi dolma kalıcılaşmalı
        }
        else
        {
            Assert.Contains(Reason.PassageUncertain, d.Warnings);
            Assert.Equal("g2", d.NewState!.Pending!.GrantId);
        }
    }

    [Fact]
    public void Sensor_verifies_pending_entry()
    {
        var pending = Scan(T(), EntrySensor).NewState!;
        var (result, state) = DecisionEngine.ApplyPassage(pending, "g1", Direction.Entry, grantAlreadyPassed: false);
        Assert.Equal(PassageResult.Verified, result);
        Assert.Equal(Presence.Inside, state.Presence);
        Assert.Equal(Evidence.Verified, state.Evidence);
        Assert.Equal(1, state.VerifiedEntries);
        Assert.Equal(0, state.EstimatedEntries);
        Assert.Null(state.Pending);
    }

    [Fact]
    public void Duplicate_sensor_is_not_counted()
    {
        var pending = Scan(T(), EntrySensor).NewState!;
        var (_, verified) = DecisionEngine.ApplyPassage(pending, "g1", Direction.Entry, false);
        var (result, again) = DecisionEngine.ApplyPassage(verified, "g1", Direction.Entry, grantAlreadyPassed: true);
        Assert.Equal(PassageResult.Duplicate, result);
        Assert.Same(verified, again);
    }

    [Fact]
    public void Late_sensor_after_expiry_verifies_uncertain_state()
    {
        var pending = Scan(T(), EntrySensor).NewState!;
        var uncertain = DecisionEngine.Expire(pending, Now.AddSeconds(30));
        var (result, state) = DecisionEngine.ApplyPassage(uncertain, "g1", Direction.Entry, false);
        Assert.Equal(PassageResult.VerifiedLate, result);
        Assert.Equal(Presence.Inside, state.Presence);
        Assert.Equal(1, state.VerifiedEntries);
    }

    [Fact]
    public void Superseded_grant_sensor_counts_passage_but_keeps_current_state()
    {
        var pending = Scan(T(), EntrySensor).NewState!;
        var uncertain = DecisionEngine.Expire(pending, Now.AddSeconds(30));
        var second = Scan(T(), EntrySensorOther, uncertain, now: Now.AddSeconds(31), grantId: "g2").NewState!;
        var (result, state) = DecisionEngine.ApplyPassage(second, "g1", Direction.Entry, false);
        Assert.Equal(PassageResult.VerifiedSuperseded, result);
        Assert.Equal(Presence.EntryPending, state.Presence);
        Assert.Equal("g2", state.Pending!.GrantId);
        Assert.Equal(1, state.VerifiedEntries);
    }

    [Fact]
    public void Cancelled_grant_restores_previous_state()
    {
        var inside = Scan(T(), EntryNoSensor).NewState!;
        var exitPending = Scan(T(), ExitSensor, inside, grantId: "x1").NewState!;
        Assert.Equal(Presence.ExitPending, exitPending.Presence);
        var restored = DecisionEngine.CancelGrant(exitPending, "x1");
        Assert.Equal(Presence.Inside, restored.Presence);
        Assert.Equal(Evidence.Estimated, restored.Evidence);
        Assert.Null(restored.Pending);
        Assert.True(restored.Revision > exitPending.Revision);

        Assert.Same(exitPending, DecisionEngine.CancelGrant(exitPending, "other"));
    }

    [Fact]
    public void Undo_undelivered_grant_restores_counts()
    {
        var before = TicketState.Initial;
        var after = Scan(T(), EntryNoSensor, before).NewState!;
        var undone = DecisionEngine.UndoUndeliveredGrant(before, after);
        Assert.Equal(Presence.Outside, undone.Presence);
        Assert.Equal(0, undone.EstimatedEntries);
        Assert.Equal(after.Revision + 1, undone.Revision);
    }

    [Fact]
    public void Exit_is_never_blocked_for_unknown_revoked_wrong_group_or_not_ready()
    {
        Assert.Equal(Outcome.Allow, Scan(null, ExitNoSensor).Outcome);
        Assert.Contains(Reason.UnknownCredential, Scan(null, ExitNoSensor).Warnings);

        var revoked = Scan(T(status: TicketStatus.Revoked), ExitNoSensor);
        Assert.Equal(Outcome.Allow, revoked.Outcome);
        Assert.Contains(Reason.Revoked, revoked.Warnings);

        var vipOnly = Scan(T(groups: ["vip"]), ExitNoSensor);
        Assert.Equal(Outcome.Allow, vipOnly.Outcome);
        Assert.Contains(Reason.WrongGateGroup, vipOnly.Warnings);

        var notReady = Scan(T(), ExitNoSensor, ready: false, clock: false);
        Assert.Equal(Outcome.Allow, notReady.Outcome);
        Assert.Contains(Reason.NotReady, notReady.Warnings);

        // Etkinlik günü dışında da çıkış serbest
        Assert.Equal(Outcome.Allow, Scan(T(), ExitNoSensor, now: Now.AddDays(10)).Outcome);
    }

    [Theory]
    [InlineData(ReentryMode.Off)]
    [InlineData(ReentryMode.Warn)]
    [InlineData(ReentryMode.Block)]
    public void Exit_never_blocked_even_with_pending_or_uncertain(ReentryMode mode)
    {
        var pending = Scan(T(), EntrySensor, mode: mode).NewState!;
        Assert.Equal(Outcome.Allow, Scan(T(), ExitNoSensor, pending, mode, now: Now.AddSeconds(1), grantId: "x").Outcome);
        Assert.Equal(Outcome.Allow, Scan(T(), ExitNoSensor, pending, mode, now: Now.AddSeconds(60), grantId: "x").Outcome);
    }

    [Fact]
    public void Exit_while_outside_is_flagged_and_does_not_go_negative()
    {
        var d = Scan(T(), ExitNoSensor);
        Assert.Equal(Outcome.Allow, d.Outcome);
        Assert.Contains(Reason.AlreadyOutside, d.Warnings);
        Assert.Equal(Presence.Outside, d.NewState!.Presence);
    }

    [Fact]
    public void Full_reentry_cycle_with_sensors_matches_master_8_3_ledger()
    {
        // Master 8.3: G3 giriş → dönüş → G1 ret (Block) → Ç1 çıkış → dönüş → G2 giriş → dönüş
        var mode = ReentryMode.Block;
        var g3 = new Lane("G3", "main", Direction.Entry, SensorProfile.Correlated);
        var g1 = new Lane("G1", "main", Direction.Entry, SensorProfile.Correlated);
        var g2 = new Lane("G2", "main", Direction.Entry, SensorProfile.Correlated);
        var c1 = new Lane("C1", "main", Direction.Exit, SensorProfile.Correlated);

        var s = Scan(T(), g3, mode: mode, grantId: "P17").NewState!;
        (_, s) = DecisionEngine.ApplyPassage(s, "P17", Direction.Entry, false);
        Assert.Equal((Presence.Inside, 1), (s.Presence, s.VerifiedEntries));

        var denied = Scan(T(), g1, s, mode, now: Now.AddMinutes(1), grantId: "X");
        Assert.Equal((Outcome.Deny, Reason.AlreadyInside), (denied.Outcome, denied.Reason));

        s = Scan(T(), c1, s, mode, now: Now.AddMinutes(30), grantId: "E1").NewState!;
        Assert.Equal(Presence.ExitPending, s.Presence);
        (_, s) = DecisionEngine.ApplyPassage(s, "E1", Direction.Exit, false);
        Assert.Equal((Presence.Outside, Evidence.Verified, 1), (s.Presence, s.Evidence, s.VerifiedExits));

        s = Scan(T(), g2, s, mode, now: Now.AddMinutes(45), grantId: "P18").NewState!;
        (_, s) = DecisionEngine.ApplyPassage(s, "P18", Direction.Entry, false);
        Assert.Equal((Presence.Inside, 2, 0), (s.Presence, s.VerifiedEntries, s.EstimatedEntries));
    }

    [Fact]
    public void Same_input_gives_same_decision()
    {
        var a = Scan(T(), EntrySensor);
        var b = Scan(T(), EntrySensor);
        Assert.Equal(a.Outcome, b.Outcome);
        Assert.Equal(a.NewState, b.NewState);
        Assert.Equal(a.Grant, b.Grant);
    }

    [Fact]
    public void Revision_is_strictly_increasing_across_expire_and_grant()
    {
        var pending = Scan(T(), EntrySensor).NewState!;          // rev 1
        var d = Scan(T(), EntrySensorOther, pending, now: Now.AddSeconds(30), grantId: "g2"); // expire → 2, grant → 3
        Assert.Equal(3, d.NewState!.Revision);
    }
}
