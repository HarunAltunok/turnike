using System.Text.Json;
using Npgsql;
using Turnike.Cloud.Data;
using Turnike.Core;

namespace Turnike.Cloud;

public sealed record LaneReportRow(
    string Day,
    string LaneId,
    string Direction,
    int Decisions,
    int Allowed,
    int Denied,
    int Review,
    int UniqueTicketsAllowed,
    int VerifiedPassages,
    int AnonymousPassages,
    int UnmatchedPassages,
    IReadOnlyDictionary<string, int> DenyReasons);

public sealed record GapDto(string EdgeId, int Epoch, long ContiguousSeq, long MaxSeq);

/// <summary>
/// Kapanış raporu (Master 14.1): gün ve hat bazında kararlar, doğrulanmış/kimliksiz geçişler, ret gerekçeleri,
/// eksik sıra aralıkları. Gün, etkinliğin saat dilimine göre hesaplanır. Rapor yalnız buluta ulaşan olayları kapsar;
/// <see cref="Gaps"/> boş değilse eksiktir ve bu açıkça yazılır.
/// </summary>
public sealed record ExhibitionReport(
    string ExhibitionId,
    string Name,
    string TimeZone,
    long ListVersion,
    IReadOnlyList<LaneReportRow> Lanes,
    IReadOnlyList<GapDto> Gaps,
    ExhibitionSummary Summary,
    DateTimeOffset GeneratedAt);

public sealed record PassExportRow(DateTimeOffset OccurredAt, string LocalTime, string EdgeId, string? LaneId, string? Direction, string Type,
    string? Outcome, string? Reason, string? Result, string? ExternalRef, string? Source, string EventId);

public sealed class ReportStore(CloudDb db, CloudStore store, TimeProvider time)
{
    public async Task<ExhibitionReport> ReportAsync(string tenantId, string exhibitionId, CancellationToken ct)
    {
        var summary = await store.SummaryAsync(tenantId, exhibitionId, ct);
        await using var t = await db.BeginAsync(tenantId, ct, System.Data.IsolationLevel.RepeatableRead);
        string name, tz;
        await using (var e = t.Command("SELECT name, time_zone FROM exhibitions WHERE exhibition_id=$1", exhibitionId))
        await using (var r = await e.ExecuteReaderAsync(ct))
        {
            if (!await r.ReadAsync(ct))
            {
                throw new CloudRequestException(404, "Etkinlik bulunamadı.");
            }

            (name, tz) = (r.GetString(0), r.GetString(1));
        }

        var rows = new Dictionary<(string Day, string Lane, string Dir), LaneAgg>();
        LaneAgg Agg(string day, string lane, string dir) =>
            rows.TryGetValue((day, lane, dir), out var a) ? a : rows[(day, lane, dir)] = new LaneAgg();

        await using (var d = t.Command("""
            SELECT to_char(occurred_at AT TIME ZONE $2, 'YYYY-MM-DD'), lane_id, direction, outcome, reason, count(*)
            FROM decisions WHERE exhibition_id=$1
            GROUP BY 1, 2, 3, 4, 5
            """, exhibitionId, tz))
        await using (var r = await d.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var a = Agg(r.GetString(0), r.GetString(1), r.GetString(2));
                var n = (int)r.GetInt64(5);
                a.Decisions += n;
                switch (r.GetString(3))
                {
                    case nameof(Outcome.Allow):
                        a.Allowed += n;
                        break;
                    case nameof(Outcome.Deny):
                        a.Denied += n;
                        a.Reasons[r.GetString(4)] = a.Reasons.GetValueOrDefault(r.GetString(4)) + n;
                        break;
                    default:
                        a.Review += n;
                        break;
                }
            }
        }

