using Skiff.Core.Lifecycle;
using Skiff.Core.Player;

namespace Skiff.Core.Tests;

public class AudibilityTests
{
    private static PlayerState Player(
        bool paused = false,
        bool muted = false,
        double volume = 0.5)
    {
        return new PlayerState(
            "https://www.bilibili.com/video/BV1GJ411x7h7",
            12.5,
            1.0,
            volume,
            muted,
            false,
            0,
            null,
            Paused: paused);
    }

    [Fact]
    public void Core_Reports_Audio_Is_Audible_Without_Player()
    {
        Assert.True(Audibility.IsAudible(coreReportsAudio: true, player: null));
    }

    [Fact]
    public void Core_Reports_Audio_Wins_Over_Paused_Player()
    {
        Assert.True(Audibility.IsAudible(coreReportsAudio: true, player: Player(paused: true)));
    }

    [Fact]
    public void Playing_Unmuted_Player_With_Volume_Is_Audible()
    {
        Assert.True(
            Audibility.IsAudible(
                coreReportsAudio: false,
                player: Player(paused: false, muted: false, volume: 0.05)));
    }

    [Fact]
    public void Paused_Player_Is_Not_Audible()
    {
        Assert.False(Audibility.IsAudible(coreReportsAudio: false, player: Player(paused: true)));
    }

    [Fact]
    public void Muted_Player_Is_Not_Audible()
    {
        Assert.False(Audibility.IsAudible(coreReportsAudio: false, player: Player(muted: true)));
    }

    [Fact]
    public void Zero_Volume_Player_Is_Not_Audible()
    {
        Assert.False(Audibility.IsAudible(coreReportsAudio: false, player: Player(volume: 0)));
    }

    [Fact]
    public void No_Core_Audio_And_No_Player_Is_Not_Audible()
    {
        Assert.False(Audibility.IsAudible(coreReportsAudio: false, player: null));
    }
}
