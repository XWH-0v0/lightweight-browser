using Skiff.Core.Memory;

namespace Skiff.Core.Tests;

public class TabMemoryAggregatorTests
{
    [Fact]
    public void TabBytes_Sums_Owned_Processes()
    {
        var agg = new TabMemoryAggregator();
        agg.SetFrameMap(new Dictionary<string, IReadOnlyList<int>> { ["t1"] = new[] { 100, 200 } });
        var samples = new[]
        {
            new ProcessSample(100, ProcessKind.Renderer, 300_000_000, DateTimeOffset.UnixEpoch),
            new ProcessSample(200, ProcessKind.Renderer, 200_000_000, DateTimeOffset.UnixEpoch),
            new ProcessSample(999, ProcessKind.Gpu, 500_000_000, DateTimeOffset.UnixEpoch),
        };

        Assert.Equal(500_000_000, agg.TabBytes("t1", samples));
    }

    [Fact]
    public void TabBytes_Missing_Pid_Counts_Zero_Not_Throw()
    {
        var agg = new TabMemoryAggregator();
        agg.SetFrameMap(new Dictionary<string, IReadOnlyList<int>> { ["t1"] = new[] { 100, 404 } });
        var samples = new[]
        {
            new ProcessSample(100, ProcessKind.Renderer, 300_000_000, DateTimeOffset.UnixEpoch),
        };

        Assert.Equal(300_000_000, agg.TabBytes("t1", samples));
    }
}
