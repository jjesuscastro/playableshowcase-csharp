using System.IO;

namespace PlayableRecorder;

internal static class RecordingTempStorage
{
    private static string PreferencePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PlayableRecorder", "temporary-recording-folder.txt");

    public static string DefaultRoot => Path.Combine(Path.GetTempPath(), "PlayableRecorder");

    public static string PreferredRoot
    {
        get
        {
            try
            {
                var configuredFolder = File.ReadAllText(PreferencePath).Trim();
                if (!string.IsNullOrWhiteSpace(configuredFolder) && Directory.Exists(configuredFolder))
                    return Path.GetFullPath(configuredFolder);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }

            return DefaultRoot;
        }
    }

    public static void SavePreference(string folder)
    {
        var fullPath = Path.GetFullPath(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(PreferencePath)!);
        File.WriteAllText(PreferencePath, fullPath);
    }

    public static string CreateWorkingDirectory()
    {
        var preferredRoot = PreferredRoot;
        try
        {
            return CreateWorkingDirectoryUnder(preferredRoot);
        }
        catch (Exception ex) when (preferredRoot != DefaultRoot &&
            ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return CreateWorkingDirectoryUnder(DefaultRoot);
        }
    }

    private static string CreateWorkingDirectoryUnder(string root)
    {
        Directory.CreateDirectory(root);
        var workingDirectory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workingDirectory);
        return workingDirectory;
    }
}
