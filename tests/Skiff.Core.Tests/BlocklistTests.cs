using Skiff.Core.Blocking;

namespace Skiff.Core.Tests;

public class BlocklistTests
{
    [Theory]
    [InlineData("https://www.doubleclick.net/ddm/ads")]
    [InlineData("https://doubleclick.net/")]
    [InlineData("https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js")]
    [InlineData("https://www.google-analytics.com/analytics.js")]
    [InlineData("https://google-analytics.com/")]
    [InlineData("https://WWW.DOUBLECLICK.NET/x")]
    public void ShouldBlock_Returns_True_For_Known_Trackers(string url)
    {
        Assert.True(Blocklist.ShouldBlock(new Uri(url)));
    }

    [Theory]
    [InlineData("https://api.bilibili.com/x/player/wbi/playurl")]
    [InlineData("https://www.bilibili.com/video/BV1GJ411x7h7")]
    [InlineData("https://bilibili.com/")]
    [InlineData("https://upos-sz-mirrorcos.bilivideo.com/upgcxcode/1/2/3.m4s")]
    [InlineData("https://bilivideo.com/")]
    [InlineData("https://hdslb.com/bfs/face/1.jpg")]
    [InlineData("https://i0.hdslb.com/bfs/archive/1.jpg")]
    public void ShouldBlock_Never_Blocks_Bilibili_Playback_Domains(string url)
    {
        Assert.False(Blocklist.ShouldBlock(new Uri(url)));
    }

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("https://www.wikipedia.org/wiki/Main_Page")]
    [InlineData("https://notdoubleclick.net/")]
    [InlineData("https://doubleclick.net.evil.example/")]
    public void ShouldBlock_Returns_False_For_Unrelated_Hosts(string url)
    {
        Assert.False(Blocklist.ShouldBlock(new Uri(url)));
    }

    [Fact]
    public void ShouldBlock_Returns_False_For_Null_Or_Non_Http()
    {
        Assert.False(Blocklist.ShouldBlock(null));
        Assert.False(Blocklist.ShouldBlock(new Uri("file:///C:/Windows/System32/drivers/etc/hosts")));
        Assert.False(Blocklist.ShouldBlock(new Uri("data:text/plain,hello")));
        Assert.False(Blocklist.ShouldBlock(new Uri("mailto:test@example.com")));
        Assert.False(Blocklist.ShouldBlock(new Uri("ftp://example.com/ad")));
    }

    [Fact]
    public void BuiltIn_Blocklist_Has_At_Most_50_Entries()
    {
        Assert.InRange(Blocklist.BlockedDomains.Count, 1, 50);
    }

    [Fact]
    public void Every_BuiltIn_Entry_Blocks_Itself_And_Subdomains()
    {
        foreach (var domain in Blocklist.BlockedDomains)
        {
            Assert.True(Blocklist.ShouldBlock(new Uri($"https://{domain}/x")), domain);
            Assert.True(Blocklist.ShouldBlock(new Uri($"https://cdn.{domain}/x")), domain);
        }
    }

    [Fact]
    public void BuiltIn_Blocklist_Does_Not_Shadow_Bilibili_Allowlist()
    {
        var allowlisted = new[] { "bilibili.com", "hdslb.com", "bilivideo.com" };

        foreach (var domain in Blocklist.BlockedDomains)
        {
            foreach (var suffix in allowlisted)
            {
                Assert.False(
                    domain.Equals(suffix, StringComparison.OrdinalIgnoreCase)
                        || domain.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase),
                    $"Blocklist entry '{domain}' shadows allowlisted suffix '{suffix}'.");
            }
        }
    }
}
