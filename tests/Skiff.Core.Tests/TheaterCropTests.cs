using System.Text.RegularExpressions;
using Skiff.Core.Theater;

namespace Skiff.Core.Tests;

public class TheaterCropTests
{
    [Theory]
    [InlineData("#comment")]
    [InlineData("#commentapp")]
    [InlineData("#reco_list")]
    [InlineData(".bili-comments")]
    [InlineData("bili-comments")]
    [InlineData(".right-container")]
    [InlineData(".recommend-list")]
    [InlineData("aside")]
    [InlineData("[class*=\"recommend-list\"]")]
    public void Css_Hides_Recommendations_Sidebar_And_Comments(string selector)
    {
        Assert.Contains(selector, TheaterCrop.Css);
    }

    [Fact]
    public void Css_Never_Hides_The_Player()
    {
        // Strip comments first: prose mentions "player" and must not mask a real
        // rule. Every rule that hides something must be scoped to page chrome;
        // a hide rule that mentions the player would break the "only the player"
        // promise this feature exists for.
        var css = Regex.Replace(TheaterCrop.Css, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        var hideRules = css
            .Split('}', StringSplitOptions.RemoveEmptyEntries)
            .Where(rule => rule.Contains("display: none", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.NotEmpty(hideRules);
        foreach (var rule in hideRules)
        {
            var selectors = rule[..rule.IndexOf('{')]
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var selector in selectors)
            {
                // Chrome containers may contain the word "video" (.video-card,
                // .video-comment); the player itself must never be a hide target.
                Assert.NotEqual("video", selector, StringComparer.Ordinal);
                Assert.DoesNotContain("bpx-", selector, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("#bilibili-player", selector, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("#playerWrap", selector, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Theory]
    [InlineData("#bilibili-player")]
    [InlineData("#playerWrap")]
    [InlineData(".bpx-player-container")]
    [InlineData(".bpx-player-video-area")]
    [InlineData(".bpx-player-video-wrap")]
    [InlineData("video")]
    public void Css_Carries_A_Keep_Rule_For_Every_Player_Container(string selector)
    {
        var css = Regex.Replace(TheaterCrop.Css, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        var keepRules = css
            .Split('}', StringSplitOptions.RemoveEmptyEntries)
            .Where(rule => rule.Contains("visibility: visible", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.NotEmpty(keepRules);
        Assert.Contains(keepRules, rule => rule[..rule.IndexOf('{')].Contains(selector, StringComparison.Ordinal));
        Assert.Contains(selector, TheaterCrop.PlayerKeepSelectors);
    }

    [Fact]
    public void EnableScript_Creates_The_Style_Element_And_Sets_The_Css()
    {
        var script = TheaterCrop.EnableScript;

        Assert.Contains("document.createElement('style')", script, StringComparison.Ordinal);
        Assert.Contains("'" + TheaterCrop.StyleElementId + "'", script, StringComparison.Ordinal);
        Assert.Contains("el.textContent = ", script, StringComparison.Ordinal);
        Assert.Contains("document.head || document.documentElement", script, StringComparison.Ordinal);

        // The CSS must travel as a JSON string literal so quotes and newlines
        // cannot break the injected JavaScript.
        Assert.Contains("\\n", script, StringComparison.Ordinal);
        Assert.Contains(".bili-comments", script, StringComparison.Ordinal);
    }

    [Fact]
    public void DisableScript_Removes_The_Style_Element_By_Id()
    {
        var script = TheaterCrop.DisableScript;

        Assert.Contains("document.getElementById('" + TheaterCrop.StyleElementId + "')", script, StringComparison.Ordinal);
        Assert.Contains("el.remove()", script, StringComparison.Ordinal);
    }
}
