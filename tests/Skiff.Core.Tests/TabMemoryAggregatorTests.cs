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

    [Fact]
    public void TabBytes_Shared_Pid_Is_Counted_Fully_Into_Each_Owned_Tab()
    {
        var agg = new TabMemoryAggregator();
        agg.SetFrameMap(new Dictionary<string, IReadOnlyList<int>>
        {
            ["t1"] = new[] { 100, 200 },
            ["t2"] = new[] { 100 },
        });
        var samples = new[]
        {
            new ProcessSample(100, ProcessKind.Renderer, 300_000_000, DateTimeOffset.UnixEpoch),
            new ProcessSample(200, ProcessKind.Renderer, 100_000_000, DateTimeOffset.UnixEpoch),
        };

        Assert.Equal(400_000_000, agg.TabBytes("t1", samples));
        Assert.Equal(300_000_000, agg.TabBytes("t2", samples));
    }

    [Fact]
    public void IsSharedPid_True_For_Pid_Mapped_By_Two_Tabs()
    {
        var agg = new TabMemoryAggregator();
        agg.SetFrameMap(new Dictionary<string, IReadOnlyList<int>>
        {
            ["t1"] = new[] { 100 },
            ["t2"] = new[] { 200, 100 },
        });

        Assert.True(agg.IsSharedPid(100));
    }

    [Fact]
    public void IsSharedPid_False_For_Single_Tab_Pid()
    {
        var agg = new TabMemoryAggregator();
        agg.SetFrameMap(new Dictionary<string, IReadOnlyList<int>>
        {
            ["t1"] = new[] { 100, 200 },
            ["t2"] = new[] { 300 },
        });

        Assert.False(agg.IsSharedPid(100));
    }

    [Fact]
    public void IsSharedPid_False_For_Unmapped_Pid()
    {
        var agg = new TabMemoryAggregator();
        agg.SetFrameMap(new Dictionary<string, IReadOnlyList<int>> { ["t1"] = new[] { 100 } });

        Assert.False(agg.IsSharedPid(999));
    }

    [Fact]
    public void IsSharedPid_Duplicate_Within_One_Tab_Is_Not_Shared()
    {
        var agg = new TabMemoryAggregator();
        agg.SetFrameMap(new Dictionary<string, IReadOnlyList<int>>
        {
            ["t1"] = new[] { 100, 100 },
            ["t2"] = new[] { 200 },
        });

        Assert.False(agg.IsSharedPid(100));
    }
}
