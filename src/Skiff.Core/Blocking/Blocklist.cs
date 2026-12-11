namespace Skiff.Core.Blocking;

/// <summary>
/// Built-in curated tracker/ad blocklist. Matching is by registrable-domain
/// suffix: a host is blocked when it equals an entry or ends with
/// <c>".{entry}"</c>, so subdomains are covered while look-alikes such as
/// <c>notdoubleclick.net</c> are not.
/// </summary>
/// <remarks>
/// Bilibili playback must never be disturbed: <c>bilibili.com</c>,
/// <c>hdslb.com</c> and <c>bilivideo.com</c> (including every subdomain) are a
/// hard allowlist that wins before the blocklist is consulted. The list is
/// intentionally short (at most 50 curated entries) and contains no allowlisted
/// suffix.
/// </remarks>
public static class Blocklist
{
    private static readonly string[] BlockedDomainList =
    [
        "2mdn.net",
        "33across.com",
        "adform.net",
        "adnxs.com",
        "adsrvr.org",
        "adservice.google.com",
        "amazon-adsystem.com",
        "amplitude.com",
        "bidswitch.net",
        "bluekai.com",
        "casalemedia.com",
        "cnzz.com",
        "criteo.com",
        "criteo.net",
        "demdex.net",
        "doubleclick.net",
        "doubleverify.com",
        "everesttech.net",
        "google-analytics.com",
        "googleadservices.com",
        "googlesyndication.com",
        "googletagmanager.com",
        "googletagservices.com",
        "hm.baidu.com",
        "hotjar.com",
        "lijit.com",
        "mathtag.com",
        "mixpanel.com",
        "moatads.com",
        "omtrdc.net",
        "openx.net",
        "outbrain.com",
        "pubmatic.com",
        "quantserve.com",
        "rubiconproject.com",
        "scorecardresearch.com",
        "segment.io",
        "sharethrough.com",
        "smartadserver.com",
        "taboola.com",
        "teads.tv",
        "umeng.com",
    ];

    private static readonly HashSet<string> BlockedDomainSet =
        new(BlockedDomainList, StringComparer.OrdinalIgnoreCase);

    private static readonly string[] AllowlistSuffixes =
    [
        "bilibili.com",
        "hdslb.com",
        "bilivideo.com",
    ];

    /// <summary>
    /// The curated entries, exposed for tests and diagnostics.
    /// </summary>
    internal static IReadOnlyList<string> BlockedDomains => BlockedDomainList;

    /// <summary>
    /// Returns true when a request for <paramref name="uri"/> should be blocked.
    /// </summary>
    /// <remarks>
    /// Null, relative and non-HTTP(S) URIs are never blocked. The Bilibili
    /// allowlist is checked first so it always wins over the blocklist.
    /// </remarks>
    public static bool ShouldBlock(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0)
        {
            return false;
        }

        foreach (var suffix in AllowlistSuffixes)
        {
            if (host.Equals(suffix, StringComparison.Ordinal)
                || host.EndsWith("." + suffix, StringComparison.Ordinal))
            {
                return false;
            }
        }

        // Walk every suffix of the host: "a.b.doubleclick.net" checks
        // "a.b.doubleclick.net", "b.doubleclick.net", "doubleclick.net", "net".
        var candidate = host;
        while (true)
        {
            if (BlockedDomainSet.Contains(candidate))
            {
                return true;
            }

            var dot = candidate.IndexOf('.');
            if (dot < 0)
            {
                return false;
            }

            candidate = candidate[(dot + 1)..];
        }
    }
}
