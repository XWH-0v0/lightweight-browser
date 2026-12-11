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
    public void Audio_Only_Media_Is_Audible_Without_A_Player()
    {
        // I2: a hidden music/podcast page has no main video and therefore no
        // player message; the media-agnostic probe signal must still exempt it.
        Assert.True(
            Audibility.IsAudible(coreReportsAudio: false, player: null, mediaAudible: true));
    }

    [Fact]
    public void Audio_Only_Media_Wins_Over_A_Paused_Main_Video()
    {
        // A page can have a paused main video plus a playing <audio> (e.g. a
        // background player); the playing media is audible even though the
        // default-true paused semantics of the player message are preserved.
        Assert.True(
            Audibility.IsAudible(
                coreReportsAudio: false,
                player: Player(paused: true),
                mediaAudible: true));
    }

    [Fact]
    public void No_Core_Audio_No_Player_And_No_Media_Signal_Is_Not_Audible()
    {
        Assert.False(
            Audibility.IsAudible(coreReportsAudio: false, player: null, mediaAudible: false));
    }

    [Fact]
    public void Playing_Unmuted_Player_With_Volume_Is_Audible_Without_Media_Signal()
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
