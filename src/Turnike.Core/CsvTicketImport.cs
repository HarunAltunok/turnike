using System.Text;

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
public static class CsvTicketImport
{
    public static ImportPreview Parse(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var issues = new List<ImportIssue>();
        if (content.Length > 0 && content[0] == '\uFEFF')
        {
            content = content[1..];
        }

        var records = ReadRecords(content, DetectDelimiter(content), issues);
        return TicketTable.Build(records.Select(r => (r.Line, (IReadOnlyList<string>)r.Fields)).ToList(), issues, "csv");
    }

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
}
