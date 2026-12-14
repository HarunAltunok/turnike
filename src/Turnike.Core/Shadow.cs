using System.Globalization;
using System.Text;

namespace Turnike.Core;

/// <summary>Eski sistemin kararı. Bilinmiyor: kayıt var ama karar okunamadı veya kaydedilmemiş.</summary>
public enum LegacyVerdict
{
    Accept,
    Reject,
    Unknown,
}

/// <summary>Eski sistem dışa aktarımındaki bir deneme (Master 19.1 adım 2). Ham kod rapora yazılmaz; yalnız özeti.</summary>
public sealed record LegacyAttempt(int Line, DateTimeOffset At, string LaneId, string? Code, LegacyVerdict Verdict, string? Reason, string? TxnId)
{
    public string? CodeHash => Code is null ? null : Turnike.Core.CodeHash.Of(Code);
}

/// <summary>Bizim motorun kararı (gölge kutusunun deneme kaydı veya geriye dönük tekrar).</summary>
public sealed record ShadowDecision(DateTimeOffset At, string LaneId, string CodeHash, Outcome Outcome, Reason Reason, string? TxnId);

/// <summary>Karar farkı raporunun hücreleri (Master 19.2).</summary>
public enum DiffCell
{
    /// <summary>Kabul / Kabul: uyum. Fiziksel geçiş ayrıca doğrulanır.</summary>
    BothAccept,

    /// <summary>Kabul / Ret: yanlış ret adayı (eksik bilet, geç iptal, gün, yön, içeride durumu).</summary>
    FalseRejectCandidate,

    /// <summary>Ret / Kabul: yanlış kabul adayı (yetki, iptal, eski liste, eski sistemin farklı kuralı).</summary>
    FalseAcceptCandidate,

    /// <summary>Ret / Ret: gerekçeler ayrıca karşılaştırılır.</summary>
    BothReject,

    /// <summary>Eski karar bilinmiyor: kaybolan olay, gözlenemeyen karar.</summary>
    LegacyUnknown,

    /// <summary>Eski denemenin bizde karşılığı yok: zaman aşımı, kapsam veya veri hatası.</summary>
    NoResult,

    /// <summary>Birden çok aday: zorla eşlenmez (Master 19.1 adım 5).</summary>
    Ambiguous,
}

public sealed record DiffRow(DiffCell Cell, LegacyAttempt Legacy, ShadowDecision? Ours, string Note);

