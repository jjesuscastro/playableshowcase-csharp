using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace PlayableRecorder;

internal sealed class PlayableHtmlPreparer
{
    private const int ConversionVersion = 7;
    private static readonly Regex EmbeddedMp4 = new(
        "data:(?<kind>audio|video)/mp4;base64,(?<data>[A-Za-z0-9+/=\\r\\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Mp4Variable = new(
        "\\b(?:var|let|const)\\s+B64\\s*=\\s*\"(?<data>[A-Za-z0-9+/=\\r\\n]+)\"",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EmbeddedMpegAudio = new(
        "data:audio/mpeg;base64,(?<data>[A-Za-z0-9+/=\\r\\n]+)",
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
        var changed = false;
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
        if (!payload.Success) return (html, changed);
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
        if (!inner.Changed) return (html, changed);
        var newBytes = Encoding.UTF8.GetBytes(inner.Html);
        using var packedOutput = new MemoryStream();
        using (var deflate = new System.IO.Compression.DeflateStream(packedOutput, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            await deflate.WriteAsync(newBytes);
        var encoded = EncodeBase122(packedOutput.ToArray());
        var replacement = $"{payload.Groups["before"].Value}{encoded}\";const expectedLength={newBytes.Length};";
        return (html[..payload.Index] + replacement + html[(payload.Index + payload.Length)..], true);
    }

    private static bool IsAdtsAac(byte[] data) =>
        data.Length >= 7 && data[0] == 0xFF && (data[1] & 0xF6) == 0xF0;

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
}
