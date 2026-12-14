using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Turnike.Core;
using Xunit;

namespace Turnike.Tests.Core;

/// <summary>Excel'in gerçekte kaydettiği hücre biçimleriyle (paylaşılan metin, sayı, biçimli sayı, formül, tarih) xlsx üretir.</summary>
internal sealed class XlsxFixture
{
    public abstract record C;

    public sealed record S(string Text) : C;          // paylaşılan metin

    public sealed record Inline(string Text) : C;     // satır içi metin

    public sealed record N(string Raw, uint Style = 0) : C; // sayı (Style: 0 genel, 1 "000000", 2 tarih d.m.yyyy, 3 yerleşik tarih 14)

    public sealed record F(string Formula, string? Cached, CellValues? Type = null) : C;

    public sealed record E(string Error) : C;

    public bool Date1904 { get; init; }

    public bool HiddenFirstSheet { get; init; }

    public bool SecondSheet { get; init; }

    public byte[] Build(params C?[][] rows)
    {
        using var ms = new MemoryStream();
        using (var doc = SpreadsheetDocument.Create(ms, SpreadsheetDocumentType.Workbook))
        {
            var wb = doc.AddWorkbookPart();
            wb.Workbook = new Workbook();
            if (Date1904)
            {
                wb.Workbook.AppendChild(new WorkbookProperties { Date1904 = true });
            }

            var sst = wb.AddNewPart<SharedStringTablePart>();
            sst.SharedStringTable = new SharedStringTable();
            var styles = wb.AddNewPart<WorkbookStylesPart>();
            styles.Stylesheet = new Stylesheet(
                new NumberingFormats(
                    new NumberingFormat { NumberFormatId = 164, FormatCode = "000000" },
                    new NumberingFormat { NumberFormatId = 165, FormatCode = "d\\.m\\.yyyy" }),
                new Fonts(new Font()),
                new Fills(new Fill(new PatternFill { PatternType = PatternValues.None }), new Fill(new PatternFill { PatternType = PatternValues.Gray125 })),
                new Borders(new Border()),
                new CellFormats(
                    new CellFormat { NumberFormatId = 0 },
                    new CellFormat { NumberFormatId = 164, ApplyNumberFormat = true },
                    new CellFormat { NumberFormatId = 165, ApplyNumberFormat = true },
                    new CellFormat { NumberFormatId = 14, ApplyNumberFormat = true }));

            var sheets = wb.Workbook.AppendChild(new Sheets());
            uint sheetId = 1;
            if (HiddenFirstSheet)
            {
                AddSheet(wb, sheets, sheetId++, "Gizli", SheetStateValues.Hidden, [[new S("code")], [new S("HIDDEN-1")]], sst);
            }

            AddSheet(wb, sheets, sheetId++, "Biletler", null, rows, sst);
            if (SecondSheet)
            {
                AddSheet(wb, sheets, sheetId, "Notlar", null, [[new S("not")]], sst);
            }
        }

        return ms.ToArray();
    }

