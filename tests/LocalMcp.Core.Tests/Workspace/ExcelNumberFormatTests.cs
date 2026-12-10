using LocalMcp.Core.Workspace.Excel;

namespace LocalMcp.Core.Tests.Workspace;

public sealed class ExcelNumberFormatTests
{
    [Theory]
    [InlineData("yyyy-mm-dd")]
    [InlineData("d/m/yyyy")]
    [InlineData("dd.mm.yyyy hh:mm")]
    [InlineData("h:mm AM/PM")]
    [InlineData("mmm-yy")]
    [InlineData("[h]:mm:ss")]
    [InlineData("[mm]:ss")]
    [InlineData("[$-40B]d. mmmm\"ta \"yyyy;@")]
    [InlineData("[Red]yyyy-mm-dd")]
    [InlineData("\"Date: \"yyyy-mm-dd")]
    public void Date_formats_are_dates(string code) => Assert.True(NumberFormats.IsDateFormat(code), code);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("General")]
    [InlineData("@")]
    [InlineData("0.00")]
    [InlineData("#,##0.00 €")]
    [InlineData("0.00E+00")]
    [InlineData("0 \"days\"")]
    [InlineData("[Red]#,##0;[Blue]-#,##0")]
    [InlineData("0\\h")]
    [InlineData("_-* #,##0_-;-* #,##0_-")]
    [InlineData("[$€-40B] #,##0.00")]
    public void Number_and_text_formats_are_not_dates(string? code) => Assert.False(NumberFormats.IsDateFormat(code), code);

    [Theory]
    [InlineData(14u, true)]
    [InlineData(22u, true)]
    [InlineData(45u, true)]
    [InlineData(47u, true)]
    [InlineData(0u, false)]
    [InlineData(13u, false)]
    [InlineData(23u, false)]
    [InlineData(49u, false)]
    public void Built_in_formats(uint id, bool isDate) => Assert.Equal(isDate, NumberFormats.IsBuiltInDate(id));

    [Theory]
    [InlineData(1, false, "1900-01-01")]
    [InlineData(59, false, "1900-02-28")]
    [InlineData(61, false, "1900-03-01")]
    [InlineData(46366, false, "2026-12-10")]
    [InlineData(0, true, "1904-01-01")]
    [InlineData(44904, true, "2026-12-10")]
    public void Serials_become_dates_in_either_system(double serial, bool date1904, string expected) =>
        Assert.Equal(expected, XlsxWorkbook.FromSerial(serial, date1904)!.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));

    [Theory]
    [InlineData(-1)]
    [InlineData(2958466)]
    [InlineData(double.NaN)]
    public void Serials_outside_Excels_dates_are_not_dates(double serial) => Assert.Null(XlsxWorkbook.FromSerial(serial, false));
}
