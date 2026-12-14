using System.Net;
using System.Net.Http.Json;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Turnike.Cloud;
using Turnike.Cloud.Security;
using Turnike.Core;
using Turnike.Core.Security;
using Schema = Turnike.Core.Schema;
using Turnike.Tests.Infrastructure;

namespace Turnike.Tests.Cloud;

/// <summary>Kapanış raporu, Excel dışa aktarımı, denetim kaydı ve canlı bildirim (SignalR). Gerçek PostgreSQL gerekir.</summary>
public sealed class ReportAndLiveTests : IAsyncLifetime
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

    // 2026-12-15 20:30 UTC = 2026-12-15 23:30 İstanbul; 22:30 UTC = 2026-12-16 01:30 İstanbul (gün sınırı yerel saate göre).
    private static EdgeEventDto Decision(long seq, string ticket, string outcome, string? reason, DateTimeOffset at, string lane = "G1",
        string direction = "Entry") =>
        new($"ev-{seq}", "edge-1", 1, seq, EventTypes.Decision, "expo-1", at,
            $"{{\"attemptId\":\"A{seq}\",\"laneId\":\"{lane}\",\"direction\":\"{direction}\",\"ticketId\":\"{ticket}\",\"outcome\":\"{outcome}\",\"reason\":{(reason is null ? "null" : $"\"{reason}\"")}}}");

    private static EdgeEventDto Passage(long seq, string ticket, string result, DateTimeOffset at, long revision) =>
        new($"ev-{seq}", "edge-1", 1, seq, EventTypes.Passage, "expo-1", at,
            $"{{\"laneId\":\"G1\",\"direction\":\"Entry\",\"sensorEventId\":\"s{seq}\",\"grantId\":\"g{seq}\",\"ticketId\":\"{ticket}\",\"result\":\"{result}\"," +
            $"\"state\":{{\"presence\":\"Inside\",\"evidence\":\"Verified\",\"revision\":{revision},\"verifiedEntries\":1,\"estimatedEntries\":0,\"verifiedExits\":0,\"estimatedExits\":0}}}}");

    private async Task<Dictionary<string, string>> SeedAsync()
    {
        await Cloud.ImportAsync("expo-1", "ticket_ref;code\n00123;Q1\n=1+1;Q2\n");
        var ids = (await Cloud.TicketsAsync("expo-1")).ToDictionary(t => t.ExternalRef!, t => t.TicketId);
        var day1 = new DateTimeOffset(2026, 12, 15, 20, 30, 0, TimeSpan.Zero);
        var day2 = new DateTimeOffset(2026, 12, 15, 22, 30, 0, TimeSpan.Zero);
        using var edge = Cloud.AsEdge("edge-1");
        var resp = await edge.PostAsJsonAsync("/api/edge/ingest", new IngestRequest(Schema.Version, "edge-1",
        [
            Decision(1, ids["00123"], "Allow", "Allowed", day1),
            Passage(2, ids["00123"], "Verified", day1.AddSeconds(2), 1),
            Decision(3, ids["00123"], "Allow", "Allowed", day1.AddMinutes(1)),
            Decision(4, ids["=1+1"], "Deny", "Revoked", day1.AddMinutes(2)),
            Decision(5, ids["=1+1"], "Deny", "Revoked", day2),
            Decision(6, ids["=1+1"], "Deny", "OutsideValidity", day2.AddMinutes(1)),
            Decision(8, ids["00123"], "Allow", "Allowed", day2.AddMinutes(5), "G2", "Exit"), // 7 eksik → rapor kesin değil
        ]), Json.Options).OkAsync<IngestResponse>();
        Assert.All(resp.Results, r => Assert.Equal(IngestStatus.Accepted, r.Status));
        return ids;
    }

    [SkippableFact]
    public async Task Report_groups_by_local_day_lane_and_reason_and_flags_gaps()
    {
        await SeedAsync();
        using var viewer = await Cloud.AsUserAsync("izleyici", Roles.Viewer, CloudHost.TenantA);
        var rep = await viewer.GetFromJsonAsync<ExhibitionReport>("/api/exhibitions/expo-1/report", Json.Options);
        Assert.NotNull(rep);

        var d1 = rep.Lanes.Single(l => l.Day == "2026-12-15" && l.LaneId == "G1");
        Assert.Equal((3, 2, 1, 1, 1), (d1.Decisions, d1.Allowed, d1.Denied, d1.UniqueTicketsAllowed, d1.VerifiedPassages));
        Assert.Equal(1, d1.DenyReasons["Revoked"]);

        var d2 = rep.Lanes.Single(l => l.Day == "2026-12-16" && l.LaneId == "G1");
        Assert.Equal((2, 0, 2), (d2.Decisions, d2.Allowed, d2.Denied));
        Assert.Equal((1, 1), (d2.DenyReasons["Revoked"], d2.DenyReasons["OutsideValidity"]));

        var exit = rep.Lanes.Single(l => l.LaneId == "G2");
        Assert.Equal(("2026-12-16", "Exit", 1), (exit.Day, exit.Direction, exit.Allowed));

        var gap = Assert.Single(rep.Gaps);
        Assert.Equal(("edge-1", 6L, 8L), (gap.EdgeId, gap.ContiguousSeq, gap.MaxSeq));

        // Başka firmanın kullanıcısı etkinliği göremez.
        using var other = await Cloud.AsUserAsync("baska", Roles.TenantAdmin, CloudHost.TenantB);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync("/api/exhibitions/expo-1/report")).StatusCode);
    }

    [SkippableFact]
    public async Task Excel_exports_keep_codes_as_text_neutralise_formulas_and_are_audited()
    {
        await SeedAsync();
        using var viewer = await Cloud.AsUserAsync("izleyici", Roles.Viewer, CloudHost.TenantA);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/exhibitions/expo-1/exports/passes.xlsx")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/exhibitions/expo-1/exports/report.xlsx")).StatusCode);

        using var op = await Cloud.AsUserAsync("gorevli", Roles.Operator, CloudHost.TenantA);
        var passes = await op.GetAsync("/api/exhibitions/expo-1/exports/passes.xlsx");
        Assert.Equal(HttpStatusCode.OK, passes.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", passes.Content.Headers.ContentType?.MediaType);
        var rows = ReadSheet(await passes.Content.ReadAsByteArrayAsync(), "Geçişler");
        Assert.Equal(8, rows.Count); // başlık + 7 olay
        Assert.Equal("Yerel saat", rows[0][0].Text);
        Assert.Equal("2026-12-15 23:30:00", rows[1][0].Text);

        // Baştaki sıfır korunur (metin hücresi), formül gibi başlayan değer formül olmaz ve "metin" işaretiyle yazılır.
        var refs = rows.Skip(1).Select(r => r[9]).ToList();
        Assert.Contains(refs, c => c.Text == "00123" && !c.IsNumber && !c.IsFormula);
        var formula = Assert.Single(refs.Where(c => c.Text == "=1+1").Distinct());
        Assert.False(formula.IsFormula);
        Assert.True(formula.QuotePrefix);
        Assert.DoesNotContain(rows.SelectMany(r => r), c => c.Text is "Q1" or "Q2"); // QR kodu dışa aktarılmaz

        var report = await op.GetAsync("/api/exhibitions/expo-1/exports/report.xlsx");
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        var bytes = await report.Content.ReadAsByteArrayAsync();
        var summary = ReadSheet(bytes, "Özet");
        Assert.Contains(summary, r => r[0].Text == "Eksik sıra aralığı" && r[1].Text.Contains("kesin değil", StringComparison.Ordinal));
        var reasons = ReadSheet(bytes, "Ret gerekçeleri");
        Assert.Contains(reasons, r => r[3].Text == "OutsideValidity" && r[4].Text == "1" && r[4].IsNumber);
        Assert.Single(ReadSheet(bytes, "Eksik aralıklar").Skip(1));

        using var admin = await Cloud.AsUserAsync("yonetici", Roles.TenantAdmin, CloudHost.TenantA);
        var audit = await admin.GetFromJsonAsync<List<AuditEntryDto>>("/api/audit", Json.Options);
        Assert.NotNull(audit);
        Assert.Contains(audit, a => a.Action == "export_passes" && a.Actor.Contains("gorevli", StringComparison.Ordinal) && a.Detail == "rows=7");
        Assert.Contains(audit, a => a.Action == "export_report" && a.Target == "expo-1");
        Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync("/api/audit")).StatusCode);

        // Sayfalama: en yeni önce, before ile devam.
        var page1 = await admin.GetFromJsonAsync<List<AuditEntryDto>>("/api/audit?limit=1", Json.Options);
        var page2 = await admin.GetFromJsonAsync<List<AuditEntryDto>>($"/api/audit?limit=1&before={page1![0].Id}", Json.Options);
        Assert.True(page2![0].Id < page1[0].Id);

        // Başka firmanın yöneticisi bu kayıtları görmez.
        using var other = await Cloud.AsUserAsync("baska", Roles.TenantAdmin, CloudHost.TenantB);
        var otherAudit = await other.GetFromJsonAsync<List<AuditEntryDto>>("/api/audit", Json.Options);
        Assert.DoesNotContain(otherAudit!, a => a.Target == "expo-1");
    }

    [SkippableFact]
    public async Task Ticket_search_never_returns_codes_and_matches_full_code_only()
    {
        await Cloud.ImportAsync("expo-1", "ticket_ref;code\nABC-1;QRCODE-0001\nABC-2;QRCODE-0002\nZZZ;X1\n");
        using var viewer = await Cloud.AsUserAsync("izleyici", Roles.Viewer, CloudHost.TenantA);
        var raw = await viewer.GetStringAsync("/api/exhibitions/expo-1/tickets");
        Assert.DoesNotContain("QRCODE", raw, StringComparison.Ordinal);

        var byRef = await viewer.GetFromJsonAsync<TicketPage>("/api/exhibitions/expo-1/tickets?q=abc", Json.Options);
        Assert.Equal(2, byRef!.Total);
        Assert.Equal("…0001", byRef.Items[0].CodeHint);
        Assert.Equal("…", (await viewer.GetFromJsonAsync<TicketPage>("/api/exhibitions/expo-1/tickets?q=ZZZ", Json.Options))!.Items[0].CodeHint);

        var byCode = await viewer.GetFromJsonAsync<TicketPage>("/api/exhibitions/expo-1/tickets?q=QRCODE-0002", Json.Options);
        Assert.Equal("ABC-2", Assert.Single(byCode!.Items).ExternalRef);
        Assert.Equal(0, (await viewer.GetFromJsonAsync<TicketPage>("/api/exhibitions/expo-1/tickets?q=QRCODE", Json.Options))!.Total);

        var paged = await viewer.GetFromJsonAsync<TicketPage>("/api/exhibitions/expo-1/tickets?limit=1&offset=1", Json.Options);
        Assert.Equal((3, "ABC-2"), (paged!.Total, Assert.Single(paged.Items).ExternalRef));

        using var other = await Cloud.AsUserAsync("baska", Roles.TenantAdmin, CloudHost.TenantB);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync("/api/exhibitions/expo-1/tickets")).StatusCode);
    }

    [SkippableFact]
    public async Task Live_hub_notifies_watchers_of_their_exhibition_only()
    {
        using var viewer = await Cloud.AsUserAsync("izleyici", Roles.Viewer, CloudHost.TenantA);
        var token = viewer.DefaultRequestHeaders.Authorization!.Parameter!;
        await using var conn = Hub(token);
        var changes = System.Threading.Channels.Channel.CreateUnbounded<LiveChange>();
        conn.On<LiveChange>("changed", c => changes.Writer.TryWrite(c));
        await conn.StartAsync();

        // Başka firmanın etkinliği "bulunamadı" ile reddedilir.
        var refused = await Assert.ThrowsAsync<HubException>(() => conn.InvokeAsync("Watch", "expo-b"));
        Assert.Contains("bulunamadı", refused.Message, StringComparison.Ordinal);
        await conn.InvokeAsync("Watch", "expo-1");

        // Birçok değişiklik kısa pencerede tek bildirime birleşir.
        await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;A\n");
        await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;A\nR2;B\n");
        var first = await Next(changes);
        Assert.Equal("expo-1", first.ExhibitionId);
        Assert.Contains(LiveKinds.List, first.Kinds);

        using (var edge = Cloud.AsEdge("edge-1"))
        {
            await edge.PostAsJsonAsync("/api/edge/ingest", new IngestRequest(Schema.Version, "edge-1",
                [new EdgeEventDto("ev-1", "edge-1", 1, 1, EventTypes.Decision, "expo-1", DateTimeOffset.UtcNow,
                    "{\"attemptId\":\"A1\",\"laneId\":\"G1\",\"direction\":\"Entry\",\"ticketId\":null,\"outcome\":\"Deny\",\"reason\":\"UnknownCredential\"}")]),
                Json.Options).OkAsync<IngestResponse>();
        }

        var ev = await Next(changes);
        Assert.Contains(LiveKinds.Events, ev.Kinds);

        // Diğer firmanın değişikliği bu bağlantıya gelmez.
        await Cloud.ImportAsync("expo-b", "ticket_ref;code\nX1;Z\n");
        await Task.Delay(LiveNotifier.Window * 4);
        Assert.False(changes.Reader.TryRead(out _));

        // İzlemeyi bırakınca bildirim gelmez.
        await conn.InvokeAsync("Unwatch", "expo-1");
        await Cloud.ImportAsync("expo-1", "ticket_ref;code\nR1;A\nR2;B\nR3;C\n");
        await Task.Delay(LiveNotifier.Window * 4);
        Assert.False(changes.Reader.TryRead(out _));
    }

    [SkippableFact]
    public async Task Live_hub_rejects_anonymous_and_integration_credentials()
    {
        await using var anon = Hub(null);
        var e = await Assert.ThrowsAnyAsync<Exception>(() => anon.StartAsync());
        Assert.Contains("401", e.Message, StringComparison.Ordinal);

        await using var bogus = Hub("not-a-session");
        await Assert.ThrowsAnyAsync<Exception>(() => bogus.StartAsync());
    }

    private HubConnection Hub(string? token) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(Cloud.Server.BaseAddress, LiveHub.Path), o =>
            {
                o.HttpMessageHandlerFactory = _ => Cloud.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling; // TestServer WebSocket'i yalnız ayrı istemciyle destekler
                if (token is not null)
                {
                    o.AccessTokenProvider = () => Task.FromResult<string?>(token);
                }
            })
            .Build();

    private static async Task<LiveChange> Next(System.Threading.Channels.Channel<LiveChange> ch)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await ch.Reader.ReadAsync(cts.Token);
    }

    private sealed record LiveChange(string ExhibitionId, string[] Kinds, DateTimeOffset At);

    private sealed record Cell(string Text, bool IsNumber, bool IsFormula, bool QuotePrefix);

    private static List<List<Cell>> ReadSheet(byte[] xlsx, string name)
    {
        using var ms = new MemoryStream(xlsx);
        using var doc = SpreadsheetDocument.Open(ms, false);
        var wb = doc.WorkbookPart!;
        var sheet = wb.Workbook!.Sheets!.Elements<Sheet>().Single(s => s.Name == name);
        var part = (WorksheetPart)wb.GetPartById(sheet.Id!);
        var formats = wb.WorkbookStylesPart?.Stylesheet?.CellFormats?.Elements<CellFormat>().ToList() ?? [];
        var result = new List<List<Cell>>();
        foreach (var row in part.Worksheet!.Descendants<Row>())
        {
            var cells = new List<Cell>();
            foreach (var c in row.Elements<DocumentFormat.OpenXml.Spreadsheet.Cell>())
            {
                var idx = XlsxTicketImport.ColumnIndex(c.CellReference!.Value!);
                while (cells.Count < idx)
                {
                    cells.Add(new Cell("", false, false, false));
                }

                var text = c.DataType?.Value == CellValues.InlineString ? c.InlineString?.InnerText ?? "" : c.CellValue?.Text ?? "";
                var style = c.StyleIndex?.Value is uint si && si < formats.Count ? formats[(int)si] : null;
                cells.Add(new Cell(text, c.DataType is null && c.CellValue is not null, c.CellFormula is not null, style?.QuotePrefix?.Value == true));
            }

            result.Add(cells);
        }

        return result;
    }
}