public sealed record ShadowReport(
    string Title,
    string Mode,
    int LegacyTotal,
    int Matched,
    int Comparable,
    int Agreeing,
    IReadOnlyDictionary<DiffCell, int> Cells,
    IReadOnlyList<DiffRow> Rows,
    IReadOnlyList<ShadowDecision> OursOnly,
    IReadOnlyList<string> Assumptions)
{
    /// <summary>Güvenle eşleşen kayıtların kapsamdaki eski denemelere oranı.</summary>
    public double Coverage => LegacyTotal == 0 ? 0 : (double)Matched / LegacyTotal;

    /// <summary>Karşılaştırılabilir eşleşmeler (eski karar biliniyor) içinde aynı karar oranı.</summary>
    public double Agreement => Comparable == 0 ? 0 : (double)Agreeing / Comparable;

    /// <summary>İnsan okuması için rapor. Ham QR yazılmaz (KVKK); yalnız kısa özet ve satır numarası.</summary>
    public string ToMarkdown(int maxRows = 200)
    {
        var tr = CultureInfo.GetCultureInfo("tr-TR");
        var sb = new StringBuilder();
        sb.AppendLine($"# {Title}").AppendLine();
        sb.AppendLine($"Yöntem: {Mode}").AppendLine();
        sb.AppendLine("| Ölçü | Değer |").AppendLine("|---|---|");
        sb.AppendLine($"| Eski sistemdeki deneme | {LegacyTotal} |");
        sb.AppendLine($"| Güvenle eşleşen | {Matched} (kapsam %{(Coverage * 100).ToString("0.00", tr)}) |");
        sb.AppendLine($"| Karşılaştırılabilir (eski karar biliniyor) | {Comparable} |");
        sb.AppendLine($"| Aynı karar | {Agreeing} (uyum %{(Agreement * 100).ToString("0.00", tr)}) |");
        sb.AppendLine($"| Yalnız bizde olan karar | {OursOnly.Count} |").AppendLine();
        sb.AppendLine("| Eski | Bizim | Sayı | İncelenecek |").AppendLine("|---|---|---|---|");
        foreach (var (cell, legacy, ours, hint) in CellRows)
        {
            sb.AppendLine($"| {legacy} | {ours} | {Cells.GetValueOrDefault(cell)} | {hint} |");
        }

        sb.AppendLine();
        var diffs = Rows.Where(r => r.Cell is not (DiffCell.BothAccept or DiffCell.BothReject) || r.Note.Length > 0).ToList();
        sb.AppendLine($"## Farklar ve eşleşmeyenler ({diffs.Count})").AppendLine();
        if (diffs.Count == 0)
        {
            sb.AppendLine("Yok.").AppendLine();
        }
        else
        {
            sb.AppendLine("| Satır | Zaman | Hat | Kod özeti | Eski | Bizim | Not |").AppendLine("|---|---|---|---|---|---|---|");
            foreach (var r in diffs.Take(maxRows))
            {
                var ours = r.Ours is null ? "yok" : $"{r.Ours.Outcome} / {r.Ours.Reason}";
                sb.AppendLine($"| {r.Legacy.Line} | {r.Legacy.At:yyyy-MM-dd HH:mm:ss} | {r.Legacy.LaneId} | {r.Legacy.CodeHash ?? "-"} | " +
                    $"{r.Legacy.Verdict}{(r.Legacy.Reason is null ? "" : " / " + r.Legacy.Reason)} | {ours} | {r.Note} |");
            }

            if (diffs.Count > maxRows)
            {
                sb.AppendLine().AppendLine($"İlk {maxRows} satır gösterildi; tamamı JSON çıktısında.");
            }

            sb.AppendLine();
        }

        sb.AppendLine("## Varsayımlar ve sınırlar").AppendLine();
        foreach (var a in Assumptions)
        {
            sb.AppendLine($"- {a}");
        }

        sb.AppendLine("- Eski sistem her durumda doğru kabul edilmez; fark yetkili kural ve kaynak kanıtıyla incelenir (Master 19.2).");
        return sb.ToString();
    }

    private static readonly (DiffCell Cell, string Legacy, string Ours, string Hint)[] CellRows =
    [
        (DiffCell.BothAccept, "Kabul", "Kabul", "Uyum; fiziksel geçiş ayrıca doğrulanır"),
        (DiffCell.FalseRejectCandidate, "Kabul", "Ret", "Yanlış ret adayı: eksik bilet, geç iptal, gün, yön, içeride durumu"),
        (DiffCell.FalseAcceptCandidate, "Ret", "Kabul", "Yanlış kabul adayı: yetki, iptal, eski liste, farklı kural"),
        (DiffCell.BothReject, "Ret", "Ret", "Aynı gerekçe mi?"),
        (DiffCell.LegacyUnknown, "Bilinmiyor", "Herhangi", "Kaybolan olay, gözlenemeyen karar"),
        (DiffCell.NoResult, "Herhangi", "Sonuç yok", "Zaman aşımı, kapsam veya veri hatası"),
        (DiffCell.Ambiguous, "Herhangi", "Birden çok aday", "Eşleme açığı; zorla eşlenmedi"),
    ];
}

/// <summary>
/// Gölge karşılaştırması (Master 19.1, 19.2). Önce ortak işlem kimliği; yoksa aynı hat + aynı kod özeti + zaman penceresi.
/// Pencerede birden çok aday varsa kayıt eşleşmemiş kalır. Bir karar en fazla bir eski denemeyle eşleşir.
/// </summary>
public static class ShadowCompare
{
    public static ShadowReport Compare(IReadOnlyList<LegacyAttempt> legacy, IReadOnlyList<ShadowDecision> ours, TimeSpan window, string title,
        string mode, IEnumerable<string>? assumptions = null)
    {
        var used = new bool[ours.Count];
        var byTxn = new Dictionary<string, int>(StringComparer.Ordinal);
        var dupTxn = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < ours.Count; i++)
        {
            if (ours[i].TxnId is { Length: > 0 } t && !byTxn.TryAdd(t, i))
            {
                dupTxn.Add(t);
            }
        }

