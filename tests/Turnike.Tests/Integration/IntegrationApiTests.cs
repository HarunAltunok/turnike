using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Turnike.Cloud;
using Turnike.Cloud.Integration;
using Turnike.Core;
using Turnike.Core.Security;
using Turnike.Tests.Infrastructure;
using Xunit;

namespace Turnike.Tests.Integration;

/// <summary>
/// Kayıt firması sözleşmesi (Master 13.3): tekrar güvenli istek, revizyon kuralları, kaynak ve firma sınırı,
/// ertelenmiş yayın ve dağıtım durumu, geçişleri kaçırmadan çekme.
/// </summary>
public sealed class IntegrationApiTests : IAsyncLifetime
{
    private PostgresDatabase? _db;
    private CloudHost? _cloud;
    private string _key = "";

    private CloudHost Cloud => _cloud ?? throw new SkipException("PostgreSQL yok (TURNIKE_TEST_PG).");

    public async Task InitializeAsync()
    {
        _db = await PostgresDatabase.TryCreateAsync();
        if (_db is null)
        {
            return;
        }

        _cloud = new CloudHost(_db, new() { ["Cloud:Integration:PublishDelayMs"] = "600000" });
        await Cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
        await Cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-2");
        await Cloud.SetupExhibitionAsync(CloudHost.TenantB, "expo-b");
        _key = await CreateClientAsync("reg-a", CloudHost.TenantA);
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

    private async Task<string> CreateClientAsync(string clientId, string tenant, string[]? exhibitions = null)
    {
        using var admin = Cloud.Admin();
        var resp = await admin.PostAsJsonAsync("/api/integrations", new { clientId, name = clientId, exhibitions, tenantId = tenant });
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("key").GetString()!;
    }

    private HttpClient Api(string? key = null)
    {
        var c = Cloud.CreateClient();
        c.DefaultRequestHeaders.Add("X-Integration-Key", key ?? _key);
        return c;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Raw)> Send(HttpClient c, HttpMethod method, string path,
        object body, string? idempotencyKey)
    {
        using var req = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, Json.Options), Encoding.UTF8, "application/json"),
        };
        if (idempotencyKey is not null)
        {
            req.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        var resp = await c.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        return (resp.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone(), resp);
    }

    private static Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Raw)> Upsert(HttpClient c, string key, string externalRef,
        string code, long revision, string exhibition = "expo-1", string[]? days = null) =>
        Send(c, HttpMethod.Put, $"/api/integration/v1/exhibitions/{exhibition}/tickets",
            new { externalRef, code, revision, validDays = days ?? ["2026-12-15"], gateGroups = new[] { "main" } }, key);

    private static string Outcome(JsonElement body) => body.GetProperty("ticket").GetProperty("outcome").GetString()!;

    private Task<int> PublishAsync() => Cloud.Services.GetRequiredService<ListPublisher>().PublishDueAsync(force: true, CancellationToken.None);

    [SkippableFact]
    public async Task Same_idempotency_key_replays_the_first_answer_and_different_content_under_it_is_refused()
    {
        using var api = Api();
        var first = await Upsert(api, "k-1", "REG-1", "QR-0001", 1);
        Assert.Equal(HttpStatusCode.Created, first.Status);
        Assert.Equal("created", Outcome(first.Body));
        Assert.Equal("false", first.Raw.Headers.GetValues("Idempotent-Replayed").Single());

        // Yanıt kayboldu, istemci aynı anahtarla tekrar denedi: aynı cevap, ikinci bilet yok.
        var replay = await Upsert(api, "k-1", "REG-1", "QR-0001", 1);
        Assert.Equal(HttpStatusCode.Created, replay.Status);
        Assert.Equal("true", replay.Raw.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(first.Body.GetProperty("ticket").GetProperty("ticketId").GetString(), replay.Body.GetProperty("ticket").GetProperty("ticketId").GetString());

        var misuse = await Upsert(api, "k-1", "REG-1", "QR-9999", 2);
        Assert.Equal(HttpStatusCode.Conflict, misuse.Status);

        var noKey = await Upsert(api, null!, "REG-1", "QR-0001", 1);
        Assert.Equal(HttpStatusCode.BadRequest, noKey.Status);

        Assert.Single(await Cloud.TicketsAsync("expo-1"));
    }

    [SkippableFact]
    public async Task Revisions_decide_order_stale_is_ignored_and_reused_revision_with_new_content_conflicts()
    {
        using var api = Api();
        Assert.Equal("created", Outcome((await Upsert(api, "a", "REG-1", "QR-1", 5)).Body));
        Assert.Equal("unchanged", Outcome((await Upsert(api, "b", "REG-1", "QR-1", 5)).Body));

        var reused = await Upsert(api, "c", "REG-1", "QR-1-DIFFERENT", 5);
        Assert.Equal(HttpStatusCode.Conflict, reused.Status);
        Assert.Equal("conflict", Outcome(reused.Body));

        var stale = await Upsert(api, "d", "REG-1", "QR-OLD", 4);
        Assert.Equal(HttpStatusCode.OK, stale.Status);
        Assert.Equal("stale", Outcome(stale.Body));
        Assert.Equal(5, stale.Body.GetProperty("ticket").GetProperty("revision").GetInt64());

        var updated = await Upsert(api, "e", "REG-1", "QR-2", 6);
        Assert.Equal("updated", Outcome(updated.Body));
        Assert.Equal("QR-2", (await Cloud.TicketsAsync("expo-1")).Single().Code);
    }

    [SkippableFact]
    public async Task Revoked_ticket_stays_revoked_on_update_until_explicitly_reinstated()
    {
        using var api = Api();
        await Upsert(api, "a", "REG-1", "QR-1", 1);
        var noReason = await Send(api, HttpMethod.Post, "/api/integration/v1/exhibitions/expo-1/tickets/revoke",
            new { externalRef = "REG-1", revision = 2 }, "r0");
        Assert.Equal(HttpStatusCode.BadRequest, noReason.Status);

        var revoked = await Send(api, HttpMethod.Post, "/api/integration/v1/exhibitions/expo-1/tickets/revoke",
            new { externalRef = "REG-1", revision = 2, reason = "Kayıt iptal edildi" }, "r1");
        Assert.Equal("revoked", Outcome(revoked.Body));

        Assert.Equal("updated", Outcome((await Upsert(api, "u3", "REG-1", "QR-1B", 3)).Body));
        Assert.Equal(nameof(TicketStatus.Revoked), (await Cloud.TicketsAsync("expo-1")).Single().Status);

        var back = await Send(api, HttpMethod.Post, "/api/integration/v1/exhibitions/expo-1/tickets/reinstate",
            new { externalRef = "REG-1", revision = 4, reason = "Ödeme geldi" }, "r2");
        Assert.Equal("reinstated", Outcome(back.Body));
        Assert.Equal(nameof(TicketStatus.Active), (await Cloud.TicketsAsync("expo-1")).Single().Status);

        var unknown = await Send(api, HttpMethod.Post, "/api/integration/v1/exhibitions/expo-1/tickets/revoke",
            new { externalRef = "NOPE", revision = 1, reason = "x" }, "r3");
        Assert.Equal(HttpStatusCode.NotFound, unknown.Status);

        var future = await Send(api, HttpMethod.Post, "/api/integration/v1/exhibitions/expo-1/tickets/revoke",
            new { externalRef = "REG-1", revision = 9, reason = "x", effectiveAt = DateTimeOffset.UtcNow.AddDays(1) }, "r4");
        Assert.Equal(HttpStatusCode.BadRequest, future.Status);
    }

    [SkippableFact]
    public async Task Api_tickets_live_beside_file_tickets_without_touching_them_and_codes_stay_unique()
    {
        await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;CODE-1\n");
        using var api = Api();

        // Aynı dış referans, farklı kaynak: dosya biletine dokunulmaz. Aynı kod ise reddedilir.
        var clash = await Upsert(api, "a", "R1", "CODE-1", 1);
        Assert.Equal(HttpStatusCode.Conflict, clash.Status);
        Assert.Equal(HttpStatusCode.Created, (await Upsert(api, "b", "R1", "CODE-API-1", 1)).Status);

        // Tam liste yenileme (eksikleri iptal et) yalnız dosya kaynağını kapsar.
        var import = await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR2;CODE-2\n", revokeMissing: true);
        Assert.True(import.Applied);
        var tickets = await Cloud.TicketsAsync("expo-1");
        Assert.Equal(nameof(TicketStatus.Active), tickets.Single(t => t.Source == nameof(TicketSource.Api)).Status);
        Assert.Equal(nameof(TicketStatus.Revoked), tickets.Single(t => t.Code == "CODE-1").Status);

        // Dosya, API biletinin kodunu kullanamaz.
        var bad = await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR3;CODE-API-1\n");
        Assert.False(bad.Applied);
        Assert.Contains(bad.Issues, i => i.Code == "CODE_CONFLICT_EXISTING");
    }

    [SkippableFact]
    public async Task Integration_keys_are_scoped_to_their_tenant_exhibitions_and_api_only()
    {
        using var api = Api();
        Assert.Equal(HttpStatusCode.NotFound, (await Upsert(api, "x1", "REG-1", "QR-1", 1, exhibition: "expo-b")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync("/api/integration/v1/exhibitions/expo-b/distribution")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync("/api/integration/v1/exhibitions/nonexistent/distribution")).StatusCode);

        // Panel ve Edge uçları kapalı.
        Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync("/api/exhibitions")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync("/api/exhibitions/expo-1/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync("/api/edge/exhibitions/expo-1/list")).StatusCode);

        var scopedKey = await CreateClientAsync("reg-scoped", CloudHost.TenantA, ["expo-2"]);
        using var scoped = Api(scopedKey);
        Assert.Equal(HttpStatusCode.NotFound, (await Upsert(scoped, "s1", "REG-1", "QR-1", 1, exhibition: "expo-1")).Status);
        Assert.Equal(HttpStatusCode.Created, (await Upsert(scoped, "s2", "REG-1", "QR-1", 1, exhibition: "expo-2")).Status);
        var list = await scoped.GetFromJsonAsync<List<ExhibitionDto>>("/api/integration/v1/exhibitions", Json.Options);
        Assert.Equal(["expo-2"], list!.Select(e => e.ExhibitionId));

        // Başka istemcinin bileti görünmez (kaynak sınırı).
        Assert.Equal(HttpStatusCode.NotFound, (await scoped.GetAsync("/api/integration/v1/exhibitions/expo-1/tickets?externalRef=REG-1")).StatusCode);

        using var wrong = Api("tki_000000000000_bogus");
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.GetAsync("/api/integration/v1/exhibitions")).StatusCode);
    }

    [SkippableFact]
    public async Task Revoked_keys_and_disabled_clients_are_refused_and_a_second_key_allows_rotation()
    {
        using var admin = Cloud.Admin();
        var second = JsonDocument.Parse(await (await admin.PostAsync($"/api/integrations/reg-a/keys?tenantId={CloudHost.TenantA}", null))
            .Content.ReadAsStringAsync()).RootElement;
        var secondKey = second.GetProperty("key").GetString()!;
        var firstKeyId = _key[4..16];

        (await admin.PostAsync($"/api/integrations/reg-a/keys/{firstKeyId}/revoke?tenantId={CloudHost.TenantA}", null)).EnsureSuccessStatusCode();
        using (var old = Api())
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await old.GetAsync("/api/integration/v1/exhibitions")).StatusCode);
        }

        using (var fresh = Api(secondKey))
        {
            Assert.Equal(HttpStatusCode.OK, (await fresh.GetAsync("/api/integration/v1/exhibitions")).StatusCode);
        }

        (await admin.PostAsync($"/api/integrations/reg-a/disable?tenantId={CloudHost.TenantA}", null)).EnsureSuccessStatusCode();
        using (var disabled = Api(secondKey))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await disabled.GetAsync("/api/integration/v1/exhibitions")).StatusCode);
        }

        // Firma B yöneticisi A'nın entegrasyonunu göremez.
        using var tenantB = await Cloud.AsUserAsync("admin-b", "tenant_admin", CloudHost.TenantB);
        Assert.Equal(HttpStatusCode.NotFound, (await tenantB.PostAsync("/api/integrations/reg-a/keys", null)).StatusCode);
        var listB = await tenantB.GetFromJsonAsync<List<IntegrationClientDto>>("/api/integrations", Json.Options);
        Assert.Empty(listB!);
    }

    [SkippableFact]
    public async Task Batch_returns_a_result_per_item_and_changes_publish_once_after_the_delay()
    {
        using var api = Api();
        var batch = await Send(api, HttpMethod.Post, "/api/integration/v1/exhibitions/expo-1/tickets/batch", new
        {
            items = new object[]
            {
                new { op = "upsert", externalRef = "B1", revision = 1, code = "QB-1", validDays = new[] { "2026-12-15" } },
                new { op = "upsert", externalRef = "B2", revision = 1, code = "QB-2" },
                new { op = "upsert", externalRef = "B3", revision = 1, code = "QB-1" },
                new { op = "upsert", externalRef = "B4", revision = 1, code = "QB-4", validDays = new[] { "2030-01-01" } },
                new { op = "revoke", externalRef = "B2", revision = 2, reason = "iptal" },
                new { op = "fly", externalRef = "B5", revision = 1 },
            },
        }, "batch-1");
        Assert.Equal(HttpStatusCode.OK, batch.Status);
        var outcomes = batch.Body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("outcome").GetString()).ToList();
        Assert.Equal(["created", "created", "conflict", "invalid", "revoked", "invalid"], outcomes);
        var pending = batch.Body.GetProperty("pendingListVersion").GetInt64();

        // Yayın bekliyor: sürüm henüz yok, dağıtım "bekleyen" gösterir.
        var before = await api.GetFromJsonAsync<DistributionDto>("/api/integration/v1/exhibitions/expo-1/distribution", Json.Options);
        Assert.Equal(0, before!.PublishedVersion);
        Assert.NotNull(before.PublishPendingSince);

        Assert.Equal(1, await PublishAsync());
        Assert.Equal(0, await PublishAsync());
        var after = await api.GetFromJsonAsync<DistributionDto>("/api/integration/v1/exhibitions/expo-1/distribution", Json.Options);
        Assert.Equal(pending, after!.PublishedVersion);
        Assert.Null(after.PublishPendingSince);
        Assert.Equal(2, after.TicketCount);
    }

    [SkippableFact]
    public async Task Ticket_status_shows_publication_site_application_presence_and_data_age()
    {
        using var api = Api();
        await Upsert(api, "a", "REG-1", "QR-1", 1);
        var t0 = await api.GetFromJsonAsync<TicketStatusDto>("/api/integration/v1/exhibitions/expo-1/tickets?externalRef=REG-1", Json.Options);
        Assert.False(t0!.Published);
        Assert.Null(t0.ReachedAllEdges);
        Assert.Null(t0.DataAgeSeconds);

        await PublishAsync();
        using var edge = Cloud.AsEdge("edge-1");
        var listResp = await edge.GetAsync("/api/edge/exhibitions/expo-1/list?known=0");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        var t1 = await api.GetFromJsonAsync<TicketStatusDto>("/api/integration/v1/exhibitions/expo-1/tickets?externalRef=REG-1", Json.Options);
        Assert.True(t1!.Published);
        Assert.False(t1.ReachedAllEdges); // indirdi ama henüz uygulamadı
        Assert.NotNull(t1.DataAgeSeconds);

        var version = t1.ListVersion;
        Assert.Equal(HttpStatusCode.NotModified, (await edge.GetAsync($"/api/edge/exhibitions/expo-1/list?known={version}")).StatusCode);
        var t2 = await api.GetFromJsonAsync<TicketStatusDto>("/api/integration/v1/exhibitions/expo-1/tickets?externalRef=REG-1", Json.Options);
        Assert.True(t2!.ReachedAllEdges);
        Assert.Equal(nameof(Presence.Outside), t2.Presence);

        var dist = await api.GetFromJsonAsync<DistributionDto>("/api/integration/v1/exhibitions/expo-1/distribution", Json.Options);
        var e = Assert.Single(dist!.Edges);
        Assert.Equal(("edge-1", version, version, true), (e.EdgeId, e.AppliedVersion, e.DownloadedVersion, e.UpToDate));
    }

    [SkippableFact]
    public async Task Passes_are_pulled_in_acceptance_order_without_gaps_and_incomplete_streams_are_reported()
    {
        using var api = Api();
        await Upsert(api, "a", "REG-1", "QR-1", 1);
        await PublishAsync();
        var ticketId = (await Cloud.TicketsAsync("expo-1")).Single().TicketId;

        static EdgeEventDto Ev(string edge, long seq, string? ticket) => new($"{edge}-ev-{seq}", edge, 1, seq, EventTypes.Decision, "expo-1",
            new DateTimeOffset(2026, 12, 15, 7, 0, (int)seq, TimeSpan.Zero),
            JsonSerializer.Serialize(new { attemptId = $"{edge}-A{seq}", laneId = "G1", direction = "Entry", ticketId = ticket, outcome = "Open", reason = "Ok" }));

        async Task Ingest(string edge, params EdgeEventDto[] events)
        {
            using var http = Cloud.AsEdge(edge);
            (await http.PostAsJsonAsync("/api/edge/ingest", new IngestRequest(Schema.Version, edge, events), Json.Options)).EnsureSuccessStatusCode();
        }

        await Ingest("edge-1", Ev("edge-1", 1, ticketId), Ev("edge-1", 2, null));
        await Ingest("edge-2", Ev("edge-2", 1, null));
        await Ingest("edge-1", Ev("edge-1", 4, null)); // 3 henüz gelmedi: akış eksik

        var page1 = await api.GetFromJsonAsync<PassPage>("/api/integration/v1/exhibitions/expo-1/passes?limit=2", Json.Options);
        Assert.Equal(2, page1!.Items.Count);
        Assert.True(page1.HasMore);
        Assert.Equal("REG-1", page1.Items[0].ExternalRef);
        Assert.Equal("Open", page1.Items[0].Outcome);
        var page2 = await api.GetFromJsonAsync<PassPage>($"/api/integration/v1/exhibitions/expo-1/passes?after={page1.Next}&limit=10", Json.Options);
        Assert.Equal(2, page2!.Items.Count);
        Assert.False(page2.HasMore);
        Assert.Equal(["edge-1-ev-1", "edge-1-ev-2", "edge-2-ev-1", "edge-1-ev-4"], page1.Items.Concat(page2.Items).Select(p => p.EventId));
        Assert.True(page1.Items.Concat(page2.Items).Select(p => p.Seq).SequenceEqual(Enumerable.Range(1, 4).Select(i => (long)i)));

        var gap = Assert.Single(page2.IncompleteStreams);
        Assert.Equal(("edge-1", 2L, 4L), (gap.EdgeId, gap.ContiguousSeq, gap.MaxSeq));

        // Eksik olay gelince akış tamamlanır ve devam konumundan sonra görünür (geç gelen kaçmaz).
        await Ingest("edge-1", Ev("edge-1", 3, null));
        var page3 = await api.GetFromJsonAsync<PassPage>($"/api/integration/v1/exhibitions/expo-1/passes?after={page2.Next}", Json.Options);
        Assert.Equal(["edge-1-ev-3"], page3!.Items.Select(p => p.EventId));
        Assert.Empty(page3.IncompleteStreams);
    }

    [SkippableFact]
    public async Task Concurrent_ingests_never_let_the_pass_cursor_skip_an_event()
    {
        using var api = Api();
        const int Writers = 6;
        const int PerWriter = 15;
        var edges = new[] { "edge-1", "edge-2" };
        var seen = new List<string>();
        long after = 0;
        using var stop = new CancellationTokenSource();

        var reader = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var page = await api.GetFromJsonAsync<PassPage>($"/api/integration/v1/exhibitions/expo-1/passes?after={after}&limit=1000", Json.Options);
                seen.AddRange(page!.Items.Select(p => p.EventId));
                after = page.Next;
                await Task.Delay(5);
            }
        });

        var writers = Enumerable.Range(0, Writers).Select(w => Task.Run(async () =>
        {
            var edge = edges[w % 2];
            using var http = Cloud.AsEdge(edge);
            for (var i = 0; i < PerWriter; i++)
            {
                var seq = (w / 2 * PerWriter) + i + 1;
                var ev = new EdgeEventDto($"{edge}-c-{seq}", edge, 1, seq, EventTypes.Decision, "expo-1", DateTimeOffset.UtcNow,
                    JsonSerializer.Serialize(new { attemptId = $"{edge}-c{seq}", laneId = "G1", direction = "Entry", ticketId = (string?)null, outcome = "Deny", reason = "UnknownCredential" }));
                (await http.PostAsJsonAsync("/api/edge/ingest", new IngestRequest(Schema.Version, edge, [ev]), Json.Options)).EnsureSuccessStatusCode();
            }
        })).ToArray();
        await Task.WhenAll(writers);
        await Task.Delay(100);
        stop.Cancel();
        await reader;

        var final = await api.GetFromJsonAsync<PassPage>($"/api/integration/v1/exhibitions/expo-1/passes?after={after}&limit=1000", Json.Options);
        seen.AddRange(final!.Items.Select(p => p.EventId));
        Assert.Equal(Writers * PerWriter, seen.Count);
        Assert.Equal(Writers * PerWriter, seen.Distinct().Count());
    }

    [SkippableFact]
    public async Task Xlsx_file_is_accepted_by_the_import_endpoint_and_keeps_leading_zeros()
    {
        var xlsx = new Turnike.Tests.Core.XlsxFixture().Build(
            [new Turnike.Tests.Core.XlsxFixture.S("ticket_ref"), new Turnike.Tests.Core.XlsxFixture.S("code")],
            [new Turnike.Tests.Core.XlsxFixture.S("X1"), new Turnike.Tests.Core.XlsxFixture.S("000123")]);
        using var admin = Cloud.Admin();
        var resp = await admin.PostAsync("/api/exhibitions/expo-1/imports", new ByteArrayContent(xlsx));
        var result = (await resp.Content.ReadFromJsonAsync<ImportResult>(Json.Options))!;
        Assert.True(result.Applied, string.Join("; ", result.Issues.Select(i => i.Message)));
        Assert.Equal("000123", (await Cloud.TicketsAsync("expo-1")).Single().Code);
    }
}
