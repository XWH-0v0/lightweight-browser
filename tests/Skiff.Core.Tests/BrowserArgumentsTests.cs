using Skiff.Core.Lifecycle;
using Skiff.Core.Memory;
using Skiff.Core.Settings;

namespace Skiff.Core.Tests;

public class BrowserArgumentsTests
{
    [Fact]
    public void Build_Null_Settings_Produces_No_Arguments()
    {
        Assert.Equal(string.Empty, BrowserArguments.Build((SkiffSettings?)null));
    }

    [Fact]
    public void Build_Unset_Overrides_Produce_No_Arguments()
    {
        Assert.Equal(string.Empty, BrowserArguments.Build(DefaultSettings()));
        Assert.Equal(string.Empty, BrowserArguments.Build(null, null));
    }

    [Fact]
    public void Build_Emits_Exact_Chromium_Switches_For_Both_Streams()
    {
        var args = BrowserArguments.Build(32, 8);

        Assert.Equal(
            "--mse-video-buffer-size-limit-mb=32 --mse-audio-buffer-size-limit-mb=8",
            args);
    }

    [Fact]
    public void Build_Emits_Only_The_Configured_Stream()
    {
        Assert.Equal("--mse-video-buffer-size-limit-mb=256", BrowserArguments.Build(256, null));
        Assert.Equal("--mse-audio-buffer-size-limit-mb=64", BrowserArguments.Build(null, 64));
    }

    [Fact]
    public void Build_Reads_Both_Values_From_Settings()
    {
        var settings = DefaultSettings() with { MseVideoBufferMb = 48, MseAudioBufferMb = 16 };

        Assert.Equal(
            "--mse-video-buffer-size-limit-mb=48 --mse-audio-buffer-size-limit-mb=16",
            BrowserArguments.Build(settings));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Build_Ignores_Non_Positive_Override(int value)
    {
        // A hand-edited settings file must never inject an invalid Chromium
        // switch value (an invalid value can make environment creation fail).
        Assert.Equal(string.Empty, BrowserArguments.Build(value, value));
    }

    private static SkiffSettings DefaultSettings() => new(
        LifecycleThresholds.Default,
        WatchdogConfig.Default,
        new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        BlocklistEnabled: true,
        MseVideoBufferMb: null,
        MseAudioBufferMb: null,
        FollowSystemProxy: false);
}