        var byKey = ours.Select((d, i) => (d, i)).ToLookup(x => (x.d.LaneId, x.d.CodeHash));
        var rows = new List<DiffRow>(legacy.Count);
        foreach (var l in legacy.OrderBy(l => l.At).ThenBy(l => l.Line))
        {
            int? match = null;
            var note = "";
            if (l.TxnId is { Length: > 0 } txn && byTxn.TryGetValue(txn, out var ti))
            {
                if (dupTxn.Contains(txn))
                {
                    rows.Add(new DiffRow(DiffCell.Ambiguous, l, null, "İşlem kimliği bizde birden çok kez geçiyor"));
                    continue;
                }

                if (!used[ti])
                {
                    match = ti;
                }
            }
            else if (l.CodeHash is { } hash)
            {
                var candidates = byKey[(l.LaneId, hash)].Where(x => !used[x.i] && (x.d.At - l.At).Duration() <= window).ToList();
                if (candidates.Count > 1)
                {
                    rows.Add(new DiffRow(DiffCell.Ambiguous, l, null, $"{candidates.Count} aday ±{window.TotalSeconds:0.#} sn içinde"));
                    continue;
                }

                if (candidates.Count == 1)
                {
                    match = candidates[0].i;
                }
            }
            else
            {
                note = "Eski kayıtta kod da işlem kimliği de yok";
            }

            if (match is not { } m)
            {
                rows.Add(new DiffRow(DiffCell.NoResult, l, null, note.Length > 0 ? note : "Bizde karşılık bulunamadı"));
                continue;
            }

            used[m] = true;
            var d = ours[m];
            var ourAccept = d.Outcome == Outcome.Allow;
            var cell = l.Verdict switch
            {
                LegacyVerdict.Unknown => DiffCell.LegacyUnknown,
                LegacyVerdict.Accept => ourAccept ? DiffCell.BothAccept : DiffCell.FalseRejectCandidate,
                _ => ourAccept ? DiffCell.FalseAcceptCandidate : DiffCell.BothReject,
            };
            if (cell == DiffCell.BothReject && l.Reason is { Length: > 0 } lr && !SameReason(lr, d.Reason))
            {
                note = "Gerekçe farklı olabilir";
            }

            rows.Add(new DiffRow(cell, l, d, note));
        }

        var cells = Enum.GetValues<DiffCell>().ToDictionary(c => c, c => rows.Count(r => r.Cell == c));
        var matched = rows.Count(r => r.Ours is not null);
        var comparable = rows.Count(r => r.Ours is not null && r.Cell != DiffCell.LegacyUnknown);
        var agreeing = cells[DiffCell.BothAccept] + cells[DiffCell.BothReject];
        var oursOnly = ours.Where((_, i) => !used[i]).ToList();
        return new ShadowReport(title, mode, legacy.Count, matched, comparable, agreeing, cells, rows, oursOnly,
            [$"Eşleme penceresi ±{window.TotalSeconds:0.#} sn; önce işlem kimliği, yoksa hat + kod özeti.", .. assumptions ?? []]);
    }

    /// <summary>Eski sistemin serbest metin gerekçesini bizim sözlüğe kaba eşler; eşlenemezse "farklı olabilir" notu düşer.</summary>
    private static bool SameReason(string legacy, Reason ours)
    {
        var l = legacy.ToLowerInvariant();
        return ours switch
        {
            Reason.UnknownCredential => l.Contains("bulunamad", StringComparison.Ordinal) || l.Contains("unknown", StringComparison.Ordinal)
                || l.Contains("geçersiz", StringComparison.Ordinal) || l.Contains("invalid", StringComparison.Ordinal),
            Reason.Revoked => l.Contains("iptal", StringComparison.Ordinal) || l.Contains("revok", StringComparison.Ordinal) || l.Contains("cancel", StringComparison.Ordinal),
            Reason.OutsideValidity => l.Contains("gün", StringComparison.Ordinal) || l.Contains("tarih", StringComparison.Ordinal)
                || l.Contains("day", StringComparison.Ordinal) || l.Contains("date", StringComparison.Ordinal),
            Reason.AlreadyInside => l.Contains("içeride", StringComparison.Ordinal) || l.Contains("inside", StringComparison.Ordinal)
                || l.Contains("passback", StringComparison.Ordinal) || l.Contains("kullanıl", StringComparison.Ordinal) || l.Contains("used", StringComparison.Ordinal),
            Reason.WrongGateGroup => l.Contains("kapı", StringComparison.Ordinal) || l.Contains("gate", StringComparison.Ordinal) || l.Contains("zone", StringComparison.Ordinal),
            _ => false,
        };
    }
}

