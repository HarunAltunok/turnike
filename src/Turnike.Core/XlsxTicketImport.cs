using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace Turnike.Core;

/// <summary>
/// Excel (.xlsx) bilet listesi okuyucu (Master 13.1). Makro ve formül çalıştırılmaz: formül hücresinde Excel'in
/// kaydettiği son değer alınır ve uyarılır, değer yoksa hata verilir. Hücrelerin metin karşılığı kurallara göre
/// çıkarılır, sonra CSV ile aynı <see cref="TicketTable"/> doğrulamasından geçer.
/// <para>
/// Excel'in sayıya çevirdiği kodlar geri döndürülemeyebilir: kod sütununda sayı hücresi, yalnız sıfırlardan oluşan
/// bir hücre biçimi varsa (ör. "000000") ekranda görünen haliyle, tam sayı ve 15 haneden kısaysa uyarıyla kabul
/// edilir; ondalık veya 15 haneyi aşan sayı (Excel hassasiyeti) hata olur ve kaynaktan metin olarak istenir.
/// </para>
/// </summary>
public static class XlsxTicketImport
{
    /// <summary>Paket içindeki tek bir parçanın açılmış boyut sınırı (sıkıştırma bombasına karşı).</summary>
    public const long MaxCharactersInPart = 200_000_000;

    public const int MaxRows = 500_000;
    public const int MaxColumns = 64;

    private const string Format = "xlsx";

    /// <summary>Dosyanın xlsx (ZIP) olup olmadığını ilk baytlardan anlar.</summary>
    public static bool LooksLikeXlsx(ReadOnlySpan<byte> head) =>
        head.Length >= 4 && head[0] == (byte)'P' && head[1] == (byte)'K' && head[2] == 3 && head[3] == 4;

    public static ImportPreview Parse(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var issues = new List<ImportIssue>();
        if (!LooksLikeXlsx(content))
        {
            issues.Add(new ImportIssue(1, IssueSeverity.Error, "NOT_XLSX", "Dosya xlsx değil (eski .xls desteklenmez; CSV veya xlsx olarak kaydedin)."));
            return new ImportPreview([], issues, 0) { Format = Format };
        }

        try
        {
            using var stream = new MemoryStream(content, writable: false);
            using var doc = SpreadsheetDocument.Open(stream, false, new OpenSettings { MaxCharactersInPart = MaxCharactersInPart });
            if (doc.DocumentType == SpreadsheetDocumentType.MacroEnabledWorkbook || doc.WorkbookPart?.VbaProjectPart is not null)
            {
                issues.Add(new ImportIssue(1, IssueSeverity.Warning, "MACROS_IGNORED", "Dosyada makro var; makrolar çalıştırılmadı."));
            }

            var records = ReadFirstSheet(doc, issues);
            return TicketTable.Build(records, issues, Format);
        }
        catch (Exception e) when (e is OpenXmlPackageException or InvalidDataException or IOException or FileFormatException
            or InvalidOperationException or System.Xml.XmlException or ArgumentException)
        {
            issues.Add(new ImportIssue(1, IssueSeverity.Error, "XLSX_UNREADABLE", "xlsx dosyası okunamadı: " + e.Message));
            return new ImportPreview([], issues, 0) { Format = Format };
        }
    }

