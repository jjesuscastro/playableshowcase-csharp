using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;

namespace PlayableRecorder;

internal sealed class DropboxLinkService
{
    private const string Scopes = "account_info.read files.metadata.read files.content.read sharing.read sharing.write";
    private static readonly HttpClient Http = new();
    private static readonly string AppDataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlayableRecorder");
    private static readonly string RefreshTokenPath = Path.Combine(AppDataDirectory, "dropbox-refresh-token.bin");
    private static readonly string DropboxFolderMappingsPath = Path.Combine(AppDataDirectory, "dropbox-folder-mappings.json");
    private static readonly string[] DropboxInfoPaths =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Dropbox", "info.json"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dropbox", "info.json")
    ];

    public bool IsConnected => File.Exists(RefreshTokenPath);

    public async Task<IReadOnlyList<string>> DownloadAndExtractTaskHtmlsAsync(int batchStart, int requestedStart,
        int requestedEnd, string destination, IProgress<double?>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(RefreshTokenPath))
            throw new InvalidOperationException("Connect Dropbox from the Dropbox menu before importing task HTMLs.");
        var appKey = ReadAppKey();
        if (string.IsNullOrWhiteSpace(appKey))
            throw new InvalidOperationException("DROPBOX_APP_KEY was not found. Add it to the project .env file or publish configuration.");

        var refreshToken = Encoding.UTF8.GetString(Unprotect(File.ReadAllBytes(RefreshTokenPath)));
        using var tokenResponse = await SendWithRateLimitRetryAsync(() => new HttpRequestMessage(HttpMethod.Post,
            "https://api.dropboxapi.com/oauth2/token")
        {
            Content = new FormUrlEncodedContent([
                new("grant_type", "refresh_token"), new("refresh_token", refreshToken), new("client_id", appKey)])
        }, cancellationToken);
        var tokenText = await tokenResponse.Content.ReadAsStringAsync(cancellationToken);
        if (!tokenResponse.IsSuccessStatusCode)
            throw new InvalidOperationException($"Dropbox token refresh failed: {tokenText}");
        using var tokenJson = JsonDocument.Parse(tokenText);
        var accessToken = tokenJson.RootElement.GetProperty("access_token").GetString()!;

        var accountResponse = await PostApiAsync("users/get_current_account", accessToken, new { }, cancellationToken: cancellationToken);
        using var account = JsonDocument.Parse(accountResponse);
        var rootNamespaceId = account.RootElement.GetProperty("root_info").GetProperty("root_namespace_id").GetString();
        var archivePath = $"/HPL Game Design/Internal Project/{batchStart}-{batchStart + 99}.zip";
        using var response = await SendStreamingWithRateLimitRetryAsync(() =>
        {
            var downloadRequest = new HttpRequestMessage(HttpMethod.Post, "https://content.dropboxapi.com/2/files/download");
            downloadRequest.Headers.Authorization = new("Bearer", accessToken);
            downloadRequest.Headers.TryAddWithoutValidation("Dropbox-API-Arg", JsonSerializer.Serialize(new { path = archivePath }));
            foreach (var header in CreatePathRootHeaders(true, rootNamespaceId))
                downloadRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return downloadRequest;
        }, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(cancellationToken);
            if (error.Contains("files.content.read", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "Dropbox has not enabled the files.content.read permission for this app. The app owner must enable it in the Dropbox App Console under Permissions and save the change. Then choose Dropbox → Reconnect Dropbox in Playable Showcase and approve the updated permissions.");
            throw new InvalidOperationException($"Could not download {batchStart}-{batchStart + 99}.zip from Dropbox: {error}");
        }

        var temporaryDirectory = Path.Combine(AppDataDirectory, "ImportTemp");
        Directory.CreateDirectory(temporaryDirectory);
        var zipPath = Path.Combine(temporaryDirectory, $"{batchStart}-{batchStart + 99}.zip");
        try
        {
            var totalBytes = response.Content.Headers.ContentLength;
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var file = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None,
                             128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[128 * 1024];
                long downloadedBytes = 0;
                int bytesRead;
                while ((bytesRead = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    downloadedBytes += bytesRead;
                    progress?.Report(totalBytes is > 0 ? Math.Min(1, downloadedBytes / (double)totalBytes.Value) : null);
                }
                progress?.Report(1);
            }
            return ExtractTaskHtmls(zipPath, requestedStart, requestedEnd, destination);
        }
        finally
        {
            if (File.Exists(zipPath)) File.Delete(zipPath);
            CleanupLegacyTaskArchives();
        }
    }

    private static async Task<HttpResponseMessage> SendStreamingWithRateLimitRetryAsync(
        Func<HttpRequestMessage> createRequest, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = createRequest();
            var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var transient = response.StatusCode == System.Net.HttpStatusCode.TooManyRequests ||
                (int)response.StatusCode >= 500;
            if (!transient || attempt >= 4) return response;

            var retryAfter = response.Headers.RetryAfter?.Delta;
            if (retryAfter is null && response.Headers.RetryAfter?.Date is DateTimeOffset retryDate)
                retryAfter = retryDate - DateTimeOffset.UtcNow;
            var delay = retryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
            if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
            if (delay > TimeSpan.FromMinutes(1)) delay = TimeSpan.FromMinutes(1);
            response.Dispose();
            await Task.Delay(delay, cancellationToken);
        }
    }

    private static IReadOnlyList<string> ExtractTaskHtmls(string zipPath, int requestedStart, int requestedEnd,
        string destination)
    {
        destination = Path.GetFullPath(destination);
        Directory.CreateDirectory(destination);
        using var archive = ZipFile.OpenRead(zipPath);
        var taskNumberPattern = new Regex("(?:^|\\D)(\\d+)(?=\\D|$)", RegexOptions.Compiled);
        var importedHtmls = new List<string>();
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var isHtml = Path.GetExtension(entry.Name).Equals(".html", StringComparison.OrdinalIgnoreCase) ||
                         Path.GetExtension(entry.Name).Equals(".htm", StringComparison.OrdinalIgnoreCase);
            if (!isHtml) continue;
            var taskNumberMatch = taskNumberPattern.Match(Path.GetFileNameWithoutExtension(entry.Name));
            if (!taskNumberMatch.Success || !int.TryParse(taskNumberMatch.Groups[1].Value, out var taskNumber) ||
                taskNumber < requestedStart || taskNumber > requestedEnd) continue;

            var target = Path.Combine(destination, Path.GetFileName(entry.FullName));
            entry.ExtractToFile(target, overwrite: true);
            importedHtmls.Add(target);
        }

        return importedHtmls
            .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void CleanupLegacyTaskArchives()
    {
        var legacyDirectory = Path.Combine(AppDataDirectory, "ImportedTaskHtml");
        if (!Directory.Exists(legacyDirectory)) return;
        foreach (var zipPath in Directory.EnumerateFiles(legacyDirectory, "*.zip", SearchOption.AllDirectories))
            try { File.Delete(zipPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
    }

    private sealed record DropboxFolderMapping(string AccountId, string LocalFolderPath, string DropboxFolderPath, bool UseAccountRoot);
    private sealed record DropboxSearchMatch(string FilePath, string FolderPath, bool UseAccountRoot, long Size, string ContentHash);

    public IReadOnlyList<DropboxWorkspace> ScanDropboxFolders()
    {
        var workspaces = new List<DropboxWorkspace>();
        foreach (var infoPath in DropboxInfoPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(infoPath)) continue;
            try
            {
                using var info = JsonDocument.Parse(File.ReadAllText(infoPath));
                foreach (var account in info.RootElement.EnumerateObject())
                {
                    if (!account.Value.TryGetProperty("path", out var pathValue)) continue;
                    var localPath = pathValue.GetString();
                    if (string.IsNullOrWhiteSpace(localPath) || !Directory.Exists(localPath)) continue;
                    if (TryGetDropboxSyncRoot(localPath, out var syncRootPath)) localPath = syncRootPath;
                    if (workspaces.Any(workspace =>
                            string.Equals(workspace.LocalPath, localPath, StringComparison.OrdinalIgnoreCase))) continue;
                    workspaces.Add(new DropboxWorkspace(account.Name, Path.GetFullPath(localPath)));
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or ArgumentException) { }
        }

        return workspaces;
    }

    private static string? ReadAppKey()
    {
        var environmentKey = Environment.GetEnvironmentVariable("DROPBOX_APP_KEY");
        if (!string.IsNullOrWhiteSpace(environmentKey)) return environmentKey.Trim();

        var publishedKeyPath = Path.Combine(AppContext.BaseDirectory, "dropbox-app-key.txt");
        if (File.Exists(publishedKeyPath)) return File.ReadAllText(publishedKeyPath).Trim();
        return ReadDotEnvValue("DROPBOX_APP_KEY");
    }

    private static string? ReadDotEnvValue(string key)
    {
        var directory = new DirectoryInfo(Environment.CurrentDirectory);
        for (var depth = 0; directory is not null && depth < 8; depth++, directory = directory.Parent)
        {
            var dotenvPath = Path.Combine(directory.FullName, ".env");
            if (!File.Exists(dotenvPath)) continue;
            foreach (var line in File.ReadLines(dotenvPath))
            {
                var trimmed = line.Trim();
                var prefix = key + "=";
                if (!trimmed.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var value = trimmed[prefix.Length..].Trim().Trim('"', '\'');
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }
        return null;
    }

    public Task<bool> ConnectAsync(Window owner)
    {
        var appKey = ReadAppKey();
        if (string.IsNullOrWhiteSpace(appKey))
            throw new InvalidOperationException("DROPBOX_APP_KEY was not found. Add it to the project .env file or publish configuration.");

        var currentVerifier = "";
        void OpenAuthorizationPage()
        {
            var verifierBytes = RandomNumberGenerator.GetBytes(32);
            currentVerifier = Base64Url(verifierBytes);
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(currentVerifier)));
            var query = new Dictionary<string, string>
            {
                ["client_id"] = appKey,
                ["response_type"] = "code",
                ["token_access_type"] = "offline",
                ["code_challenge"] = challenge,
                ["code_challenge_method"] = "S256",
                ["scope"] = Scopes
            };
            var url = "https://www.dropbox.com/oauth2/authorize?" + string.Join("&", query.Select(pair =>
                Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }

        async Task ExchangeAuthorizationCodeAsync(string code)
        {
            using var tokenResponse = await SendWithRateLimitRetryAsync(() => new HttpRequestMessage(HttpMethod.Post,
                "https://api.dropboxapi.com/oauth2/token")
            {
                Content = new FormUrlEncodedContent(
                [
                    new("code", code.Trim()),
                    new("grant_type", "authorization_code"),
                    new("client_id", appKey),
                    new("code_verifier", currentVerifier)
                ])
            });
            var responseText = await tokenResponse.Content.ReadAsStringAsync();
            if (!tokenResponse.IsSuccessStatusCode)
                throw new InvalidOperationException($"Dropbox authorization failed: {responseText}");

            using var json = JsonDocument.Parse(responseText);
            if (!json.RootElement.TryGetProperty("refresh_token", out var refreshTokenValue))
                throw new InvalidOperationException("Dropbox did not return a refresh token. Approve offline access and try again.");

            Directory.CreateDirectory(AppDataDirectory);
            File.WriteAllBytes(RefreshTokenPath, Protect(Encoding.UTF8.GetBytes(refreshTokenValue.GetString()!)));
        }

        OpenAuthorizationPage();
        var connected = DropboxCodeDialog.Show(owner, OpenAuthorizationPage, ExchangeAuthorizationCodeAsync);
        return Task.FromResult(connected);
    }

    public void Disconnect()
    {
        if (File.Exists(RefreshTokenPath)) File.Delete(RefreshTokenPath);
    }

    public async Task<string?> CreateOrGetFolderLinkAsync(string localFilePath)
    {
        return await CreateOrGetFolderLinkAsync(localFilePath, null, CancellationToken.None);
    }

    public bool IsDropboxPath(string localPath)
    {
        if (IsInsideCloudSyncRoot(localPath)) return true;

        string fullPath;
        try { fullPath = Path.GetFullPath(localPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }

        return ScanDropboxFolders().Any(workspace => IsPathInsideRoot(fullPath, workspace.LocalPath));
    }

    private static bool IsPathInsideRoot(string path, string root)
    {
        var normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normalizedRoot,
                   StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(normalizedRoot + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string?> CreateOrGetFolderLinkAsync(string localFilePath, IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var appKey = ReadAppKey();
        if (!File.Exists(RefreshTokenPath) || string.IsNullOrWhiteSpace(appKey))
            throw new InvalidOperationException("Connect Dropbox from the Dropbox menu before saving links automatically.");

        var refreshToken = Encoding.UTF8.GetString(Unprotect(File.ReadAllBytes(RefreshTokenPath)));
        using var tokenResponse = await SendWithRateLimitRetryAsync(() => new HttpRequestMessage(HttpMethod.Post,
            "https://api.dropboxapi.com/oauth2/token")
        {
            Content = new FormUrlEncodedContent(
            [
                new("grant_type", "refresh_token"),
                new("refresh_token", refreshToken),
                new("client_id", appKey)
            ])
        });
        var tokenText = await tokenResponse.Content.ReadAsStringAsync();
        if (!tokenResponse.IsSuccessStatusCode)
            throw new InvalidOperationException($"Dropbox token refresh failed: {tokenText}");
        using var tokenJson = JsonDocument.Parse(tokenText);
        var accessToken = tokenJson.RootElement.GetProperty("access_token").GetString()!;

        var accountResponse = await PostApiAsync("users/get_current_account", accessToken, new { }, cancellationToken: cancellationToken);
        using var account = JsonDocument.Parse(accountResponse);
        var accountId = account.RootElement.GetProperty("account_id").GetString()!;
        var rootNamespaceId = account.RootElement.GetProperty("root_info").GetProperty("root_namespace_id").GetString();
        var localFolderPath = Path.GetFullPath(Path.GetDirectoryName(localFilePath)!);
        var localSize = new FileInfo(localFilePath).Length;
        var localHash = await Task.Run(() => GetDropboxContentHash(localFilePath), cancellationToken);

        var folder = await LocateRemoteFolderAsync(localFilePath, localFolderPath, localSize, localHash,
            accountId, rootNamespaceId, accessToken, progress, cancellationToken);
        if (folder is null) return null;

        var folderDropboxPath = folder.FolderPath;
        var headers = CreatePathRootHeaders(folder.UseAccountRoot, rootNamespaceId);

        var existingResponse = await PostApiAsync("sharing/list_shared_links", accessToken,
            new { path = folderDropboxPath, direct_only = true }, headers, cancellationToken);
        using var existing = JsonDocument.Parse(existingResponse);
        if (existing.RootElement.TryGetProperty("links", out var links) && links.GetArrayLength() > 0)
        {
            var publicLinks = links.EnumerateArray().Where(IsPublicLink).ToArray();
            var directLink = publicLinks.FirstOrDefault(link =>
                link.TryGetProperty("path_lower", out var path) &&
                string.Equals(path.GetString(), folderDropboxPath, StringComparison.OrdinalIgnoreCase));
            if (directLink.ValueKind == JsonValueKind.Object) return directLink.GetProperty("url").GetString();
            if (publicLinks.Length > 0) return publicLinks[0].GetProperty("url").GetString();
        }

        var createResponse = await PostApiAsync("sharing/create_shared_link_with_settings", accessToken,
            new { path = folderDropboxPath, settings = new { requested_visibility = "public" } }, headers, cancellationToken);
        using var created = JsonDocument.Parse(createResponse);
        if (!IsPublicLink(created.RootElement))
            throw new InvalidOperationException("Dropbox created the link with restricted visibility because of the folder or team sharing policy.");
        return created.RootElement.GetProperty("url").GetString();
    }

    private static bool IsPublicLink(JsonElement link)
    {
        if (!link.TryGetProperty("link_permissions", out var permissions) ||
            !permissions.TryGetProperty("resolved_visibility", out var visibility)) return false;
        var tag = visibility.ValueKind == JsonValueKind.Object && visibility.TryGetProperty(".tag", out var tagValue)
            ? tagValue.GetString()
            : visibility.ValueKind == JsonValueKind.String ? visibility.GetString() : null;
        return string.Equals(tag, "public", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> PostApiAsync(string endpoint, string accessToken, object body,
        IReadOnlyDictionary<string, string>? extraHeaders = null, CancellationToken cancellationToken = default)
    {
        using var response = await SendWithRateLimitRetryAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "https://api.dropboxapi.com/2/" + endpoint);
            request.Headers.Authorization = new("Bearer", accessToken);
            if (extraHeaders is not null)
                foreach (var header in extraHeaders) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            return request;
        }, cancellationToken);
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Dropbox {endpoint} failed: {text}");
        return text;
    }

    private static async Task<HttpResponseMessage> SendWithRateLimitRetryAsync(Func<HttpRequestMessage> createRequest,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = createRequest();
            var response = await Http.SendAsync(request, cancellationToken);
            var transient = response.StatusCode == System.Net.HttpStatusCode.TooManyRequests ||
                (int)response.StatusCode >= 500;
            if (!transient || attempt >= 4) return response;

            var retryAfter = response.Headers.RetryAfter?.Delta;
            if (retryAfter is null && response.Headers.RetryAfter?.Date is DateTimeOffset retryDate)
                retryAfter = retryDate - DateTimeOffset.UtcNow;
            var delay = retryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
            if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
            if (delay > TimeSpan.FromMinutes(1)) delay = TimeSpan.FromMinutes(1);
            response.Dispose();
            await Task.Delay(delay, cancellationToken);
        }
    }

    private async Task<DropboxSearchMatch?> LocateRemoteFolderAsync(string localFilePath, string localFolderPath, long localSize,
        string localHash, string accountId, string? rootNamespaceId, string accessToken, IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var cached = ReadDropboxFolderMappings().FirstOrDefault(mapping =>
            string.Equals(mapping.AccountId, accountId, StringComparison.Ordinal) &&
            string.Equals(mapping.LocalFolderPath, localFolderPath, StringComparison.OrdinalIgnoreCase));
        if (cached is not null)
        {
            var cachedFilePath = JoinDropboxPath(cached.DropboxFolderPath, Path.GetFileName(localFilePath));
            var cachedHeaders = CreatePathRootHeaders(cached.UseAccountRoot, rootNamespaceId);
            await WaitForRemoteVideoAsync(localSize, localHash, cachedFilePath, accessToken, cachedHeaders,
                progress, cancellationToken);
            return new DropboxSearchMatch(cachedFilePath, cached.DropboxFolderPath, cached.UseAccountRoot, localSize, localHash);
        }

        progress?.Report("Looking for the saved video in Dropbox…");
        var contexts = new List<(bool UseAccountRoot, IReadOnlyDictionary<string, string> Headers)>();
        if (!string.IsNullOrWhiteSpace(rootNamespaceId))
            contexts.Add((true, CreatePathRootHeaders(useAccountRoot: true, rootNamespaceId)));
        contexts.Add((false, CreatePathRootHeaders(useAccountRoot: false, rootNamespaceId)));

        var deadline = DateTimeOffset.UtcNow.AddMinutes(30);
        var attempt = 0;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var context in contexts)
            {
                var matches = await SearchForVideoAsync(Path.GetFileName(localFilePath), localSize, localHash,
                    context.UseAccountRoot, context.Headers, accessToken, cancellationToken);
                if (matches.Count == 0) continue;

                var selected = SelectBestDropboxMatch(matches, localFolderPath);
                SaveDropboxFolderMapping(new DropboxFolderMapping(accountId, localFolderPath,
                    selected.FolderPath, selected.UseAccountRoot));
                return selected;
            }

            progress?.Report("Waiting for Dropbox to finish syncing the saved video…");
            var seconds = attempt++ < 6 ? 5 : 15;
            await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken);
        }

        if (!IsDropboxPath(localFilePath)) return null;
        throw new TimeoutException("Dropbox has not finished syncing this video yet. The row will stay marked as syncing; retry after Dropbox finishes.");
    }

    private static async Task<List<DropboxSearchMatch>> SearchForVideoAsync(string fileName, long localSize,
        string localHash, bool useAccountRoot, IReadOnlyDictionary<string, string> headers, string accessToken,
        CancellationToken cancellationToken)
    {
        var responseText = await PostApiAsync("files/search_v2", accessToken,
            new { query = fileName, options = new { path = "", max_results = 100, filename_only = true } },
            headers, cancellationToken);
        using var response = JsonDocument.Parse(responseText);
        if (!response.RootElement.TryGetProperty("matches", out var matches)) return [];

        var found = new List<DropboxSearchMatch>();
        foreach (var match in matches.EnumerateArray())
        {
            if (!match.TryGetProperty("metadata", out var metadata)) continue;
            if (metadata.TryGetProperty("metadata", out var wrappedMetadata)) metadata = wrappedMetadata;
            if (metadata.TryGetProperty(".tag", out var tag) &&
                !string.Equals(tag.GetString(), "file", StringComparison.OrdinalIgnoreCase)) continue;
            if (!metadata.TryGetProperty("name", out var name) ||
                !string.Equals(name.GetString(), fileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (!metadata.TryGetProperty("size", out var size) || size.GetInt64() != localSize) continue;
            if (!metadata.TryGetProperty("content_hash", out var hash) ||
                !string.Equals(hash.GetString(), localHash, StringComparison.OrdinalIgnoreCase)) continue;
            if (!metadata.TryGetProperty("path_display", out var pathValue) || string.IsNullOrWhiteSpace(pathValue.GetString())) continue;

            var filePath = pathValue.GetString()!;
            var separator = filePath.LastIndexOf('/');
            var folderPath = separator <= 0 ? "/" : filePath[..separator];
            found.Add(new DropboxSearchMatch(filePath, folderPath, useAccountRoot, localSize, localHash));
        }

        return found;
    }

    private static DropboxSearchMatch SelectBestDropboxMatch(IReadOnlyList<DropboxSearchMatch> matches,
        string localFolderPath)
    {
        var distinctMatches = matches
            .DistinctBy(match => $"{match.UseAccountRoot}:{match.FilePath}", StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (distinctMatches.Length == 1) return distinctMatches[0];
        var localFolderName = Path.GetFileName(localFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var sameName = distinctMatches.Where(match =>
            string.Equals(Path.GetFileName(match.FolderPath), localFolderName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (sameName.Length == 1) return sameName[0];
        throw new InvalidOperationException("Dropbox found identical copies of this video in multiple folders and couldn't safely identify the matching folder.");
    }

    private static async Task WaitForRemoteVideoAsync(long localSize, string localHash, string dropboxPath,
        string accessToken, IReadOnlyDictionary<string, string> headers, IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        progress?.Report("Waiting for Dropbox to upload the saved video…");
        var deadline = DateTimeOffset.UtcNow.AddMinutes(30);
        var attempt = 0;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var metadataText = await PostApiAsync("files/get_metadata", accessToken,
                    new { path = dropboxPath }, headers, cancellationToken);
                using var metadata = JsonDocument.Parse(metadataText);
                var root = metadata.RootElement;
                var remoteSize = root.TryGetProperty("size", out var sizeValue) ? sizeValue.GetInt64() : -1;
                var remoteHash = root.TryGetProperty("content_hash", out var hashValue) ? hashValue.GetString() : null;
                if (remoteSize == localSize && string.Equals(remoteHash, localHash, StringComparison.OrdinalIgnoreCase))
                    return;
                progress?.Report("Dropbox is syncing the saved video…");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("path/not_found", StringComparison.OrdinalIgnoreCase))
            {
                progress?.Report("Waiting for Dropbox to upload the saved video…");
            }

            var seconds = attempt++ < 6 ? 5 : 15;
            await Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken);
        }
        throw new TimeoutException("Dropbox has not finished syncing this video yet. The row will stay marked as syncing; retry after Dropbox finishes.");
    }

    private static Dictionary<string, string> CreatePathRootHeaders(bool useAccountRoot, string? rootNamespaceId)
    {
        if (!useAccountRoot || string.IsNullOrWhiteSpace(rootNamespaceId)) return [];
        return new Dictionary<string, string>
        {
            ["Dropbox-API-Path-Root"] = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                [".tag"] = "root",
                ["root"] = rootNamespaceId
            })
        };
    }

    private static string JoinDropboxPath(string folderPath, string fileName) =>
        folderPath.TrimEnd('/') + "/" + fileName;

    private static IReadOnlyList<DropboxFolderMapping> ReadDropboxFolderMappings()
    {
        try
        {
            if (!File.Exists(DropboxFolderMappingsPath)) return [];
            return JsonSerializer.Deserialize<List<DropboxFolderMapping>>(File.ReadAllText(DropboxFolderMappingsPath)) ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    private static void SaveDropboxFolderMapping(DropboxFolderMapping mapping)
    {
        var mappings = ReadDropboxFolderMappings()
            .Where(existing => !string.Equals(existing.AccountId, mapping.AccountId, StringComparison.Ordinal) ||
                !string.Equals(existing.LocalFolderPath, mapping.LocalFolderPath, StringComparison.OrdinalIgnoreCase))
            .Append(mapping)
            .ToArray();
        Directory.CreateDirectory(AppDataDirectory);
        var temporaryPath = DropboxFolderMappingsPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(mappings));
        File.Move(temporaryPath, DropboxFolderMappingsPath, overwrite: true);
    }

    private static string GetDropboxContentHash(string path)
    {
        const int blockSize = 4 * 1024 * 1024;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, blockSize, FileOptions.SequentialScan);
        using var wholeHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[blockSize];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            wholeHash.AppendData(SHA256.HashData(buffer.AsSpan(0, read)));
        return Convert.ToHexString(wholeHash.GetHashAndReset()).ToLowerInvariant();
    }

    private static bool IsInsideCloudSyncRoot(string localPath) => TryGetDropboxSyncRoot(localPath, out _);

    private static bool TryGetDropboxSyncRoot(string localPath, out string syncRootPath)
    {
        syncRootPath = "";
        try
        {
            var fullPath = Path.GetFullPath(localPath);
            var directoryPath = File.Exists(fullPath) ? Path.GetDirectoryName(fullPath) : fullPath;
            if (string.IsNullOrWhiteSpace(directoryPath)) return false;
            var directory = new DirectoryInfo(directoryPath);
            if (!TryGetCloudProviderName(directory.FullName, out var providerName) ||
                !providerName.Contains("Dropbox", StringComparison.OrdinalIgnoreCase)) return false;

            syncRootPath = directory.FullName;
            for (var parent = directory.Parent; parent is not null; parent = parent.Parent)
            {
                if (!TryGetCloudProviderName(parent.FullName, out var parentProvider) ||
                    !string.Equals(providerName, parentProvider, StringComparison.OrdinalIgnoreCase)) break;
                syncRootPath = parent.FullName;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException) { }
        return false;
    }

    private static bool TryGetCloudProviderName(string path, out string providerName)
    {
        providerName = "";
        IntPtr buffer = IntPtr.Zero;
        try
        {
            const int providerInfoClass = 2;
            const int providerBufferSize = 4096;
            buffer = Marshal.AllocHGlobal(providerBufferSize);
            var result = CfGetSyncRootInfoByPath(path, providerInfoClass, buffer, providerBufferSize, out _);
            if (result < 0) return false;
            providerName = Marshal.PtrToStringUni(IntPtr.Add(buffer, sizeof(int)), 255) ?? "";
            return !string.IsNullOrWhiteSpace(providerName);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ExternalException or ArgumentException) { return false; }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("CldApi.dll", CharSet = CharSet.Unicode, EntryPoint = "CfGetSyncRootInfoByPath")]
    private static extern int CfGetSyncRootInfoByPath(string filePath, int infoClass, IntPtr infoBuffer,
        uint infoBufferLength, out uint returnedLength);

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Protect(byte[] data) => TransformDpapi(data, protect: true);
    private static byte[] Unprotect(byte[] data) => TransformDpapi(data, protect: false);

    private static byte[] TransformDpapi(byte[] input, bool protect)
    {
        var inputPointer = Marshal.AllocHGlobal(input.Length);
        Marshal.Copy(input, 0, inputPointer, input.Length);
        try
        {
            var blob = new DataBlob { Size = input.Length, Data = inputPointer };
            var ok = protect
                ? CryptProtectData(ref blob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output)
                : CryptUnprotectData(ref blob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out output);
            if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(inputPointer); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct DataBlob { public int Size; public IntPtr Data; }
    [DllImport("Crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("Crypt32.dll", SetLastError = true)] private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("Kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}

internal sealed record DropboxWorkspace(string AccountType, string LocalPath);

internal sealed class DropboxCodeDialog : Window
{
    private readonly TextBox _codeBox;
    private readonly TextBlock _errorText;
    private readonly Action _retryBrowser;
    private readonly Func<string, Task> _connectAsync;

    private DropboxCodeDialog(Action retryBrowser, Func<string, Task> connectAsync)
    {
        _retryBrowser = retryBrowser;
        _connectAsync = connectAsync;
        Title = "Connect Dropbox";
        Width = 500;
        MinWidth = 500;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 38,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0),
            UseAeroCaptionButtons = false
        });
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(12, 14, 19));
        Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(242, 243, 247));
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI");

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(38) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var titleBar = new Grid { Background = new SolidColorBrush(Color.FromRgb(16, 19, 26)) };
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0)
        };
        var iconPath = Path.Combine(AppContext.BaseDirectory, "icon.png");
        if (File.Exists(iconPath))
            titleContent.Children.Add(new Image
            {
                Source = new BitmapImage(new System.Uri(iconPath)),
                Width = 16,
                Height = 16
            });
        titleContent.Children.Add(new TextBlock
        {
            Text = "Playable Showcase",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(232, 234, 240)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        });
        titleContent.Children.Add(new TextBlock
        {
            Text = "· Connect Dropbox",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(146, 153, 170)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        });
        titleBar.Children.Add(titleContent);
        var closeButton = new Button
        {
            Content = "\u00D7",
            Style = (Style)Application.Current.FindResource("WindowCloseButtonStyle"),
            ToolTip = "Close"
        };
        WindowChrome.SetIsHitTestVisibleInChrome(closeButton, true);
        closeButton.Click += (_, _) => Close();
        Grid.SetColumn(closeButton, 1);
        titleBar.Children.Add(closeButton);
        root.Children.Add(titleBar);

        var layout = new Grid { Margin = new Thickness(22, 20, 22, 18) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var instructions = new TextBlock
        {
            Text = "Approve Playable Showcase in Dropbox, then paste Dropbox's one-time code here.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Margin = new Thickness(0, 0, 0, 14)
        };
        layout.Children.Add(instructions);

        _codeBox = new TextBox
        {
            Height = 38,
            Padding = new Thickness(10, 7, 10, 7),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(17, 20, 28)),
            Foreground = Foreground,
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(52, 57, 71)),
            BorderThickness = new Thickness(1),
            FontSize = 13,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        Grid.SetRow(_codeBox, 1);
        layout.Children.Add(_codeBox);

        _errorText = new TextBlock
        {
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 133, 141)),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Margin = new Thickness(0, 7, 0, 0),
            Visibility = Visibility.Collapsed
        };
        Grid.SetRow(_errorText, 2);
        layout.Children.Add(_errorText);

        var buttons = new Grid { Margin = new Thickness(0, 16, 0, 0) };
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var retryButton = new Button { Content = "Retry in browser", MinWidth = 130, Height = 36, Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0) };
        retryButton.Click += (_, _) =>
        {
            try
            {
                _codeBox.Clear();
                _retryBrowser();
                _errorText.Visibility = Visibility.Collapsed;
                _codeBox.Focus();
            }
            catch (Exception ex)
            {
                _errorText.Text = ex.Message;
                _errorText.Visibility = Visibility.Visible;
            }
        };
        Grid.SetColumn(retryButton, 0);
        buttons.Children.Add(retryButton);

        var cancelButton = new Button { Content = "Cancel", MinWidth = 82, Height = 36, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        Grid.SetColumn(cancelButton, 2);
        buttons.Children.Add(cancelButton);

        var connectButton = new Button
        {
            Content = "Connect",
            MinWidth = 94,
            Height = 36,
            IsDefault = true,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(128, 104, 248)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(128, 104, 248))
        };
        connectButton.Click += async (_, _) =>
        {
            var code = _codeBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(code))
            {
                _errorText.Text = "Paste the one-time code from Dropbox first.";
                _errorText.Visibility = Visibility.Visible;
                _codeBox.Focus();
                return;
            }

            connectButton.IsEnabled = false;
            connectButton.Content = "Connecting…";
            try
            {
                await _connectAsync(code);
                DialogResult = true;
            }
            catch (Exception ex)
            {
                _errorText.Text = $"{ex.Message} Click Retry in browser to start a fresh authorization.";
                _errorText.Visibility = Visibility.Visible;
                _codeBox.SelectAll();
                _codeBox.Focus();
            }
            finally
            {
                if (IsVisible)
                {
                    connectButton.IsEnabled = true;
                    connectButton.Content = "Connect";
                }
            }
        };
        Grid.SetColumn(connectButton, 3);
        buttons.Children.Add(connectButton);

        Grid.SetRow(buttons, 3);
        layout.Children.Add(buttons);
        Grid.SetRow(layout, 1);
        root.Children.Add(layout);
        Content = root;
        Loaded += (_, _) => _codeBox.Focus();
    }

    public static bool Show(Window owner, Action retryBrowser, Func<string, Task> connectAsync)
    {
        var dialog = new DropboxCodeDialog(retryBrowser, connectAsync) { Owner = owner };
        return dialog.ShowDialog() == true;
    }
}
