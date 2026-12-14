using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace Turnike.Core;

/// <summary>
/// Rapor çıktısı için küçük xlsx yazıcı (Master 14.1 "Excel çıktılarında kimlikler metin olarak korunur").
/// <list type="bullet">
/// <item>Metin her zaman satır içi metin hücresidir: Excel onu sayıya, tarihe veya formüle çevirmez (baştaki sıfırlar kalır).</item>
/// <item>=, +, -, @ ile başlayan dış kaynaklı metinler "quotePrefix" stiliyle yazılır: hücre düzenlense bile formül olmaz.</item>
/// <item>Yalnız <see cref="double"/>/<see cref="long"/>/<see cref="int"/> değerler sayı hücresidir; tarih/saat metin olarak (ISO) yazılır.</item>
/// <item>Formül hiç yazılmaz.</item>
/// </list>
/// </summary>
public sealed class XlsxWriter
{
    private readonly List<(string Name, IReadOnlyList<string> Header, IReadOnlyList<IReadOnlyList<object?>> Rows)> _sheets = [];

    public XlsxWriter Sheet(string name, IReadOnlyList<string> header, IEnumerable<IReadOnlyList<object?>> rows)
    {
        // Sayfa adı: en çok 31 karakter, []:*?/\ yasak.
        var clean = new string(name.Where(c => "[]:*?/\\".IndexOf(c) < 0).ToArray());
        _sheets.Add((clean.Length > 31 ? clean[..31] : clean, header, rows.ToList()));
        return this;
    }

    public byte[] ToBytes()
    {
        using var ms = new MemoryStream();
        Write(ms);
        return ms.ToArray();
    }

    public void Write(Stream output)
    {
        using var doc = SpreadsheetDocument.Create(output, SpreadsheetDocumentType.Workbook);
        var wb = doc.AddWorkbookPart();
        wb.Workbook = new Workbook();
        var styles = wb.AddNewPart<WorkbookStylesPart>();
        // 0: normal, 1: başlık (kalın), 2: quotePrefix metin.
        styles.Stylesheet = new Stylesheet(
            new Fonts(new Font(), new Font(new Bold())),
            new Fills(new Fill(new PatternFill { PatternType = PatternValues.None }), new Fill(new PatternFill { PatternType = PatternValues.Gray125 })),
            new Borders(new Border()),
            new CellFormats(
                new CellFormat(),
                new CellFormat { FontId = 1, ApplyFont = true },
                new CellFormat { QuotePrefix = true }));

        var sheets = wb.Workbook.AppendChild(new Sheets());
        uint id = 1;
        foreach (var (name, header, rows) in _sheets)
        {
            var ws = wb.AddNewPart<WorksheetPart>();
            using (var writer = OpenXmlWriter.Create(ws))
            {
                writer.WriteStartElement(new Worksheet());
                writer.WriteElement(new SheetViews(new SheetView(
                    new Pane { VerticalSplit = 1, TopLeftCell = "A2", ActivePane = PaneValues.BottomLeft, State = PaneStateValues.Frozen })
                    { WorkbookViewId = 0 }));
                writer.WriteElement(new Columns(header.Select((h, i) => new Column
                {
                    Min = (uint)(i + 1),
                    Max = (uint)(i + 1),
                    Width = Math.Clamp(Math.Max(h.Length, rows.Take(200).Select(r => i < r.Count ? Text(r[i])?.Length ?? 0 : 0).DefaultIfEmpty(0).Max()) + 2, 8, 60),
                    CustomWidth = true,
                })));
                writer.WriteStartElement(new SheetData());
                WriteRow(writer, 1, header.Cast<object?>().ToList(), headerRow: true);
                var n = 2;
                foreach (var row in rows)
                {
                    WriteRow(writer, n++, row, headerRow: false);
                }

                writer.WriteEndElement();
                writer.WriteEndElement();
            }

            sheets.AppendChild(new Sheet { Id = wb.GetIdOfPart(ws), SheetId = id++, Name = name });
        }
    }

    private static void WriteRow(OpenXmlWriter w, int index, IReadOnlyList<object?> values, bool headerRow)
    {
        w.WriteStartElement(new Row { RowIndex = (uint)index });
        for (var i = 0; i < values.Count; i++)
        {
            var reference = ColumnName(i) + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            switch (values[i])
            {
                case null:
                    continue;
                case int or long or double or decimal when !headerRow:
                    w.WriteElement(new Cell
                    {
                        CellReference = reference,
                        CellValue = new CellValue(Convert.ToString(values[i], System.Globalization.CultureInfo.InvariantCulture)!),
                    });
                    break;
                default:
                    var text = Text(values[i])!;
                    var cell = new Cell
                    {
                        CellReference = reference,
                        DataType = CellValues.InlineString,
                        InlineString = new InlineString(new Text(Sanitize(text)) { Space = SpaceProcessingModeValues.Preserve }),
                    };
                    if (headerRow)
                    {
                        cell.StyleIndex = 1;
                    }
                    else if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
                    {
                        cell.StyleIndex = 2;
                    }

                    w.WriteElement(cell);
                    break;
            }
        }

        w.WriteEndElement();
    }

    private static string? Text(object? v) => v switch
    {
        null => null,
        DateTimeOffset d => d.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        bool b => b ? "evet" : "hayır",
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => v.ToString(),
    };

    /// <summary>XML 1.0'da yasak kontrol karakterleri dosyayı bozar; görünür yer tutucuyla değiştirilir.</summary>
    private static string Sanitize(string s) =>
        s.Any(c => c < 0x20 && c is not '\t' and not '\n' and not '\r') ? new string(s.Select(c => c < 0x20 && c is not '\t' and not '\n' and not '\r' ? '?' : c).ToArray()) : s;

    public static string ColumnName(int index)
    {
        var name = "";
        index++;
        while (index > 0)
        {
            var m = (index - 1) % 26;
            name = (char)('A' + m) + name;
            index = (index - 1) / 26;
        }

        return name;
    }
}
