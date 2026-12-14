using System.Net;
using System.Net.Http.Json;
using System.Text;
using Turnike.Core;
using Turnike.Edge;
using Turnike.Edge.Devices;
using Turnike.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Turnike.Tests.Edge;

/// <summary>
/// HTTP okuyucu adaptörü ortak kabul paketi (Master 10.3): hat anahtarı, basit okuyucu profili, tekrar bastırma,
/// hız ve gövde sınırı, cihaz bekleme sınırı, ayrı kapı komutu (teslim, ret, bağlantı yok, belirsiz, tekrar).
/// </summary>
public class DeviceAdapterTests
{
    private const string Csv = "code;ticket_ref\nAAA1;R1\nBBB2;R2\nCCC3;R3\n";

    private static async Task<EdgeHost> StartAsync(Dictionary<string, string?>? extra = null, List<LaneConfig>? lanes = null)
    {
        var host = new EdgeHost(new EdgeConfig
        {
            Lanes = lanes ?? [new("G1", "main", Direction.Entry, SensorProfile.None), new("G2", "main", Direction.Entry, SensorProfile.None),
                new("C1", "main", Direction.Exit, SensorProfile.None)],
            Extra = extra ?? [],
        }, TestClock.Create());
        using var admin = host.AdminClient();
        (await admin.PostAsync("/api/admin/lists/csv?activate=true", new StringContent(Csv))).EnsureSuccessStatusCode();
        return host;
    }

    private static HttpClient Keyed(EdgeHost host, string key)
    {
        var c = host.CreateClient();
        c.DefaultRequestHeaders.Add("X-Device-Key", key);
        return c;
    }

    private static Task<HttpResponseMessage> Scan(HttpClient http, string lane, string code, string? rid = null) =>
        http.PostAsJsonAsync($"/api/lanes/{lane}/scan", new ScanRequest(rid ?? Guid.NewGuid().ToString("N"), code), Json.Options);

