using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace PlayableRecorder;

internal static class TemporaryFileCleaner
{
    private const string HelperResourceName = "PlayableRecorder.Clear-Temporary-Files.ps1";

    public static void Start()
    {
        var localRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlayableRecorder");
        var jobDirectory = Path.Combine(Path.GetTempPath(), "PlayableRecorder-Cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(jobDirectory);
        var helperPath = Path.Combine(jobDirectory, "Clear-Temporary-Files.ps1");
        var jobPath = Path.Combine(jobDirectory, "job.json");
        var targets = new[]
        {
            Path.Combine(localRoot, "CefCache"),
            Path.Combine(localRoot, "PreparedHtml"),
            UpdateService.GetUpdatesDirectory(),
            Path.Combine(Path.GetTempPath(), "PlayableRecorder"),
            Path.Combine(localRoot, "tutorial-seen.flag")
        };

        try
        {
            using (var resource = typeof(TemporaryFileCleaner).Assembly.GetManifestResourceStream(HelperResourceName)
                ?? throw new InvalidOperationException("The temporary-file cleanup helper is missing from this build."))
            using (var helper = File.Create(helperPath))
                resource.CopyTo(helper);

            using var parent = Process.GetCurrentProcess();
            var job = new CleanupJob(
                parent.Id,
                parent.StartTime.ToUniversalTime().Ticks,
                targets,
                jobDirectory);
            File.WriteAllText(jobPath, JsonSerializer.Serialize(job, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(powershell)) powershell = "powershell.exe";
            var startInfo = new ProcessStartInfo
            {
                FileName = powershell,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetTempPath()
            };
            startInfo.ArgumentList.Add("-STA");
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(helperPath);
            startInfo.ArgumentList.Add(jobPath);

            using var cleaner = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Could not start the temporary-file cleanup window.");
        }
        catch
        {
            try { Directory.Delete(jobDirectory, recursive: true); }
            catch { }
            throw;
        }
    }

    private sealed record CleanupJob(int ProcessId, long ProcessStartTimeUtcTicks, string[] Targets, string HelperDirectory);
}
