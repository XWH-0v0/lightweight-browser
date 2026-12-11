using Skiff.Core.Bookmarks;

namespace Skiff.Core.Tests;

public class BookmarkStoreTests
{
    [Fact]
    public void Roundtrip_Preserves_Order_Titles_And_Urls()
    {
        IReadOnlyList<Bookmark> bookmarks =
        [
            new Bookmark("哔哩哔哩", "https://www.bilibili.com"),
            new Bookmark("GitHub", "https://github.com"),
        ];

        var json = BookmarkStore.Serialize(bookmarks);
        var loaded = BookmarkStore.Deserialize(json);

        Assert.Equal(2, loaded.Count);
        Assert.Equal(bookmarks[0], loaded[0]);
        Assert.Equal(bookmarks[1], loaded[1]);
    }

    [Fact]
    public void Serialize_Empty_List_Produces_Empty_Array()
    {
        var json = BookmarkStore.Serialize(Array.Empty<Bookmark>());

        Assert.Equal("[]", json.Trim());
        Assert.Empty(BookmarkStore.Deserialize(json));
    }

    [Fact]
    public void Deserialize_Is_Case_Insensitive()
    {
        var loaded = BookmarkStore.Deserialize(
            """[{"TITLE":"Example","uRl":"https://example.com/a"}]""");

        var bookmark = Assert.Single(loaded);
        Assert.Equal("Example", bookmark.Title);
        Assert.Equal("https://example.com/a", bookmark.Url);
    }

    [Fact]
    public void Deserialize_Null_Title_Becomes_Empty()
    {
        var loaded = BookmarkStore.Deserialize(
            """[{"title":null,"url":"https://example.com/a"}]""");

        var bookmark = Assert.Single(loaded);
        Assert.Equal(string.Empty, bookmark.Title);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[null]")]
    [InlineData("[{\"title\":\"x\"}]")]
    [InlineData("[{\"title\":\"x\",\"url\":null}]")]
    [InlineData("[{\"title\":\"x\",\"url\":\"   \"}]")]
    public void Deserialize_Corrupt_Returns_Empty(string json)
    {
        Assert.Empty(BookmarkStore.Deserialize(json));
    }

    [Fact]
    public void Deserialize_Null_Returns_Empty()
    {
        Assert.Empty(BookmarkStore.Deserialize(null!));
    }
}
