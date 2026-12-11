using Skiff.Core.Lifecycle;
using Skiff.Core.Memory;

namespace Skiff.Core.Tests;

public class TabBadgeTests
{
    [Fact]
    public void FormatMegabytes_Zero()
    {
        Assert.Equal("0.0 MB", TabBadge.FormatMegabytes(0));
    }

    [Fact]
    public void FormatMegabytes_One_Decimal_Place()
    {
        Assert.Equal("64.0 MB", TabBadge.FormatMegabytes(64L * 1024 * 1024));
        Assert.Equal("1.5 MB", TabBadge.FormatMegabytes(3L * 1024 * 1024 / 2));
    }

    [Fact]
    public void FormatMegabytes_Clamps_Negative()
    {
        Assert.Equal("0.0 MB", TabBadge.FormatMegabytes(-1));
    }

    [Fact]
    public void Format_Appends_Shared_Marker_Only_When_Shared()
    {
        Assert.Equal("64.0 MB", TabBadge.Format(64L * 1024 * 1024, shared: false));
        Assert.Equal("64.0 MB*", TabBadge.Format(64L * 1024 * 1024, shared: true));
    }

    [Theory]
    [InlineData(TabLifecycleState.Active)]
    [InlineData(TabLifecycleState.Low)]
    [InlineData(TabLifecycleState.Frozen)]
    [InlineData(TabLifecycleState.Discarded)]
    public void StateColor_And_Label_Are_Non_Empty_For_Every_State(TabLifecycleState state)
    {
        Assert.Matches("^#[0-9A-F]{6}$", TabBadge.StateColor(state));
        Assert.False(string.IsNullOrWhiteSpace(TabBadge.StateLabel(state)));
    }

    [Fact]
    public void StateColor_Is_Distinct_Per_State()
    {
        var colors = new[]
        {
            TabBadge.StateColor(TabLifecycleState.Active),
            TabBadge.StateColor(TabLifecycleState.Low),
            TabBadge.StateColor(TabLifecycleState.Frozen),
            TabBadge.StateColor(TabLifecycleState.Discarded),
        };

        Assert.Equal(colors.Length, colors.Distinct(StringComparer.Ordinal).Count());
    }
}
