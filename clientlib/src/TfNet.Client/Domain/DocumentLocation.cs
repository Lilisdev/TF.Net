namespace TfNet.Domain;

/// <summary>
/// Where a discovery document lives (discovery.md §3): <c>/ipns/&lt;name&gt;/&lt;path&gt;</c>,
/// <c>/ipfs/&lt;cid&gt;/&lt;path&gt;</c> (read through an HTTPS gateway) or an <c>https://</c> URL.
/// </summary>
internal static class DocumentLocation
{
    public const int MaxLength = 255;

    /// <summary>The URLs to try for <paramref name="location"/>, in order; false when it is not allowed.</summary>
    public static bool TryResolve(string? location, IReadOnlyList<Uri> gateways, out IReadOnlyList<Uri> urls)
    {
        urls = [];
        if (location is null || location.Length is 0 or > MaxLength) return false;
        if (location.StartsWith("/ipns/", StringComparison.Ordinal) || location.StartsWith("/ipfs/", StringComparison.Ordinal))
        {
            if (!IsIpfsPath(location)) return false;
            var list = new List<Uri>(gateways.Count);
            foreach (var gateway in gateways)
            {
                if (Uri.TryCreate(gateway.GetLeftPart(UriPartial.Authority) + location, UriKind.Absolute, out var url) && IsAllowedHttps(url)) list.Add(url);
            }
            urls = list;
            return list.Count > 0;
        }
        if (!location.StartsWith("https://", StringComparison.Ordinal) || !Uri.TryCreate(location, UriKind.Absolute, out var https) || !IsAllowedHttps(https)) return false;
        urls = [https];
        return true;
    }

    /// <summary>https, a host, no credentials, no fragment.</summary>
    public static bool IsAllowedHttps(Uri url) =>
        url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0 && url.Fragment.Length == 0 && url.Host.Length > 0;

    /// <summary>"ipfs" or "https": the only source detail telemetry records (never a host).</summary>
    public static string KindOf(string location) => location.StartsWith('/') ? "ipfs" : "https";

    static bool IsIpfsPath(string location)
    {
        var segments = location.Split('/');
        // "", "ipns"|"ipfs", name, path…
        if (segments.Length < 4) return false;
        for (int i = 2; i < segments.Length; i++)
        {
            var s = segments[i];
            if (s.Length == 0 || s == "." || s == "..") return false;
            foreach (var c in s)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~')) return false;
            }
        }
        return true;
    }
}
