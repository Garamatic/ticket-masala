namespace TicketMasala.Web.Security;

/// <summary>
/// One CSV value that a spreadsheet will show rather than run. Ticket text can come from
/// anonymous intake, and staff open the export in Excel, where a cell starting with one of
/// these characters is a formula (VULN-82).
/// </summary>
public static class CsvCell
{
    public static string Escape(string? value)
    {
        var text = value ?? string.Empty;
        // Spreadsheets skip leading blanks before deciding, so look past them.
        var first = text.AsSpan().TrimStart();
        if ((first.Length > 0 && first[0] is ('=' or '+' or '-' or '@')) || text.StartsWith('\t') || text.StartsWith('\r'))
            text = "'" + text;

        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}