    private static List<(int Line, IReadOnlyList<string> Fields)> ReadFirstSheet(SpreadsheetDocument doc, List<ImportIssue> issues)
    {
        var wb = doc.WorkbookPart ?? throw new InvalidDataException("Çalışma kitabı yok.");
        var sheets = wb.Workbook?.Sheets?.Elements<Sheet>().ToList() ?? [];
        var visible = sheets.Where(s => s.State is null || s.State.Value == SheetStateValues.Visible).ToList();
        if (visible.Count == 0)
        {
            throw new InvalidDataException("Görünür çalışma sayfası yok.");
        }

        var sheet = visible[0];
        if (visible.Count > 1)
        {
            issues.Add(new ImportIssue(1, IssueSeverity.Warning, "MULTIPLE_SHEETS",
                $"Birden çok sayfa var; yalnız ilk görünür sayfa '{sheet.Name?.Value}' okundu."));
        }

        var part = (WorksheetPart)wb.GetPartById(sheet.Id!.Value!);
        var shared = wb.SharedStringTablePart?.SharedStringTable?.Elements<SharedStringItem>().Select(ItemText).ToArray() ?? [];
        var styles = new StyleInfo(wb.WorkbookStylesPart?.Stylesheet);
        var date1904 = wb.Workbook?.WorkbookProperties?.Date1904?.Value ?? false;

        var raw = new List<(int Row, SortedDictionary<int, Cell> Cells)>();
        using (var reader = OpenXmlReader.Create(part))
        {
            while (reader.Read())
            {
                if (reader.ElementType != typeof(Row) || !reader.IsStartElement)
                {
                    continue;
                }

                var row = (Row)reader.LoadCurrentElement()!;
                var rowNumber = row.RowIndex is { } ri ? checked((int)ri.Value) : (raw.Count == 0 ? 1 : raw[^1].Row + 1);
                if (raw.Count >= MaxRows)
                {
                    throw new InvalidDataException($"Sayfada {MaxRows} satırdan fazlası var.");
                }

                var cells = new SortedDictionary<int, Cell>();
                var next = 0;
                foreach (var cell in row.Elements<Cell>())
                {
                    var col = cell.CellReference?.Value is { } r ? ColumnIndex(r) : next;
                    if (col >= MaxColumns)
                    {
                        if (CellText(cell, shared, styles, date1904, false, false, out _) is { Length: > 0 })
                        {
                            throw new InvalidDataException($"Sayfada {MaxColumns} sütundan fazlası dolu.");
                        }

                        continue;
                    }

                    cells[col] = cell;
                    next = col + 1;
                }

                raw.Add((rowNumber, cells));
            }
        }

        // Başlık: ilk boş olmayan satır. Sütun anlamı başlıktan çözülür, sonra her hücre sütununa göre yorumlanır.
        var records = new List<(int Line, IReadOnlyList<string> Fields)>();
        var headerIndex = raw.FindIndex(r => r.Cells.Values.Any(c => CellText(c, shared, styles, date1904, false, false, out _).Length > 0));
        if (headerIndex < 0)
        {
            return records;
        }

        var (headerRow, headerCells) = raw[headerIndex];
        var width = headerCells.Keys.Max() + 1;
        var header = new string[width];
        for (var i = 0; i < width; i++)
        {
            header[i] = headerCells.TryGetValue(i, out var hc) ? CellText(hc, shared, styles, date1904, false, false, out _) : "";
        }

        // Sondaki boş başlık sütunları (biçimlendirilmiş ama boş hücreler) atılır.
        while (width > 0 && header[width - 1].Length == 0)
        {
            width--;
        }

        header = header[..width];
        records.Add((headerRow, header));
        var (codeCol, _, daysCol, _, _) = TicketTable.Columns(header);

        foreach (var (rowNumber, cells) in raw.Skip(headerIndex + 1))
        {
            // Başlığın dışında dolu hücre varsa satır geniş okunur; TicketTable alan sayısı hatası verir (CSV ile aynı).
            var filled = cells.Keys.Where(k => k >= width && CellText(cells[k], shared, styles, date1904, false, false, out _).Length > 0).ToList();
            var fields = new string[filled.Count > 0 ? filled.Max() + 1 : width];
            for (var i = 0; i < fields.Length; i++)
            {
                if (!cells.TryGetValue(i, out var cell))
                {
                    fields[i] = "";
                    continue;
                }

                fields[i] = CellText(cell, shared, styles, date1904, i == codeCol, i == daysCol, out var note);
                if (note is not null)
                {
                    issues.Add(new ImportIssue(rowNumber, note.Value.Severity, note.Value.Code, note.Value.Message));
                }
            }

            records.Add((rowNumber, fields));
        }

        return records;
    }

