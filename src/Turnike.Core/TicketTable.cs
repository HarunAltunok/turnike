using System.Globalization;
using System.Text.RegularExpressions;

namespace Turnike.Core;

/// <summary>
/// Biçimden bağımsız bilet tablosu doğrulaması (CSV ve xlsx aynı kuralları paylaşır, Master 13.1).
/// İlk kayıt başlıktır. Her hücre metindir; kırpma, sayıya çevirme veya tahmin yapılmaz.
/// </summary>
public static partial class TicketTable
{
    private static readonly string[] CodeHeaders = ["code", "qr", "kod", "qr_code", "barcode"];
    private static readonly string[] RefHeaders = ["ticket_ref", "ref", "bilet_no", "external_ref", "ticket_no"];
    private static readonly string[] DaysHeaders = ["valid_days", "days", "gunler", "günler"];
    private static readonly string[] GroupsHeaders = ["gate_groups", "groups", "kapi_gruplari", "kapı_grupları"];
    private static readonly string[] StatusHeaders = ["status", "durum"];

    /// <summary>Başlıktaki sütun adlarından kod, gün vb. sütunlarının konumu (xlsx okuyucusu hücre yorumu için kullanır).</summary>
    public static (int Code, int Ref, int Days, int Groups, int Status) Columns(IReadOnlyList<string> header)
    {
        var columns = header.Select(h => h.Trim().ToLowerInvariant()).ToArray();
        return (Find(columns, CodeHeaders), Find(columns, RefHeaders), Find(columns, DaysHeaders), Find(columns, GroupsHeaders), Find(columns, StatusHeaders));
    }

