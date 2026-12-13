using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PlayableRecorder;

internal sealed record UpdateRelease(string Tag, string Version, string PageUrl, IReadOnlyList<UpdateAsset> Assets);
internal sealed record UpdateAsset(string Name, long Size, Uri DownloadUrl, string? Digest);
internal sealed record UpdateProgress(int Percent, long Received, long Total);

internal static class UpdateService
{
    private const string Repository = "jjesuscastro/playableshowcase-csharp";
    private const string LatestReleaseUrl = "https://api.github.com/repos/" + Repository + "/releases/latest";
    public const string ReleasePageUrl = "https://github.com/" + Repository + "/releases/latest";
    public const string PortableArchiveName = "PlayableShowcase-win-x64.zip";
    public const string SingleFileName = "PlayableShowcase.exe";
    private const long MaxAssetSize = 2L * 1024 * 1024 * 1024;

    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private static readonly Regex StableVersionPattern = new(
        "^v?(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string CurrentVersion
    {
        get
        {
            var informational = typeof(Program).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var version = informational?.Split('+', 2)[0];
            return IsStableVersion(version) ? version! : "1.0.0";
        }
    }

    public static async Task<UpdateRelease?> GetLatestReleaseAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await SendTrustedGetAsync(new Uri(LatestReleaseUrl), isApi: true, timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureSuccess(response, "Update check");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var release = await JsonSerializer.DeserializeAsync<GitHubRelease>(stream, cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("The update server returned an empty release.");
        if (release.Draft || release.Prerelease || !IsStableVersion(release.TagName))
            throw new InvalidDataException("The update server did not return a stable release.");

        var pageUrl = TrustedGitHubUrl(release.HtmlUrl, "release page");
        var assets = (release.Assets ?? []).Select(asset => new UpdateAsset(
            asset.Name ?? string.Empty,
            asset.Size,
            TrustedGitHubUrl(asset.BrowserDownloadUrl, "release asset"),
            asset.Digest)).ToArray();
        return new UpdateRelease(release.TagName, NormalizeVersion(release.TagName), pageUrl.AbsoluteUri, assets);
    }

    public static int CompareVersions(string left, string right)
    {
        var leftParts = ParseVersion(left);
        var rightParts = ParseVersion(right);
        for (var i = 0; i < leftParts.Length; i++)
        {
            var comparison = leftParts[i].CompareTo(rightParts[i]);
            if (comparison != 0) return comparison;
        }
        return 0;
    }

    public static async Task<string> DownloadAsync(
        UpdateRelease release,
        bool singleFile,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var downloadToken = timeout.Token;
        var assetName = singleFile ? SingleFileName : PortableArchiveName;
        var asset = FindUniqueAsset(release, assetName);
        if (asset.Size <= 0 || asset.Size > MaxAssetSize)
            throw new InvalidDataException("The update package has an invalid size.");
        var expectedHash = ParseAssetDigest(asset.Digest, assetName);
        var updatesDirectory = GetUpdatesDirectory();
        Directory.CreateDirectory(updatesDirectory);
        var extension = singleFile ? ".exe" : ".zip";
        var target = Path.Combine(updatesDirectory, $"PlayableShowcase-v{release.Version}{extension}");

        if (File.Exists(target))
        {
            try
            {
                if (string.Equals(await FileSha256Async(target, downloadToken), expectedHash, StringComparison.OrdinalIgnoreCase))
                    return target;
            }
            catch (IOException)
            {
                // Another app instance may be checking or installing this shared cache file.
                target = CreateUniqueUpdatePath(updatesDirectory, release.Version, extension);
            }

            if (File.Exists(target))
                target = CreateUniqueUpdatePath(updatesDirectory, release.Version, extension);
        }

        var partial = target + $".{Guid.NewGuid():N}.partial";
        try
        {
            using var response = await SendTrustedGetAsync(asset.DownloadUrl, isApi: false, downloadToken);
            EnsureSuccess(response, "Update download");
            var actualSize = response.Content.Headers.ContentLength;
            if (actualSize.HasValue && actualSize.Value != asset.Size)
                throw new InvalidDataException("The update size does not match the release metadata.");

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[131072];
            long received = 0;
            {
                await using var input = await response.Content.ReadAsStreamAsync(downloadToken);
                await using var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true);
                while (true)
                {
                    var count = await input.ReadAsync(buffer, downloadToken);
                    if (count == 0) break;
                    received += count;
                    if (received > asset.Size) throw new InvalidDataException("The update exceeds its advertised size.");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), downloadToken);
                    progress?.Report(new UpdateProgress((int)(received * 100 / asset.Size), received, asset.Size));
                }
                await output.FlushAsync(downloadToken);
            }

            if (received != asset.Size) throw new InvalidDataException("The update download is incomplete.");
            var actualHash = Convert.ToHexString(hash.GetHashAndReset());
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The update checksum did not match. Try checking for updates again.");

            try
            {
                File.Move(partial, target);
            }
            catch (IOException) when (File.Exists(target))
            {
                string? existingHash = null;
                try { existingHash = await FileSha256Async(target, downloadToken); }
                catch (IOException) { }
                if (string.Equals(existingHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(partial);
                    return target;
                }

                var uniqueTarget = CreateUniqueUpdatePath(updatesDirectory, release.Version, extension);
                File.Move(partial, uniqueTarget);
                target = uniqueTarget;
            }
            return target;
        }
        finally
        {
            if (File.Exists(partial)) File.Delete(partial);
        }
    }

