using System.Text.Json.Nodes;
using Skiff.Core.Player;

namespace Skiff.Core.Tests;

public class PlayerStateTests
{
    private const string FullMessage =
        """{"type":"player","url":"https://www.bilibili.com/video/BV1GJ411x7h7","currentTime":123.4,"playbackRate":2.0,"volume":0.5,"muted":false,"fullscreen":false,"partIndex":1,"qualityLabel":"1080P","readyState":4,"bufferedEnd":180.5}""";

    [Fact]
    public void Parse_Valid_Json_Returns_State()
    {
        var s = PlayerState.Parse("""{"url":"https://www.bilibili.com/video/BV1GJ411x7h7","currentTime":123.4,"playbackRate":2.0,"volume":0.5,"muted":false,"fullscreen":false,"partIndex":1}""");
        Assert.NotNull(s);
        Assert.Equal("https://www.bilibili.com/video/BV1GJ411x7h7", s!.Url);
        Assert.Equal(123.4, s.CurrentTime);
        Assert.Equal(2.0, s.PlaybackRate);
        Assert.Equal(0.5, s.Volume);
        Assert.False(s.Muted);
        Assert.False(s.Fullscreen);
        Assert.Equal(1, s.PartIndex);
        Assert.Null(s.QualityLabel);
    }

    [Fact]
    public void Parse_Paused_Reads_Present_Value()
    {
        var s = PlayerState.Parse(Json(o => o["paused"] = false));
        Assert.NotNull(s);
        Assert.False(s!.Paused);
    }

    [Fact]
    public void Parse_Paused_Defaults_True_When_Absent()
    {
        // Older monitor messages (and player messages from before the paused
        // field) must stay parseable; unknown pause state is treated as paused
        // so a stale message can never create an audibility exemption.
        var s = PlayerState.Parse(FullMessage);
        Assert.NotNull(s);
        Assert.True(s!.Paused);
    }

    [Fact]
    public void Parse_Malformed_Paused_Returns_Null()
    {
        Assert.Null(PlayerState.Parse(Json(o => o["paused"] = "false")));
    }

    [Fact]
    public void Parse_Missing_Video_Fields_Returns_Null()
    {
        Assert.Null(PlayerState.Parse("""{"type":"player"}"""));
    }

    [Fact]
    public void Parse_OutOfRange_Rate_Returns_Null()
    {
        Assert.Null(PlayerState.Parse(Json(o => o["playbackRate"] = 0)));
        Assert.Null(PlayerState.Parse(Json(o => o["playbackRate"] = 99)));
        Assert.Null(PlayerState.Parse(Json(o => o["playbackRate"] = 16.0001)));
        Assert.Null(PlayerState.Parse(Json(o => o["playbackRate"] = -1)));
    }

    [Fact]
    public void Parse_Rate_Boundaries()
    {
        // The valid range is (0, 16]: both ends are checked against the rule.
        Assert.Equal(0.1, PlayerState.Parse(Json(o => o["playbackRate"] = 0.1))!.PlaybackRate);
        Assert.Equal(16.0, PlayerState.Parse(Json(o => o["playbackRate"] = 16))!.PlaybackRate);
    }

    [Fact]
    public void Parse_Volume_Boundaries()
    {
        // The valid range is [0, 1]: both ends are inclusive.
        Assert.Equal(0.0, PlayerState.Parse(Json(o => o["volume"] = 0))!.Volume);
        Assert.Equal(1.0, PlayerState.Parse(Json(o => o["volume"] = 1))!.Volume);
        Assert.Null(PlayerState.Parse(Json(o => o["volume"] = -0.001)));
        Assert.Null(PlayerState.Parse(Json(o => o["volume"] = 1.001)));
    }

    [Fact]
    public void Parse_CurrentTime_Must_Be_NonNegative()
    {
        Assert.Equal(0.0, PlayerState.Parse(Json(o => o["currentTime"] = 0))!.CurrentTime);
        Assert.Null(PlayerState.Parse(Json(o => o["currentTime"] = -0.1)));
    }

    [Fact]
    public void Parse_Missing_Individual_Required_Field_Returns_Null()
    {
        foreach (var field in new[]
                 {
                     "url", "currentTime", "playbackRate", "volume", "muted", "fullscreen", "partIndex",
                 })
        {
            Assert.Null(PlayerState.Parse(Json(o => o.Remove(field))));
        }
    }

    [Fact]
    public void Parse_Wrong_Field_Types_Return_Null()
    {
        Assert.Null(PlayerState.Parse(Json(o => o["currentTime"] = "123.4")));
        Assert.Null(PlayerState.Parse(Json(o => o["muted"] = "false")));
        Assert.Null(PlayerState.Parse(Json(o => o["partIndex"] = "1")));
        Assert.Null(PlayerState.Parse(Json(o => o["url"] = 42)));
    }

    [Fact]
    public void Parse_Empty_Url_Returns_Null()
    {
        Assert.Null(PlayerState.Parse(Json(o => o["url"] = "")));
    }

    [Fact]
    public void Parse_Tolerates_Extra_Fields()
    {
        // type/readyState/bufferedEnd are protocol fields owned by MonitorScript;
        // the parser must ignore everything it does not need.
        var s = PlayerState.Parse(FullMessage);
        Assert.NotNull(s);
        Assert.Equal(123.4, s!.CurrentTime);
        Assert.Equal("1080P", s.QualityLabel);
    }

    [Fact]
    public void Parse_Invalid_Or_NonObject_Json_Returns_Null()
    {
        Assert.Null(PlayerState.Parse(""));
        Assert.Null(PlayerState.Parse("not json"));
        Assert.Null(PlayerState.Parse("[]"));
        Assert.Null(PlayerState.Parse("null"));
        Assert.Null(PlayerState.Parse(null!));
    }

    private static string Json(Action<JsonObject> mutate)
    {
        var root = JsonNode.Parse(FullMessage)!.AsObject();
        mutate(root);
        return root.ToJsonString();
    }
}
