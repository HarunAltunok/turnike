using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Turnike.Core;

public enum IssueSeverity
{
    Warning,
    Error,
}

/// <summary>İçe aktarma önizlemesindeki tek bir bulgu. Satır numarası başlık dahil 1 tabanlıdır.</summary>
public sealed record ImportIssue(int Line, IssueSeverity Severity, string Code, string Message);

/// <summary>Dosyadan okunmuş, henüz iç kimliği atanmamış bilet satırı.</summary>
public sealed record ParsedTicketRow(
    int Line,
    string ExternalRef,
    string Code,
    TicketStatus Status,
    IReadOnlySet<DateOnly> ValidDays,
    IReadOnlySet<string> GateGroups);

public sealed record ImportPreview(IReadOnlyList<ParsedTicketRow> Rows, IReadOnlyList<ImportIssue> Issues, int DataLines)
{
    /// <summary>Kaynak biçim ("csv" veya "xlsx"); yayımlanan sürümün kökeni olarak saklanır.</summary>
    public string Format { get; init; } = "csv";

    public int ErrorCount => Issues.Count(i => i.Severity == IssueSeverity.Error);

    public int WarningCount => Issues.Count(i => i.Severity == IssueSeverity.Warning);

    /// <summary>Kritik hata varsa çalışan liste korunur, yeni liste etkinleştirilmez (Master 13.1 adım 4).</summary>
    public bool CanActivate => ErrorCount == 0 && Rows.Count > 0;
}

/// <summary>
/// CSV bilet listesi okuyucu. Her hücre metin olarak alınır; baştaki sıfırlar, harf büyüklüğü ve iç boşluklar
/// korunur. Sayıya çevirme, kırpma veya karakter birleştirme yapılmaz (Master 7.2). Excel'in bozduğu
/// değerler uydurulmaz, hata olarak bildirilir (Master 13.1 adım 3).
/// </summary>
public static partial class CsvTicketImport
{
    private static readonly string[] CodeHeaders = ["code", "qr", "kod", "qr_code", "barcode"];
    private static readonly string[] RefHeaders = ["ticket_ref", "ref", "bilet_no", "external_ref", "ticket_no"];
    private static readonly string[] DaysHeaders = ["valid_days", "days", "gunler", "günler"];
    private static readonly string[] GroupsHeaders = ["gate_groups", "groups", "kapi_gruplari", "kapı_grupları"];
    private static readonly string[] StatusHeaders = ["status", "durum"];

    public static ImportPreview Parse(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var issues = new List<ImportIssue>();
        var rows = new List<ParsedTicketRow>();

        if (content.Length > 0 && content[0] == '﻿')
        {
            content = content[1..];
        }

        var records = ReadRecords(content, DetectDelimiter(content), issues);
        if (records.Count == 0)
        {
            issues.Add(new ImportIssue(1, IssueSeverity.Error, "EMPTY_FILE", "Dosya boş."));
            return new ImportPreview(rows, issues, 0);
        }

        var (headerLine, header) = records[0];
        var columns = header.Select(h => h.Trim().ToLowerInvariant()).ToArray();
        int codeIdx = Find(columns, CodeHeaders);
        int refIdx = Find(columns, RefHeaders);
        int daysIdx = Find(columns, DaysHeaders);
        int groupsIdx = Find(columns, GroupsHeaders);
        int statusIdx = Find(columns, StatusHeaders);
        if (codeIdx < 0)
        {
            issues.Add(new ImportIssue(headerLine, IssueSeverity.Error, "MISSING_CODE_COLUMN",
                "Başlıkta QR kod sütunu yok (beklenen: code, qr veya kod)."));
            return new ImportPreview(rows, issues, records.Count - 1);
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
            if (fields.Count != columns.Length)
            {
                issues.Add(new ImportIssue(line, IssueSeverity.Error, "FIELD_COUNT",
                    $"Satırda {fields.Count} alan var, başlıkta {columns.Length}."));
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

        return new ImportPreview(rows, issues, dataLines);
    }

    /// <summary>Hücre içi liste ayırıcıları: |, ; ve , (tırnaklı hücrede). Boş parçalar atlanır.</summary>
    private static IEnumerable<string> SplitList(string value) =>
        value.Split(['|', ';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static int Find(string[] columns, string[] names) =>
        Array.FindIndex(columns, c => names.Contains(c, StringComparer.Ordinal));

    /// <summary>Türkçe Excel genellikle ';' ile kaydeder. Ayırıcı başlık satırından seçilir.</summary>
    internal static char DetectDelimiter(string content)
    {
        var end = content.IndexOfAny(['\r', '\n']);
        var header = end < 0 ? content : content[..end];
        if (header.Contains('\t'))
        {
            return '\t';
        }

        return header.Count(c => c == ';') > header.Count(c => c == ',') ? ';' : ',';
    }

    /// <summary>RFC 4180 okuyucu: tırnaklı alan, "" kaçışı, alan içinde satır sonu. Her kayıt başladığı satırla döner.</summary>
    internal static List<(int Line, List<string> Fields)> ReadRecords(string content, char delimiter, List<ImportIssue> issues)
    {
        var records = new List<(int, List<string>)>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var line = 1;
        var recordLine = 1;
        var inQuotes = false;
        var fieldWasQuoted = false;
        var i = 0;

        void EndField()
        {
            fields.Add(field.ToString());
            field.Clear();
            fieldWasQuoted = false;
        }

        void EndRecord()
        {
            EndField();
            records.Add((recordLine, fields));
            fields = [];
        }

        while (i < content.Length)
        {
            var c = content[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < content.Length && content[i + 1] == '"')
                    {
                        field.Append('"');
                        i += 2;
                        continue;
                    }

                    inQuotes = false;
                    i++;
                    continue;
                }

                if (c == '\n')
                {
                    line++;
                }

                field.Append(c);
                i++;
                continue;
            }

            if (c == '"' && field.Length == 0 && !fieldWasQuoted)
            {
                inQuotes = true;
                fieldWasQuoted = true;
                i++;
                continue;
            }

            if (c == delimiter)
            {
                EndField();
                i++;
                continue;
            }

            if (c == '\r' || c == '\n')
            {
                EndRecord();
                if (c == '\r' && i + 1 < content.Length && content[i + 1] == '\n')
                {
                    i++;
                }

                i++;
                line++;
                recordLine = line;
                continue;
            }

            if (fieldWasQuoted)
            {
                issues.Add(new ImportIssue(line, IssueSeverity.Error, "QUOTE_FORMAT", "Kapanış tırnağından sonra beklenmeyen karakter."));
            }

            field.Append(c);
            i++;
        }

        if (inQuotes)
        {
            issues.Add(new ImportIssue(recordLine, IssueSeverity.Error, "UNTERMINATED_QUOTE", "Tırnak kapanmamış."));
        }

        if (field.Length > 0 || fields.Count > 0 || fieldWasQuoted)
        {
            EndRecord();
        }

        return records;
    }

    [GeneratedRegex(@"^[0-9](?:[.,][0-9]+)?[eE]\+?[0-9]+$")]
    private static partial Regex ScientificNotation();

    [GeneratedRegex(@"^[0-9]+\.0$")]
    private static partial Regex DecimalZeroSuffix();
}