    public static bool TryGetInstallTarget(out bool singleFile, out string targetPath)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
        {
            singleFile = false;
            targetPath = string.Empty;
            return false;
        }

        executable = Path.GetFullPath(executable);
        var appDirectory = Path.GetDirectoryName(executable)!;
        var portableRoot = Directory.GetParent(appDirectory)?.FullName;
        var portableExecutable = portableRoot is null ? string.Empty : Path.Combine(portableRoot, "app", "PlayableShowcase.exe");
        if (string.Equals(executable, portableExecutable, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(appDirectory, "PlayableShowcase.dll")))
        {
            singleFile = false;
            targetPath = portableRoot!;
            return true;
        }

        if (string.Equals(Path.GetFileName(executable), SingleFileName, StringComparison.OrdinalIgnoreCase) &&
            !File.Exists(Path.Combine(appDirectory, "PlayableShowcase.dll")))
        {
            singleFile = true;
            targetPath = executable;
            return true;
        }

        singleFile = false;
        targetPath = string.Empty;
        return false;
    }

    public static string GetUpdatesDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlayableRecorder", "updates");

    public static string? ConfirmUpdatedStartup(string[] args)
    {
        string? markerPath = null;
        string? updatedVersion = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--update-confirm" && i + 1 < args.Length) markerPath = args[++i];
            else if (args[i] == "--updated-version" && i + 1 < args.Length) updatedVersion = args[++i];
        }

        if (markerPath is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(markerPath))!);
            File.WriteAllText(markerPath, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return updatedVersion;
    }

    public static string? FindHtmlArgument(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--update-confirm" or "--updated-version")
            {
                i++;
                continue;
            }
            if (!args[i].StartsWith("--", StringComparison.Ordinal) && File.Exists(args[i])) return args[i];
        }
        return null;
    }

    public static string? ConsumeUpdateError()
    {
        var directory = GetUpdatesDirectory();
        if (!Directory.Exists(directory)) return null;
        var messages = new List<string>();
        foreach (var path in Directory.EnumerateFiles(directory, "update-error-*.txt"))
        {
            try
            {
                messages.Add(File.ReadAllText(path));
                File.Delete(path);
            }
            catch (IOException) { }
        }
        return messages.Count == 0 ? null : string.Join(Environment.NewLine, messages);
    }

    private static UpdateAsset FindUniqueAsset(UpdateRelease release, string name)
    {
        var matches = release.Assets.Where(asset => asset.Name == name).ToArray();
        if (matches.Length != 1) throw new InvalidDataException($"Release {release.Tag} must contain exactly one {name} asset.");
        return matches[0];
    }

    private static async Task<HttpResponseMessage> SendTrustedGetAsync(Uri uri, bool isApi, CancellationToken cancellationToken)
    {
        EnsureTrustedHost(uri, isApi);
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("PlayableShowcase", CurrentVersion));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null || redirects == 5) throw new HttpRequestException("The update server returned an invalid redirect.");
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                EnsureTrustedHost(uri, isApi: false);
                continue;
            }
            EnsureTrustedHost(uri, isApi);
            return response;
        }
        throw new HttpRequestException("The update server redirected too many times.");
    }

    private static void EnsureTrustedHost(Uri uri, bool isApi)
    {
        var trustedHost = isApi
            ? string.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase)
            : uri.Host is "github.com" or "objects.githubusercontent.com" or "release-assets.githubusercontent.com";
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !trustedHost || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidDataException("The update server returned an untrusted URL.");
    }

    private static Uri TrustedGitHubUrl(string? value, string description)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) throw new InvalidDataException($"The release has an invalid {description} URL.");
        EnsureTrustedHost(uri, isApi: false);
        return uri;
    }

    private static void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{operation} returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
    }

    private static async Task<string> FileSha256Async(string path, CancellationToken cancellationToken)
    {
        IOException? lastError = null;
        for (var attempt = 1; attempt <= 20; attempt++)
        {
            try
            {
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 131072, useAsync: true);
                var hash = await SHA256.HashDataAsync(file, cancellationToken);
                return Convert.ToHexString(hash);
            }
            catch (IOException ex)
            {
                lastError = ex;
                if (attempt < 20) await Task.Delay(500, cancellationToken);
            }
        }
        throw new IOException($"The update file is still in use or unreadable: {path}", lastError);
    }

    private static string CreateUniqueUpdatePath(string directory, string version, string extension) =>
        Path.Combine(directory, $"PlayableShowcase-v{version}-{Environment.ProcessId}-{Guid.NewGuid():N}{extension}");

    private static string ParseAssetDigest(string? digest, string assetName)
    {
        const string prefix = "sha256:";
        if (digest is null || !digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"GitHub did not provide a SHA-256 digest for {assetName}.");
        var hash = digest[prefix.Length..];
        if (!Regex.IsMatch(hash, "^[a-fA-F0-9]{64}$", RegexOptions.CultureInvariant))
            throw new InvalidDataException($"GitHub returned an invalid SHA-256 digest for {assetName}.");
        return hash;
    }

    private static bool IsStableVersion(string? value) => value is not null && StableVersionPattern.IsMatch(value);

    private static int[] ParseVersion(string value)
    {
        var match = StableVersionPattern.Match(value);
        if (!match.Success) throw new InvalidDataException($"Invalid stable version: {value}");
        return [int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value), int.Parse(match.Groups[3].Value)];
    }

    private static string NormalizeVersion(string value) => value.StartsWith('v') ? value[1..] : value;

    private sealed class GitHubRelease
    {
        public GitHubRelease() { }
        [JsonPropertyName("tag_name")] public string TagName { get; init; } = string.Empty;
        [JsonPropertyName("html_url")] public string HtmlUrl { get; init; } = string.Empty;
        [JsonPropertyName("draft")] public bool Draft { get; init; }
        [JsonPropertyName("prerelease")] public bool Prerelease { get; init; }
        [JsonPropertyName("assets")] public List<GitHubAsset>? Assets { get; init; }
    }

    private sealed class GitHubAsset
    {
        public GitHubAsset() { }
        [JsonPropertyName("name")] public string? Name { get; init; }
        [JsonPropertyName("size")] public long Size { get; init; }
        [JsonPropertyName("browser_download_url")] public string? BrowserDownloadUrl { get; init; }
        [JsonPropertyName("digest")] public string? Digest { get; init; }
    }
}
