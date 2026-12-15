using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace PlayableRecorder;

internal sealed class PlayableHtmlPreparer
{
    private const int ConversionVersion = 20;
    private static readonly Regex EmbeddedMp4 = new(
        "data:(?<kind>audio|video)/mp4;base64,(?<data>[A-Za-z0-9+/=\\r\\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Mp4Variable = new(
        "\\b(?:var|let|const)\\s+B64\\s*=\\s*\"(?<data>[A-Za-z0-9+/=\\r\\n]+)\"",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VideoBase64Variable = new(
        "\\b(?:var|let|const)\\s+VIDEO_BASE64\\s*=\\s*[\"'](?<data>[A-Za-z0-9+/=\\r\\n]+)[\"']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EmbeddedMpegAudio = new(
        "data:audio/mpeg;base64,(?<data>[A-Za-z0-9+/=\\r\\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HowlerM4aFormat = new(
        @"(?<prefix>format\s*:\s*\[\s*['""])(?<format>m4a)(?<suffix>['""]\s*\])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FixedCocosContainerSize = new(
        "(?<prefix><div\\s+id=[\"']Cocos2dGameContainer[\"'][^>]*?\\bstyle=[\"'][^\"']*)\\bwidth\\s*:\\s*\\d+px\\s*;\\s*height\\s*:\\s*\\d+px(?<suffix>[^\"']*[\"'])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RemoteMp4Source = new(
        "(?<prefix><(?:video|source)\\b[^>]*?\\bsrc\\s*=\\s*[\"'])(?<url>https?://[^\"'\\s<>]+\\.mp4(?:\\?[^\"'\\s<>]*)?)(?<suffix>[\"'])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HttpClient RemoteMediaClient = new();
    private static readonly Regex Base122Payload = new(
        @"(?<before>const source="")(?<payload>.*?)"";\s*const expectedLength=(?<length>\d+);",
        RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex PackagedPlayablePayload = new(
        "(?<prefix><script\\s+id=[\"']playable-data[\"'][^>]*>)(?<data>[A-Za-z0-9+/=\\r\\n]+)(?<suffix></script>)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PlayableAssetsPayload = new(
        "(?<prefix><script\\s+id=[\"']pl-assets[\"'][^>]*>)(?<data>.*?)(?<suffix></script>)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex CocosZipPayload = new(
        "window\\.__zip\\s*=\\s*[\"'](?<data>[A-Za-z0-9+/=\\r\\n]+)[\"']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CocosBase85ZipPayload = new(
        @"window\.__zip\s*=\s*\(function\s+decode85\(s,\s*n,\s*a\)\s*\{.*?\}\)\(\s*""(?<data>[^""]+)""\s*,\s*(?<length>\d+)\s*,\s*""(?<alphabet>[^""]+)""\s*\)",
        RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex CocosObfuscationIndex = new(
        @"window\.oasjidx\s*=\s*(?<index>\d+)", RegexOptions.Compiled);
    private static readonly Regex InlineScript = new(
        @"<script\b[^>]*>.*?</script\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex BrotliPlayablePayload = new(
        @"data:;base64,(?<data>[A-Za-z0-9+/=_-]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly int[] Base122Illegal = [0, 10, 13, 34, 38, 92];

    private string? _cachedPath;
    private DateTime _cachedWriteTimeUtc;
    private long _cachedLength;
    private string? _cachedHtml;

    public async Task<string> PrepareAsync(string path, Action? preparingVideo = null)
    {
        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException("The HTML file no longer exists.", path);
        if (string.Equals(_cachedPath, file.FullName, StringComparison.OrdinalIgnoreCase) &&
            _cachedWriteTimeUtc == file.LastWriteTimeUtc && _cachedLength == file.Length && _cachedHtml is not null)
            return _cachedHtml;

        var cachePath = GetCachePath(file);
        if (File.Exists(cachePath))
        {
            var cached = await File.ReadAllTextAsync(cachePath);
            File.SetLastWriteTimeUtc(cachePath, DateTime.UtcNow);
            Remember(file, cached);
            return cached;
        }

        var html = await File.ReadAllTextAsync(file.FullName);
        var transformed = await RewriteEmbeddedMediaAsync(html, preparingVideo);
        if (!transformed.Changed)
        {
            Remember(file, html);
            return html;
        }

        var cacheFolder = Path.GetDirectoryName(cachePath)!;
        Directory.CreateDirectory(cacheFolder);
        await File.WriteAllTextAsync(cachePath, transformed.Html);
        TrimCache(cacheFolder, cachePath);
        html = transformed.Html;
        Remember(file, html);
        return html;
    }

    private static string GetCachePath(FileInfo file)
    {
        var cacheKey = $"{ConversionVersion}\0{file.FullName}\0{file.Length}\0{file.LastWriteTimeUtc.Ticks}";
        var cacheName = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey))) + ".html";
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlayableRecorder", "PreparedHtml", cacheName);
    }

    private static async Task<(string Html, bool Changed)> RewriteEmbeddedMediaAsync(string html, Action? preparingVideo)
    {
        var changed = MovePakoBeforeBundleLoader(ref html);
        var cocosSizedHtml = FixedCocosContainerSize.Replace(html,
            "$1width: 100vw; height: 100vh$2", count: 1);
        if (!string.Equals(cocosSizedHtml, html, StringComparison.Ordinal))
        {
            html = cocosSizedHtml;
            changed = true;
        }

        var mpegAudioMatches = EmbeddedMpegAudio.Matches(html);
        if (mpegAudioMatches.Count > 0)
        {
            StringBuilder? output = null;
            var position = 0;
            foreach (Match match in mpegAudioMatches)
            {
                var source = Convert.FromBase64String(match.Groups["data"].Value);
                if (!IsAdtsAac(source)) continue;

                preparingVideo?.Invoke();
                output ??= new StringBuilder(html.Length);
                output.Append(html, position, match.Index - position)
                    .Append("data:audio/webm;base64,")
                    .Append(Convert.ToBase64String(await ConvertToWebMAsync(source, audioOnly: true)));
                position = match.Index + match.Length;
                changed = true;
            }
            if (output is not null)
            {
                output.Append(html, position, html.Length - position);
                html = output.ToString();
            }
        }

        if (html.Contains("b64ToBlobUrl(B64, \"video/mp4\")", StringComparison.OrdinalIgnoreCase))
        {
            var variableMatch = Mp4Variable.Match(html);
            if (variableMatch.Success)
            {
                preparingVideo?.Invoke();
                var source = Convert.FromBase64String(variableMatch.Groups["data"].Value);
                var converted = await ConvertToWebMAsync(source, maxVideoWidth: 720);
                html = html[..variableMatch.Groups["data"].Index] + Convert.ToBase64String(converted) +
                    html[(variableMatch.Groups["data"].Index + variableMatch.Groups["data"].Length)..];
                html = html.Replace("b64ToBlobUrl(B64, \"video/mp4\")", "b64ToBlobUrl(B64, \"video/webm\")", StringComparison.OrdinalIgnoreCase)
                    .Replace("data:video/mp4;base64,\" + B64", "data:video/webm;base64,\" + B64", StringComparison.OrdinalIgnoreCase);
                changed = true;
            }
        }

        if (html.Contains("data:video/mp4;base64,\" + VIDEO_BASE64", StringComparison.OrdinalIgnoreCase))
        {
            var variableMatch = VideoBase64Variable.Match(html);
            if (variableMatch.Success)
            {
                preparingVideo?.Invoke();
                var source = Convert.FromBase64String(variableMatch.Groups["data"].Value);
                var converted = await ConvertToWebMAsync(source, maxVideoWidth: 720);
                html = html[..variableMatch.Groups["data"].Index] + Convert.ToBase64String(converted) +
                    html[(variableMatch.Groups["data"].Index + variableMatch.Groups["data"].Length)..];
                html = html.Replace("data:video/mp4;base64,\" + VIDEO_BASE64", "data:video/webm;base64,\" + VIDEO_BASE64", StringComparison.OrdinalIgnoreCase);
                changed = true;
            }
        }

        var mediaMatches = EmbeddedMp4.Matches(html);
        if (mediaMatches.Count > 0)
        {
            preparingVideo?.Invoke();
            var output = new StringBuilder(html.Length);
            var position = 0;
            foreach (Match match in mediaMatches)
            {
                output.Append(html, position, match.Index - position);
                var audio = match.Groups["kind"].Value.Equals("audio", StringComparison.OrdinalIgnoreCase);
                var converted = await ConvertToWebMAsync(Convert.FromBase64String(match.Groups["data"].Value), audio);
                output.Append(audio ? "data:audio/webm;base64," : "data:video/webm;base64,")
                    .Append(Convert.ToBase64String(converted));
                position = match.Index + match.Length;
            }
            output.Append(html, position, html.Length - position);
            html = output.ToString();
            if (mediaMatches.Cast<Match>().Any(match => match.Groups["kind"].Value.Equals("audio", StringComparison.OrdinalIgnoreCase)))
                html = HowlerM4aFormat.Replace(html, "$1webm$3");
            changed = true;
        }

        var remoteMatches = RemoteMp4Source.Matches(html);
        if (remoteMatches.Count > 0)
        {
            preparingVideo?.Invoke();
            var convertedVideos = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var output = new StringBuilder(html.Length);
            var position = 0;
            foreach (Match match in remoteMatches)
            {
                output.Append(html, position, match.Index - position);
                var url = match.Groups["url"].Value;
                if (!convertedVideos.TryGetValue(url, out var dataUrl))
                {
                    var source = await RemoteMediaClient.GetByteArrayAsync(url);
                    var converted = await ConvertToWebMAsync(source, maxVideoWidth: 720);
                    dataUrl = "data:video/webm;base64," + Convert.ToBase64String(converted);
                    convertedVideos.Add(url, dataUrl);
                }

                output.Append(match.Groups["prefix"].Value)
                    .Append(dataUrl)
                    .Append(match.Groups["suffix"].Value);
                position = match.Index + match.Length;
            }
            output.Append(html, position, html.Length - position);
            html = output.ToString();
            changed = true;
        }

        var payload = Base122Payload.Match(html);
        if (payload.Success)
        {
            var expectedLength = int.Parse(payload.Groups["length"].Value, System.Globalization.CultureInfo.InvariantCulture);
            var packed = DecodeBase122(payload.Groups["payload"].Value, expectedLength);
            byte[] inflated;
            using (var compressedStream = new MemoryStream(packed))
            using (var deflate = new System.IO.Compression.DeflateStream(compressedStream, System.IO.Compression.CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                await deflate.CopyToAsync(output);
                inflated = output.ToArray();
            }

            var innerHtml = Encoding.UTF8.GetString(inflated);
            var inner = await RewriteEmbeddedMediaAsync(innerHtml, preparingVideo);
            if (inner.Changed)
            {
                var newBytes = Encoding.UTF8.GetBytes(inner.Html);
                using var packedOutput = new MemoryStream();
                using (var deflate = new System.IO.Compression.DeflateStream(packedOutput, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                    await deflate.WriteAsync(newBytes);
                var encoded = EncodeBase122(packedOutput.ToArray());
                var replacement = $"{payload.Groups["before"].Value}{encoded}\";const expectedLength={newBytes.Length};";
                html = html[..payload.Index] + replacement + html[(payload.Index + payload.Length)..];
                changed = true;
            }
        }

        var playableAssets = PlayableAssetsPayload.Match(html);
        if (playableAssets.Success)
        {
            var rewritten = await RewritePlayableVideoAssetsAsync(playableAssets.Groups["data"].Value, preparingVideo);
            if (rewritten is not null)
            {
                var replacement = playableAssets.Groups["prefix"].Value + rewritten + playableAssets.Groups["suffix"].Value;
                html = html[..playableAssets.Index] + replacement + html[(playableAssets.Index + playableAssets.Length)..];
                changed = true;
            }
        }

        var packaged = PackagedPlayablePayload.Match(html);
        if (packaged.Success)
        {
            var rewritten = await RewritePackagedPlayableAsync(packaged.Groups["data"].Value);
            if (rewritten is not null)
            {
                var replacement = packaged.Groups["prefix"].Value + rewritten + packaged.Groups["suffix"].Value;
                html = html[..packaged.Index] + replacement + html[(packaged.Index + packaged.Length)..];
                changed = true;
            }
        }

        var cocosBase85 = CocosBase85ZipPayload.Match(html);
        if (cocosBase85.Success &&
            TryDecodeCocosBase85(cocosBase85.Groups["data"].Value,
                int.Parse(cocosBase85.Groups["length"].Value, System.Globalization.CultureInfo.InvariantCulture),
                cocosBase85.Groups["alphabet"].Value, out var base85Zip))
        {
            var rewritten = await RewriteCocosZipMediaAsync(Convert.ToBase64String(base85Zip), preparingVideo);
            if (rewritten is not null)
            {
                var rewrittenZip = Convert.FromBase64String(rewritten);
                var encodedZip = EncodeCocosBase85(rewrittenZip, cocosBase85.Groups["alphabet"].Value);
                html = html[..cocosBase85.Groups["data"].Index] + encodedZip +
                    html[(cocosBase85.Groups["data"].Index + cocosBase85.Groups["data"].Length)..];
                cocosBase85 = CocosBase85ZipPayload.Match(html);
                var lengthText = rewrittenZip.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
                html = html[..cocosBase85.Groups["length"].Index] + lengthText +
                    html[(cocosBase85.Groups["length"].Index + cocosBase85.Groups["length"].Length)..];
                changed = true;
            }
        }

        var cocosZip = CocosZipPayload.Match(html);
        if (cocosZip.Success)
        {
            var rewritten = await RewriteCocosZipMediaAsync(cocosZip.Groups["data"].Value, preparingVideo);
            if (rewritten is not null)
            {
                html = html[..cocosZip.Groups["data"].Index] + rewritten +
                    html[(cocosZip.Groups["data"].Index + cocosZip.Groups["data"].Length)..];
                changed = true;
            }
        }

        foreach (Match brotliPayload in BrotliPlayablePayload.Matches(html))
        {
            var rewritten = await RewriteBrotliPlayableAudioAsync(brotliPayload.Groups["data"].Value, preparingVideo);
            if (rewritten is null) continue;

            html = html[..brotliPayload.Groups["data"].Index] + rewritten +
                html[(brotliPayload.Groups["data"].Index + brotliPayload.Groups["data"].Length)..];
            changed = true;
            break;
        }

        return (html, changed);
    }

    private static bool TryDecodeCocosBase85(string encoded, int expectedLength, string alphabet, out byte[] bytes)
    {
        bytes = [];
        if (expectedLength < 0 || expectedLength > 100 * 1024 * 1024 || alphabet.Length != 85 ||
            encoded.Length != ((expectedLength + 3) / 4) * 5)
            return false;

        var values = new int[128];
        Array.Fill(values, -1);
        for (var i = 0; i < alphabet.Length; i++)
        {
            var character = alphabet[i];
            if (character >= values.Length || values[character] >= 0) return false;
            values[character] = i;
        }

        bytes = new byte[expectedLength];
        var position = 0;
        for (var i = 0; i < encoded.Length; i += 5)
        {
            uint value = 0;
            for (var j = 0; j < 5; j++)
            {
                var character = encoded[i + j];
                if (character >= values.Length || values[character] < 0) return false;
                value = unchecked(value * 85 + (uint)values[character]);
            }
            for (var j = 0; j < 4 && position < bytes.Length; j++)
                bytes[position++] = (byte)(value >> ((3 - j) * 8));
        }
        return position == expectedLength;
    }

    private static string EncodeCocosBase85(byte[] bytes, string alphabet)
    {
        var output = new StringBuilder(((bytes.Length + 3) / 4) * 5);
        Span<char> digits = stackalloc char[5];
        for (var offset = 0; offset < bytes.Length; offset += 4)
        {
            uint value = (uint)bytes[offset] << 24;
            if (offset + 1 < bytes.Length) value |= (uint)bytes[offset + 1] << 16;
            if (offset + 2 < bytes.Length) value |= (uint)bytes[offset + 2] << 8;
            if (offset + 3 < bytes.Length) value |= bytes[offset + 3];

            for (var i = 4; i >= 0; i--)
            {
                digits[i] = alphabet[(int)(value % 85)];
                value /= 85;
            }
            output.Append(digits);
        }
        return output.ToString();
    }

    private static async Task<string?> RewritePlayableVideoAssetsAsync(string encodedAssets, Action? preparingVideo)
    {
        JsonObject? assets;
        try { assets = JsonNode.Parse(encodedAssets) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
        if (assets is null) return null;

        var changed = false;
        foreach (var (name, node) in assets.ToArray())
        {
            if (node is not JsonArray asset || asset.Count < 2 ||
                !string.Equals((string?)asset[0], "video/mp4", StringComparison.OrdinalIgnoreCase) ||
                (string?)asset[1] is not { } encodedVideo)
                continue;

            byte[] source;
            try { source = Convert.FromBase64String(encodedVideo); }
            catch (FormatException) { continue; }

            preparingVideo?.Invoke();
            var converted = await ConvertToWebMAsync(source, maxVideoWidth: 720);
            asset[0] = "video/webm";
            asset[1] = Convert.ToBase64String(converted);
            changed = true;
        }

        return changed ? assets.ToJsonString() : null;
    }

    private static async Task<string?> RewriteBrotliPlayableAudioAsync(string encodedPayload, Action? preparingVideo)
    {
        byte[] compressed;
        try
        {
            var base64 = encodedPayload.Replace('-', '+').Replace('_', '/');
            while (base64.Length % 4 != 0) base64 += "=";
            compressed = Convert.FromBase64String(base64);
        }
        catch (FormatException) { return null; }

        byte[] unpacked;
        try
        {
            using var input = new MemoryStream(compressed);
            using var brotli = new System.IO.Compression.BrotliStream(input, System.IO.Compression.CompressionMode.Decompress);
            using var output = new MemoryStream();
            await brotli.CopyToAsync(output);
            unpacked = output.ToArray();
        }
        catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
        {
            return null;
        }

        var source = Encoding.UTF8.GetString(unpacked);
        var audioMatches = EmbeddedMp4.Matches(source)
            .Where(match => match.Groups["kind"].Value.Equals("audio", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (audioMatches.Length == 0) return null;

        var rewritten = new StringBuilder(source.Length);
        var position = 0;
        foreach (var match in audioMatches)
        {
            preparingVideo?.Invoke();
            var converted = await ConvertToWebMAsync(
                Convert.FromBase64String(match.Groups["data"].Value), audioOnly: true);
            rewritten.Append(source, position, match.Index - position)
                .Append("data:audio/webm;base64,")
                .Append(Convert.ToBase64String(converted));
            position = match.Index + match.Length;
        }
        rewritten.Append(source, position, source.Length - position);

        var rewrittenSource = HowlerM4aFormat.Replace(rewritten.ToString(), "$1webm$3");

        using var packed = new MemoryStream();
        using (var brotli = new System.IO.Compression.BrotliStream(
            packed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            await brotli.WriteAsync(Encoding.UTF8.GetBytes(rewrittenSource));
        return Convert.ToBase64String(packed.ToArray());
    }

    private static async Task<string?> RewriteCocosZipMediaAsync(string encodedArchive, Action? preparingVideo)
    {
        byte[] zipped;
        try { zipped = Convert.FromBase64String(encodedArchive); }
        catch (FormatException) { return null; }
        if (zipped.Length < 4 || zipped[0] != 0x50 || zipped[1] != 0x4b) return null;

        using var input = new MemoryStream(zipped);
        System.IO.Compression.ZipArchive archive;
        try { archive = new System.IO.Compression.ZipArchive(input, System.IO.Compression.ZipArchiveMode.Read); }
        catch (InvalidDataException) { return null; }
        var comments = ReadZipEntryComments(zipped);
        using (archive)
        {
            var markerIndex = 21;
            var indexEntry = archive.GetEntry("index.js");
            if (indexEntry is not null)
            {
                using var indexStream = indexEntry.Open();
                using var indexText = new StreamReader(indexStream);
                var indexMatch = CocosObfuscationIndex.Match(await indexText.ReadToEndAsync());
                if (indexMatch.Success)
                    markerIndex = int.Parse(indexMatch.Groups["index"].Value, System.Globalization.CultureInfo.InvariantCulture);
            }

            // These Cocos exports hide one character in each data URI at oasjidx; the adapter strips it in getRes.
            var entries = new List<StoredZipEntry>(archive.Entries.Count);
            var changed = false;
            var renamedRawAudio = false;
            var entryIndex = 0;
            foreach (var entry in archive.Entries)
            {
                using var entryStream = entry.Open();
                using var dataStream = new MemoryStream();
                await entryStream.CopyToAsync(dataStream);
                var data = dataStream.ToArray();
                var entryName = entry.FullName;
                var comment = entryIndex < comments.Count ? comments[entryIndex] : string.Empty;
                if (entry.FullName.Equals("__res", StringComparison.OrdinalIgnoreCase))
                {
                    var rewrittenResources = await RewriteCocosResourceMapAsync(data, markerIndex, preparingVideo);
                    if (rewrittenResources is not null)
                    {
                        data = rewrittenResources;
                        changed = true;
                    }
                }
                if (entry.FullName.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase) &&
                    !TryDecodeCocosMediaDataUri(data, markerIndex, out _, out _) && IsMp4Container(data))
                {
                    preparingVideo?.Invoke();
                    data = await ConvertToMp3Async(data);
                    entryName = entry.FullName[..^4] + ".mp3";
                    comment = RewriteAudioDataUriComment(comment);
                    changed = true;
                    renamedRawAudio = true;
                }
                entries.Add(new StoredZipEntry(entryName, data, comment));
                entryIndex++;
            }

            if (renamedRawAudio)
            {
                for (var i = 0; i < entries.Count; i++)
                {
                    if (!entries[i].Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                    var text = Encoding.UTF8.GetString(entries[i].Data);
                    var updated = text.Replace(".m4a", ".mp3", StringComparison.OrdinalIgnoreCase);
                    if (!string.Equals(text, updated, StringComparison.Ordinal))
                        entries[i] = entries[i] with { Data = Encoding.UTF8.GetBytes(updated) };
                }
            }

            if (!changed) return null;
            return Convert.ToBase64String(WriteStoredZip(entries));
        }
    }

    private static async Task<byte[]?> RewriteCocosResourceMapAsync(byte[] data, int markerIndex, Action? preparingVideo)
    {
        JsonObject? resources;
        try { resources = JsonNode.Parse(Encoding.UTF8.GetString(data)) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
        if (resources is null) return null;

        var changed = false;
        foreach (var (name, node) in resources.ToArray())
        {
            if (!name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                node is not JsonValue value || !value.TryGetValue<string>(out var uri) ||
                !TryDecodeCocosMediaDataUri(Encoding.UTF8.GetBytes(uri), markerIndex, out var media, out var audio))
                continue;

            preparingVideo?.Invoke();
            var webm = await ConvertToWebMAsync(media, audioOnly: audio, maxVideoWidth: audio ? null : 720);
            var mime = audio ? "data:audio/webm;base64," : "data:video/webm;base64,";
            resources[name] = JsonValue.Create(InsertAtIndex(mime + Convert.ToBase64String(webm), markerIndex, '5'));
            changed = true;
        }

        return changed ? Encoding.UTF8.GetBytes(resources.ToJsonString()) : null;
    }

    private static bool TryDecodeCocosMediaDataUri(byte[] data, int markerIndex, out byte[] media, out bool isAudio)
    {
        media = [];
        var uri = Encoding.UTF8.GetString(data).Trim();
        const string audioPrefix = "data:audio/mp4;base64";
        const string videoPrefix = "data:video/mp4;base64";
        var prefix = uri.StartsWith(audioPrefix, StringComparison.OrdinalIgnoreCase) ? audioPrefix :
            uri.StartsWith(videoPrefix, StringComparison.OrdinalIgnoreCase) ? videoPrefix : null;
        isAudio = prefix == audioPrefix;
        if (prefix is null) return false;

        var comma = uri.IndexOf(',');
        if (comma == prefix.Length + 1 && markerIndex == prefix.Length)
        {
            uri = uri.Remove(markerIndex, 1);
            comma--;
        }
        if (comma != prefix.Length || !uri.AsSpan(0, comma).Equals(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            media = Convert.FromBase64String(uri[(comma + 1)..]);
            return true;
        }
        catch (FormatException) { return false; }
    }

    private static string InsertAtIndex(string value, int index, char character) =>
        index >= 0 && index <= value.Length ? value.Insert(index, character.ToString()) : value;

    private static bool MovePakoBeforeBundleLoader(ref string html)
    {
        var scripts = InlineScript.Matches(html);
        Match? pakoScript = null;
        Match? loaderScript = null;
        foreach (Match script in scripts)
        {
            var bodyStart = script.Index + script.Value.IndexOf('>') + 1;
            var bodyLength = script.Length - (bodyStart - script.Index) - "</script>".Length;
            if (bodyLength <= 0) continue;
            var body = html.AsSpan(bodyStart, bodyLength);
            if (body.Contains("globalThis?globalThis:e||self).pako={}".AsSpan(), StringComparison.Ordinal))
                pakoScript = script;
            if (body.Contains("async function decompress(base64)".AsSpan(), StringComparison.Ordinal) &&
                body.Contains("pako.ungzip".AsSpan(), StringComparison.Ordinal))
                loaderScript = script;
        }

        if (pakoScript is null || loaderScript is null || pakoScript.Index < loaderScript.Index) return false;
        var tag = pakoScript.Value;
        html = html.Remove(pakoScript.Index, pakoScript.Length);
        html = html.Insert(loaderScript.Index, tag);
        return true;
    }

    private static string RewriteAudioDataUriComment(string comment)
    {
        if (comment.StartsWith("data:audio/", StringComparison.OrdinalIgnoreCase))
            return comment.Replace("data:audio/mp4", "data:audio/mpeg", StringComparison.OrdinalIgnoreCase);
        return "data:audio/mpeg;base64,";
    }

    private static List<string> ReadZipEntryComments(byte[] zip)
    {
        var comments = new List<string>();
        var minimum = Math.Max(0, zip.Length - 65_557);
        var end = -1;
        for (var i = zip.Length - 22; i >= minimum; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(i, 4)) == 0x06054b50)
            {
                end = i;
                break;
            }
        }
        if (end < 0) return comments;

        var count = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(end + 10, 2));
        var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(end + 16, 4));
        for (var i = 0; i < count && offset + 46 <= zip.Length; i++)
        {
            var header = zip.AsSpan(offset);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x02014b50) break;
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header[28..]);
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(header[30..]);
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(header[32..]);
            var commentOffset = offset + 46 + nameLength + extraLength;
            if (commentOffset + commentLength > zip.Length) break;
            comments.Add(Encoding.UTF8.GetString(zip, commentOffset, commentLength));
            offset = commentOffset + commentLength;
        }
        return comments;
    }

    private static async Task<string?> RewritePackagedPlayableAsync(string encodedArchive)
    {
        byte[] zipped;
        try
        {
            var gzipBytes = Convert.FromBase64String(encodedArchive);
            using var input = new MemoryStream(gzipBytes);
            using var gzip = new System.IO.Compression.GZipStream(input, System.IO.Compression.CompressionMode.Decompress);
            using var output = new MemoryStream();
            await gzip.CopyToAsync(output);
            zipped = output.ToArray();
        }
        catch (InvalidDataException) { return null; }
        catch (FormatException) { return null; }

        if (zipped.Length < 4 || zipped[0] != 0x50 || zipped[1] != 0x4b) return null;
        using var zipStream = new MemoryStream(zipped);
        System.IO.Compression.ZipArchive archive;
        try { archive = new System.IO.Compression.ZipArchive(zipStream, System.IO.Compression.ZipArchiveMode.Read); }
        catch (InvalidDataException) { return null; }
        var comments = ReadZipEntryComments(zipped);
        using (archive)
        {
        var manifestEntry = archive.GetEntry("manifest.json");
        if (manifestEntry is null || archive.GetEntry("index.html") is null) return null;

        JsonArray? manifest;
        try
        {
            using var manifestStream = manifestEntry.Open();
            manifest = await JsonNode.ParseAsync(manifestStream) as JsonArray;
        }
        catch (System.Text.Json.JsonException) { return null; }
        if (manifest is null) return null;

        var replacements = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var changed = false;
        foreach (var item in manifest)
        {
            var path = (string?)item?["path"];
            var header = (string?)item?["header"];
            if (path is null || header is null ||
                !(header.StartsWith("data:audio/mp4;base64,", StringComparison.OrdinalIgnoreCase) ||
                  header.StartsWith("data:video/mp4;base64,", StringComparison.OrdinalIgnoreCase)))
                continue;

            var entry = archive.GetEntry(path);
            if (entry is null) continue;
            byte[] source;
            using (var entryStream = entry.Open())
            using (var sourceStream = new MemoryStream())
            {
                await entryStream.CopyToAsync(sourceStream);
                source = sourceStream.ToArray();
            }

            var audio = header.StartsWith("data:audio/", StringComparison.OrdinalIgnoreCase);
            replacements[path] = await ConvertToWebMAsync(source, audioOnly: audio, maxVideoWidth: audio ? null : 720);
            item!["header"] = audio ? "data:audio/webm;base64," : "data:video/webm;base64,";
            changed = true;
        }

        if (!changed) return null;
        replacements["manifest.json"] = Encoding.UTF8.GetBytes(manifest.ToJsonString());

        var entries = new List<StoredZipEntry>(archive.Entries.Count);
        var entryIndex = 0;
        foreach (var entry in archive.Entries)
        {
            if (!replacements.TryGetValue(entry.FullName, out var data))
            {
                using var entryStream = entry.Open();
                using var dataStream = new MemoryStream();
                await entryStream.CopyToAsync(dataStream);
                data = dataStream.ToArray();
            }
            entries.Add(new StoredZipEntry(entry.FullName, data,
                entryIndex < comments.Count ? comments[entryIndex] : string.Empty));
            entryIndex++;
        }

        var rebuilt = WriteStoredZip(entries);
        using var compressed = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(compressed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            await gzip.WriteAsync(rebuilt);
        return Convert.ToBase64String(compressed.ToArray());
        }
    }

    private sealed record StoredZipEntry(string Name, byte[] Data, string Comment = "");
    private sealed record StoredZipCentralEntry(byte[] NameBytes, byte[] CommentBytes, uint Crc, uint Size, uint Offset);

    private static byte[] WriteStoredZip(IReadOnlyList<StoredZipEntry> entries)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        var central = new List<StoredZipCentralEntry>(entries.Count);
        const ushort utf8Flag = 0x0800;
        foreach (var entry in entries)
        {
            var name = Encoding.UTF8.GetBytes(entry.Name);
            var comment = Encoding.UTF8.GetBytes(entry.Comment);
            var size = checked((uint)entry.Data.Length);
            var crc = ComputeCrc32(entry.Data);
            var offset = checked((uint)output.Position);
            writer.Write(0x04034b50u);
            writer.Write((ushort)20);
            writer.Write(utf8Flag);
            writer.Write((ushort)0);
            writer.Write((ushort)0);
            writer.Write((ushort)0);
            writer.Write(crc);
            writer.Write(size);
            writer.Write(size);
            writer.Write(checked((ushort)name.Length));
            writer.Write((ushort)0);
            writer.Write(name);
            writer.Write(entry.Data);
            central.Add(new StoredZipCentralEntry(name, comment, crc, size, offset));
        }

        var centralOffset = checked((uint)output.Position);
        foreach (var entry in central)
        {
            writer.Write(0x02014b50u);
            writer.Write((ushort)20);
            writer.Write((ushort)20);
            writer.Write(utf8Flag);
            writer.Write((ushort)0);
            writer.Write((ushort)0);
            writer.Write((ushort)0);
            writer.Write(entry.Crc);
            writer.Write(entry.Size);
            writer.Write(entry.Size);
            writer.Write(checked((ushort)entry.NameBytes.Length));
            writer.Write((ushort)0);
            writer.Write(checked((ushort)entry.CommentBytes.Length));
            writer.Write((ushort)0);
            writer.Write((ushort)0);
            writer.Write(0u);
            writer.Write(entry.Offset);
            writer.Write(entry.NameBytes);
            writer.Write(entry.CommentBytes);
        }

        var centralSize = checked((uint)output.Position - centralOffset);
        writer.Write(0x06054b50u);
        writer.Write((ushort)0);
        writer.Write((ushort)0);
        writer.Write(checked((ushort)central.Count));
        writer.Write(checked((ushort)central.Count));
        writer.Write(centralSize);
        writer.Write(centralOffset);
        writer.Write((ushort)0);
        writer.Flush();
        return output.ToArray();
    }

    private static uint ComputeCrc32(byte[] data)
    {
        var crc = 0xffffffffu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0u);
        }
        return ~crc;
    }

    private static bool IsAdtsAac(byte[] data) =>
        data.Length >= 7 && data[0] == 0xFF && (data[1] & 0xF6) == 0xF0;

    private static bool IsMp4Container(byte[] data) =>
        data.Length >= 12 && data.AsSpan(4, 4).SequenceEqual("ftyp"u8);

    private static byte[] DecodeBase122(string source, int expectedLength)
    {
        var bytes = new List<byte>(expectedLength);
        var queue = 0;
        var bitCount = 0;
        void Push7(int value)
        {
            queue |= (value & 0x7f) << bitCount;
            bitCount += 7;
            while (bitCount >= 8 && bytes.Count < expectedLength)
            {
                bytes.Add((byte)(queue & 0xff));
                queue >>= 8;
                bitCount -= 8;
            }
        }

        foreach (var character in source)
        {
            if (bytes.Count >= expectedLength) break;
            if (character < 128) Push7(character);
            else
            {
                var packed = character - 128;
                var illegalIndex = packed >> 8;
                if ((uint)illegalIndex >= Base122Illegal.Length)
                    throw new InvalidDataException("The HTML contains an invalid embedded asset payload.");
                Push7(Base122Illegal[illegalIndex]);
                if (bytes.Count < expectedLength) Push7(packed & 0x7f);
            }
        }
        if (bytes.Count != expectedLength)
            throw new InvalidDataException("The embedded HTML payload is incomplete.");
        return bytes.ToArray();
    }

    private static string EncodeBase122(byte[] source)
    {
        var groups = new List<int>((source.Length * 8 + 6) / 7);
        ulong queue = 0;
        var bitCount = 0;
        foreach (var value in source)
        {
            queue |= (ulong)value << bitCount;
            bitCount += 8;
            while (bitCount >= 7)
            {
                groups.Add((int)(queue & 0x7f));
                queue >>= 7;
                bitCount -= 7;
            }
        }
        if (bitCount > 0) groups.Add((int)(queue & 0x7f));

        var result = new StringBuilder(groups.Count);
        for (var i = 0; i < groups.Count; i++)
        {
            var value = groups[i];
            var illegalIndex = Array.IndexOf(Base122Illegal, value);
            if (illegalIndex < 0) result.Append((char)value);
            else
            {
                var next = i + 1 < groups.Count ? groups[++i] : 0;
                result.Append((char)(128 + (illegalIndex << 8) + next));
            }
        }
        return result.ToString();
    }

    private void Remember(FileInfo file, string html)
    {
        _cachedPath = file.FullName;
        _cachedWriteTimeUtc = file.LastWriteTimeUtc;
        _cachedLength = file.Length;
        _cachedHtml = html;
    }

    private static void TrimCache(string folder, string keepPath)
    {
        var files = new DirectoryInfo(folder).GetFiles("*.html").OrderBy(file => file.LastWriteTimeUtc).ToList();
        foreach (var file in files.Where(file => file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-30)).ToArray())
        {
            file.Delete();
            files.Remove(file);
        }

        var totalBytes = files.Sum(file => file.Length);
        foreach (var file in files)
        {
            if (totalBytes <= 1024L * 1024 * 1024) break;
            if (string.Equals(file.FullName, keepPath, StringComparison.OrdinalIgnoreCase)) continue;
            totalBytes -= file.Length;
            file.Delete();
        }
    }

    private static async Task<byte[]> ConvertToWebMAsync(byte[] input, bool audioOnly = false, int? maxVideoWidth = null)
    {
        var ffmpeg = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "win-x64", "ffmpeg.exe");
        if (!File.Exists(ffmpeg)) throw new FileNotFoundException("FFmpeg is required to prepare embedded MP4 video.", ffmpeg);

        var startInfo = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var arguments = new List<string> { "-hide_banner", "-loglevel", "error", "-i", "{input}" };
        if (audioOnly)
        {
            arguments.AddRange(["-map", "0:a:0", "-vn", "-c:a", "libopus", "-b:a", "96k"]);
        }
        else
        {
            arguments.AddRange(["-map", "0:v:0", "-map", "0:a?"]);
            if (maxVideoWidth is int width)
                arguments.AddRange(["-vf", $"scale=w='min({width},iw)':h=-2:flags=fast_bilinear,setsar=1"]);
            arguments.AddRange(["-fps_mode", "passthrough", "-c:v", "libvpx", "-deadline", "realtime", "-cpu-used", "8", "-crf", "28", "-b:v", "1M", "-c:a", "libopus", "-b:a", "96k"]);
        }
        arguments.AddRange(["-f", "webm", "pipe:1"]);
        var tempDirectory = Path.Combine(Path.GetTempPath(), "PlayableRecorder", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        var inputPath = Path.Combine(tempDirectory, "embedded.mp4");
        await File.WriteAllBytesAsync(inputPath, input);
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        startInfo.ArgumentList[startInfo.ArgumentList.IndexOf("{input}")] = inputPath;

        try
        {
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("FFmpeg could not be started.");
            using var output = new MemoryStream();
            var outputTask = process.StandardOutput.BaseStream.CopyToAsync(output);
            var errorTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            await outputTask;
            var error = await errorTask;
            if (process.ExitCode != 0 || output.Length == 0)
                throw new InvalidOperationException($"Could not convert an embedded MP4 for Chromium playback. {error}".Trim());
            return output.ToArray();
        }
        finally
        {
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    private static async Task<byte[]> ConvertToMp3Async(byte[] input)
    {
        var ffmpeg = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "win-x64", "ffmpeg.exe");
        if (!File.Exists(ffmpeg)) throw new FileNotFoundException("FFmpeg is required to prepare embedded Cocos audio.", ffmpeg);

        var startInfo = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var tempDirectory = Path.Combine(Path.GetTempPath(), "PlayableRecorder", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        var inputPath = Path.Combine(tempDirectory, "embedded.m4a");
        await File.WriteAllBytesAsync(inputPath, input);
        foreach (var argument in new[]
        {
            "-hide_banner", "-loglevel", "error", "-i", inputPath,
            "-map", "0:a:0", "-vn", "-c:a", "libmp3lame", "-b:a", "96k", "-f", "mp3", "pipe:1"
        }) startInfo.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("FFmpeg could not be started.");
            using var output = new MemoryStream();
            var outputTask = process.StandardOutput.BaseStream.CopyToAsync(output);
            var errorTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            await outputTask;
            var error = await errorTask;
            if (process.ExitCode != 0 || output.Length == 0)
                throw new InvalidOperationException($"Could not convert embedded Cocos audio to MP3. {error}".Trim());
            return output.ToArray();
        }
        finally
        {
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

}
