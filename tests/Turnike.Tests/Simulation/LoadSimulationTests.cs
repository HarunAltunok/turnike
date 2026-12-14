using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using Turnike.Core;
using Turnike.Edge;
using Turnike.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Turnike.Tests.Simulation;

/// <summary>
/// Sanal kapılarla yük senaryoları (Master 17.1 kademe 1–2, MIMARI-v0.1 "2 kapıdan 6 kapıya").
/// Beklenen sayılar simülasyonun kendi defterinden gelir; Edge ve bulut bu deftere ve birbirine eşit olmalı.
/// Gecikme gerçek saatle ölçülür ama bu konteynerdeki sayılar saha donanımı için taahhüt değildir.
/// </summary>
public sealed class LoadSimulationTests(ITestOutputHelper output) : IAsyncLifetime
{
    private PostgresDatabase? _db;
    private CloudHost? _cloud;

    private CloudHost Cloud => _cloud ?? throw new SkipException("PostgreSQL yok (TURNIKE_TEST_PG).");

    public async Task InitializeAsync()
    {
        _db = await PostgresDatabase.TryCreateAsync();
        if (_db is not null)
        {
            _cloud = new CloudHost(_db.ConnectionString);
            await Cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        }
    }

    public async Task DisposeAsync()
    {
        if (_cloud is not null)
        {
            await _cloud.DisposeAsync();
        }

        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    private void Report(string title, EdgeStatus s, TimeSpan wall)
    {
        output.WriteLine($"== {title} ==");
        output.WriteLine($"Süre: {wall.TotalSeconds:F1} s, okutma: {s.Latency.Count}");
        output.WriteLine($"Edge yanıtı (kalıcı yazma dahil): p50 {s.Latency.P50Ms} ms, p95 {s.Latency.P95Ms} ms, p99 {s.Latency.P99Ms} ms, max {s.Latency.MaxMs} ms");
        output.WriteLine($"Giriş doğrulanmış/tahmini: {s.Passages.VerifiedEntries}/{s.Passages.EstimatedEntries}, çıkış: {s.Passages.VerifiedExits}/{s.Passages.EstimatedExits}, tekil: {s.Passages.UniqueTicketsEntered}, belirsiz: {s.Passages.Uncertain}");
        foreach (var d in s.Decisions)
        {
            output.WriteLine($"  {d.Outcome}/{d.Reason}: {d.Count}");
        }
    }

    private static async Task RunParallel<T>(IEnumerable<T> items, int workers, Func<T, Task> action)
    {
        var queue = new ConcurrentQueue<T>(items);
        var tasks = Enumerable.Range(0, workers).Select(async _ =>
        {
            while (queue.TryDequeue(out var item))
            {
                await action(item);
            }
        });
        await Task.WhenAll(tasks);
    }

    private static async Task SyncUntilDrained(EdgeHost edge)
    {
        for (var i = 0; i < 20; i++)
        {
            var r = await edge.Sync.SyncOnceAsync();
            Assert.Null(r.Error);
            if ((await edge.StatusAsync()).Outbox.Pending == 0 && r.Activation is null or { Status: ActivationStatus.AlreadyActive })
            {
                return;
            }
        }

        Assert.Fail("Eşitleme 20 turda tamamlanmadı.");
    }

    private static async Task AssertCloudEqualsEdge(CloudHost cloud, EdgeHost edge)
    {
        var e = await edge.StatusAsync();
        var c = await cloud.SummaryAsync("expo-1");
        Assert.Equal(0, e.Outbox.Pending);
        Assert.Equal(0, e.Outbox.Conflict);
        Assert.Equal(e.Outbox.LastSeq, c.Edges.Single(x => x.EdgeId == e.EdgeId).ContiguousSeq);
        Assert.Equal(e.Passages.VerifiedEntries, c.VerifiedEntries);
        Assert.Equal(e.Passages.EstimatedEntries, c.EstimatedEntries);
        Assert.Equal(e.Passages.VerifiedExits, c.VerifiedExits);
        Assert.Equal(e.Passages.EstimatedExits, c.EstimatedExits);
        Assert.Equal(e.Passages.UniqueTicketsEntered, c.UniqueTicketsEntered);
        Assert.Equal(e.Passages.InsideVerified + e.Passages.InsideEstimated, c.InsideVerified + c.InsideEstimated);
        Assert.Equal(e.Passages.Uncertain, c.Uncertain);
        Assert.Equal(
            e.Decisions.OrderBy(d => d.Outcome).ThenBy(d => d.Reason).Select(d => (d.Outcome, d.Reason, d.Count)),
            c.Decisions.OrderBy(d => d.Outcome).ThenBy(d => d.Reason).Select(d => (d.Outcome, d.Reason, d.Count)));
    }

    [SkippableFact]
    public async Task Two_gates_4000_tickets_peak_exit_reentry_and_reconciliation()
    {
        const int n = 4000;
        Assert.True((await Cloud.ImportAsync("expo-1", SyntheticTickets.Csv(n))).Applied);
        await using var edge = new EdgeHost(new EdgeConfig
        {
            Lanes = [new("G1", "main", Direction.Entry, SensorProfile.None), new("C1", "main", Direction.Exit, SensorProfile.None)],
        }, TestClock.Create(), Cloud, realStopwatch: true);
        await edge.Sync.SyncOnceAsync();
        Assert.True(edge.Controller.Ready);

        using var http = edge.Device();
        var g1 = new VirtualGate(http, "G1");
        var c1 = new VirtualGate(http, "C1");
        var sw = Stopwatch.StartNew();

        // Yoğun açılış: 4.000 kişi, cihaz tarafında 4 eş zamanlı istek kaynağı
        await RunParallel(Enumerable.Range(1, n), 4, async i => Assert.True((await g1.ScanAsync(SyntheticTickets.Code(i))).Open));
        // 1.000 çıkış, 500 geri giriş, 100 bilinmeyen kod, 50 cihaz tekrarı
        await RunParallel(Enumerable.Range(1, 1000), 4, async i => Assert.True((await c1.ScanAsync(SyntheticTickets.Code(i))).Open));
        await RunParallel(Enumerable.Range(1, 500), 4, async i =>
        {
            var r = await g1.ScanAsync(SyntheticTickets.Code(i));
            Assert.True(r.Open);
            Assert.Empty(r.Warnings);
        });
        await RunParallel(Enumerable.Range(n + 1, 100), 4, async i => Assert.Equal(Reason.UnknownCredential, (await g1.ScanAsync(SyntheticTickets.Code(i))).Reason));
        await RunParallel(Enumerable.Range(2001, 50), 4, async i =>
        {
            var id = $"retry-{i}";
            var a = await g1.ScanAsync(SyntheticTickets.Code(i), id);
            var b = await g1.ScanAsync(SyntheticTickets.Code(i), id);
            Assert.True(b.Replayed);
            Assert.False(b.Open);
            Assert.Equal(a.AttemptId, b.AttemptId);
        });
        sw.Stop();

        var s = await edge.StatusAsync();
        Report("2 kapı / 4.000 bilet", s, sw.Elapsed);
        Assert.Equal(n + 500 + 50, s.Passages.EstimatedEntries);
        Assert.Equal(1000, s.Passages.EstimatedExits);
        Assert.Equal(n, s.Passages.UniqueTicketsEntered);
        Assert.Equal(n - 1000 + 500, s.Passages.InsideEstimated);
        Assert.Equal(50, s.Decisions.Where(d => d.Reason == "Allowed" && d.Outcome == "Allow").Sum(d => d.Count) - (n + 500 + 1000));
        Assert.Equal(100, s.Decisions.Single(d => d.Reason == "UnknownCredential").Count);
        Assert.True(s.Latency.P99Ms < 250, $"p99 {s.Latency.P99Ms} ms");

        var syncWatch = Stopwatch.StartNew();
        await SyncUntilDrained(edge);
        output.WriteLine($"Buluta aktarım: {s.Outbox.Pending} olay, {syncWatch.Elapsed.TotalSeconds:F1} s");
        await AssertCloudEqualsEdge(Cloud, edge);
    }

    [SkippableFact]
    public async Task Six_gates_10000_tickets_with_sensors_outage_kiosk_restart_and_reconciliation()
    {
        const int n = 10_000;
        var lanes = new List<LaneConfig>
        {
            new("G1", "main", Direction.Entry, SensorProfile.None),
            new("G2", "main", Direction.Entry, SensorProfile.None),
            new("G3", "main", Direction.Entry, SensorProfile.Correlated),
            new("G4", "main", Direction.Entry, SensorProfile.Correlated),
            new("C1", "main", Direction.Exit, SensorProfile.None),
            new("C2", "main", Direction.Exit, SensorProfile.Correlated),
        };
        var entryLanes = new[] { "G1", "G2", "G3", "G4" };
        var sensorLanes = new HashSet<string> { "G3", "G4", "C2" };
        var importWatch = Stopwatch.StartNew();
        Assert.True((await Cloud.ImportAsync("expo-1", SyntheticTickets.Csv(n))).Applied);
        output.WriteLine($"10.000 satır CSV bulut içe aktarma: {importWatch.Elapsed.TotalMilliseconds:F0} ms");

        var config = new EdgeConfig { Lanes = lanes };
        var clock = TestClock.Create();
        var network = new NetworkSwitch();

        // Simülasyon defteri: beklenen sonuçlar buradan gelir.
        int estimatedEntries = 0, verifiedEntries = 0, estimatedExits = 0, verifiedExits = 0, noSensor = 0, duplicateSensors = 0;
        var kioskCodes = new ConcurrentBag<string>();
        var awaitingSensor = new ConcurrentDictionary<string, bool>(); // izin verildi, sensör hiç gelmedi
        var countedEntries = new ConcurrentDictionary<string, int>();   // doğrulanmış veya tahmini sayılmış giriş
        var sw = Stopwatch.StartNew();
        LatencySnapshot latencyBeforeRestart;

        async Task Enter(HttpClient http, int visitor, string code)
        {
            var lane = entryLanes[visitor % entryLanes.Length];
            var gate = new VirtualGate(http, lane);
            var r = await gate.ScanAsync(code);
            Assert.True(r.Open, $"{code} @ {lane}: {r.Reason}");
            if (!sensorLanes.Contains(lane))
            {
                Interlocked.Increment(ref estimatedEntries);
                countedEntries.AddOrUpdate(code, 1, (_, c) => c + 1);
                awaitingSensor[code] = false;
                return;
            }

            // %3 sensör hiç gelmez, %2 sensör iki kez gelir
            if (visitor % 33 == 0)
            {
                Interlocked.Increment(ref noSensor);
                awaitingSensor[code] = true;
                return;
            }

            Assert.Equal("Verified", (await gate.SensorAsync(r.GrantId)).Result);
            Interlocked.Increment(ref verifiedEntries);
            countedEntries.AddOrUpdate(code, 1, (_, c) => c + 1);
            awaitingSensor[code] = false;
            if (visitor % 50 == 0)
            {
                Assert.Equal("Duplicate", (await gate.SensorAsync(r.GrantId)).Result);
                Interlocked.Increment(ref duplicateSensors);
            }
        }

        async Task Exit(HttpClient http, int visitor, string code)
        {
            var lane = visitor % 2 == 0 ? "C1" : "C2";
            var gate = new VirtualGate(http, lane);
            var r = await gate.ScanAsync(code);
            Assert.True(r.Open);
            awaitingSensor[code] = false; // çıkış bekleyen giriş iznini geçersiz kılar
            if (lane == "C1")
            {
                Interlocked.Increment(ref estimatedExits);
            }
            else
            {
                Assert.Equal("Verified", (await gate.SensorAsync(r.GrantId)).Result);
                Interlocked.Increment(ref verifiedExits);
            }
        }

        await using (var edge = new EdgeHost(config, clock, Cloud, network, realStopwatch: true))
        {
            await edge.Sync.SyncOnceAsync();
            Assert.True(edge.Controller.Ready);
            using var http = edge.Device();

            // İlk yarı internet varken
            await RunParallel(Enumerable.Range(1, n / 2), 6, i => Enter(http, i, SyntheticTickets.Code(i)));
            await SyncUntilDrained(edge);

            // İnternet kesildi: ikinci yarı + 200 kiosk kaydı
            network.State = NetworkSwitch.Mode.Down;
            await RunParallel(Enumerable.Range(n / 2 + 1, n / 2), 6, i => Enter(http, i, SyntheticTickets.Code(i)));
            using var kiosk = edge.Kiosk();
            await RunParallel(Enumerable.Range(1, 200), 4, async k =>
            {
                var t = await kiosk.PostAsJsonAsync("/api/kiosk/tickets", new KioskTicketRequest($"desk-{k}", null, null), Json.Options)
                    .OkAsync<KioskTicketResponse>();
                kioskCodes.Add(t.Code);
            });
            var kiosks = kioskCodes.ToArray();
            await RunParallel(Enumerable.Range(0, kiosks.Length), 6, k => Enter(http, n + k + 1, kiosks[k]));

            // Çıkışlar ve geri girişler
            await RunParallel(Enumerable.Range(1, 3000), 6, i => Exit(http, i, SyntheticTickets.Code(i)));
            await RunParallel(Enumerable.Range(1, 1500), 6, i => Enter(http, i, SyntheticTickets.Code(i)));
            latencyBeforeRestart = (await edge.StatusAsync()).Latency;
        }

        // İnternet yokken elektrik kesildi ve geri geldi
        await using var restarted = new EdgeHost(config, clock, Cloud, network, realStopwatch: true);
        Assert.True(restarted.Controller.Ready);
        using var http2 = restarted.Device();

        // Aynı bilet iki sensörlü kapıda aynı anda (yan kapı kuralı): en çok bir izin
        int concurrentGrants = 0;
        for (var i = 9001; i <= 9100; i++)
        {
            var code = SyntheticTickets.Code(i);
            var exit = await new VirtualGate(http2, "C1").ScanAsync(code); // önce dışarı çıkar
            Assert.True(exit.Open);
            Interlocked.Increment(ref estimatedExits);
            var pair = await Task.WhenAll(new VirtualGate(http2, "G3").ScanAsync(code), new VirtualGate(http2, "G4").ScanAsync(code));
            Assert.True(pair.Count(p => p.Open) == 1, $"{code}: {pair.Count(p => p.Open)} izin");
            var winner = pair.Single(p => p.Open);
            var lane = ReferenceEquals(winner, pair[0]) ? "G3" : "G4";
            Assert.Equal("Verified", (await new VirtualGate(http2, lane).SensorAsync(winner.GrantId)).Result);
            Interlocked.Increment(ref verifiedEntries);
            countedEntries.AddOrUpdate(code, 1, (_, c) => c + 1);
            awaitingSensor[code] = false;
            concurrentGrants++;
        }

        // Sensörü gelmeyen izinler: yeniden başlamada belirsize çekildi
        var mid = await restarted.StatusAsync();
        var expectedUncertain = awaitingSensor.Count(kv => kv.Value);
        Assert.True(expectedUncertain > 0);
        Assert.Equal(expectedUncertain, mid.Passages.Uncertain);

        network.State = NetworkSwitch.Mode.Up;
        var syncWatch = Stopwatch.StartNew();
        await SyncUntilDrained(restarted);
        var syncTime = syncWatch.Elapsed;
        sw.Stop();

        var s = await restarted.StatusAsync();
        Report("6 kapı / 10.000 bilet + 200 kiosk", s with { Latency = latencyBeforeRestart }, sw.Elapsed);
        output.WriteLine($"Yeniden başlatma sonrası okutma gecikmesi: p95 {s.Latency.P95Ms} ms, p99 {s.Latency.P99Ms} ms");
        output.WriteLine($"Kesinti sonrası buluta aktarım: {syncTime.TotalSeconds:F1} s, son sıra {s.Outbox.LastSeq}");
        output.WriteLine($"Defter: tahmini giriş {estimatedEntries}, doğrulanmış giriş {verifiedEntries}, sensörü gelmeyen izin {noSensor} (sonunda belirsiz {expectedUncertain}), çift sensör {duplicateSensors}, eş zamanlı çift okutma {concurrentGrants}");

        Assert.Equal(estimatedEntries, s.Passages.EstimatedEntries);
        Assert.Equal(verifiedEntries, s.Passages.VerifiedEntries);
        Assert.Equal(estimatedExits, s.Passages.EstimatedExits);
        Assert.Equal(verifiedExits, s.Passages.VerifiedExits);
        Assert.Equal(expectedUncertain, s.Passages.Uncertain);
        Assert.Equal(countedEntries.Count, s.Passages.UniqueTicketsEntered);
        Assert.Equal(200, s.KioskTicketCount);
        Assert.True(latencyBeforeRestart.P99Ms < 250, $"p99 {latencyBeforeRestart.P99Ms} ms");

        await AssertCloudEqualsEdge(Cloud, restarted);
        var cloudSummary = await Cloud.SummaryAsync("expo-1");
        Assert.Equal(200, cloudSummary.KioskTickets);
        Assert.Equal(n + 200, cloudSummary.Tickets);
    }
}
