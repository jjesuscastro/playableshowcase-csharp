using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;

namespace PlayableRecorder;

public static class Program
{
    private const string InstanceMutexName = "Local\\PlayableShowcase.SingleInstance";
    private const int ShowNormal = 5;
    private const int ShowRestore = 9;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(IntPtr windowHandle, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr windowHandle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr windowHandle);

    [STAThread]
    public static int Main(string[] args)
    {
#if CEF_SINGLE_FILE
        var subprocessExitCode = CefSharp.BrowserSubprocess.SelfHost.Main(args);
        if (subprocessExitCode >= 0) return subprocessExitCode;
#endif

        using var instanceMutex = new Mutex(initiallyOwned: false, InstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            FocusExistingInstance();
            return 0;
        }

        instanceMutex.WaitOne();
        try
        {
            var app = new App();
            app.InitializeComponent();
            return app.Run();
        }
        finally
        {
            instanceMutex.ReleaseMutex();
        }
    }

    private static void FocusExistingInstance()
    {
        using var currentProcess = Process.GetCurrentProcess();
        for (var attempt = 0; attempt < 40; attempt++)
        {
            using var existingProcess = Process.GetProcessesByName(currentProcess.ProcessName)
                .FirstOrDefault(process => process.Id != currentProcess.Id);
            if (existingProcess is not null)
            {
                existingProcess.Refresh();
                var windowHandle = existingProcess.MainWindowHandle;
                if (windowHandle != IntPtr.Zero)
                {
                    ShowWindowAsync(windowHandle, IsIconic(windowHandle) ? ShowRestore : ShowNormal);
                    SetForegroundWindow(windowHandle);
                    return;
                }
            }

            Thread.Sleep(100);
        }
    }
}
