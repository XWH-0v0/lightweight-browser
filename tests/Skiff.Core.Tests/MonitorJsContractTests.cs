namespace Skiff.Core.Tests;

/// <summary>
/// Structural guards for the injected page probe. The visibility/kind predicate
/// must live in JavaScript (it needs getClientRects/getComputedStyle), so these
/// tests pin the R24 guards and the unchanged v0/v1/v2 message contracts rather
/// than duplicating a DOM implementation in C#.
/// </summary>
public class MonitorJsContractTests
{
    [Fact]
    public void Form_Scan_Requires_A_Visible_Editable_With_Layout_Area()
    {
        var script = ReadMonitorJs();

        Assert.Contains("function isVisible(element)", script, StringComparison.Ordinal);
        Assert.Contains("getClientRects", script, StringComparison.Ordinal);
        Assert.Contains("rects[i].width > 0 && rects[i].height > 0", script, StringComparison.Ordinal);
        Assert.Contains("getComputedStyle", script, StringComparison.Ordinal);
        Assert.Contains("style.display !== 'none'", script, StringComparison.Ordinal);
        Assert.Contains("style.visibility !== 'hidden'", script, StringComparison.Ordinal);
        Assert.Contains("style.visibility !== 'collapse'", script, StringComparison.Ordinal);
        Assert.Contains("isVisible(element)", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Form_Scan_Excludes_Hidden_And_Non_Text_Input_Types()
    {
        var script = ReadMonitorJs();

        Assert.Contains("NON_TEXT_INPUT_TYPES", script, StringComparison.Ordinal);
        Assert.Contains("'hidden'", script, StringComparison.Ordinal);
        Assert.Contains("'button'", script, StringComparison.Ordinal);
        Assert.Contains("'checkbox'", script, StringComparison.Ordinal);
        Assert.Contains("element.readOnly", script, StringComparison.Ordinal);
        Assert.Contains("element.disabled", script, StringComparison.Ordinal);
        Assert.Contains("isContentEditable", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Form_Scan_Stays_Event_Driven_And_Rescans_Every_Tick()
    {
        var script = ReadMonitorJs();

        Assert.Contains("'focusin'", script, StringComparison.Ordinal);
        Assert.Contains("'focusout'", script, StringComparison.Ordinal);
        Assert.Contains("'input'", script, StringComparison.Ordinal);
        Assert.Contains("'change'", script, StringComparison.Ordinal);
        Assert.Contains("refreshFormSignal();", script, StringComparison.Ordinal);
        Assert.Contains("window.setInterval(tick, 1000)", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Player_Form_Capture_Longtask_Message_Contracts_Are_Unchanged()
    {
        var script = ReadMonitorJs();

        Assert.Contains("type: 'player'", script, StringComparison.Ordinal);
        Assert.Contains("paused: !!video.paused", script, StringComparison.Ordinal);
        Assert.Contains("type: 'form'", script, StringComparison.Ordinal);
        Assert.Contains("hasInput: formHasInput", script, StringComparison.Ordinal);
        Assert.Contains("type: 'capture'", script, StringComparison.Ordinal);
        Assert.Contains("active: captureActive", script, StringComparison.Ordinal);
        Assert.Contains("type: 'longtask'", script, StringComparison.Ordinal);
        Assert.Contains("count: count", script, StringComparison.Ordinal);
        Assert.Contains("totalMs: totalMs", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Audio_And_DisplayMedia_Contracts_Are_Present()
    {
        var script = ReadMonitorJs();

        // I2: media-agnostic audibility for an audio-only hidden tab.
        Assert.Contains("type: 'audio'", script, StringComparison.Ordinal);
        Assert.Contains("audible: mediaAudible", script, StringComparison.Ordinal);
        Assert.Contains("querySelectorAll('audio, video')", script, StringComparison.Ordinal);
        Assert.Contains("element.paused || element.ended || element.muted", script, StringComparison.Ordinal);
        Assert.Contains("element.volume > 0", script, StringComparison.Ordinal);

        // getDisplayMedia (screen share) must enjoy the same capture exemption.
        Assert.Contains("'getDisplayMedia'", script, StringComparison.Ordinal);
        Assert.Contains("instrumentMediaRequest", script, StringComparison.Ordinal);

        // The player contract (including the paused default semantics) is intact.
        Assert.Contains("paused: !!video.paused", script, StringComparison.Ordinal);
    }

    private static string ReadMonitorJs()
    {
        var path = FindMonitorJs();
        return File.ReadAllText(path);
    }

    /// <summary>
    /// Walks up from the test output directory to the repository root so the test
    /// also works when the suite is run from a different working directory.
    /// </summary>
    private static string FindMonitorJs()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "Skiff", "Assets", "monitor.js");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException(
            $"Could not locate src/Skiff/Assets/monitor.js above '{AppContext.BaseDirectory}'.");
    }
}
