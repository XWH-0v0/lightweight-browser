using Skiff.Core.Memory;

namespace Skiff.Core.Tests;

/// <summary>
/// Pins the 标签 → frame → 进程 join (spec §5.1.3 / review focus 4): a renderer
/// that hosts exactly one tab's main frame belongs to that tab; a renderer that
/// hosts several tabs' main frames, or no tab's main frame at all (pure
/// iframe/worker/stale process), is shared and counted fully into every tab.
/// </summary>
public class TabFrameAttributionTests
{
    [Fact]
    public void BuildMap_Single_Owner_Tab_Gets_Only_Its_Renderer()
    {
        var map = TabFrameAttribution.BuildMap(
            new Dictionary<string, uint> { ["t1"] = 10, ["t2"] = 20 },
            new[]
            {
                // 101 is an iframe hosted by the same process as t1's main frame.
                new FrameAttributedProcess(100, new uint[] { 10, 101 }),
                new FrameAttributedProcess(200, new uint[] { 20 }),
            });

        Assert.Equal(new[] { 100 }, map["t1"]);
        Assert.Equal(new[] { 200 }, map["t2"]);
    }

    [Fact]
    public void BuildMap_Same_Site_Shared_Renderer_Maps_To_Every_Matched_Tab()
    {
        var map = TabFrameAttribution.BuildMap(
            new Dictionary<string, uint> { ["t1"] = 10, ["t2"] = 20 },
            new[]
            {
                new FrameAttributedProcess(300, new uint[] { 10, 20 }),
                new FrameAttributedProcess(400, new uint[] { 999 }),
            });

        // 300 matches two main frames -> shared; 400 matches none -> shared.
        Assert.Equal(new[] { 300, 400 }, map["t1"]);
        Assert.Equal(new[] { 300, 400 }, map["t2"]);
    }

    [Fact]
    public void BuildMap_Process_Without_A_Main_Frame_Maps_To_All_Tabs()
    {
        var map = TabFrameAttribution.BuildMap(
            new Dictionary<string, uint> { ["t1"] = 10, ["t2"] = 20, ["t3"] = 30 },
            new[]
            {
                new FrameAttributedProcess(500, Array.Empty<uint>()),
                new FrameAttributedProcess(501, new uint[] { 777 }),
            });

        Assert.Equal(new[] { 500, 501 }, map["t1"]);
        Assert.Equal(new[] { 500, 501 }, map["t2"]);
        Assert.Equal(new[] { 500, 501 }, map["t3"]);
    }

    [Fact]
    public void BuildMap_Tab_Without_A_Captured_Frame_Id_Receives_Shared_Processes_Only()
    {
        var map = TabFrameAttribution.BuildMap(
            new Dictionary<string, uint> { ["t1"] = 10, ["t2"] = 0 },
            new[]
            {
                // t2's own renderer reports frame 20, which cannot be joined while
                // t2's main-frame id is still unknown, so it behaves as shared.
                new FrameAttributedProcess(100, new uint[] { 10 }),
                new FrameAttributedProcess(200, new uint[] { 20 }),
            });

        Assert.Equal(new[] { 100, 200 }, map["t1"]);
        Assert.Equal(new[] { 200 }, map["t2"]);
    }

    [Fact]
    public void BuildMap_Empty_Tab_Set_Returns_Empty_Map()
    {
        var map = TabFrameAttribution.BuildMap(
            new Dictionary<string, uint>(),
            new[] { new FrameAttributedProcess(100, new uint[] { 10 }) });

        Assert.Empty(map);
    }

    [Fact]
    public void BuildMap_Keeps_A_Tab_With_No_Owned_Process()
    {
        var map = TabFrameAttribution.BuildMap(
            new Dictionary<string, uint> { ["t1"] = 10, ["t2"] = 20 },
            new[] { new FrameAttributedProcess(100, new uint[] { 10 }) });

        Assert.True(map.ContainsKey("t1"));
        Assert.True(map.ContainsKey("t2"));
        Assert.Empty(map["t2"]);
    }

    [Fact]
    public void Shared_Process_Is_Counted_Fully_Into_Each_Tab_And_Marked_Shared()
    {
        var map = TabFrameAttribution.BuildMap(
            new Dictionary<string, uint> { ["t1"] = 10, ["t2"] = 20 },
            new[]
            {
                new FrameAttributedProcess(300, new uint[] { 10, 20 }),
                new FrameAttributedProcess(100, new uint[] { 10 }),
            });
        var aggregator = new TabMemoryAggregator();
        aggregator.SetFrameMap(map);
        var samples = new[]
        {
            new ProcessSample(100, ProcessKind.Renderer, 100_000_000, DateTimeOffset.UnixEpoch),
            new ProcessSample(300, ProcessKind.Renderer, 300_000_000, DateTimeOffset.UnixEpoch),
        };

        // Review focus 4: overlapping ownership must not drop bytes; the shared
        // renderer is counted fully into both tabs and exposes the shared marker.
        Assert.Equal(400_000_000, aggregator.TabBytes("t1", samples));
        Assert.Equal(300_000_000, aggregator.TabBytes("t2", samples));
        Assert.True(aggregator.IsSharedPid(300));
        Assert.False(aggregator.IsSharedPid(100));
    }
}
