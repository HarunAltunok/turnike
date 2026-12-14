using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Turnike.Core;

namespace Turnike.Tool;

/// <summary>
/// Gölge pilot araçları (Master 19.1, 19.2). Eski sistemin dışa aktarımı bizim kararlarla karşılaştırılır; rapor ham QR
/// içermez (yalnız kısa özet). Hiçbiri kapıya, buluta veya eski sisteme yazmaz.
/// </summary>
internal static class ShadowCommands
{
    /// <summary>shadow replay: eski denemeleri bizim çekirdekten geçirir (geriye dönük tekrar).</summary>
    public static int Replay(string legacyPath, string ticketsPath, IReadOnlyList<string> laneSpecs, IReadOnlyList<string> maps, string tz,
        IReadOnlyList<string> days, string reentry, string? outPath, string? jsonPath, TextWriter o)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(tz);
        var (legacy, errors) = LegacyLogImport.Parse(File.ReadAllText(legacyPath), zone, Map(maps));
        var preview = TicketImport.Parse(File.ReadAllBytes(ticketsPath));
        if (!preview.CanActivate)
        {
            throw new InvalidDataException("Bilet listesi hatalı: " + string.Join("; ", preview.Issues.Where(i => i.Severity == IssueSeverity.Error).Take(5).Select(i => $"{i.Line}: {i.Message}")));
        }

        var byCode = preview.Rows.ToDictionary(r => r.Code,
            r => new Ticket("ext:" + r.ExternalRef, r.Code, r.Status, r.ValidDays, r.GateGroups), StringComparer.Ordinal);
        var lanes = laneSpecs.Select(ParseLane).ToDictionary(l => l.LaneId, StringComparer.Ordinal);
        if (lanes.Count == 0)
        {
            throw new ArgumentException("En az bir --lane <hat>=<kapı-grubu>:<entry|exit> gerekli.");
        }

        var mode = Enum.Parse<ReentryMode>(reentry, ignoreCase: true);
        var policy = new ExhibitionPolicy("replay", zone,
            days.SelectMany(d => d.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Select(d => DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture)).ToHashSet(),
            mode, TimeSpan.FromSeconds(8));
        var ours = ShadowReplay.Run(byCode, lanes, policy, legacy, out var skipped);
        var report = ShadowCompare.Compare(legacy, ours, TimeSpan.Zero, "Gölge karşılaştırması: geriye dönük tekrar",
            $"Geriye dönük tekrar (anlık karar veya hız kanıtı değildir), tekrar giriş modu {mode}",
            [
                $"Bilet listesi: {byCode.Count} bilet ({Path.GetFileName(ticketsPath)}). Listenin hangi ana ait olduğu ayrıca kayıt altına alınmalı.",
                "Durum, eski sistemde gerçekleşen kabullerle güncellendi; bizim kararımız durumu değiştirmedi (Master 19.1 adım 7).",
                "Sensör bilgisi yok: bütün geçişler tahmini sayıldı.",
                .. errors.Select(e => "Okunamayan satır: " + e),
                .. skipped,
            ]);
        return Write(report, outPath, jsonPath, o);
    }

    /// <summary>shadow compare: gölge kutusunun kayıtlarını (edge.db) eski sistemle eşler.</summary>
    public static int Compare(string legacyPath, string edgeDb, IReadOnlyList<string> maps, string tz, int windowMs, string? outPath,
        string? jsonPath, TextWriter o)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(tz);
        var (legacy, errors) = LegacyLogImport.Parse(File.ReadAllText(legacyPath), zone, Map(maps));
        var ours = new List<ShadowDecision>();
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = edgeDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT lane_id, request_id, code_hash, outcome, reason, created_ms FROM attempts ORDER BY created_ms";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                ours.Add(new ShadowDecision(DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(5)), r.GetString(0), r.GetString(2),
                    Enum.Parse<Outcome>(r.GetString(3)), Enum.TryParse<Reason>(r.GetString(4), out var reason) ? reason : Reason.UnknownCredential,
                    r.GetString(1)));
            }
        }

        var report = ShadowCompare.Compare(legacy, ours, TimeSpan.FromMilliseconds(windowMs), "Gölge karşılaştırması: canlı kopya akışı",
            "Gölge kutusunun kayıtları ile eski sistemin dışa aktarımı",
            [
                $"Bizim kayıtlar: {ours.Count} deneme ({Path.GetFileName(edgeDb)}).",
                "Gölge hatları kapı komutu göndermez ve kendi iznini geçiş saymaz (LaneOptions.Shadow).",
                "Kutu ile eski sistemin saatleri arasındaki fark eşleme penceresinden büyükse kayıtlar eşleşmez; önce saatleri karşılaştırın.",
                .. errors.Select(e => "Okunamayan satır: " + e),
            ]);
        return Write(report, outPath, jsonPath, o);
    }

    private static int Write(ShadowReport report, string? outPath, string? jsonPath, TextWriter o)
    {
        var md = report.ToMarkdown();
        if (outPath is null)
        {
            o.Write(md);
        }
        else
        {
            File.WriteAllText(outPath, md, new UTF8Encoding(false));
            o.WriteLine($"Rapor: {outPath}");
        }

        if (jsonPath is not null)
        {
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(new
            {
                report.Title,
                report.Mode,
                report.LegacyTotal,
                report.Matched,
                report.Comparable,
                report.Agreeing,
                report.Coverage,
                report.Agreement,
                cells = report.Cells.ToDictionary(k => k.Key.ToString(), k => k.Value),
                rows = report.Rows.Select(r => new
                {
                    cell = r.Cell.ToString(), line = r.Legacy.Line, at = r.Legacy.At, lane = r.Legacy.LaneId, codeHash = r.Legacy.CodeHash,
                    legacy = r.Legacy.Verdict.ToString(), legacyReason = r.Legacy.Reason, txn = r.Legacy.TxnId,
                    ours = r.Ours?.Outcome.ToString(), ourReason = r.Ours?.Reason.ToString(), r.Note,
                }),
                oursOnly = report.OursOnly.Count,
                report.Assumptions,
            }, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), new UTF8Encoding(false));
        }

        o.WriteLine($"Kapsam %{report.Coverage * 100:0.00}, uyum %{report.Agreement * 100:0.00}, " +
            $"yanlış ret adayı {report.Cells[DiffCell.FalseRejectCandidate]}, yanlış kabul adayı {report.Cells[DiffCell.FalseAcceptCandidate]}");
        return 0;
    }

    private static Dictionary<string, string> Map(IReadOnlyList<string> maps) =>
        maps.Select(m => m.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.Ordinal);

    /// <summary>G1=main:entry</summary>
    private static Lane ParseLane(string spec)
    {
        var p = spec.Split('=', 2);
        var q = p.Length == 2 ? p[1].Split(':', 2) : [];
        if (q.Length != 2)
        {
            throw new ArgumentException($"Hat tanımı '{spec}' biçimi <hat>=<kapı-grubu>:<entry|exit> olmalı.");
        }

        return new Lane(p[0].Trim(), q[0].Trim(), Enum.Parse<Direction>(q[1].Trim(), ignoreCase: true), SensorProfile.None);
    }
}
