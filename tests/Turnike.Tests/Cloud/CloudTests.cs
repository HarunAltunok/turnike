using System.Net;
using System.Net.Http.Json;
using Turnike.Cloud;
using Turnike.Core;
using Turnike.Tests.Infrastructure;

namespace Turnike.Tests.Cloud;

/// <summary>Bulut: içe aktarma, sürüm, izolasyon ve idempotent olay kabulü. Gerçek PostgreSQL gerekir.</summary>
public sealed class CloudTests : IAsyncLifetime
{
    private PostgresDatabase? _db;
    private CloudHost? _cloud;

    private CloudHost Cloud => _cloud ?? throw new SkipException("PostgreSQL yok (TURNIKE_TEST_PG).");

    public async Task InitializeAsync()
    {
        _db = await PostgresDatabase.TryCreateAsync();
        if (_db is not null)
        {
            _cloud = new CloudHost(_db);
            await Cloud.SetupExhibitionAsync(CloudHost.TenantA, "expo-1");
            await Cloud.SetupExhibitionAsync(CloudHost.TenantB, "expo-b");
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

    private static EdgeEventDto Ev(long seq, string type = EventTypes.Decision, string? id = null, string payload = "{\"attemptId\":\"A\",\"laneId\":\"G1\",\"direction\":\"Entry\",\"ticketId\":null,\"outcome\":\"Deny\",\"reason\":\"UnknownCredential\"}", string exhibition = "expo-1", string edge = "edge-1") =>
        new(id ?? $"ev-{seq}", edge, 1, seq, type, exhibition, new DateTimeOffset(2026, 12, 15, 7, 0, 0, TimeSpan.Zero), payload.Replace("\"A\"", $"\"A{seq}\""));

    private async Task<IngestResponse> IngestAsync(string edge, params EdgeEventDto[] events)
    {
        using var http = Cloud.AsEdge(edge);
        return await http.PostAsJsonAsync("/api/edge/ingest", new IngestRequest(Schema.Version, edge, events), Json.Options).OkAsync<IngestResponse>();
    }

    [SkippableFact]
    public async Task Import_assigns_stable_ids_and_same_file_is_a_noop()
    {
        var csv = "ticket_ref;code\nR1;00042\nR2;42\n";
        var first = await Cloud.ImportAsync("expo-1", csv);
        Assert.True(first.Applied);
        Assert.Equal((1L, 2, 0, 0), (first.Version!.Value, first.Added, first.Updated, first.Unchanged));

        var again = await Cloud.ImportAsync("expo-1", csv);
        Assert.True(again.DuplicateFile);
        Assert.False(again.Applied);
        Assert.Equal(1, (await Cloud.SummaryAsync("expo-1")).ListVersion);

        var ids = (await Cloud.TicketsAsync("expo-1")).ToDictionary(t => t.ExternalRef!, t => t.TicketId);

        // Kod yenileme: aynı referans, yeni kod → aynı iç kimlik
        var renewed = await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;00042-B\nR2;42\n");
        Assert.Equal((2L, 0, 1, 1), (renewed.Version!.Value, renewed.Added, renewed.Updated, renewed.Unchanged));
        var after = (await Cloud.TicketsAsync("expo-1")).ToDictionary(t => t.ExternalRef!);
        Assert.Equal(ids["R1"], after["R1"].TicketId);
        Assert.Equal("00042-B", after["R1"].Code);
    }

    [SkippableFact]
    public async Task Codes_can_be_swapped_between_tickets_in_one_import()
    {
        await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;A\nR2;B\n");
        var swapped = await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;B\nR2;A\n");
        Assert.True(swapped.Applied, string.Join(",", swapped.Issues));
        var t = (await Cloud.TicketsAsync("expo-1")).ToDictionary(x => x.ExternalRef!);
        Assert.Equal(("B", "A"), (t["R1"].Code, t["R2"].Code));
    }

    [SkippableFact]
    public async Task Missing_rows_are_kept_unless_revoke_is_explicitly_requested()
    {
        await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;A\nR2;B\nR3;C\n");
        var partial = await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;A\n");
        Assert.True(partial.Applied);
        Assert.Equal((2, 0), (partial.Missing, partial.RevokedMissing));
        Assert.Null(partial.Version); // değişen bilet yok → yeni sürüm yok
        Assert.All(await Cloud.TicketsAsync("expo-1"), t => Assert.Equal("Active", t.Status));

        var dry = await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;A\n", dryRun: true, revokeMissing: true);
        Assert.False(dry.Applied);
        Assert.Equal(2, dry.RevokedMissing);
        Assert.All(await Cloud.TicketsAsync("expo-1"), t => Assert.Equal("Active", t.Status));

        var full = await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;A\n", revokeMissing: true);
        Assert.Equal(2, full.RevokedMissing);
        Assert.Equal(2, (await Cloud.TicketsAsync("expo-1")).Count(t => t.Status == "Revoked"));
    }

    [SkippableFact]
    public async Task Code_conflict_with_existing_ticket_and_csv_errors_block_the_import()
    {
        await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;A\n");
        var clash = await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR9;A\n");
        Assert.False(clash.Applied);
        Assert.Contains(clash.Issues, i => i.Code == "CODE_CONFLICT_EXISTING");

        var excel = await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR5;1.2E+10\n");
        Assert.False(excel.Applied);
        Assert.Single(await Cloud.TicketsAsync("expo-1"));
    }

    [SkippableFact]
    public async Task Snapshot_digest_verifies_and_known_version_returns_304()
    {
        await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;00042\n");
        using var http = Cloud.AsEdge("edge-1");
        var snap = await http.GetFromJsonAsync<ListSnapshotDto>("/api/edge/exhibitions/expo-1/list?known=0", Json.Options);
        Assert.NotNull(snap);
        Assert.Equal(ListDigest.Compute(snap.ExhibitionId, snap.Version, snap.Policy, snap.Tickets), snap.Digest);
        Assert.Equal("00042", snap.Tickets.Single().Code);
        Assert.Equal("Europe/Istanbul", snap.Policy.TimeZone);
        var notModified = await http.GetAsync($"/api/edge/exhibitions/expo-1/list?known={snap.Version}");
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
    }

    [SkippableFact]
    public async Task Tenants_are_isolated_for_lists_and_events()
    {
        await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;00042\n");
        using var b = Cloud.AsEdge("edge-b");
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync("/api/edge/exhibitions/expo-1/list?known=0")).StatusCode);

        var r = await IngestAsync("edge-b", Ev(1, exhibition: "expo-1", edge: "edge-b"));
        Assert.Equal(IngestStatus.Rejected, r.Results.Single().Status);
        Assert.Empty((await Cloud.SummaryAsync("expo-1")).Decisions);

        // Başka cihaz kimliğiyle gönderim
        using var a = Cloud.AsEdge("edge-1");
        var spoof = await a.PostAsJsonAsync("/api/edge/ingest", new IngestRequest(Schema.Version, "edge-2", [Ev(1, edge: "edge-2")]), Json.Options);
        Assert.Equal(HttpStatusCode.Forbidden, spoof.StatusCode);

        using var anon = Cloud.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/edge/exhibitions/expo-1/list")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/exhibitions/expo-1/summary")).StatusCode);
    }

    [SkippableFact]
    public async Task Ingest_is_idempotent_detects_conflicts_and_tracks_contiguous_sequence()
    {
        var r1 = await IngestAsync("edge-1", Ev(1), Ev(2), Ev(4));
        Assert.All(r1.Results, x => Assert.Equal(IngestStatus.Accepted, x.Status));
        Assert.Equal(2, r1.ContiguousSeq); // 3 eksik

        var r2 = await IngestAsync("edge-1", Ev(1), Ev(2)); // onay kaybı sonrası tekrar
        Assert.All(r2.Results, x => Assert.Equal(IngestStatus.Duplicate, x.Status));

        var conflict = await IngestAsync("edge-1", Ev(2, payload: "{\"attemptId\":\"A\",\"laneId\":\"G9\",\"direction\":\"Entry\",\"ticketId\":null,\"outcome\":\"Deny\",\"reason\":\"Revoked\"}"));
        Assert.Equal(IngestStatus.Conflict, conflict.Results.Single().Status);

        var sameSeqOtherId = await IngestAsync("edge-1", Ev(4, id: "other-id"));
        Assert.Equal(IngestStatus.Conflict, sameSeqOtherId.Results.Single().Status);

        var r3 = await IngestAsync("edge-1", Ev(3));
        Assert.Equal(4, r3.ContiguousSeq);

        var summary = await Cloud.SummaryAsync("expo-1");
        Assert.Equal(4, summary.Decisions.Sum(d => d.Count)); // tekrar ve çakışma sayıma girmez
        var stream = summary.Edges.Single(e => e.EdgeId == "edge-1");
        Assert.Equal((4L, 4L, 4L), (stream.ContiguousSeq, stream.MaxSeq, stream.Received));
    }

    [SkippableFact]
    public async Task Gate_command_not_applied_turns_the_allow_into_a_deny_in_cloud_counts()
    {
        await IngestAsync("edge-1",
            Ev(1, payload: "{\"attemptId\":\"A\",\"laneId\":\"G1\",\"direction\":\"Entry\",\"ticketId\":\"T1\",\"outcome\":\"Allow\",\"reason\":\"Allowed\"}"),
            Ev(2, EventTypes.GateCommand, payload: "{\"attemptId\":\"A1\",\"outcome\":\"NotApplied\"}"),
            Ev(3, EventTypes.GrantCancelled, payload: "{\"grantId\":\"g\",\"ticketId\":\"T1\",\"attemptId\":\"A1\",\"cause\":\"command_not_applied\",\"state\":null}"));
        var s = await Cloud.SummaryAsync("expo-1");
        var d = Assert.Single(s.Decisions);
        Assert.Equal(("Deny", "GateCommandFailed", 1), (d.Outcome, d.Reason, d.Count));
        Assert.Equal(3, s.Edges.Single().ContiguousSeq);
    }

    [SkippableFact]
    public async Task Malformed_event_is_rejected_without_blocking_the_rest_of_the_batch()
    {
        var bad = Ev(1, payload: "{not json");
        var r = await IngestAsync("edge-1", bad, Ev(2));
        Assert.Equal(IngestStatus.Rejected, r.Results.Single(x => x.Seq == 1).Status);
        Assert.Equal(IngestStatus.Accepted, r.Results.Single(x => x.Seq == 2).Status);
        Assert.Equal(0, r.ContiguousSeq); // 1 kabul edilmedi, boşluk görünür
    }

    [SkippableFact]
    public async Task Late_state_event_with_lower_revision_does_not_roll_back_view()
    {
        string P(long rev, string presence, int ee) =>
            $"{{\"grantId\":\"g\",\"ticketId\":\"T1\",\"state\":{{\"presence\":\"{presence}\",\"evidence\":\"Estimated\",\"revision\":{rev},\"verifiedEntries\":0,\"estimatedEntries\":{ee},\"verifiedExits\":0,\"estimatedExits\":0}}}}";
        await IngestAsync("edge-1", Ev(2, EventTypes.GrantExpired, payload: P(5, "Inside", 2)));
        await IngestAsync("edge-1", Ev(1, EventTypes.GrantExpired, payload: P(3, "Outside", 1)));
        var s = await Cloud.SummaryAsync("expo-1");
        Assert.Equal((1, 2), (s.InsideEstimated, s.EstimatedEntries));
    }

    [SkippableFact]
    public async Task Invalid_exhibition_policy_is_rejected()
    {
        using var admin = Cloud.Admin();
        var bad = await admin.PostAsJsonAsync("/api/exhibitions",
            new CreateExhibitionRequest("x", "X", "Mars/Olympus", ["2026-12-15"], TenantId: CloudHost.TenantA));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var badDay = await admin.PostAsJsonAsync("/api/exhibitions",
            new CreateExhibitionRequest("y", "Y", "Europe/Istanbul", ["15.12.2026"], TenantId: CloudHost.TenantA));
        Assert.Equal(HttpStatusCode.BadRequest, badDay.StatusCode);
        var dup = await admin.PostAsJsonAsync("/api/exhibitions",
            new CreateExhibitionRequest("expo-1", "Again", "Europe/Istanbul", ["2026-12-15"], TenantId: CloudHost.TenantA));
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
    }
}
