namespace Skiff.Core.Tests;

public class SkiffPathsTests
{
    [Fact]
    public void UdfPath_Is_LocalAppData_Skiff_UDF()
    {
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Skiff", "UDF");
        Assert.Equal(expected, SkiffPaths.UdfPath);
    }

    [Fact]
    public void SessionPath_Is_LocalAppData_Skiff_Session_Json()
    {
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Skiff",
            "session.json");
        Assert.Equal(expected, SkiffPaths.SessionPath);
    }

    [Fact]
    public void BookmarksPath_Is_LocalAppData_Skiff_Bookmarks_Json()
    {
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Skiff",
            "bookmarks.json");
        Assert.Equal(expected, SkiffPaths.BookmarksPath);
    }

    [Fact]
    public void SettingsPath_Is_LocalAppData_Skiff_Settings_Json()
    {
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Skiff",
            "settings.json");
        Assert.Equal(expected, SkiffPaths.SettingsPath);
    }

    [Fact]
    public void DiagnosticsPath_Is_LocalAppData_Skiff_Diagnostics_Csv()
    {
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Skiff",
            "diagnostics.csv");
        Assert.Equal(expected, SkiffPaths.DiagnosticsPath);
    }

    [Fact]
    public void SessionAndBookmark_Files_Live_Next_To_But_Outside_The_Udf()
    {
        var skiffRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Skiff");

        Assert.Equal(skiffRoot, Path.GetDirectoryName(SkiffPaths.SessionPath));
        Assert.Equal(skiffRoot, Path.GetDirectoryName(SkiffPaths.BookmarksPath));
        Assert.Equal(Path.Combine(skiffRoot, "UDF"), SkiffPaths.UdfPath);
    }
}