        // Tekil bilet: gün + hat + yön bazında ayrı sorgu (gerekçe kırılımında tekrar sayılmasın).
        await using (var u = t.Command("""
            SELECT to_char(occurred_at AT TIME ZONE $2, 'YYYY-MM-DD'), lane_id, direction, count(DISTINCT ticket_id)
            FROM decisions WHERE exhibition_id=$1 AND outcome='Allow' GROUP BY 1, 2, 3
            """, exhibitionId, tz))
        await using (var r = await u.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                Agg(r.GetString(0), r.GetString(1), r.GetString(2)).Unique = (int)r.GetInt64(3);
            }
        }

        await using (var p = t.Command("""
            SELECT to_char(occurred_at AT TIME ZONE $2, 'YYYY-MM-DD'), payload::jsonb->>'laneId', payload::jsonb->>'direction',
                   payload::jsonb->>'result', count(*)
            FROM events WHERE exhibition_id=$1 AND type='passage' GROUP BY 1, 2, 3, 4
            """, exhibitionId, tz))
        await using (var r = await p.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var a = Agg(r.GetString(0), r.IsDBNull(1) ? "?" : r.GetString(1), r.IsDBNull(2) ? "?" : r.GetString(2));
                var n = (int)r.GetInt64(4);
                switch (r.IsDBNull(3) ? "" : r.GetString(3))
                {
                    case "Verified" or "VerifiedLate" or "VerifiedSuperseded":
                        a.Verified += n;
                        break;
                    case "Anonymous":
                        a.Anonymous += n;
                        break;
                    case "Unmatched":
                        a.Unmatched += n;
                        break;
                }
            }
        }

        var gaps = new List<GapDto>();
        await using (var g = t.Command("""
            SELECT s.edge_id, s.epoch, s.contiguous_seq, max(e.seq) FROM edge_streams s
            JOIN events e ON e.edge_id = s.edge_id AND e.epoch = s.epoch
            WHERE e.exhibition_id=$1 GROUP BY 1, 2, 3 HAVING max(e.seq) > s.contiguous_seq ORDER BY 1, 2
            """, exhibitionId))
        await using (var r = await g.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                gaps.Add(new GapDto(r.GetString(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3)));
            }
        }

        var lanes = rows.OrderBy(k => k.Key.Day, StringComparer.Ordinal).ThenBy(k => k.Key.Lane, StringComparer.Ordinal).ThenBy(k => k.Key.Dir)
            .Select(k => new LaneReportRow(k.Key.Day, k.Key.Lane, k.Key.Dir, k.Value.Decisions, k.Value.Allowed, k.Value.Denied, k.Value.Review,
                k.Value.Unique, k.Value.Verified, k.Value.Anonymous, k.Value.Unmatched, k.Value.Reasons))
            .ToList();
        return new ExhibitionReport(exhibitionId, name, tz, summary.ListVersion, lanes, gaps, summary, time.GetUtcNow());
    }

    /// <summary>Karar ve geçiş olayları, kabul sırasıyla. Dış referans metin olarak; QR kodu dışa aktarılmaz.</summary>
    public async Task<List<PassExportRow>> PassesAsync(string tenantId, string exhibitionId, CancellationToken ct, int max = 500_000)
    {
        await using var t = await db.BeginAsync(tenantId, ct, System.Data.IsolationLevel.RepeatableRead);
        var tz = await t.ScalarAsync<string>("SELECT time_zone FROM exhibitions WHERE exhibition_id=$1", ct, exhibitionId)
            ?? throw new CloudRequestException(404, "Etkinlik bulunamadı.");
        var zone = TimeZoneInfo.FindSystemTimeZoneById(tz);
        await using var cmd = t.Command("""
            SELECT e.occurred_at, e.edge_id, e.type, e.payload, tk.external_ref, tk.source, e.event_id
            FROM events e
            LEFT JOIN tickets tk ON tk.exhibition_id = e.exhibition_id AND tk.ticket_id = (e.payload::jsonb ->> 'ticketId')
            WHERE e.exhibition_id=$1 AND e.type IN ('decision','passage')
            ORDER BY e.accept_seq NULLS LAST, e.occurred_at LIMIT $2
            """, exhibitionId, max);
        var list = new List<PassExportRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            using var doc = JsonDocument.Parse(r.GetString(3));
            var p = doc.RootElement;
            string? S(string n) => p.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var at = r.GetFieldValue<DateTimeOffset>(0);
            list.Add(new PassExportRow(at, TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                r.GetString(1), S("laneId"), S("direction"), r.GetString(2), S("outcome"), S("reason"), S("result"),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.GetString(6)));
        }

        return list;
    }

    /// <summary>Kapanış raporu çalışma kitabı. İlk sayfa raporun kapsamını ve sınırlarını yazar.</summary>
    public static byte[] ReportWorkbook(ExhibitionReport rep, string generatedBy)
    {
        var s = rep.Summary;
        var info = new List<IReadOnlyList<object?>>
        {
            Row("Etkinlik", rep.ExhibitionId),
            Row("Ad", rep.Name),
            Row("Saat dilimi", rep.TimeZone),
            Row("Liste sürümü", rep.ListVersion),
            Row("Rapor üretildi (UTC)", rep.GeneratedAt),
            Row("Üreten", generatedBy),
            Row("Kapsam", "Buluta ulaşan olaylar. Sahadan henüz gelmeyen olaylar sayılmaz."),
            Row("Eksik sıra aralığı", rep.Gaps.Count == 0 ? "yok" : $"{rep.Gaps.Count} akışta eksik var: rapor kesin değil"),
            Row("Giriş · doğrulanmış (sensör)", s.VerifiedEntries),
            Row("Giriş · tahmini (sensörsüz)", s.EstimatedEntries),
            Row("Çıkış · doğrulanmış", s.VerifiedExits),
            Row("Çıkış · tahmini", s.EstimatedExits),
            Row("Tekil bilet (en az bir giriş)", s.UniqueTicketsEntered),
            Row("İçeride · doğrulanmış", s.InsideVerified),
            Row("İçeride · tahmini", s.InsideEstimated),
            Row("Belirsiz", s.Uncertain),
            Row("Not", "Doğrulanmış ve tahmini sayılar toplanmaz. Kimliksiz çıkış varsa içeride sayısı kesin kişi sayısı değildir."),
        };
        var reasons = rep.Lanes.SelectMany(l => l.DenyReasons.Select(kv => (l.Day, l.LaneId, l.Direction, kv.Key, kv.Value)))
            .OrderBy(x => x.Day, StringComparer.Ordinal).ThenBy(x => x.LaneId, StringComparer.Ordinal).ThenByDescending(x => x.Value)
            .Select(x => (IReadOnlyList<object?>)[x.Day, x.LaneId, Dir(x.Direction), x.Key, x.Value]);
        return new XlsxWriter()
            .Sheet("Özet", ["Alan", "Değer"], info)
            .Sheet("Hatlar", ["Gün", "Hat", "Yön", "Karar", "İzin", "Ret", "İnceleme", "Tekil bilet (izin)", "Doğrulanmış geçiş", "Kimliksiz geçiş", "Eşleşmeyen sensör"],
                rep.Lanes.Select(l => (IReadOnlyList<object?>)[l.Day, l.LaneId, Dir(l.Direction), l.Decisions, l.Allowed, l.Denied, l.Review,
                    l.UniqueTicketsAllowed, l.VerifiedPassages, l.AnonymousPassages, l.UnmatchedPassages]))
            .Sheet("Ret gerekçeleri", ["Gün", "Hat", "Yön", "Gerekçe", "Adet"], reasons)
            .Sheet("Eksik aralıklar", ["Edge", "Dönem", "Kesintisiz sıra", "En yüksek sıra"],
                rep.Gaps.Select(g => (IReadOnlyList<object?>)[g.EdgeId, g.Epoch, g.ContiguousSeq, g.MaxSeq]))
            .ToBytes();
    }

    public static byte[] PassesWorkbook(IReadOnlyList<PassExportRow> rows) =>
        new XlsxWriter()
            .Sheet("Geçişler", ["Yerel saat", "UTC", "Edge", "Hat", "Yön", "Tür", "Sonuç", "Gerekçe", "Sensör sonucu", "Bilet referansı", "Kaynak", "Olay kimliği"],
                rows.Select(p => (IReadOnlyList<object?>)[p.LocalTime, p.OccurredAt.UtcDateTime, p.EdgeId, p.LaneId, Dir(p.Direction), p.Type == "decision" ? "karar" : "geçiş",
                    p.Outcome, p.Reason, p.Result, p.ExternalRef, p.Source, p.EventId]))
            .ToBytes();

    private static IReadOnlyList<object?> Row(string k, object? v) => [k, v];

    private static string? Dir(string? d) => d switch { "Entry" => "Giriş", "Exit" => "Çıkış", _ => d };

    private sealed class LaneAgg
    {
        public int Decisions;
        public int Allowed;
        public int Denied;
        public int Review;
        public int Unique;
        public int Verified;
        public int Anonymous;
        public int Unmatched;
        public Dictionary<string, int> Reasons { get; } = new(StringComparer.Ordinal);
    }
}
