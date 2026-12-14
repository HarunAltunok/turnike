using Turnike.Core;

namespace Turnike.Tests.Core;

public class CsvTicketImportTests
{
    [Fact]
    public void Leading_zeros_and_case_are_preserved_and_00042_differs_from_42()
    {
        var p = CsvTicketImport.Parse("code\n00042\n42\nAbC-01\n");
        Assert.True(p.CanActivate);
        Assert.Equal(["00042", "42", "AbC-01"], p.Rows.Select(r => r.Code));
        Assert.Equal("00042", p.Rows[0].ExternalRef);
    }

    [Fact]
    public void Semicolon_delimiter_from_turkish_excel_is_detected()
    {
        var p = CsvTicketImport.Parse("bilet_no;kod;günler;kapı_grupları;durum\nR1;0007;2026-12-15|2026-12-16;main;aktif\nR2;0008;;vip;iptal\n");
        Assert.True(p.CanActivate, string.Join(",", p.Issues));
        var r1 = p.Rows[0];
        Assert.Equal(("R1", "0007", TicketStatus.Active), (r1.ExternalRef, r1.Code, r1.Status));
        Assert.Equal(2, r1.ValidDays.Count);
        Assert.Contains("main", r1.GateGroups);
        Assert.Equal(TicketStatus.Revoked, p.Rows[1].Status);
        Assert.Empty(p.Rows[1].ValidDays);
    }

    [Fact]
    public void Bom_crlf_and_quoted_fields_with_delimiters_and_quotes_work()
    {
        var csv = "\uFEFFcode,ticket_ref,gate_groups\r\n\"00,1\",\"R \"\"1\"\"\",\"main,vip\"\r\nM2,\"multi\nline ref\",\r\nM3,R3,\r\n";
        var p = CsvTicketImport.Parse(csv);
        Assert.True(p.CanActivate, string.Join(",", p.Issues));
        Assert.Equal("00,1", p.Rows[0].Code);
        Assert.Equal("R \"1\"", p.Rows[0].ExternalRef);
        Assert.Equal(new HashSet<string> { "main", "vip" }, p.Rows[0].GateGroups);
        Assert.Equal("multi\nline ref", p.Rows[1].ExternalRef);
        Assert.Equal(3, p.Rows[1].Line);
        Assert.Equal(5, p.Rows[2].Line); // çok satırlı alandan sonra fiziksel satır numarası
        Assert.Contains(CsvTicketImport.Parse("code\n\"a\nb\"\n").Issues, i => i.Code == "CONTROL_CHARACTER");
    }

    [Fact]
    public void Line_numbers_follow_physical_lines_after_multiline_field()
    {
        var p = CsvTicketImport.Parse("code,ref,status\nA,\"r\nr\",active\nX,R2,bogus\n");
        var issue = Assert.Single(p.Issues);
        Assert.Equal(("BAD_STATUS", 4), (issue.Code, issue.Line));
    }

    [Theory]
    [InlineData("1.23457E+11")]
    [InlineData("1,23E+11")]
    [InlineData("4E10")]
    public void Excel_scientific_notation_is_an_error_and_blocks_activation(string code)
    {
        var p = CsvTicketImport.Parse($"code\n\"{code}\"\nOK1\n");
        Assert.False(p.CanActivate);
        Assert.Contains(p.Issues, i => i.Code == "EXCEL_SCIENTIFIC" && i.Line == 2);
    }

    [Fact]
    public void Decimal_zero_suffix_is_a_warning_only()
    {
        var p = CsvTicketImport.Parse("code\n123.0\n");
        Assert.True(p.CanActivate);
        Assert.Contains(p.Issues, i => i.Code == "POSSIBLE_NUMERIC_CONVERSION" && i.Severity == IssueSeverity.Warning);
    }

    [Fact]
    public void Duplicate_code_and_duplicate_ref_are_errors()
    {
        var p = CsvTicketImport.Parse("code,ref\nA,R1\nA,R2\nB,R1\n");
        Assert.False(p.CanActivate);
        Assert.Contains(p.Issues, i => i.Code == "DUPLICATE_CODE" && i.Line == 3);
        Assert.Contains(p.Issues, i => i.Code == "DUPLICATE_REF" && i.Line == 4);
        Assert.Single(p.Rows);
    }

    [Fact]
    public void Whitespace_is_preserved_but_warned()
    {
        var p = CsvTicketImport.Parse("code\n\" 0042 \"\n");
        Assert.True(p.CanActivate);
        Assert.Equal(" 0042 ", p.Rows[0].Code);
        Assert.Contains(p.Issues, i => i.Code == "SURROUNDING_WHITESPACE");
    }

    [Fact]
    public void Missing_code_column_empty_code_and_bad_day_are_errors()
    {
        Assert.Contains(CsvTicketImport.Parse("name\nx\n").Issues, i => i.Code == "MISSING_CODE_COLUMN");
        Assert.Contains(CsvTicketImport.Parse("code,ref\n,R1\n").Issues, i => i.Code == "EMPTY_CODE");
        Assert.Contains(CsvTicketImport.Parse("code,valid_days\nA,15.12.2026\n").Issues, i => i.Code == "BAD_DAY");
    }

    [Fact]
    public void Field_count_mismatch_and_unterminated_quote_are_errors()
    {
        Assert.Contains(CsvTicketImport.Parse("code,ref\nA\n").Issues, i => i.Code == "FIELD_COUNT");
        Assert.Contains(CsvTicketImport.Parse("code\n\"A\n").Issues, i => i.Code == "UNTERMINATED_QUOTE");
        Assert.Contains(CsvTicketImport.Parse("code\n\"A\"x\n").Issues, i => i.Code == "QUOTE_FORMAT");
    }

    [Fact]
    public void Empty_file_and_header_only_cannot_activate()
    {
        Assert.False(CsvTicketImport.Parse("").CanActivate);
        var headerOnly = CsvTicketImport.Parse("code\n");
        Assert.False(headerOnly.CanActivate);
        Assert.Contains(headerOnly.Issues, i => i.Code == "NO_ROWS");
    }

    [Fact]
    public void Blank_lines_are_skipped_and_file_without_trailing_newline_works()
    {
        var p = CsvTicketImport.Parse("code\n\nA\n   \nB");
        Assert.Equal(["A", "B"], p.Rows.Select(r => r.Code));
        Assert.Equal(2, p.DataLines);
    }

    [Fact]
    public void Ten_thousand_rows_parse_quickly()
    {
        var sb = new System.Text.StringBuilder("code;ticket_ref\n");
        for (var i = 0; i < 10_000; i++)
        {
            sb.Append(i.ToString("D10")).Append(";R").Append(i).Append('\n');
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var p = CsvTicketImport.Parse(sb.ToString());
        sw.Stop();
        Assert.True(p.CanActivate);
        Assert.Equal(10_000, p.Rows.Count);
        Assert.Equal("0000000000", p.Rows[0].Code);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"{sw.ElapsedMilliseconds} ms");
    }
}
