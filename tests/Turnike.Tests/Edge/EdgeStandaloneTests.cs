using System.Net;
using System.Net.Http.Json;
using Turnike.Core;
using Turnike.Edge;
using Turnike.Tests.Infrastructure;

namespace Turnike.Tests.Edge;

/// <summary>Bulutsuz Edge: yerel CSV, karar yolu, tekrar, kalıcılık ve hata davranışları.</summary>
public class EdgeStandaloneTests
{
    private static readonly List<LaneConfig> SensorLanes =
    [
        new("G1", "main", Direction.Entry, SensorProfile.None),
        new("G2", "main", Direction.Entry, SensorProfile.Correlated),
        new("G3", "main", Direction.Entry, SensorProfile.Correlated),
        new("V1", "vip", Direction.Entry, SensorProfile.None),
        new("C1", "main", Direction.Exit, SensorProfile.None),
        new("C2", "main", Direction.Exit, SensorProfile.Correlated),
    ];

    private static async Task<EdgeHost> StartAsync(EdgeConfig? config = null, string csv = "code;ticket_ref;gate_groups\n00042;R1;\n42;R2;\nVIP1;R3;vip\n")
    {
        var host = new EdgeHost(config ?? new EdgeConfig { Lanes = SensorLanes }, TestClock.Create());
        if (csv.Length > 0)
        {
            using var admin = host.AdminClient();
            using var resp = await admin.PostAsync("/api/admin/lists/csv?activate=true", new StringContent(csv));
            var body = await resp.Content.ReadAsStringAsync();
            Assert.True(resp.IsSuccessStatusCode, body);
            Assert.Contains("\"Activated\"", body);
        }

        return host;
    }

    [Fact]
    public async Task Not_ready_without_list_denies_entry_but_opens_exit()
    {
        await using var host = await StartAsync(csv: "");
        using var http = host.Device();
        var health = await host.CreateClient().GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);

