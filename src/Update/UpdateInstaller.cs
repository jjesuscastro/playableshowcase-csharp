using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace PlayableRecorder;

internal static class UpdateInstaller
{
    private const string HelperResourceName = "PlayableRecorder.Install-Update.ps1";

    public static string Start(string stagedPackage, string version, bool singleFile)
    {
        if (!UpdateService.TryGetInstallTarget(out var runningSingleFile, out var installTarget) || runningSingleFile != singleFile)
            throw new InvalidOperationException("This app location cannot be updated automatically. Download the latest release manually.");
        if (!File.Exists(stagedPackage)) throw new FileNotFoundException("The staged update package is missing.", stagedPackage);

        var targetDirectory = singleFile ? Path.GetDirectoryName(installTarget)! : Directory.GetParent(installTarget)!.FullName;
        var probePath = Path.Combine(targetDirectory, $".PlayableShowcase-write-check-{Guid.NewGuid():N}.tmp");
        try
        {
            using (File.Create(probePath)) { }
        }
        catch (Exception ex)
        {
            throw new IOException("The app folder is not writable. Move Playable Showcase to a writable folder, then check for updates again.", ex);
        }
        finally
        {
            if (File.Exists(probePath)) File.Delete(probePath);
        }

        var updateDirectory = UpdateService.GetUpdatesDirectory();
        Directory.CreateDirectory(updateDirectory);
        var id = Guid.NewGuid().ToString("N");
        var helperPath = Path.Combine(updateDirectory, $"install-update-{id}.ps1");
        var jobPath = Path.Combine(updateDirectory, $"install-update-{id}.json");
        var markerPath = Path.Combine(updateDirectory, $"install-update-{id}.started");
        var errorPath = Path.Combine(updateDirectory, $"update-error-{id}.txt");

        using (var resource = typeof(UpdateInstaller).Assembly.GetManifestResourceStream(HelperResourceName)
            ?? throw new InvalidOperationException("The update helper is missing from this build."))
        using (var helper = File.Create(helperPath))
            resource.CopyTo(helper);

        using var parentProcess = Process.GetCurrentProcess();
        var job = new UpdateJob(
            singleFile ? "single-file" : "portable",
            Environment.ProcessId,
            parentProcess.StartTime.ToUniversalTime().Ticks,
            installTarget,
            stagedPackage,
            version,
            ComputeFileSha256(stagedPackage),
            markerPath,
            errorPath);
        File.WriteAllText(jobPath, JsonSerializer.Serialize(job, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell)) powershell = "powershell.exe";
        var startInfo = new ProcessStartInfo
        {
            FileName = powershell,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = updateDirectory
        };
        startInfo.ArgumentList.Add("-STA");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(helperPath);
        startInfo.ArgumentList.Add(jobPath);

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null) throw new InvalidOperationException("Could not start the update helper.");
        }
        catch
        {
            TryDelete(helperPath);
            TryDelete(jobPath);
            throw;
        }

        return $"Update to v{version} will install after Playable Showcase closes.";
    }

    private static string ComputeFileSha256(string path)
    {
        IOException? lastError = null;
        for (var attempt = 1; attempt <= 20; attempt++)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return Convert.ToHexString(SHA256.HashData(file));
            }
            catch (IOException ex)
            {
                lastError = ex;
                if (attempt < 20) Thread.Sleep(500);
            }
        }
        throw new IOException($"The staged update file is still in use or unreadable: {path}", lastError);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { }
    }

    private sealed record UpdateJob(
        string Mode,
        int ParentProcessId,
        long ParentProcessStartTimeUtcTicks,
        string InstallTarget,
        string StagedPackage,
        string Version,
        string Sha256,
        string MarkerPath,
        string ErrorPath);
}