    private readonly record struct Note(IssueSeverity Severity, string Code, string Message);

    /// <summary>Hücrenin metin karşılığı. Formül çalıştırılmaz; kayıtlı son değer kullanılır.</summary>
    private static string CellText(Cell cell, string[] shared, StyleInfo styles, bool date1904, bool isCode, bool isDays, out Note? note)
    {
        note = null;
        var value = cell.CellValue?.Text;
        var hasFormula = cell.CellFormula is not null;
        var type = cell.DataType?.Value;
        string text;

        if (type == CellValues.InlineString)
        {
            text = cell.InlineString is { } inl ? ItemText(inl) : "";
        }
        else if (value is null)
        {
            if (hasFormula)
            {
                note = new Note(IssueSeverity.Error, "FORMULA_WITHOUT_VALUE",
                    "Formül hücresinde kayıtlı değer yok (formüller çalıştırılmaz). Değer olarak yapıştırıp kaydedin.");
            }

            return "";
        }
        else if (type == CellValues.SharedString)
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var idx) || idx < 0 || idx >= shared.Length)
            {
                throw new InvalidDataException("Paylaşılan metin dizini geçersiz.");
            }

            text = shared[idx];
        }
        else if (type == CellValues.String)
        {
            text = value;
        }
        else if (type == CellValues.Boolean)
        {
            text = value == "1" ? "TRUE" : "FALSE";
        }
        else if (type == CellValues.Error)
        {
            note = new Note(IssueSeverity.Error, "EXCEL_ERROR_CELL", $"Hücrede Excel hatası var ({value}).");
            return "";
        }
        else if (type == CellValues.Date)
        {
            // ISO 8601 tarih hücresi (Strict biçim).
            text = DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : value;
        }
        else
        {
            text = NumberText(value, styles.Format(cell.StyleIndex?.Value), date1904, isCode, isDays, out note);
        }

        if (hasFormula && note is null && text.Length > 0)
        {
            note = new Note(IssueSeverity.Warning, "FORMULA_VALUE_USED", "Formül çalıştırılmadı; Excel'in kayıtlı son değeri kullanıldı.");
        }

        return text;
    }

    private static string NumberText(string value, NumberFormat format, bool date1904, bool isCode, bool isDays, out Note? note)
    {
        note = null;
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            throw new InvalidDataException($"Sayı hücresi okunamadı: '{value}'.");
        }

        if (isDays || (format.IsDate && !isCode))
        {
            if (number >= 1 && number < 2_958_466 && Math.Floor(number) == number)
            {
                var date = DateTime.FromOADate(number + (date1904 ? 1462 : 0));
                return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }

            if (isDays)
            {
                note = new Note(IssueSeverity.Error, "BAD_DAY", $"'{value}' tarih olarak yorumlanamadı.");
                return "";
            }
        }

        var integral = Math.Floor(number) == number && Math.Abs(number) < 1e15;
        if (isCode)
        {
            if (!integral)
            {
                note = new Note(IssueSeverity.Error, "EXCEL_PRECISION",
                    $"QR kodu sayıya çevrilmiş ve hassasiyet kaybolmuş olabilir ('{value}'). Kaynaktan metin biçiminde isteyin.");
                return "";
            }

            var digits = ((long)number).ToString(CultureInfo.InvariantCulture);
            if (format.ZeroPadWidth > digits.Length && number >= 0)
            {
                // Hücre biçimi "000000" gibi: ekranda görünen değer sıfırlarla doldurulmuş haldir.
                note = new Note(IssueSeverity.Warning, "EXCEL_NUMERIC_CODE_PADDED",
                    $"QR kodu sayı olarak saklanmış; hücre biçimine göre '{digits.PadLeft(format.ZeroPadWidth, '0')}' okundu. Kaynağı metin olarak kaydedin.");
                return digits.PadLeft(format.ZeroPadWidth, '0');
            }

            note = new Note(IssueSeverity.Warning, "EXCEL_NUMERIC_CODE",
                $"QR kodu sayı olarak saklanmış ('{digits}'); baştaki sıfırlar kaybolmuş olabilir. Kaynakla karşılaştırın.");
            return digits;
        }

        return integral
            ? ((long)number).ToString(CultureInfo.InvariantCulture)
            : number.ToString("R", CultureInfo.InvariantCulture);
    }

    /// <summary>Zengin metin dahil hücre metni; fonetik (rPh) parçalar alınmaz.</summary>
    private static string ItemText(OpenXmlElement item)
    {
        if (item.GetFirstChild<Text>() is { } t && !item.Elements<Run>().Any())
        {
            return t.Text;
        }

        return string.Concat(item.Elements<Run>().Select(r => r.Text?.Text ?? ""));
    }

    /// <summary>"AB12" → 27 (0 tabanlı sütun).</summary>
    public static int ColumnIndex(string reference)
    {
        var col = 0;
        foreach (var ch in reference)
        {
            if (ch is >= 'A' and <= 'Z')
            {
                col = checked((col * 26) + (ch - 'A' + 1));
            }
            else if (ch is >= 'a' and <= 'z')
            {
                col = checked((col * 26) + (ch - 'a' + 1));
            }
            else
            {
                break;
            }
        }

        return col - 1;
    }

    private readonly record struct NumberFormat(bool IsDate, int ZeroPadWidth);

    /// <summary>Hücre stilinden sayı biçimi: tarih mi, yalnız sıfırlardan oluşan doldurma biçimi mi.</summary>
    private sealed class StyleInfo
    {
        private readonly NumberFormat[] _byStyle;

        public StyleInfo(Stylesheet? sheet)
        {
            var custom = sheet?.NumberingFormats?.Elements<NumberingFormat>()
                .Where(n => n.NumberFormatId is not null)
                .ToDictionary(n => n.NumberFormatId!.Value, n => n.FormatCode?.Value ?? "") ?? [];
            var xfs = sheet?.CellFormats?.Elements<CellFormat>().ToList() ?? [];
            _byStyle = xfs.Select(xf =>
            {
                var id = xf.NumberFormatId?.Value ?? 0;
                if (id is >= 14 and <= 22 or >= 45 and <= 47)
                {
                    return new NumberFormat(true, 0);
                }

                if (!custom.TryGetValue(id, out var code))
                {
                    return new NumberFormat(false, 0);
                }

                // Tırnak içi metin ve [renk] gibi bölümler atılarak yalnız biçim karakterlerine bakılır.
                var plain = StripLiterals(code.Split(';')[0]);
                if (plain.Length > 0 && plain.All(c => c == '0'))
                {
                    return new NumberFormat(false, plain.Length);
                }

                var lower = plain.ToLowerInvariant();
                return new NumberFormat(lower.Contains('y') || lower.Contains('d') || (lower.Contains('m') && !lower.Contains('0')), 0);
            }).ToArray();
        }

        public NumberFormat Format(uint? styleIndex) =>
            styleIndex is { } i && i < _byStyle.Length ? _byStyle[i] : default;

        private static string StripLiterals(string code)
        {
            var sb = new System.Text.StringBuilder();
            var inQuote = false;
            var inBracket = false;
            for (var i = 0; i < code.Length; i++)
            {
                var c = code[i];
                if (inQuote)
                {
                    inQuote = c != '"';
                    continue;
                }

                if (inBracket)
                {
                    inBracket = c != ']';
                    continue;
                }

                switch (c)
                {
                    case '"':
                        inQuote = true;
                        break;
                    case '[':
                        inBracket = true;
                        break;
                    case '\\':
                        i++;
                        break;
                    case '_' or '*':
                        i++;
                        break;
                    default:
                        sb.Append(c);
                        break;
                }
            }

            return sb.ToString();
        }
    }
}
