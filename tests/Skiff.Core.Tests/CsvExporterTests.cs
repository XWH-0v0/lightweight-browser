using System.Globalization;
using Skiff.Core.Diagnostics;

namespace Skiff.Core.Tests;

public class CsvExporterTests
{
    private const string Header = "at,tabId,pid,kind,privateBytes,event";

    [Fact]
    public void Export_Header_And_Escaping()
    {
        var csv = CsvExporter.Export(new[]
        {
            new DiagRow(DateTimeOffset.UnixEpoch, "t1", 100, "Renderer", 838860800, "restart,prewarm"),
        });

        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(Header, lines[0]);
        Assert.Contains("\"restart,prewarm\"", lines[1]);
    }

    [Fact]
    public void Export_Doubles_Embedded_Quotes()
    {
        var csv = CsvExporter.Export(new[]
        {
            new DiagRow(DateTimeOffset.UnixEpoch, "t1", 1, "Renderer", 2, "a\"b"),
        });

        Assert.Contains("\"a\"\"b\"", csv);
    }

    [Fact]
    public void Export_Quotes_Fields_With_Newlines()
    {
        var csv = CsvExporter.Export(new[]
        {
            new DiagRow(DateTimeOffset.UnixEpoch, "t1", 1, "Renderer", 2, "line1\nline2"),
        });

        Assert.Contains("\"line1\nline2\"", csv);
    }

    [Fact]
    public void Export_Empty_Rows_Is_Header_Only()
    {
        var csv = CsvExporter.Export(Array.Empty<DiagRow>());

        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.Equal(Header, lines[0]);
    }

    [Fact]
    public void Export_Writes_Invariant_Iso_Timestamp_And_Values()
    {
        var at = new DateTimeOffset(2026, 12, 11, 9, 8, 7, TimeSpan.FromHours(8));
        var csv = CsvExporter.Export(new[]
        {
            new DiagRow(at, "tab-1", 4242, "Renderer", 123456789, "sample"),
        });

        var line = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries)[1];
        var fields = line.Split(',');
        Assert.Equal(6, fields.Length);
        Assert.Equal(at, DateTimeOffset.Parse(fields[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
        Assert.Equal("tab-1", fields[1]);
        Assert.Equal("4242", fields[2]);
        Assert.Equal("Renderer", fields[3]);
        Assert.Equal("123456789", fields[4]);
        Assert.Equal("sample", fields[5]);
    }
}