/// <summary>
/// Geriye dönük tekrar (Master 19.1 adım 9): eski sistemin denemeleri zaman sırasıyla bizim çekirdekten geçirilir.
/// Bizim izin gerçek geçiş sayılmaz; durum eski sistemde gerçekleşen kabullerle güncellenir (adım 7). Anlık karar veya
/// mekanik hız kanıtı değildir.
/// </summary>
public static class ShadowReplay
{
    public static IReadOnlyList<ShadowDecision> Run(IReadOnlyDictionary<string, Ticket> byCode, IReadOnlyDictionary<string, Lane> lanes,
        ExhibitionPolicy policy, IReadOnlyList<LegacyAttempt> legacy, out List<string> skipped)
    {
        skipped = [];
        var states = new Dictionary<string, TicketState>(StringComparer.Ordinal);
        var result = new List<ShadowDecision>();
        var seq = 0;
        foreach (var l in legacy.OrderBy(l => l.At).ThenBy(l => l.Line))
        {
            if (l.Code is null)
            {
                skipped.Add($"Satır {l.Line}: kod yok, tekrar edilemedi.");
                continue;
            }

            if (!lanes.TryGetValue(l.LaneId, out var lane))
            {
                skipped.Add($"Satır {l.Line}: '{l.LaneId}' hattı tanımlı değil.");
                continue;
            }

            var ticket = byCode.GetValueOrDefault(l.Code);
            var state = ticket is null ? TicketState.Initial : states.GetValueOrDefault(ticket.TicketId, TicketState.Initial);
            var d = DecisionEngine.Evaluate(new ScanInput(ticket, lane, policy, state, l.At, $"replay-{++seq}"));
            result.Add(new ShadowDecision(l.At, l.LaneId, CodeHash.Of(l.Code), d.Outcome, d.Reason, l.Line.ToString(CultureInfo.InvariantCulture)));

            // Gözlenen durum: eski sistem kabul ettiyse kişi geçti varsayılır (tahmini kanıt). Bizim kararımız durumu değiştirmez.
            if (ticket is not null && l.Verdict == LegacyVerdict.Accept)
            {
                states[ticket.TicketId] = lane.Direction == Direction.Entry
                    ? state with { Presence = Presence.Inside, Evidence = Evidence.Estimated, Pending = null, EstimatedEntries = state.EstimatedEntries + 1, Revision = state.Revision + 1 }
                    : state with { Presence = Presence.Outside, Evidence = Evidence.Estimated, Pending = null, EstimatedExits = state.EstimatedExits + 1, Revision = state.Revision + 1 };
            }
        }

        return result;
    }
}

