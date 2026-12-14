using System.Net.Http.Json;
using Turnike.Core;
using Turnike.Edge;
using Turnike.Tests.Infrastructure;
using Turnike.Tool;

namespace Turnike.Tests.Core;

/// <summary>Gölge pilot karşılaştırması (Master 19.1, 19.2).</summary>
public class ShadowTests
{
    private static readonly TimeZoneInfo Istanbul = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 10, 0, 0, TimeSpan.FromHours(3));

    private static LegacyAttempt L(int line, double sec, string lane, string? code, LegacyVerdict v, string? reason = null, string? txn = null) =>
        new(line, T0.AddSeconds(sec), lane, code, v, reason, txn);

    private static ShadowDecision O(double sec, string lane, string code, Outcome o, Reason r = Reason.Allowed, string? txn = null) =>
        new(T0.AddSeconds(sec), lane, CodeHash.Of(code), o, r, txn);

    [Fact]
    public void Report_cells_coverage_and_agreement_follow_the_master_example_shape()
    {
        LegacyAttempt[] legacy =
        [
            L(2, 0, "G1", "A", LegacyVerdict.Accept),
            L(3, 5, "G1", "B", LegacyVerdict.Accept),                    // bizde ret → yanlış ret adayı
            L(4, 9, "G1", "C", LegacyVerdict.Reject, "Bilet iptal"),     // bizde kabul → yanlış kabul adayı
            L(5, 12, "G1", "D", LegacyVerdict.Reject, "Bilet bulunamadı"),
            L(6, 15, "G1", "E", LegacyVerdict.Unknown),
            L(7, 20, "G1", "F", LegacyVerdict.Accept),                   // bizde karşılık yok
            L(8, 25, "G2", "A", LegacyVerdict.Accept),                   // pencere dışında (8 sn)
        ];
        ShadowDecision[] ours =
        [
            O(0.4, "G1", "A", Outcome.Allow),
            O(5.2, "G1", "B", Outcome.Deny, Reason.UnknownCredential),
            O(9.1, "G1", "C", Outcome.Allow),
            O(12.3, "G1", "D", Outcome.Deny, Reason.UnknownCredential),
            O(15, "G1", "E", Outcome.Allow),
            O(33, "G2", "A", Outcome.Allow),
            O(50, "G3", "Z", Outcome.Allow),                              // yalnız bizde
        ];
        var r = ShadowCompare.Compare(legacy, ours, TimeSpan.FromSeconds(3), "t", "m");
        Assert.Equal(7, r.LegacyTotal);
        Assert.Equal(5, r.Matched);
        Assert.Equal(4, r.Comparable);
        Assert.Equal(2, r.Agreeing);
        Assert.Equal(1, r.Cells[DiffCell.FalseRejectCandidate]);
        Assert.Equal(1, r.Cells[DiffCell.FalseAcceptCandidate]);
        Assert.Equal(1, r.Cells[DiffCell.LegacyUnknown]);
        Assert.Equal(2, r.Cells[DiffCell.NoResult]);
        Assert.Equal(2, r.OursOnly.Count);
        Assert.Equal(5.0 / 7, r.Coverage, 6);
        Assert.Equal(0.5, r.Agreement, 6);
        // Aynı gerekçeyle ret: not yok.
        Assert.Equal("", r.Rows.Single(x => x.Legacy.Line == 5).Note);

        var md = r.ToMarkdown();
        Assert.Contains("%71,43", md, StringComparison.Ordinal);
        Assert.Contains("Yanlış ret adayı", md, StringComparison.Ordinal);
        Assert.DoesNotContain("| A |", md, StringComparison.Ordinal); // ham kod rapora yazılmaz
        Assert.Contains(CodeHash.Of("B"), md, StringComparison.Ordinal);
    }

    [Fact]
    public void Several_candidates_stay_unmatched_and_transaction_id_wins_over_time()
    {
        // Aynı kod aynı hatta pencere içinde iki kez: hangisi olduğu bilinemez.
        var amb = ShadowCompare.Compare([L(2, 0, "G1", "A", LegacyVerdict.Accept)],
            [O(-1, "G1", "A", Outcome.Allow), O(1, "G1", "A", Outcome.Deny)], TimeSpan.FromSeconds(3), "t", "m");
        Assert.Equal(DiffCell.Ambiguous, amb.Rows.Single().Cell);
        Assert.Equal(0, amb.Matched);

        // Ortak işlem kimliği varsa zaman farkı önemsizdir.
        var txn = ShadowCompare.Compare([L(2, 0, "G1", "A", LegacyVerdict.Accept, txn: "tx-9")],
            [O(-1, "G1", "A", Outcome.Deny), O(120, "G1", "A", Outcome.Allow, txn: "tx-9")], TimeSpan.FromSeconds(3), "t", "m");
        Assert.Equal(DiffCell.BothAccept, txn.Rows.Single().Cell);
        Assert.Single(txn.OursOnly);

        // Bir karar iki eski denemeye birden eşlenmez.
        var once = ShadowCompare.Compare([L(2, 0, "G1", "A", LegacyVerdict.Accept), L(3, 1, "G1", "A", LegacyVerdict.Accept)],
            [O(0.5, "G1", "A", Outcome.Allow)], TimeSpan.FromSeconds(3), "t", "m");
        Assert.Equal(1, once.Matched);
        Assert.Equal(1, once.Cells[DiffCell.NoResult]);
    }

    [Fact]
    public void Legacy_log_reads_local_and_utc_times_verdict_words_and_lane_map()
    {
        var csv = "zaman;kapı;kod;sonuç;gerekçe;işlem\n" +
                  "2026-12-15 10:00:00;Kapı 1;00042;Kabul;;t1\n" +
                  "2026-12-15T07:00:05Z;Kapı 1;00042;RET;İçeride;t2\n" +
                  "15.12.2026 10:00:09;Kapı 2;X;??;;\n" +
                  "dün;Kapı 1;Y;kabul;;\n";
        var (rows, errors) = LegacyLogImport.Parse(csv, Istanbul, new Dictionary<string, string> { ["Kapı 1"] = "G1" });
        Assert.Equal(3, rows.Count);
        Assert.Single(errors);
        Assert.Equal((T0, "G1", "00042", LegacyVerdict.Accept, "t1"), (rows[0].At, rows[0].LaneId, rows[0].Code, rows[0].Verdict, rows[0].TxnId));
        Assert.Equal((T0.AddSeconds(5), LegacyVerdict.Reject, "İçeride"), (rows[1].At, rows[1].Verdict, rows[1].Reason));
        Assert.Equal(("Kapı 2", LegacyVerdict.Unknown), (rows[2].LaneId, rows[2].Verdict));
    }

    [Fact]
    public void Replay_state_follows_legacy_accepts_not_our_own_grants()
    {
        var policy = new ExhibitionPolicy("x", Istanbul, new HashSet<DateOnly>(), ReentryMode.Block, TimeSpan.FromSeconds(8));
        var lanes = new Dictionary<string, Lane> { ["G1"] = new("G1", "main", Direction.Entry, SensorProfile.None), ["C1"] = new("C1", "main", Direction.Exit, SensorProfile.None) };
        var tickets = new Dictionary<string, Ticket>
        {
            ["A"] = new("t-a", "A", TicketStatus.Active, new HashSet<DateOnly>(), new HashSet<string>()),
            ["B"] = new("t-b", "B", TicketStatus.Active, new HashSet<DateOnly>(), new HashSet<string>()),
        };
        LegacyAttempt[] legacy =
        [
            L(2, 0, "G1", "A", LegacyVerdict.Reject),  // eski sistem almadı: biz kabul ederiz ama durum "dışarıda" kalır
            L(3, 10, "G1", "A", LegacyVerdict.Accept), // ikinci denemede de bizce kabul (kendi iznimiz durumu değiştirmedi)
            L(4, 20, "G1", "A", LegacyVerdict.Reject), // artık içeride: Block modunda ret
            L(5, 30, "C1", "A", LegacyVerdict.Accept),
            L(6, 40, "G1", "A", LegacyVerdict.Accept),
            L(7, 50, "G1", "NOPE", LegacyVerdict.Reject),
            L(8, 60, "X9", "B", LegacyVerdict.Accept),
        ];
        var ours = ShadowReplay.Run(tickets, lanes, policy, legacy, out var skipped);
        Assert.Equal([Outcome.Allow, Outcome.Allow, Outcome.Deny, Outcome.Allow, Outcome.Allow, Outcome.Deny], ours.Select(d => d.Outcome));
        Assert.Equal(Reason.AlreadyInside, ours[2].Reason);
        Assert.Contains(skipped, s => s.Contains("X9", StringComparison.Ordinal));
        var report = ShadowCompare.Compare(legacy, ours, TimeSpan.Zero, "t", "m");
        Assert.Equal(1, report.Cells[DiffCell.FalseAcceptCandidate]);
        Assert.Equal(6, report.Matched);
    }

    [Fact]
    public async Task Shadow_lane_never_opens_or_changes_state_and_the_tool_compares_its_database()
    {
        var config = new EdgeConfig
        {
            Lanes = [new("G1", "main", Direction.Entry, SensorProfile.None)],
            StandaloneReentryMode = "Block",
            Extra = new() { ["Edge:Lanes:0:Shadow"] = "true" },
        };
        var time = TestClock.Create();
        await using (var edge = new EdgeHost(config, time))
        {
            using (var admin = edge.AdminClient())
            {
                (await admin.PostAsync("/api/admin/lists/csv?activate=true", new StringContent("code;ticket_ref\nA;R1\n"))).EnsureSuccessStatusCode();
            }

            using var dev = edge.Device();
            var g1 = new VirtualGate(dev, "G1");
            var first = await g1.ScanAsync("A", "tx-1");
            Assert.Equal((false, Outcome.Allow), (first.Open, first.Outcome));
            Assert.Null(first.GrantId);
            time.Advance(TimeSpan.FromSeconds(10));
            // Kendi iznimiz geçiş sayılmadı: Block modunda bile ikinci okutma yine kabul kararı.
            Assert.Equal(Outcome.Allow, (await g1.ScanAsync("A", "tx-2")).Outcome);
            Assert.Equal(Presence.Outside, edge.Controller.StateOfCode("A")!.Presence);
            time.Advance(TimeSpan.FromSeconds(10));
            Assert.Equal(Reason.UnknownCredential, (await g1.ScanAsync("ZZ", "tx-3")).Reason);
        }

        // Eski sistem: ilkini aldı, ikincisini (içeride diye) reddetti, üçüncüyü reddetti.
        var dir = Directory.CreateTempSubdirectory("turnike-shadow-").FullName;
        try
        {
            var legacy = Path.Combine(dir, "legacy.csv");
            File.WriteAllText(legacy,
                "time;gate;code;result;reason;txn\n" +
                "2026-12-15T07:00:00Z;Turnike-1;A;1;;tx-1\n" +
                "2026-12-15T07:00:10Z;Turnike-1;A;0;anti-passback;tx-2\n" +
                "2026-12-15T07:00:20Z;Turnike-1;ZZ;0;geçersiz;\n");
            var outMd = Path.Combine(dir, "r.md");
            var o = new StringWriter();
            var code = await Cli.RunAsync(["shadow", "compare", "--legacy", legacy, "--edge-db", config.DatabasePath, "--map", "Turnike-1=G1",
                "--out", outMd, "--json", Path.Combine(dir, "r.json")], o, new StringWriter(), new StringReader(""));
            Assert.Equal(0, code);
            var md = await File.ReadAllTextAsync(outMd);
            Assert.Contains("| Güvenle eşleşen | 3 (kapsam %100,00) |", md, StringComparison.Ordinal);
            Assert.Contains("| Ret | Kabul | 1 |", md, StringComparison.Ordinal); // anti-passback: kural farkı adayı
            Assert.Contains("uyum %66,67", o.ToString().Replace('.', ','), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Replay_tool_writes_a_report_from_files()
    {
        var dir = Directory.CreateTempSubdirectory("turnike-replay-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "tickets.csv"), "code;ticket_ref;status\nA;R1;\nB;R2;iptal\n");
            File.WriteAllText(Path.Combine(dir, "legacy.csv"),
                "time,gate,code,decision\n2026-12-15 10:00:00,G1,A,accept\n2026-12-15 10:01:00,G1,B,accept\n2026-12-15 10:02:00,G1,C,reject\n");
            var o = new StringWriter();
            var e = new StringWriter();
            var code = await Cli.RunAsync(["shadow", "replay", "--legacy", Path.Combine(dir, "legacy.csv"), "--tickets", Path.Combine(dir, "tickets.csv"),
                "--lane", "G1=main:entry", "--days", "2026-12-15,2026-12-16", "--reentry", "Off"], o, e, new StringReader(""));
            Assert.True(code == 0, e.ToString());
            var text = o.ToString();
            Assert.Contains("| Kabul | Ret | 1 |", text, StringComparison.Ordinal); // B: listede iptal, eski sistem geçirmiş
            Assert.Contains("Geriye dönük tekrar", text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