    /// <summary>Kayıtlardan önizleme üretir. <paramref name="issues"/> okuyucunun bulduklarını taşır ve tamamlanır.</summary>
    public static ImportPreview Build(IReadOnlyList<(int Line, IReadOnlyList<string> Fields)> records, List<ImportIssue> issues, string format)
    {
        var rows = new List<ParsedTicketRow>();
        if (records.Count == 0)
        {
            issues.Add(new ImportIssue(1, IssueSeverity.Error, "EMPTY_FILE", "Dosya boş."));
            return new ImportPreview([], issues, 0) { Format = format };
        }

        var (headerLine, header) = records[0];
        var columnCount = header.Count;
        var (codeIdx, refIdx, daysIdx, groupsIdx, statusIdx) = Columns(header);
        if (codeIdx < 0)
        {
            issues.Add(new ImportIssue(headerLine, IssueSeverity.Error, "MISSING_CODE_COLUMN",
                "Başlıkta QR kod sütunu yok (beklenen: code, qr veya kod)."));
            return new ImportPreview(rows, issues, records.Count - 1) { Format = format };
        }

        var seenCodes = new Dictionary<string, int>(StringComparer.Ordinal);
        var seenRefs = new Dictionary<string, int>(StringComparer.Ordinal);
        var dataLines = 0;

        foreach (var (line, fields) in records.Skip(1))
        {
            if (fields.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            dataLines++;
            if (fields.Count != columnCount)
            {
                issues.Add(new ImportIssue(line, IssueSeverity.Error, "FIELD_COUNT",
                    $"Satırda {fields.Count} alan var, başlıkta {columnCount}."));
                continue;
            }

            var rowOk = true;
            var code = fields[codeIdx];
            if (code.Length == 0)
            {
                issues.Add(new ImportIssue(line, IssueSeverity.Error, "EMPTY_CODE", "QR kodu boş."));
                continue;
            }

            if (ScientificNotation().IsMatch(code))
            {
                issues.Add(new ImportIssue(line, IssueSeverity.Error, "EXCEL_SCIENTIFIC",
                    $"'{code}' bilimsel gösterime dönüşmüş. Kaynaktan metin biçiminde yeniden isteyin."));
                rowOk = false;
            }
            else if (DecimalZeroSuffix().IsMatch(code))
            {
                issues.Add(new ImportIssue(line, IssueSeverity.Warning, "POSSIBLE_NUMERIC_CONVERSION",
                    $"'{code}' sayıya çevrilmiş olabilir (.0 eki)."));
            }

            if (code != code.Trim())
            {
                issues.Add(new ImportIssue(line, IssueSeverity.Warning, "SURROUNDING_WHITESPACE",
                    "Kodun başında veya sonunda boşluk var. Değer olduğu gibi korundu."));
            }

            if (code.Any(char.IsControl))
            {
                issues.Add(new ImportIssue(line, IssueSeverity.Error, "CONTROL_CHARACTER", "Kodda kontrol karakteri var."));
                rowOk = false;
            }

            var extRef = refIdx >= 0 && fields[refIdx].Length > 0 ? fields[refIdx] : code;

            if (seenCodes.TryGetValue(code, out var firstCodeLine))
            {
                issues.Add(new ImportIssue(line, IssueSeverity.Error, "DUPLICATE_CODE",
                    $"Aynı QR kodu {firstCodeLine}. satırda da var."));
                rowOk = false;
            }
            else
            {
                seenCodes[code] = line;
            }

            if (seenRefs.TryGetValue(extRef, out var firstRefLine))
            {
                issues.Add(new ImportIssue(line, IssueSeverity.Error, "DUPLICATE_REF",
                    $"Aynı bilet referansı {firstRefLine}. satırda da var."));
                rowOk = false;
            }
            else
            {
                seenRefs[extRef] = line;
            }

            var status = TicketStatus.Active;
            if (statusIdx >= 0)
            {
                var raw = fields[statusIdx].Trim().ToLowerInvariant();
                switch (raw)
                {
                    case "" or "active" or "aktif" or "valid" or "gecerli" or "geçerli":
                        break;
                    case "revoked" or "cancelled" or "canceled" or "iptal":
                        status = TicketStatus.Revoked;
                        break;
                    default:
                        issues.Add(new ImportIssue(line, IssueSeverity.Error, "BAD_STATUS", $"Bilinmeyen durum '{fields[statusIdx]}'."));
                        rowOk = false;
                        break;
                }
            }

            var days = new HashSet<DateOnly>();
            if (daysIdx >= 0)
            {
                foreach (var part in SplitList(fields[daysIdx]))
                {
                    if (DateOnly.TryParseExact(part, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                    {
                        days.Add(d);
                    }
                    else
                    {
                        issues.Add(new ImportIssue(line, IssueSeverity.Error, "BAD_DAY", $"'{part}' YYYY-AA-GG biçiminde değil."));
                        rowOk = false;
                    }
                }
            }

            var groups = new HashSet<string>(StringComparer.Ordinal);
            if (groupsIdx >= 0)
            {
                foreach (var part in SplitList(fields[groupsIdx]))
                {
                    groups.Add(part);
                }
            }

            if (rowOk)
            {
                rows.Add(new ParsedTicketRow(line, extRef, code, status, days, groups));
            }
        }

        if (dataLines == 0)
        {
            issues.Add(new ImportIssue(headerLine, IssueSeverity.Error, "NO_ROWS", "Başlıktan sonra bilet satırı yok."));
        }

        return new ImportPreview(rows, issues, dataLines) { Format = format };
    }

    /// <summary>Hücre içi liste ayırıcıları: |, ; ve , (tırnaklı hücrede). Boş parçalar atlanır.</summary>
    private static IEnumerable<string> SplitList(string value) =>
        value.Split(['|', ';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static int Find(string[] columns, string[] names) =>
        Array.FindIndex(columns, c => names.Contains(c, StringComparer.Ordinal));

    [GeneratedRegex(@"^[0-9](?:[.,][0-9]+)?[eE]\+?[0-9]+$")]
    private static partial Regex ScientificNotation();

    [GeneratedRegex(@"^[0-9]+\.0$")]
    private static partial Regex DecimalZeroSuffix();
}
