using System.Text;

namespace Turnike.Core;

/// <summary>
/// Yüklenen dosyanın biçimini içeriğinden tanır: xlsx (ZIP imzası) veya CSV. CSV önce katı UTF-8 olarak çözülür;
/// geçersizse Türkçe Excel'in "CSV (virgülle ayrılmış)" kaydı olan Windows-1254 ile çözülür ve uyarılır.
/// </summary>
public static class TicketImport
{
    public const int MaxFileBytes = 25 * 1024 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    static TicketImport() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static ImportPreview Parse(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (XlsxTicketImport.LooksLikeXlsx(content))
        {
            return XlsxTicketImport.Parse(content);
        }

        if (content.Length >= 4 && content[0] == 0xD0 && content[1] == 0xCF && content[2] == 0x11 && content[3] == 0xE0)
        {
            return XlsxTicketImport.Parse(content); // eski .xls: anlaşılır hata
        }

        string text;
        string? note = null;
        try
        {
            text = StrictUtf8.GetString(content);
        }
        catch (DecoderFallbackException)
        {
            text = Encoding.GetEncoding(1254).GetString(content);
            note = "Dosya UTF-8 değil; Türkçe Windows (1254) kodlamasıyla okundu. Türkçe karakterleri önizlemede kontrol edin.";
        }

        var preview = CsvTicketImport.Parse(text);
        return note is null
            ? preview
            : preview with { Issues = [new ImportIssue(1, IssueSeverity.Warning, "LEGACY_ENCODING", note), .. preview.Issues] };
    }
}