    private static void AddSheet(WorkbookPart wb, Sheets sheets, uint id, string name, SheetStateValues? state, C?[][] rows, SharedStringTablePart sst)
    {
        var ws = wb.AddNewPart<WorksheetPart>();
        var data = new SheetData();
        for (var r = 0; r < rows.Length; r++)
        {
            var row = new Row { RowIndex = (uint)(r + 1) };
            for (var c = 0; c < rows[r].Length; c++)
            {
                if (rows[r][c] is not { } spec)
                {
                    continue;
                }

                var cell = new Cell { CellReference = $"{(char)('A' + c)}{r + 1}" };
                switch (spec)
                {
                    case S s:
                        sst.SharedStringTable!.AppendChild(new SharedStringItem(new Text(s.Text) { Space = SpaceProcessingModeValues.Preserve }));
                        cell.DataType = CellValues.SharedString;
                        cell.CellValue = new CellValue((sst.SharedStringTable!.ChildElements.Count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
                        break;
                    case Inline i:
                        cell.DataType = CellValues.InlineString;
                        cell.InlineString = new InlineString(new Text(i.Text));
                        break;
                    case N n:
                        cell.CellValue = new CellValue(n.Raw);
                        if (n.Style != 0)
                        {
                            cell.StyleIndex = n.Style;
                        }

                        break;
                    case F f:
                        cell.CellFormula = new CellFormula(f.Formula);
                        if (f.Type is { } t)
                        {
                            cell.DataType = t;
                        }

                        if (f.Cached is not null)
                        {
                            cell.CellValue = new CellValue(f.Cached);
                        }

                        break;
                    case E e:
                        cell.DataType = CellValues.Error;
                        cell.CellValue = new CellValue(e.Error);
                        break;
                }

                row.AppendChild(cell);
            }

            data.AppendChild(row);
        }

        ws.Worksheet = new Worksheet(data);
        var sheet = new Sheet { Id = wb.GetIdOfPart(ws), SheetId = id, Name = name };
        if (state is { } st)
        {
            sheet.State = st;
        }

        sheets.AppendChild(sheet);
    }
}

public sealed class XlsxTicketImportTests
{
    private static readonly XlsxFixture Fx = new();

    [Fact]
    public void Text_cells_are_kept_exactly_and_follow_the_same_rules_as_csv()
    {
        var bytes = Fx.Build(
            [new XlsxFixture.S("bilet_no"), new XlsxFixture.S("kod"), new XlsxFixture.S("günler"), new XlsxFixture.S("kapı_grupları"), new XlsxFixture.S("durum")],
            [new XlsxFixture.S("R1"), new XlsxFixture.S("000042"), new XlsxFixture.S("2026-12-15|2026-12-16"), new XlsxFixture.S("main"), new XlsxFixture.S("aktif")],
            [new XlsxFixture.S("R2"), new XlsxFixture.Inline("AbC 01"), null, new XlsxFixture.S("vip"), new XlsxFixture.S("iptal")]);
        var p = XlsxTicketImport.Parse(bytes);

        Assert.Equal("xlsx", p.Format);
        Assert.True(p.CanActivate, string.Join("; ", p.Issues.Select(i => i.Code)));
        Assert.Equal(["000042", "AbC 01"], p.Rows.Select(r => r.Code));
        Assert.Equal(2, p.Rows[0].ValidDays.Count);
        Assert.Equal(TicketStatus.Revoked, p.Rows[1].Status);
        Assert.Equal(3, p.Rows[1].Line); // Excel satır numarası
        Assert.Empty(p.Rows[1].ValidDays);
    }

    [Fact]
    public void Numeric_code_cells_are_flagged_and_zero_padded_only_when_the_cell_format_says_so()
    {
        var bytes = Fx.Build(
            [new XlsxFixture.S("ref"), new XlsxFixture.S("code")],
            [new XlsxFixture.S("A"), new XlsxFixture.N("42")],
            [new XlsxFixture.S("B"), new XlsxFixture.N("42", Style: 1)],
            [new XlsxFixture.S("C"), new XlsxFixture.N("1.2345678901234567E+19")],
            [new XlsxFixture.S("D"), new XlsxFixture.N("12.5")]);
        var p = XlsxTicketImport.Parse(bytes);

        Assert.Equal(["42", "000042"], p.Rows.Select(r => r.Code));
        Assert.Contains(p.Issues, i => i.Line == 2 && i.Code == "EXCEL_NUMERIC_CODE" && i.Severity == IssueSeverity.Warning);
        Assert.Contains(p.Issues, i => i.Line == 3 && i.Code == "EXCEL_NUMERIC_CODE_PADDED");
        Assert.Contains(p.Issues, i => i.Line == 4 && i.Code == "EXCEL_PRECISION" && i.Severity == IssueSeverity.Error);
        Assert.Contains(p.Issues, i => i.Line == 5 && i.Code == "EXCEL_PRECISION");
        Assert.False(p.CanActivate);
    }

    [Fact]
    public void Formulas_are_never_evaluated_cached_value_is_used_with_a_warning_and_missing_value_is_an_error()
    {
        var bytes = Fx.Build(
            [new XlsxFixture.S("ref"), new XlsxFixture.S("code")],
            [new XlsxFixture.S("A"), new XlsxFixture.F("CONCAT(\"Q\",\"1\")", "Q1", CellValues.String)],
            [new XlsxFixture.S("B"), new XlsxFixture.F("CONCAT(\"Q\",\"2\")", null, CellValues.String)],
            [new XlsxFixture.S("C"), new XlsxFixture.E("#N/A")]);
        var p = XlsxTicketImport.Parse(bytes);

        Assert.Equal(["Q1"], p.Rows.Select(r => r.Code));
        Assert.Contains(p.Issues, i => i.Line == 2 && i.Code == "FORMULA_VALUE_USED");
        Assert.Contains(p.Issues, i => i.Line == 3 && i.Code == "FORMULA_WITHOUT_VALUE" && i.Severity == IssueSeverity.Error);
        Assert.Contains(p.Issues, i => i.Line == 4 && i.Code == "EXCEL_ERROR_CELL");
    }

    [Theory]
    [InlineData(false, "46371")] // 2026-12-15, 1900 sistemi
    [InlineData(true, "44909")]  // 2026-12-15, 1904 sistemi
    public void Date_cells_in_the_days_column_become_iso_days(bool date1904, string serial)
    {
        var fx = new XlsxFixture { Date1904 = date1904 };
        var bytes = fx.Build(
            [new XlsxFixture.S("code"), new XlsxFixture.S("valid_days")],
            [new XlsxFixture.S("Q1"), new XlsxFixture.N(serial, Style: 2)],
            [new XlsxFixture.S("Q2"), new XlsxFixture.N(serial, Style: 3)],
            [new XlsxFixture.S("Q3"), new XlsxFixture.N(serial)]);
        var p = XlsxTicketImport.Parse(bytes);

        Assert.True(p.CanActivate, string.Join("; ", p.Issues.Select(i => i.Code + i.Message)));
        Assert.All(p.Rows, r => Assert.Equal([new DateOnly(2026, 12, 15)], r.ValidDays));
    }

    [Fact]
    public void First_visible_sheet_is_read_and_extra_sheets_are_reported()
    {
        var fx = new XlsxFixture { HiddenFirstSheet = true, SecondSheet = true };
        var p = XlsxTicketImport.Parse(fx.Build([new XlsxFixture.S("code")], [new XlsxFixture.S("VISIBLE-1")]));

        Assert.Equal(["VISIBLE-1"], p.Rows.Select(r => r.Code));
        Assert.Contains(p.Issues, i => i.Code == "MULTIPLE_SHEETS" && i.Message.Contains("Biletler", StringComparison.Ordinal));
    }

    [Fact]
    public void Sparse_rows_cells_outside_the_header_and_duplicates_are_reported_by_excel_row()
    {
        var bytes = Fx.Build(
            [new XlsxFixture.S("ref"), new XlsxFixture.S("code")],
            [new XlsxFixture.S("A"), new XlsxFixture.S("Q1")],
            [],
            [new XlsxFixture.S("B"), new XlsxFixture.S("Q1")],
            [new XlsxFixture.S("C"), new XlsxFixture.S("Q3"), new XlsxFixture.S("taşan")]);
        var p = XlsxTicketImport.Parse(bytes);

        Assert.Contains(p.Issues, i => i.Line == 4 && i.Code == "DUPLICATE_CODE");
        Assert.Contains(p.Issues, i => i.Line == 5 && i.Code == "FIELD_COUNT");
        Assert.Equal(3, p.DataLines);
    }

    [Theory]
    [InlineData(new byte[] { 0xD0, 0xCF, 0x11, 0xE0 }, "NOT_XLSX")]               // eski .xls
    [InlineData(new byte[] { (byte)'P', (byte)'K', 3, 4, 0, 0, 0 }, "XLSX_UNREADABLE")] // bozuk ZIP
    public void Non_xlsx_or_corrupt_files_are_rejected_without_throwing(byte[] content, string code)
    {
        var p = XlsxTicketImport.Parse(content);
        Assert.Contains(p.Issues, i => i.Code == code && i.Severity == IssueSeverity.Error);
        Assert.False(p.CanActivate);
    }

    [Theory]
    [InlineData("A1", 0)]
    [InlineData("Z9", 25)]
    [InlineData("AA10", 26)]
    [InlineData("AB12", 27)]
    public void Column_letters_map_to_indexes(string reference, int index) =>
        Assert.Equal(index, XlsxTicketImport.ColumnIndex(reference));
}
