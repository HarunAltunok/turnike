using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Turnike.Cloud;
using Turnike.Cloud.Integration;
using Turnike.Core;
using Turnike.Core.Security;
using Turnike.Tests.Infrastructure;
using Xunit;

namespace Turnike.Tests.Integration;

/// <summary>
/// İmzalı dış bildirimler (Master 13.3 "Webhook"): değişiklikle aynı işlemde kuyruğa girer, imza gövdeye ve zamana
/// bağlıdır, geçici hata artan aralıkla tekrar denenir, kalıcı hata görünür olur ve yeniden teslim edilebilir.
/// </summary>
public sealed class WebhookTests : IAsyncLifetime
{
    private PostgresDatabase? _db;
    private CloudHost? _cloud;
    private WebhookReceiver? _receiver;

    private CloudHost Cloud => _cloud ?? throw new SkipException("PostgreSQL yok (TURNIKE_TEST_PG).");

    private WebhookReceiver Receiver => _receiver!;

    public async Task InitializeAsync()
    {
        _db = await PostgresDatabase.TryCreateAsync();
        if (_db is null)
        {
            return;
        }

        _cloud = new CloudHost(_db, new()
        {
            ["Cloud:Webhooks:BackoffSeconds:0"] = "1",
            ["Cloud:Webhooks:MaxAttempts"] = "3",
        });
        await Cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        await Cloud.SetupExhibitionAsync(CloudHost.TenantB, "expo-b");
        _receiver = await WebhookReceiver.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_receiver is not null)
        {
            await _receiver.DisposeAsync();
        }