        var entry = await new VirtualGate(http, "G1").ScanAsync("00042");
        Assert.Equal((false, Reason.NotReady), (entry.Open, entry.Reason));
        var exit = await new VirtualGate(http, "C1").ScanAsync("00042");
        Assert.True(exit.Open);
        Assert.Contains(Reason.NotReady, exit.Warnings);
    }

    [Fact]
    public async Task Leading_zero_codes_are_distinct_tickets_end_to_end()
    {
        await using var host = await StartAsync();
        using var http = host.Device();
        var g1 = new VirtualGate(http, "G1");
        Assert.True((await g1.ScanAsync("00042")).Open);
        var other = await g1.ScanAsync("42");
        Assert.True(other.Open);
        Assert.Empty(other.Warnings); // 42 ayrı bilet; 00042 içeride diye uyarı almaz
        Assert.False((await g1.ScanAsync("042")).Open);
        Assert.Equal(Reason.UnknownCredential, (await g1.ScanAsync("042")).Reason);
        var status = await host.StatusAsync();
        Assert.Equal(2, status.Passages.UniqueTicketsEntered);
    }

    [Fact]
    public async Task Gate_group_is_enforced()
    {
        await using var host = await StartAsync();
        using var http = host.Device();
        Assert.Equal(Reason.WrongGateGroup, (await new VirtualGate(http, "G1").ScanAsync("VIP1")).Reason);
        Assert.True((await new VirtualGate(http, "V1").ScanAsync("VIP1")).Open);
        Assert.True((await new VirtualGate(http, "V1").ScanAsync("00042")).Open); // grup verilmemiş bilet her kapıda
    }

    [Fact]
    public async Task Device_retry_with_same_request_id_never_opens_twice_or_counts_twice()
    {
        await using var host = await StartAsync();
        using var http = host.Device();
        var g1 = new VirtualGate(http, "G1");
        var first = await g1.ScanAsync("00042", "req-1");
        var again = await g1.ScanAsync("00042", "req-1");
        Assert.True(first.Open);
        Assert.True(again.Replayed);
        Assert.False(again.Open); // cihaz tekilleştirmeyi belgelemedikçe yeniden açma yok (T05)
        Assert.Equal(first.AttemptId, again.AttemptId);
        Assert.Equal(first.GrantId, again.GrantId);

        var status = await host.StatusAsync();
        Assert.Equal(1, status.Passages.EstimatedEntries);
        Assert.Equal(1, status.Decisions.Single(d => d.Outcome == "Allow").Count);

        // Aynı istek kimliği farklı içerikle → çakışma
        var conflict = await http.PostAsJsonAsync("/api/lanes/G1/scan", new ScanRequest("req-1", "42"), Json.Options);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        // Aynı istek kimliği başka hatta ayrı istektir
        Assert.False((await new VirtualGate(http, "G2").ScanAsync("42", "req-1")).Replayed);
    }

    [Fact]
    public async Task Replay_reopens_only_when_lane_declares_idempotent_grants_and_grant_still_valid()
    {
        var config = new EdgeConfig { Lanes = [new("G1", "main", Direction.Entry, SensorProfile.Correlated, ReplayOpensGate: true)] };
        await using var host = await StartAsync(config);
        using var http = host.Device();
        var g1 = new VirtualGate(http, "G1");
        var first = await g1.ScanAsync("00042", "r");
        Assert.True((await g1.ScanAsync("00042", "r")).Open);
        host.Time.Advance(TimeSpan.FromSeconds(9));
        Assert.False((await g1.ScanAsync("00042", "r")).Open); // izin süresi dolmuş
        Assert.Equal(first.GrantId, (await g1.ScanAsync("00042", "r")).GrantId);
    }

    [Fact]
    public async Task Sensor_lane_full_cycle_with_duplicate_and_unmatched_sensors()
    {
        await using var host = await StartAsync();
        using var http = host.Device();
        var g2 = new VirtualGate(http, "G2");
        var g3 = new VirtualGate(http, "G3");
        var c2 = new VirtualGate(http, "C2");

        var grant = await g2.ScanAsync("00042");
        Assert.True(grant is { Open: true, AwaitsSensor: true });

        // Aynı bilet başka kapıda, izin açıkken: ret (yan kapı kuralı)
        Assert.Equal(Reason.PendingPassage, (await g3.ScanAsync("00042")).Reason);

        Assert.Equal("Verified", (await g2.SensorAsync(grant.GrantId, "s1")).Result);
        Assert.True((await g2.SensorAsync(grant.GrantId, "s1")).Replayed);              // aynı sensör olayı
        Assert.Equal("Duplicate", (await g2.SensorAsync(grant.GrantId, "s2")).Result);  // aynı izin, ikinci sensör
        Assert.Equal("Unmatched", (await g2.SensorAsync("no-such-grant")).Result);
        Assert.Equal("Unmatched", (await g3.SensorAsync(grant.GrantId)).Result);         // yanlış hat zorla bağlanmaz
        Assert.Equal("Anonymous", (await g2.SensorAsync(null)).Result);

        var exit = await c2.ScanAsync("00042");
        Assert.True(exit.Open);
        await c2.SensorAsync(exit.GrantId);

        var s = await host.StatusAsync();
        Assert.Equal((1, 0, 1, 0), (s.Passages.VerifiedEntries, s.Passages.EstimatedEntries, s.Passages.VerifiedExits, s.Passages.EstimatedExits));
        Assert.Equal(1, s.Passages.AnonymousPassages);
        Assert.Equal(0, s.Passages.InsideVerified);
    }

    [Fact]
    public async Task Pending_grant_expires_to_uncertain_and_late_sensor_still_verifies()
    {
        await using var host = await StartAsync();
        using var http = host.Device();
        var g2 = new VirtualGate(http, "G2");
        var grant = await g2.ScanAsync("00042");
        host.Time.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(1, await host.Controller.SweepAsync());
        Assert.Equal(Presence.Uncertain, host.Controller.StateOfCode("00042")!.Presence);
        Assert.Equal(1, (await host.StatusAsync()).Passages.Uncertain);

        Assert.Equal("VerifiedLate", (await g2.SensorAsync(grant.GrantId)).Result);
        Assert.Equal(Presence.Inside, host.Controller.StateOfCode("00042")!.Presence);
    }

    [Fact]
    public async Task Not_applied_confirmation_restores_previous_state()
    {
        await using var host = await StartAsync();
        using var http = host.Device();
        var g2 = new VirtualGate(http, "G2");
        var grant = await g2.ScanAsync("00042");
        var resp = await g2.NotAppliedAsync(grant.GrantId!);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(Presence.Outside, host.Controller.StateOfCode("00042")!.Presence);
        Assert.True((await new VirtualGate(http, "G3").ScanAsync("00042")).Open); // yeniden denemek mümkün

        // Sensörsüz hatta teslim edilmiş izin bu yolla geri alınamaz
        var g1 = await new VirtualGate(http, "G1").ScanAsync("42");
        Assert.Equal(HttpStatusCode.Conflict, (await new VirtualGate(http, "G1").NotAppliedAsync(g1.GrantId!)).StatusCode);
    }

    [Fact]
    public async Task Block_mode_rejects_reentry_until_exit()
    {
        var config = new EdgeConfig { Lanes = SensorLanes, StandaloneReentryMode = "Block" };
        await using var host = await StartAsync(config);
        using var http = host.Device();
        var g1 = new VirtualGate(http, "G1");
        var c1 = new VirtualGate(http, "C1");
        Assert.True((await g1.ScanAsync("00042")).Open);
        Assert.Equal(Reason.AlreadyInside, (await g1.ScanAsync("00042")).Reason);
        Assert.True((await c1.ScanAsync("00042")).Open);
        Assert.True((await g1.ScanAsync("00042")).Open);
    }

    [Fact]
    public async Task Concurrent_same_ticket_on_two_sensor_gates_yields_exactly_one_grant()
    {
        var config = new EdgeConfig { Lanes = SensorLanes, StandaloneReentryMode = "Block" };
        await using var host = await StartAsync(config);
        using var http = host.Device();
        for (var round = 0; round < 20; round++)
        {
            var code = round % 2 == 0 ? "00042" : "42";
            var results = await Task.WhenAll(
                new VirtualGate(http, "G2").ScanAsync(code),
                new VirtualGate(http, "G3").ScanAsync(code));
            Assert.True(results.Count(r => r.Open) <= 1, $"round {round}: {results.Count(r => r.Open)} grants");
            var open = results.SingleOrDefault(r => r.Open);
            if (open is not null)
            {
                await host.Controller.GrantNotAppliedAsync(open.GrantId!.Length > 0 && results[0].Open ? "G2" : "G3", open.GrantId!);
            }
        }
    }

    [Fact]
    public async Task Exit_opens_even_for_unknown_or_revoked_ticket()
    {
        await using var host = await StartAsync(csv: "code;status\nA1;aktif\nX1;iptal\n");
        using var http = host.Device();
        var c1 = new VirtualGate(http, "C1");
        Assert.True((await c1.ScanAsync("nope")).Open);
        var revoked = await c1.ScanAsync("X1");
        Assert.True(revoked.Open);
        Assert.Contains(Reason.Revoked, revoked.Warnings);
        Assert.Equal(Reason.Revoked, (await new VirtualGate(http, "G1").ScanAsync("X1")).Reason);
    }

    [Fact]
    public async Task Storage_failure_denies_entries_opens_exits_and_recovers()
    {
        await using var host = await StartAsync();
        using var http = host.Device();
        host.Faults.FailWrites = true;
        var entry = await new VirtualGate(http, "G1").ScanAsync("00042");
        Assert.Equal((false, Reason.StorageFailure), (entry.Open, entry.Reason));
        var exit = await new VirtualGate(http, "C1").ScanAsync("00042");
        Assert.True(exit.Open);
        Assert.Contains(Reason.StorageFailure, exit.Warnings);
        Assert.False(host.Controller.Ready);
        Assert.Equal(Presence.Outside, host.Controller.StateOfCode("00042")!.Presence); // bellek diskten önde değil

        // Hâlâ yazılamazken hazır olmaz; düzelince ilk taramada hazır
        await host.Controller.SweepAsync();
        Assert.False(host.Controller.Ready);
        host.Faults.FailWrites = false;
        await host.Controller.SweepAsync();
        Assert.True(host.Controller.Ready);
        Assert.True((await new VirtualGate(http, "G1").ScanAsync("00042")).Open);
    }

    [Fact]
    public async Task Deadline_exceeded_during_persist_does_not_open_and_undoes_state()
    {
        await using var host = await StartAsync();
        using var http = host.Device();
        host.Faults.BeforeCommit = () => host.Time.Advance(TimeSpan.FromSeconds(2)); // yavaş disk
        var r = await new VirtualGate(http, "G1").ScanAsync("00042");
        host.Faults.BeforeCommit = null;
        Assert.Equal((false, Reason.DeadlineExceeded), (r.Open, r.Reason));
        var state = host.Controller.StateOfCode("00042")!;
        Assert.Equal(Presence.Outside, state.Presence);
        Assert.Equal(0, state.EstimatedEntries);
        var s = await host.StatusAsync();
        Assert.DoesNotContain(s.Decisions, d => d.Outcome == "Allow");
        Assert.Contains(s.Decisions, d => d.Reason == "DeadlineExceeded");

        // Aynı isteğin tekrarı da açmaz
        Assert.False((await new VirtualGate(http, "G1").ScanAsync("00042", "x")).Replayed);
    }

    [Fact]
    public async Task Restart_restores_tickets_states_counts_and_marks_pending_uncertain()
    {
        var config = new EdgeConfig { Lanes = SensorLanes };
        var time = TestClock.Create();
        string grantId;
        long outboxBefore;
        await using (var host = new EdgeHost(config, time))
        {
            using var admin = host.AdminClient();
            (await admin.PostAsync("/api/admin/lists/csv?activate=true", new StringContent("code\n00042\n42\n"))).EnsureSuccessStatusCode();
            using var http = host.Device();
            Assert.True((await new VirtualGate(http, "G1").ScanAsync("00042")).Open);
            grantId = (await new VirtualGate(http, "G2").ScanAsync("42")).GrantId!;
            outboxBefore = (await host.StatusAsync()).Outbox.LastSeq;
        }

        // Elektrik kesildi, aynı veritabanıyla yeniden açıldı
        await using var restarted = new EdgeHost(config, time);
        Assert.True(restarted.Controller.Ready);
        Assert.Equal(Presence.Inside, restarted.Controller.StateOfCode("00042")!.Presence);
        Assert.Equal(Presence.Uncertain, restarted.Controller.StateOfCode("42")!.Presence);
        var s = await restarted.StatusAsync();
        Assert.Equal(1, s.Passages.EstimatedEntries);
        Assert.Equal(2, s.Decisions.Where(d => d.Outcome == "Allow").Sum(d => d.Count));
        Assert.True(s.Outbox.LastSeq > outboxBefore); // yeniden başlamada süresi belirsizleşen izin olayı eklendi

        // Geç sensör belirsizliği çözer
        using var http2 = restarted.Device();
        Assert.Equal("VerifiedLate", (await new VirtualGate(http2, "G2").SensorAsync(grantId)).Result);
    }

    [Fact]
    public async Task Database_of_another_exhibition_is_refused()
    {
        var path = Path.Combine(Path.GetTempPath(), "turnike-tests", Guid.NewGuid().ToString("N"), "edge.db");
        await using (var a = await StartAsync(new EdgeConfig { DatabasePath = path, ExhibitionId = "expo-A" }))
        {
            Assert.True(a.Controller.Ready);
        }

        await using var b = new EdgeHost(new EdgeConfig { DatabasePath = path, ExhibitionId = "expo-B" }, TestClock.Create());
        Assert.False(b.Controller.Ready);
        Assert.Contains((await b.StatusAsync()).NotReadyReasons, r => r.Contains("expo-A"));
    }

    [Fact]
    public async Task Clock_moved_backwards_after_restart_sends_entries_to_review_until_confirmed()
    {
        var config = new EdgeConfig { Lanes = SensorLanes };
        var time = TestClock.Create();
        await using (var host = await StartAsync(config))
        {
            // farklı saatle ilk çalışmayı yap
        }

        var future = TestClock.Create();
        future.Advance(TimeSpan.FromHours(5));
        await using (var host = new EdgeHost(config, future))
        {
            using var http = host.Device();
            Assert.True((await new VirtualGate(http, "G1").ScanAsync("00042")).Open);
        }

        await using var back = new EdgeHost(config, time); // saat 5 saat geri gitti
        Assert.False(back.Controller.ClockTrusted);
        using var http2 = back.Device();
        var r = await new VirtualGate(http2, "G1").ScanAsync("42");
        Assert.Equal((Outcome.Review, Reason.ClockUntrusted, false), (r.Outcome, r.Reason, r.Open));
        Assert.True((await new VirtualGate(http2, "C1").ScanAsync("42")).Open);

        using var admin = back.AdminClient();
        (await admin.PostAsync("/api/admin/clock/confirm", null)).EnsureSuccessStatusCode();
        Assert.True((await new VirtualGate(http2, "G1").ScanAsync("42")).Open);
    }

    [Fact]
    public async Task Kiosk_ticket_is_idempotent_and_usable_on_another_gate()
    {
        await using var host = await StartAsync();
        using var kiosk = host.Kiosk();
        var a = await kiosk.PostAsJsonAsync("/api/kiosk/tickets", new KioskTicketRequest("kr-1", ["2026-12-15"], null), Json.Options).OkAsync<KioskTicketResponse>();
        var again = await kiosk.PostAsJsonAsync("/api/kiosk/tickets", new KioskTicketRequest("kr-1", ["2026-12-15"], null), Json.Options).OkAsync<KioskTicketResponse>();
        Assert.Equal(a.TicketId, again.TicketId);
        Assert.Equal(a.Code, again.Code);
        Assert.True(again.Replayed);
        Assert.Matches("^K[0-9A-HJKMNP-TV-Z]{16}$", a.Code);

        var different = await kiosk.PostAsJsonAsync("/api/kiosk/tickets", new KioskTicketRequest("kr-1", ["2026-12-16"], null), Json.Options);
        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);
        var outside = await kiosk.PostAsJsonAsync("/api/kiosk/tickets", new KioskTicketRequest("kr-2", ["2027-01-01"], null), Json.Options);
        Assert.Equal(HttpStatusCode.BadRequest, outside.StatusCode);

        using var http = host.Device();
        Assert.True((await new VirtualGate(http, "G2").ScanAsync(a.Code)).Open);
        Assert.Equal(1, (await host.StatusAsync()).KioskTicketCount);

        // Yeniden yüklenen tam liste yerel kiosk biletini ezmez
        using var admin = host.AdminClient();
        (await admin.PostAsync("/api/admin/lists/csv?activate=true", new StringContent("code;ticket_ref\n00042;R1\n"))).EnsureSuccessStatusCode();
        Assert.NotNull(host.Controller.StateOfCode(a.Code));
        Assert.Equal(Presence.EntryPending, host.Controller.StateOfCode(a.Code)!.Presence);
    }

    [Fact]
    public async Task Kiosk_storage_failure_returns_no_ticket()
    {
        await using var host = await StartAsync();
        using var kiosk = host.Kiosk();
        host.Faults.FailWrites = true;
        var resp = await kiosk.PostAsJsonAsync("/api/kiosk/tickets", new KioskTicketRequest("kr-x", null, null), Json.Options);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        host.Faults.FailWrites = false;
        await host.Controller.SweepAsync();
        var ok = await kiosk.PostAsJsonAsync("/api/kiosk/tickets", new KioskTicketRequest("kr-x", null, null), Json.Options).OkAsync<KioskTicketResponse>();
        Assert.False(ok.Replayed); // ilk deneme hiç kalıcılaşmamıştı
    }

    [Fact]
    public async Task Csv_reimport_keeps_presence_and_bad_csv_keeps_running_list()
    {
        await using var host = await StartAsync();
        using var http = host.Device();
        Assert.True((await new VirtualGate(http, "G1").ScanAsync("00042")).Open);

        using var admin = host.AdminClient();
        var bad = await admin.PostAsync("/api/admin/lists/csv?activate=true", new StringContent("code\n1.23E+11\n"));
        var badBody = await bad.Content.ReadAsStringAsync();
        Assert.Contains("EXCEL_SCIENTIFIC", badBody);
        Assert.Contains("\"activation\":null", badBody);
        Assert.Equal(1, host.Controller.ListVersion);

        (await admin.PostAsync("/api/admin/lists/csv?activate=true", new StringContent("code;ticket_ref;gate_groups\n00042;R1;\n42;R2;\nVIP1;R3;vip\nNEW;R4;\n"))).EnsureSuccessStatusCode();
        Assert.Equal(2, host.Controller.ListVersion);
        Assert.Equal(Presence.Inside, host.Controller.StateOfCode("00042")!.Presence);
        Assert.True((await new VirtualGate(http, "G1").ScanAsync("NEW")).Open);
    }

    [Fact]
    public async Task Api_validates_lane_request_and_keys()
    {
        await using var host = await StartAsync();
        using var http = host.Device();
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync("/api/lanes/NOPE/scan", new ScanRequest("r", "x"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/lanes/G1/scan", new ScanRequest("", "x"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/lanes/G1/scan", new ScanRequest("r", new string('x', 5000)))).StatusCode);
        using var anon = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/api/lanes/G1/scan", new ScanRequest("r", "x"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/api/kiosk/tickets", new KioskTicketRequest("r", null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync("/api/admin/clock/confirm", null)).StatusCode);
    }

    [Fact]
    public async Task Raw_qr_value_is_never_written_to_outbox_for_unknown_codes()
    {
        await using var host = await StartAsync();
        using var http = host.Device();
        await new VirtualGate(http, "G1").ScanAsync("SECRET-UNKNOWN-QR");
        var store = (EdgeStore)host.Services.GetService(typeof(EdgeStore))!;
        var events = store.ReadPendingOutbox(1000);
        Assert.DoesNotContain(events, e => e.Payload.Contains("SECRET-UNKNOWN-QR", StringComparison.Ordinal));
        Assert.Contains(events, e => e.Payload.Contains(CodeHash.Of("SECRET-UNKNOWN-QR"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Online_backup_produces_a_consistent_copy()
    {
        await using var host = await StartAsync();
        using var http = host.Device();
        await new VirtualGate(http, "G1").ScanAsync("00042");
        using var admin = host.AdminClient();
        var path = (await admin.PostAsync("/api/admin/backup", null).OkAsync<System.Text.Json.JsonElement>()).GetProperty("path").GetString()!;
        Assert.True(File.Exists(path));
        using var copy = new EdgeStore(path, new StorageFaultInjector());
        Assert.Equal("ok", copy.QuickCheck());
        var loaded = copy.Load();
        Assert.Equal(3, loaded.Tickets.Count);
        Assert.Single(loaded.States);
    }
}
