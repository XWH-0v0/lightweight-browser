namespace Skiff.Core.Tests;

public class SkiffPathsTests
{
    [Fact]
    public void UdfPath_Is_LocalAppData_Skiff_UDF()
    {
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Skiff", "UDF");
        Assert.Equal(expected, SkiffPaths.UdfPath);
    }
}
