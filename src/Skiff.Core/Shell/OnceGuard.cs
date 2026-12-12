using System.Runtime.CompilerServices;

namespace Skiff.Core.Shell;

/// <summary>
/// Reference-identity "attach exactly once" guard. The shell uses it per
/// <c>CoreWebView2Controller</c> so a hot-restart rollback re-adoption of a
/// still-live controller does not attach the event set a second time (which
/// would run NewWindowRequested twice — two tabs per click — and
/// AcceleratorKeyPressed twice — Ctrl+W closing two tabs).
/// </summary>
/// <remarks>
/// Keys are held weakly (<see cref="ConditionalWeakTable{TKey,TValue}"/>): a
/// closed controller's entry cannot keep it alive, and a fresh controller is a
/// fresh key. Same pattern as the request blocker's installed-filter guard.
/// </remarks>
public sealed class OnceGuard<TKey> where TKey : class
{
    private static readonly object Marker = new();
    private readonly ConditionalWeakTable<TKey, object> _marked = new();
    private readonly object _gate = new();

    /// <summary>
    /// Marks <paramref name="key"/> as done. Returns <c>true</c> the first time
    /// for a given reference, <c>false</c> for every later call. Thread-safe.
    /// </summary>
    public bool TryMark(TKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            if (_marked.TryGetValue(key, out _))
            {
                return false;
            }

            _marked.Add(key, Marker);
            return true;
        }
    }
}
