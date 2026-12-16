using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace PlayableRecorder;

internal sealed record RedirectLink(string Url, string Host);

internal static class RedirectScanner
{
    private const int MaxHtmlBytes = 32 * 1024 * 1024;
    private const int MaxArchiveBytes = 48 * 1024 * 1024;
    private const int MaxEntryBytes = 12 * 1024 * 1024;

    private static readonly Regex UrlPattern = new(
        """https?://[^\s"'`<>\\),; }\]]+""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ZipPattern = new(
        "(?:window\\.)?__zip\\s*=\\s*['\\\"](?<data>[A-Za-z0-9+/=\\r\\n]+)['\\\"]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AdapterZipPattern = new(
        """window\.__adapter_zip__\s*(?:\+=|=)\s*["'`](?<data>[A-Za-z0-9+/=\r\n]+)["'`]""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DirectCtaPattern = new(
        """(?:mraid\.open|window\.open|openStoreUrl|openURL|ExitApi\.exit|location\.assign|location\.replace)\s*\(\s*['"`](?<url>https?://[^'"`]+)['"`]|(?:window\.)?location(?:\.href)?\s*=\s*['"`](?<url2>https?://[^'"`]+)['"`]""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LinkHrefPattern = new(
        """<a\b[^>]*\bhref\s*=\s*['"`](?<url>https?://[^'"`]+)['"`]""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UrlAssignmentPattern = new(
        """(?<name>[A-Za-z_$][\w$]*)\s*[:=]\s*['"`](?<url>https?://[^'"`]+)['"`]""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CtaVariablePattern = new(
        """(?:mraid\.open|window\.open|openStoreUrl|openURL|ExitApi\.exit|location\.assign|location\.replace)\s*\(\s*(?<name>[A-Za-z_$][\w$]*)\b|(?:window\.)?location(?:\.href)?\s*=\s*(?<name2>[A-Za-z_$][\w$]*)\b""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ForwardLinksPattern = new(
        """["']?forwardLinks["']?\s*:\s*\{(?<links>[^{}]{0,2048})\}""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IReadOnlyList<RedirectLink> Scan(string htmlPath)
    {
        var info = new FileInfo(htmlPath);
        if (!info.Exists || info.Length > MaxHtmlBytes) return [];

        var html = File.ReadAllText(htmlPath);
        var sources = new List<string> { html };
        var zipMatch = ZipPattern.Match(html);
        if (zipMatch.Success)
            AddEmbeddedZipSources(zipMatch.Groups["data"].Value, sources);
        var adapterZipMatches = AdapterZipPattern.Matches(html);
        if (adapterZipMatches.Count > 0)
            AddAdapterZipSource(string.Concat(adapterZipMatches.Select(match => match.Groups["data"].Value)), sources);

        var storeLinks = new Dictionary<string, RedirectLink>(StringComparer.OrdinalIgnoreCase);
        var ctaLinks = new Dictionary<string, RedirectLink>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            foreach (Match match in UrlPattern.Matches(source))
                AddCandidate(match.Value, storeLinks, appStoreOnly: true);
            foreach (Match match in DirectCtaPattern.Matches(source))
            {
                var url = match.Groups["url"].Success
                    ? match.Groups["url"].Value
                    : match.Groups["url2"].Value;
                AddCandidate(url, ctaLinks, appStoreOnly: false);
            }
            foreach (Match match in LinkHrefPattern.Matches(source))
                AddCandidate(match.Groups["url"].Value, ctaLinks, appStoreOnly: false);
            foreach (Match match in ForwardLinksPattern.Matches(source))
            {
                var links = match.Groups["links"].Value;
                foreach (Match url in UrlPattern.Matches(links))
                    AddCandidate(url.Value, ctaLinks, appStoreOnly: false);
            }

            var urlsByVariable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match assignment in UrlAssignmentPattern.Matches(source))
                urlsByVariable[assignment.Groups["name"].Value] = assignment.Groups["url"].Value;
            foreach (Match call in CtaVariablePattern.Matches(source))
            {
                var name = call.Groups["name"].Success
                    ? call.Groups["name"].Value
                    : call.Groups["name2"].Value;
                if (urlsByVariable.TryGetValue(name, out var url))
                    AddCandidate(url, ctaLinks, appStoreOnly: false);
            }
        }

        return storeLinks.Values.Concat(ctaLinks.Values)
            .DistinctBy(link => link.Url, StringComparer.OrdinalIgnoreCase)
            .OrderBy(GetCandidatePriority)
            .ToArray();
    }

    private static int GetCandidatePriority(RedirectLink link)
    {
        if (link.Host == "play.google.com") return 0;
        return Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) && IsAppStoreLink(uri) ? 1 : 2;
    }

    private static void AddEmbeddedZipSources(string base64, ICollection<string> sources)
    {
        try
        {
            var bytes = Convert.FromBase64String(base64);
            if (bytes.Length > MaxArchiveBytes) return;
            using var stream = new MemoryStream(bytes);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            long totalExpandedBytes = 0;
            foreach (var entry in archive.Entries)
            {
                if (entry.Length <= 0 || entry.Length > MaxEntryBytes ||
                    !(entry.FullName.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
                      entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                      entry.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase)))
                    continue;

                totalExpandedBytes += entry.Length;
                if (totalExpandedBytes > MaxArchiveBytes) break;
                using var entryStream = entry.Open();
                using var reader = new StreamReader(entryStream);
                sources.Add(reader.ReadToEnd());
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or IOException or ArgumentException)
        {
            // A missing or malformed embedded archive does not prevent scanning the outer HTML.
        }
    }

    private static void AddAdapterZipSource(string base64, ICollection<string> sources)
    {
        try
        {
            var bytes = Convert.FromBase64String(base64);
            if (bytes.Length > MaxArchiveBytes) return;

            using var compressedStream = new MemoryStream(bytes);
            using var zlibStream = new ZLibStream(compressedStream, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = zlibStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > MaxArchiveBytes) return;
                output.Write(buffer, 0, read);
            }

            sources.Add(Encoding.UTF8.GetString(output.GetBuffer(), 0, checked((int)output.Length)));
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or IOException or ArgumentException)
        {
            // A missing or malformed adapter archive does not prevent scanning the outer HTML.
        }
    }

