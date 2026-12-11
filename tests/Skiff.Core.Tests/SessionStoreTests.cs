using Skiff.Core.Session;

namespace Skiff.Core.Tests;

public class SessionStoreTests
{
    [Fact]
    public void Roundtrip_Preserves_Two_Tabs_With_Pinned_And_Scroll()
    {
        IReadOnlyList<SessionTab> tabs =
        [
            new SessionTab("https://www.bilibili.com/video/BV1GJ411x7h7", IsPinned: true, ScrollY: 1234.5),
            new SessionTab("https://example.com/article", IsPinned: false, ScrollY: 0),
        ];

        var json = SessionStore.Serialize(tabs);
        var loaded = SessionStore.Deserialize(json);

        Assert.Equal(2, loaded.Count);
        Assert.Equal(tabs[0], loaded[0]);
        Assert.Equal(tabs[1], loaded[1]);
    }

    [Fact]
    public void Serialize_Empty_List_Produces_Empty_Array()
    {
        var json = SessionStore.Serialize(Array.Empty<SessionTab>());

        Assert.Equal("[]", json.Trim());
        Assert.Empty(SessionStore.Deserialize(json));
    }

    [Fact]
    public void Deserialize_Is_Case_Insensitive()
    {
        var loaded = SessionStore.Deserialize(
            """[{"URL":"https://example.com/a","ispinned":true,"scrolly":42.5}]""");

        var tab = Assert.Single(loaded);
        Assert.Equal("https://example.com/a", tab.Url);
        Assert.True(tab.IsPinned);
        Assert.Equal(42.5, tab.ScrollY);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[null]")]
    [InlineData("[{\"url\":null}]")]
    public void Deserialize_Corrupt_Returns_Empty(string json)
    {
        Assert.Empty(SessionStore.Deserialize(json));
    }

    [Fact]
    public void Deserialize_Null_Returns_Empty()
    {
        Assert.Empty(SessionStore.Deserialize(null!));
    }
}
