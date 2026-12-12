using System.Diagnostics;
using System.Globalization;
using Microsoft.Web.WebView2.Core;

namespace Skiff.Services;

/// <summary>
/// Best-effort capture of a live document's vertical scroll offset through
/// <c>ExecuteScriptAsync("window.scrollY")</c>. The script call is bounded so a
/// suspended, wedged or script-blocking page can never stall the caller (the
/// lifecycle tick or the debounced session save). Shared by
/// <see cref="LifecycleEngine"/> (pre-discard capture), the session writer and the
/// cold-restart path (<see cref="HotRestartService"/>).
/// </summary>
public static class ScrollCapture
{
    /// <summary>
    /// Returns the page's <c>window.scrollY</c> rounded to an <see cref="int"/>,
    /// or <c>null</c> when the value is unavailable, non-finite, timed out or the
    /// page blocks script — never a fabricated <c>0</c>, so a failed capture
    /// cannot erase a previously captured offset (R29). A successful capture may
    /// legitimately be <c>0</c> (the page is scrolled to the top). Never throws.
    /// </summary>
    /// <param name="core">The live controller's core.</param>
    /// <param name="timeout">Upper bound for the script round-trip.</param>
    /// <param name="log">Optional diagnostic sink (Debug output by default).</param>
    /// <returns>The rounded, clamped offset, or <c>null</c> when unavailable.</returns>
    public static async Task<int?> CaptureAsync(
        CoreWebView2 core,
        TimeSpan timeout,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(core);

        try
        {
            var scriptTask = core.ExecuteScriptAsync("window.scrollY");
            var completed = await Task.WhenAny(scriptTask, Task.Delay(timeout)).ConfigureAwait(true);
            if (!ReferenceEquals(completed, scriptTask))
            {
                Log(log, "[scroll] capture timed out");
                // Never let a late fault become unobserved.
                _ = scriptTask.ContinueWith(
                    task => _ = task.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return null;
            }

            var json = await scriptTask.ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var text = json.Trim('"');
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                && double.IsFinite(value))
            {
                return (int)Math.Clamp(Math.Round(value), 0d, int.MaxValue);
            }
        }
        catch (Exception ex)
        {
            // A page that blocks script still gets saved/discarded; scroll is optional.
            Log(log, $"[scroll] capture failed: {ex.GetType().Name}: {ex.Message}");
        }

        return null;
    }

    private static void Log(Action<string>? log, string message)
    {
        if (log is null)
        {
            Debug.WriteLine(message);
        }
        else
        {
            log(message);
        }
    }
}