    private static void AddCandidate(string value, IDictionary<string, RedirectLink> candidates, bool appStoreOnly)
    {
        var cleaned = value.TrimEnd('.', ',', ';', ':', ']', '}', ')');
        if (!Uri.TryCreate(cleaned, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return;

        var host = uri.Host.ToLowerInvariant();
        if (appStoreOnly && !IsAppStoreLink(uri)) return;
        var url = uri.AbsoluteUri;
        candidates.TryAdd(url, new RedirectLink(url, host));
    }

    private static bool IsAppStoreLink(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        var path = uri.AbsolutePath;
        if (host == "play.google.com" || host.EndsWith(".play.google.com", StringComparison.Ordinal))
            return path.StartsWith("/store/apps/details", StringComparison.OrdinalIgnoreCase) &&
                   uri.Query.Contains("id=", StringComparison.OrdinalIgnoreCase);
        if (host == "apps.apple.com" || host.EndsWith(".apps.apple.com", StringComparison.Ordinal) ||
            host == "itunes.apple.com" || host.EndsWith(".itunes.apple.com", StringComparison.Ordinal))
            return Regex.IsMatch(path, @"^/(?:[a-z]{2}/)?app/", RegexOptions.IgnoreCase);
        if (host == "appgallery.huawei.com" || host.EndsWith(".appgallery.huawei.com", StringComparison.Ordinal) ||
            host == "apps.samsung.com" || host.EndsWith(".apps.samsung.com", StringComparison.Ordinal))
            return path.Length > 1;
        return false;
    }
}
