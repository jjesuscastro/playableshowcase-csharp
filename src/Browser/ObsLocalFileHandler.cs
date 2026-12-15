using CefSharp;
using System.IO;

namespace PlayableRecorder;

/// <summary>
/// Serves local playable files using the same http://absolute/ mapping as obs-browser.
/// </summary>
internal sealed class ObsLocalFileHandler : ISchemeHandlerFactory
{
    private string? _rootDirectory;

    public void SetRootDirectory(string path) =>
        Volatile.Write(ref _rootDirectory, Path.GetFullPath(path));

    public IResourceHandler Create(IBrowser browser, IFrame frame, string schemeName, IRequest request)
    {
        var rootDirectory = Volatile.Read(ref _rootDirectory);
        if (string.IsNullOrEmpty(rootDirectory) || !Uri.TryCreate(request.Url, UriKind.Absolute, out var uri))
            return null!;

        var decodedPath = Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/');
        var filePath = Path.GetFullPath(decodedPath);
        var rootPrefix = Path.EndsInDirectorySeparator(rootDirectory)
            ? rootDirectory
            : rootDirectory + Path.DirectorySeparatorChar;
        if (!filePath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(filePath))
            return null!;

        var extension = Path.GetExtension(filePath).TrimStart('.');
        var mimeType = string.IsNullOrEmpty(extension) ? string.Empty : Cef.GetMimeType(extension);
        return ResourceHandler.FromFilePath(filePath,
            string.IsNullOrEmpty(mimeType) ? "application/octet-stream" : mimeType,
            autoDisposeStream: true);
    }
}