        if (_cloud is not null)
        {
            await _cloud.DisposeAsync();
        }

        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    private async Task<(Guid Id, string Secret)> SubscribeAsync(string tenant, string[] categories, string? url = null)
    {
        using var admin = Cloud.Admin();
        var resp = await admin.PostAsJsonAsync("/api/webhooks", new { url = url ?? Receiver.Url, categories, tenantId = tenant });
        var text = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, text);
        var created = JsonSerializer.Deserialize<CreatedWebhook>(text, Json.Options)!;
        return (created.Endpoint.EndpointId, created.Secret);
    }

    private static EdgeEventDto Decision(long seq, string edge = "edge-1", string exhibition = "expo-1") => new($"{edge}-w-{seq}", edge, 1, seq,
        EventTypes.Decision, exhibition, DateTimeOffset.UtcNow,
        JsonSerializer.Serialize(new { attemptId = $"A{seq}", laneId = "G1", direction = "Entry", ticketId = (string?)null, outcome = "Deny", reason = "UnknownCredential" }));

    private async Task IngestAsync(string edge, params EdgeEventDto[] events)
    {
        using var http = Cloud.AsEdge(edge);
        (await http.PostAsJsonAsync("/api/edge/ingest", new IngestRequest(Schema.Version, edge, events), Json.Options)).EnsureSuccessStatusCode();
    }

    private async Task<List<WebhookDeliveryDto>> DeliveriesAsync(string tenant)
    {
        using var admin = Cloud.Admin();
        return (await admin.GetFromJsonAsync<List<WebhookDeliveryDto>>($"/api/webhooks/deliveries?tenantId={tenant}", Json.Options))!;
    }

    [SkippableFact]
    public async Task Pass_and_list_events_are_delivered_signed_and_the_signature_binds_body_and_time()
    {
        var (_, secret) = await SubscribeAsync(CloudHost.TenantA, [WebhookCategories.Pass, WebhookCategories.List]);
        await IngestAsync("edge-1", Decision(1));
        await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;CODE-1\n");

        var got = await Receiver.WaitForAsync(_ => true, count: 2);
        var pass = got.Single(r => r.Headers[WebhookSignature.CategoryHeader] == "pass.decision");
        var list = got.Single(r => r.Headers[WebhookSignature.CategoryHeader] == "list.published");

        Assert.True(WebhookSignature.Verify(pass.Headers[WebhookSignature.Header], pass.Body, [secret], DateTimeOffset.UtcNow));
        Assert.False(WebhookSignature.Verify(pass.Headers[WebhookSignature.Header], [.. pass.Body, (byte)' '], [secret], DateTimeOffset.UtcNow));
        Assert.False(WebhookSignature.Verify(pass.Headers[WebhookSignature.Header], pass.Body, ["whsec_wrong"], DateTimeOffset.UtcNow));
        Assert.False(WebhookSignature.Verify(pass.Headers[WebhookSignature.Header], pass.Body, [secret], DateTimeOffset.UtcNow.AddMinutes(10)));

        var body = JsonDocument.Parse(pass.Body).RootElement;
        Assert.Equal("pass.decision", body.GetProperty("type").GetString());
        Assert.Equal("expo-1", body.GetProperty("exhibitionId").GetString());
        Assert.Equal("Deny", body.GetProperty("data").GetProperty("outcome").GetString());
        Assert.Equal(pass.Headers[WebhookSignature.EventHeader], body.GetProperty("id").GetString());
        Assert.Equal("1", pass.Headers[WebhookSignature.KeyVersionHeader]);
        Assert.Equal(1, JsonDocument.Parse(list.Body).RootElement.GetProperty("data").GetProperty("version").GetInt64());

        // Tekrar gönderilen olay (aynı edge, aynı sıra) yeni bildirim üretmez.
        await IngestAsync("edge-1", Decision(1));
        await Task.Delay(500);
        Assert.Equal(2, Receiver.Requests.Count);
    }

    [SkippableFact]
    public async Task Transient_failures_are_retried_with_the_same_ids_and_permanent_failures_wait_for_redelivery()
    {
        await SubscribeAsync(CloudHost.TenantA, [WebhookCategories.Pass]);
        Receiver.Respond = n => n switch { 1 => 503, 2 => 429, _ => 200 };
        await IngestAsync("edge-1", Decision(1));

        var three = await Receiver.WaitForAsync(_ => true, count: 3);
        Assert.Single(three.Select(r => r.Headers[WebhookSignature.DeliveryHeader]).Distinct());
        Assert.Single(three.Select(r => r.Headers[WebhookSignature.EventHeader]).Distinct());
        Assert.True(three[1].At - three[0].At >= TimeSpan.FromMilliseconds(800), "tekrar bekleme süresine uymalı");
        await WaitUntilAsync(async () => (await DeliveriesAsync(CloudHost.TenantA)).Single().Status == DeliveryStatus.Delivered);
        Assert.Equal(3, (await DeliveriesAsync(CloudHost.TenantA)).Single().Attempts);

        // 400: kalıcı hata, tekrar denenmez, görünür olur.
        Receiver.Respond = _ => 400;
        await IngestAsync("edge-1", Decision(2));
        await WaitUntilAsync(async () => (await DeliveriesAsync(CloudHost.TenantA)).Any(d => d.Status == DeliveryStatus.Failed));
        var failed = (await DeliveriesAsync(CloudHost.TenantA)).Single(d => d.Status == DeliveryStatus.Failed);
        Assert.Equal((400, 1), (failed.LastStatusCode!.Value, failed.Attempts));

        // Yetkili yeniden teslim eder; aynı olay kimliği.
        Receiver.Respond = _ => 200;
        using var admin = Cloud.Admin();
        (await admin.PostAsync($"/api/webhooks/deliveries/{failed.DeliveryId}/redeliver?tenantId={CloudHost.TenantA}", null)).EnsureSuccessStatusCode();
        await WaitUntilAsync(async () => (await DeliveriesAsync(CloudHost.TenantA)).All(d => d.Status == DeliveryStatus.Delivered));
        Assert.Equal(2, Receiver.Requests.Count(r => r.Headers[WebhookSignature.EventHeader] == failed.EventId.ToString()));
    }

    [SkippableFact]
    public async Task Unreachable_receiver_ends_dead_after_the_attempt_limit_and_never_blocks_ingest()
    {
        await SubscribeAsync(CloudHost.TenantA, [WebhookCategories.Pass], url: "http://127.0.0.1:9/hook");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await IngestAsync("edge-1", Decision(1), Decision(2));
        Assert.True(sw.ElapsedMilliseconds < 2000, "veri kabulü webhook'u beklememeli");
        Assert.Equal(2, (await Cloud.SummaryAsync("expo-1")).Decisions.Sum(d => d.Count));

        await WaitUntilAsync(async () => (await DeliveriesAsync(CloudHost.TenantA)).All(d => d.Status == DeliveryStatus.Dead), timeoutMs: 20000);
        Assert.All(await DeliveriesAsync(CloudHost.TenantA), d => Assert.Equal(3, d.Attempts));
    }

    [SkippableFact]
    public async Task Rotated_secret_is_used_and_the_previous_one_still_verifies_during_the_grace_period()
    {
        var (id, oldSecret) = await SubscribeAsync(CloudHost.TenantA, [WebhookCategories.Pass]);
        using var admin = Cloud.Admin();
        var rotated = JsonDocument.Parse(await (await admin.PostAsync($"/api/webhooks/{id}/rotate-secret?tenantId={CloudHost.TenantA}", null))
            .Content.ReadAsStringAsync()).RootElement;
        var newSecret = rotated.GetProperty("secret").GetString()!;

        await IngestAsync("edge-1", Decision(1));
        var r = (await Receiver.WaitForAsync(_ => true)).Single();
        Assert.Equal("2", r.Headers[WebhookSignature.KeyVersionHeader]);
        Assert.True(WebhookSignature.Verify(r.Headers[WebhookSignature.Header], r.Body, [newSecret], DateTimeOffset.UtcNow));
        Assert.True(WebhookSignature.Verify(r.Headers[WebhookSignature.Header], r.Body, [oldSecret], DateTimeOffset.UtcNow));
    }

    [SkippableFact]
    public async Task Tenants_only_receive_their_own_events_and_disabled_endpoints_skip()
    {
        await using var other = await WebhookReceiver.StartAsync();
        await SubscribeAsync(CloudHost.TenantA, [WebhookCategories.Pass]);
        var (idB, _) = await SubscribeAsync(CloudHost.TenantB, [WebhookCategories.Pass], url: other.Url);

        await IngestAsync("edge-b", Decision(1, edge: "edge-b", exhibition: "expo-b"));
        await other.WaitForAsync(_ => true);
        await Task.Delay(400);
        Assert.Empty(Receiver.Requests);

        using var admin = Cloud.Admin();
        (await admin.PostAsync($"/api/webhooks/{idB}/enabled?enabled=false&tenantId={CloudHost.TenantB}", null)).EnsureSuccessStatusCode();
        await IngestAsync("edge-b", Decision(2, edge: "edge-b", exhibition: "expo-b"));
        await WaitUntilAsync(async () => (await DeliveriesAsync(CloudHost.TenantB)).Any(d => d.Status == DeliveryStatus.Skipped));
        Assert.Single(other.Requests);

        // Firma A yöneticisi B'nin teslimatlarını görmez, yeniden teslim edemez.
        using var tenantA = await Cloud.AsUserAsync("admin-a", "tenant_admin", CloudHost.TenantA);
        var bDelivery = (await DeliveriesAsync(CloudHost.TenantB)).First();
        Assert.Equal(HttpStatusCode.NotFound, (await tenantA.PostAsync($"/api/webhooks/deliveries/{bDelivery.DeliveryId}/redeliver", null)).StatusCode);
        var visible = (await tenantA.GetFromJsonAsync<List<WebhookEndpointDto>>("/api/webhooks", Json.Options))!;
        Assert.Equal([Receiver.Url], visible.Select(v => v.Url));
    }

    [SkippableFact]
    public async Task Secrets_are_encrypted_at_rest_and_urls_are_validated()
    {
        var (_, secret) = await SubscribeAsync(CloudHost.TenantA, [WebhookCategories.List]);
        await using (var conn = new NpgsqlConnection(_db!.OwnerConnectionString))
        {
            await conn.OpenAsync();
            // Tablo sahibi de RLS'ye tabi: firma bağlamı açıkça verilir.
            await using (var ctx = new NpgsqlCommand($"SELECT set_config('turnike.tenant_id', '{CloudHost.TenantA}', false)", conn))
            {
                await ctx.ExecuteNonQueryAsync();
            }

            await using var cmd = new NpgsqlCommand("SELECT secret FROM webhook_endpoints", conn);
            var stored = (string)(await cmd.ExecuteScalarAsync())!;
            Assert.StartsWith("v1:", stored, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, stored, StringComparison.Ordinal);
        }

        using var admin = Cloud.Admin();
        foreach (var bad in new[] { "ftp://x.example/hook", "https://user:pw@x.example/hook", "not a url" })
        {
            var resp = await admin.PostAsJsonAsync("/api/webhooks", new { url = bad, categories = new[] { "pass" }, tenantId = CloudHost.TenantA });
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        var unknownCategory = await admin.PostAsJsonAsync("/api/webhooks", new { url = Receiver.Url, categories = new[] { "everything" }, tenantId = CloudHost.TenantA });
        Assert.Equal(HttpStatusCode.BadRequest, unknownCategory.StatusCode);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.20.0.1", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("::ffff:10.0.0.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("2001:4860:4860::8888", false)]
    public void Private_and_metadata_addresses_are_blocked_for_delivery(string ip, bool blocked) =>
        Assert.Equal(blocked, WebhookNetwork.IsPrivate(IPAddress.Parse(ip)));

    [Fact]
    public void Signature_header_rejects_malformed_values()
    {
        var body = "{}"u8.ToArray();
        var now = DateTimeOffset.UtcNow;
        var good = WebhookSignature.HeaderValue(now.ToUnixTimeSeconds(), body, "s1");
        Assert.True(WebhookSignature.Verify(good, body, ["s1"], now));
        Assert.False(WebhookSignature.Verify(null, body, ["s1"], now));
        Assert.False(WebhookSignature.Verify("t=abc,v1=00", body, ["s1"], now));
        Assert.False(WebhookSignature.Verify($"t={now.ToUnixTimeSeconds()}", body, ["s1"], now));
        Assert.False(WebhookSignature.Verify(good.Replace("v1=", "v1=zz", StringComparison.Ordinal), body, ["s1"], now));
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, int timeoutMs = 15000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("Koşul zamanında sağlanmadı.");
    }
}
