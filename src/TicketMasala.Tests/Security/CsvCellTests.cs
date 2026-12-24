using TicketMasala.Web.Security;
using Xunit;

namespace TicketMasala.Tests.Security;

public class CsvCellTests
{
    [Theory]
    [InlineData("=HYPERLINK(\"http://x\")", "\"'=HYPERLINK(\"\"http://x\"\")\"")]
    [InlineData("  =1+1", "\"'  =1+1\"")]
    [InlineData("\n@SUM(A1)", "\"'\n@SUM(A1)\"")]
    [InlineData("+32 470", "\"'+32 470\"")]
    [InlineData("-1", "\"'-1\"")]
    [InlineData("\tx", "\"'\tx\"")]
    [InlineData("say \"hi\", ok", "\"say \"\"hi\"\", ok\"")]
    [InlineData("a=b", "\"a=b\"")]
    [InlineData("", "\"\"")]
    [InlineData(null, "\"\"")]
    public void A_cell_is_quoted_and_never_a_formula(string? value, string expected) =>
        Assert.Equal(expected, CsvCell.Escape(value));
}
