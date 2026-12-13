using System.Windows;

namespace PlayableRecorder;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
#if CEF_SINGLE_FILE
        var subprocessExitCode = CefSharp.BrowserSubprocess.SelfHost.Main(args);
        if (subprocessExitCode >= 0) return subprocessExitCode;
#endif

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