    private static async Task<ScanResponse> ScanOk(HttpClient http, string lane, string code, string? rid = null)
    {
        var r = await Scan(http, lane, code, rid);
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, body);
        return Json.Deserialize<ScanResponse>(body);
    }

    private static async Task<LaneDeviceStatus> Health(EdgeHost host, string lane) =>
        (await host.StatusAsync()).Devices!.Single(d => d.LaneId == lane);

    [Fact]
    public async Task Lane_key_binds_a_device_to_its_own_lane()
    {
        await using var host = await StartAsync(new() { ["Edge:Lanes:0:DeviceKey"] = "lane-g1-key-000001" });
        using var shared = host.Device();
        using var g1 = Keyed(host, "lane-g1-key-000001");

        // Kendi anahtarı olan hatta genel anahtar geçmez; hat anahtarı başka hatta geçmez.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Scan(shared, "G1", "AAA1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Scan(g1, "G2", "AAA1")).StatusCode);
        Assert.True((await ScanOk(g1, "G1", "AAA1")).Open);
        Assert.True((await ScanOk(shared, "G2", "BBB2")).Open);

        Assert.Equal(1, (await Health(host, "G1")).AuthFailures);
        Assert.Equal(1, (await Health(host, "G2")).AuthFailures);
        Assert.NotNull((await Health(host, "G1")).LastContact);
        Assert.Equal(HttpStatusCode.NotFound, (await Scan(shared, "ZZ", "AAA1")).StatusCode);
    }

    [Fact]
    public async Task Simple_reader_answers_with_status_codes_and_trims_only_line_endings()
    {
        await using var host = await StartAsync();
        using var http = host.Device();

        var open = await http.GetAsync("/api/readers/G1?code=AAA1");
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);
        Assert.StartsWith("OPEN", await open.Content.ReadAsStringAsync());

        var unknown = await http.GetAsync("/api/readers/G1?code=NOPE");
        Assert.Equal(HttpStatusCode.Forbidden, unknown.StatusCode);
        Assert.StartsWith("DENY UnknownCredential", await unknown.Content.ReadAsStringAsync());

        // USB/HID okuyucuların eklediği satır sonu kırpılır; baştaki/ortadaki boşluk koda dahildir (değiştirilmez).
        var text = await http.PostAsync("/api/readers/G2", new StringContent("BBB2\r\n", Encoding.UTF8, "text/plain"));
        Assert.Equal(HttpStatusCode.OK, text.StatusCode);
        var spaced = await http.PostAsync("/api/readers/G2", new StringContent(" CCC3\r\n", Encoding.UTF8, "text/plain"));
        Assert.Equal(HttpStatusCode.Forbidden, spaced.StatusCode);

        var form = await http.PostAsync("/api/readers/G2", new FormUrlEncodedContent([new("code", "CCC3")]));
        Assert.Equal(HttpStatusCode.OK, form.StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/api/readers/G1")).StatusCode);
        using var anon = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/readers/G1?code=AAA1")).StatusCode);

        var custom = await StartAsync(new() { ["Edge:Lanes:0:SimpleReader:OpenStatus"] = "204", ["Edge:Lanes:0:SimpleReader:DenyStatus"] = "200" });
        await using (custom)
        {
            using var c = custom.Device();
            Assert.Equal(HttpStatusCode.NoContent, (await c.GetAsync("/api/readers/G1?code=AAA1")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/readers/G1?code=NOPE")).StatusCode);
        }
    }

    [Fact]
    public async Task Reader_without_request_id_gets_duplicate_suppression_within_window_only()
    {
        await using var host = await StartAsync();
        using var http = host.Device();

        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/readers/G1?code=AAA1")).StatusCode);
        // Aynı kod pencere içinde: ilk kararın yanıtı tekrarlanır, ikinci karar oluşmaz (izin tekrar açmaz).
        var dup = await http.GetAsync("/api/readers/G1?code=AAA1");
        Assert.Equal(HttpStatusCode.Forbidden, dup.StatusCode);
        Assert.Equal(1, (await host.StatusAsync()).Decisions.Sum(d => d.Count));
        Assert.Equal(1, (await Health(host, "G1")).SuppressedDuplicates);

        // Başka hatta aynı kod tekrar değildir; pencere sonrası yeni okutma yeni karardır.
        await http.GetAsync("/api/readers/G2?code=AAA1");
        host.Time.Advance(TimeSpan.FromSeconds(2));
        await http.GetAsync("/api/readers/G1?code=AAA1");
        Assert.Equal(3, (await host.StatusAsync()).Decisions.Sum(d => d.Count));

        // Cihaz kimlik gönderirse (rid) o kullanılır: aynı rid tekrarı, bastırma sayılmaz.
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/readers/G2?code=CCC3&rid=dev-1")).StatusCode);
        host.Time.Advance(TimeSpan.FromSeconds(5));
        var replay = await http.GetAsync("/api/readers/G2?code=CCC3&rid=dev-1");
        Assert.Equal(HttpStatusCode.Forbidden, replay.StatusCode); // tekrar yeni hak doğurmaz (ReplayOpensGate kapalı)
        Assert.Equal(1, (await Health(host, "G1")).SuppressedDuplicates);
    }

    [Fact]
    public async Task Query_key_only_when_lane_allows_it_and_has_its_own_key()
    {
        await using var host = await StartAsync(new()
        {
            ["Edge:Lanes:0:DeviceKey"] = "lane-g1-key-000001",
            ["Edge:Lanes:0:SimpleReader:AllowQueryKey"] = "true",
            ["Edge:Lanes:1:SimpleReader:AllowQueryKey"] = "true", // hat anahtarı yok → genel anahtar adreste kabul edilmez
        });
        using var anon = host.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/api/readers/G1?code=AAA1&k=lane-g1-key-000001")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync($"/api/readers/G2?code=BBB2&k={EdgeConfig.DeviceKey}")).StatusCode);
        // JSON profili adreste anahtar kabul etmez.
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anon.PostAsJsonAsync("/api/lanes/G1/scan?k=lane-g1-key-000001", new ScanRequest("x", "AAA1"), Json.Options)).StatusCode);
    }

    [Fact]
    public async Task Runaway_device_is_rate_limited_per_lane_and_large_bodies_are_refused()
    {
        await using var host = await StartAsync(new() { ["Edge:Lanes:0:MaxRequestsPerSecond"] = "2" });
        using var http = host.Device();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
        {
            codes.Add((await Scan(http, "G1", "NOPE")).StatusCode);
        }

        Assert.Contains(HttpStatusCode.TooManyRequests, codes);
        Assert.True((await Health(host, "G1")).RateLimited >= 1);
        Assert.Equal(HttpStatusCode.OK, (await Scan(http, "G2", "NOPE")).StatusCode); // diğer hat etkilenmez

        var big = new string('x', ReaderEndpoints.MaxBodyBytes + 1024);
        var r = await http.PostAsync("/api/readers/G2", new StringContent(big, Encoding.UTF8, "text/plain"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, r.StatusCode);
    }

    [Fact]
    public async Task Client_timeout_shrinks_the_decision_budget()
    {
        await using var host = await StartAsync();
        var arrival = host.Time.GetTimestamp();
        host.Time.Advance(TimeSpan.FromMilliseconds(400));

        // Hat sınırı 1500 ms; cihaz 500 ms bekleyeceğini söyledi (pay 150 → bütçe 350 ms): izin üretilmez.
        var late = await host.Controller.ScanAsync("G1", new ScanRequest("b1", "AAA1"), arrival, default, deadlineMs: 350);
        Assert.Equal((false, Reason.DeadlineExceeded), (late.Open, late.Reason));
        var ok = await host.Controller.ScanAsync("G1", new ScanRequest("b2", "AAA1"), host.Time.GetTimestamp(), default, deadlineMs: 350);
        Assert.True(ok.Open); // ilk deneme geri alındı, bilet içeride sayılmadı

        var http = new DefaultHttpContextFactory();
        Assert.Equal(350, http.Budget("500", 150));
        Assert.Null(http.Budget("abc", 150));
        Assert.Null(http.Budget("-5", 150));
        Assert.Equal(1, http.Budget("100", 150));
    }

    [Fact]
    public async Task Gate_command_delivered_once_and_replays_do_not_resend()
    {
        await using var relay = await WebhookReceiver.StartAsync();
        await using var host = await StartAsync(Command(relay.Url));
        using var http = host.Device();

        var r = await ScanOk(http, "G1", "AAA1", "rid-1");
        Assert.True(r.Open);
        var sent = Assert.Single(relay.Requests);
        Assert.Contains("\"grantId\":\"" + r.GrantId + "\"", sent.Text, StringComparison.Ordinal);
        Assert.Equal("relay-secret", sent.Headers["X-Relay-Key"]);

        var replay = await ScanOk(http, "G1", "AAA1", "rid-1");
        Assert.True(replay.Replayed);
        Assert.Single(relay.Requests); // aynı izin için ikinci fiziksel komut yok

        var h = await Health(host, "G1");
        Assert.Equal((1L, 0L, 0L), (h.CommandsDelivered, h.CommandsNotApplied, h.CommandsUnknown));
        Assert.True(h.HasCommand);
        Assert.Contains(host.Services.GetRequiredService<EdgeStore>().ReadPendingOutbox(10_000), e => e.Type == EventTypes.GateCommand && e.Payload.Contains("\"Delivered\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rejected_gate_command_undoes_the_grant_so_the_visitor_can_retry()
    {
        await using var relay = await WebhookReceiver.StartAsync();
        relay.Respond = n => n == 1 ? 500 : 200;
        await using var host = await StartAsync(Command(relay.Url, "Block"), reentry: "Block");
        using var http = host.Device();

        var first = await ScanOk(http, "G1", "AAA1");
        Assert.Equal((false, Reason.GateCommandFailed), (first.Open, first.Reason));

        // Kapı açılmadığı kesin: bilet içeride sayılmaz, yeni okutma açar (tekrar giriş engeli olsa bile).
        var second = await ScanOk(http, "G1", "AAA1");
        Assert.True(second.Open, second.Reason.ToString());
        var s = await host.StatusAsync();
        Assert.Equal(1, s.Passages.EstimatedEntries);
        Assert.Contains(s.Decisions, d => d.Reason == nameof(Reason.GateCommandFailed) && d.Count == 1);
        Assert.Contains(host.Services.GetRequiredService<EdgeStore>().ReadPendingOutbox(10_000), e => e.Type == EventTypes.GrantCancelled && e.Payload.Contains("command_not_applied", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unreachable_controller_is_not_applied_after_bounded_connect_retries()
    {
        // Kapalı bir port: bağlantı reddedilir, istek hiç gitmez → yeniden denenir, sonra uygulanmadı.
        var port = FreePort();
        await using var host = await StartAsync(Command($"http://127.0.0.1:{port}/open"));
        using var http = host.Device();
        var r = await ScanOk(http, "G1", "AAA1");
        Assert.Equal((false, Reason.GateCommandFailed), (r.Open, r.Reason));
        var h = await Health(host, "G1");
        Assert.Equal(1, h.CommandsNotApplied);
        Assert.Contains("Bağlantı", h.LastCommandError, StringComparison.Ordinal);
        Assert.True((await ScanOk(http, "G1", "AAA1")).Open == false); // hâlâ ulaşılamıyor, yine açmaz
    }

    [Fact]
    public async Task Slow_controller_leaves_outcome_unknown_and_is_never_resent()
    {
        await using var relay = await WebhookReceiver.StartAsync();
        relay.DelayMs = _ => 1500;
        await using var host = await StartAsync(Command(relay.Url, timeoutMs: 300));
        using var http = host.Device();

        var r = await ScanOk(http, "G1", "AAA1", "slow-1");
        // Kapı açılmış olabilir: izin geri alınmaz, görevli uyarılır.
        Assert.True(r.Open);
        Assert.Contains("teyit edilemedi", r.Message, StringComparison.Ordinal);
        await Task.Delay(1600);
        Assert.Single(relay.Requests);
        Assert.Equal(1, (await Health(host, "G1")).CommandsUnknown);

        var replay = await ScanOk(http, "G1", "AAA1", "slow-1");
        Assert.Contains("teyit edilemedi", replay.Message, StringComparison.Ordinal);
        Assert.Single(relay.Requests);
    }

    private static Dictionary<string, string?> Command(string url, string? _ = null, int timeoutMs = 800) => new()
    {
        ["Edge:Lanes:0:Command:Url"] = url,
        ["Edge:Lanes:0:Command:TimeoutMs"] = timeoutMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Edge:Lanes:0:Command:Headers:X-Relay-Key"] = "relay-secret",
    };

    private static Task<EdgeHost> StartAsync(Dictionary<string, string?> extra, string reentry)
    {
        extra["Edge:StandalonePolicy:ReentryMode"] = reentry;
        return StartAsync(extra);
    }

    private static int FreePort()
    {
        using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private sealed class DefaultHttpContextFactory
    {
        public int? Budget(string header, int margin)
        {
            var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            ctx.Request.Headers[ReaderEndpoints.ClientTimeoutHeader] = header;
            return ReaderEndpoints.ClientBudget(ctx.Request, margin);
        }
    }
}
