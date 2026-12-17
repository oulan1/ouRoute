using ouRoute.App.Services;

namespace ouRoute.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        bool perfHost = args.Any(a => string.Equals(a, "--perf-host", StringComparison.OrdinalIgnoreCase));
        bool perfAutostart = args.Any(a => string.Equals(a, "--perf-autostart", StringComparison.OrdinalIgnoreCase));

        // Enter lightweight headless Win32 console BEFORE loading WPF / DirectX into memory
        if (perfHost || perfAutostart)
        {
            return PerfConsoleHost.Run(perfAutostart);
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