/// <summary>
/// Eski sistem dışa aktarımı (CSV, ; veya , ayırıcı, başlıklı). Sütunlar: zaman, hat/kapı, kod, karar; isteğe bağlı gerekçe
/// ve işlem kimliği. Saat dilimi bilgisi olmayan zaman etkinliğin yerel saati sayılır.
/// </summary>
public static class LegacyLogImport
{
    private static readonly string[] TimeHeaders = ["time", "timestamp", "zaman", "tarih", "datetime", "at"];
    private static readonly string[] LaneHeaders = ["lane", "gate", "kapi", "kapı", "reader", "okuyucu", "device", "cihaz"];
    private static readonly string[] CodeHeaders = ["code", "qr", "kod", "barcode", "ticket"];
    private static readonly string[] VerdictHeaders = ["decision", "result", "karar", "sonuc", "sonuç", "status", "durum"];
    private static readonly string[] ReasonHeaders = ["reason", "gerekce", "gerekçe", "message", "mesaj", "detail"];
    private static readonly string[] TxnHeaders = ["txn", "transaction", "transaction_id", "islem", "işlem", "request_id", "id"];

    public static (List<LegacyAttempt> Rows, List<string> Errors) Parse(string csv, TimeZoneInfo zone, IReadOnlyDictionary<string, string>? laneMap = null)
    {
        var rows = new List<LegacyAttempt>();
        var errors = new List<string>();
        var issues = new List<ImportIssue>();
        var records = CsvTicketImport.ReadRecords(csv, CsvTicketImport.DetectDelimiter(csv), issues);
        errors.AddRange(issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => $"Satır {i.Line}: {i.Message}"));
        if (records.Count == 0)
        {
            errors.Add("Dosya boş.");
            return (rows, errors);
        }

        var header = records[0].Fields.Select(h => h.Trim().ToLowerInvariant()).ToArray();
        int Find(string[] names) => Array.FindIndex(header, h => names.Contains(h, StringComparer.Ordinal));
        var (ti, li, ci, vi, ri, xi) = (Find(TimeHeaders), Find(LaneHeaders), Find(CodeHeaders), Find(VerdictHeaders), Find(ReasonHeaders), Find(TxnHeaders));
        if (ti < 0 || li < 0 || vi < 0 || (ci < 0 && xi < 0))
        {
            errors.Add("Başlıkta zaman, hat/kapı, karar ve kod (veya işlem kimliği) sütunları gerekli.");
            return (rows, errors);
        }

        foreach (var (line, f) in records.Skip(1))
        {
            if (f.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            if (f.Count != header.Length)
            {
                errors.Add($"Satır {line}: alan sayısı başlıkla uyuşmuyor.");
                continue;
            }

            if (!TryTime(f[ti].Trim(), zone, out var at))
            {
                errors.Add($"Satır {line}: zaman okunamadı ('{f[ti]}').");
                continue;
            }

            var lane = f[li].Trim();
            if (laneMap is not null && laneMap.TryGetValue(lane, out var mapped))
            {
                lane = mapped;
            }

            var verdict = f[vi].Trim().ToLowerInvariant() switch
            {
                "accept" or "accepted" or "allow" or "granted" or "ok" or "1" or "true" or "kabul" or "izin" or "gecti" or "geçti" or "evet" => LegacyVerdict.Accept,
                "reject" or "rejected" or "deny" or "denied" or "0" or "false" or "ret" or "red" or "reddedildi" or "hayir" or "hayır" => LegacyVerdict.Reject,
                _ => LegacyVerdict.Unknown,
            };
            rows.Add(new LegacyAttempt(line, at, lane, ci >= 0 && f[ci].Length > 0 ? f[ci] : null, verdict,
                ri >= 0 && f[ri].Trim().Length > 0 ? f[ri].Trim() : null, xi >= 0 && f[xi].Trim().Length > 0 ? f[xi].Trim() : null));
        }

        return (rows, errors);
    }

    private static bool TryTime(string s, TimeZoneInfo zone, out DateTimeOffset at)
    {
        // Açık ofset veya Z varsa o; yoksa etkinliğin yerel saati.
        if (s.Length > 0 && (s.EndsWith('Z') || s.LastIndexOfAny(['+', '-']) > 10)
            && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out at))
        {
            return true;
        }

        string[] formats = ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-dd'T'HH:mm:ss.fff", "dd.MM.yyyy HH:mm:ss", "dd/MM/yyyy HH:mm:ss"];
        if (DateTime.TryParseExact(s, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            at = new DateTimeOffset(local, zone.GetUtcOffset(local));
            return true;
        }

        at = default;
        return false;
    }
}
