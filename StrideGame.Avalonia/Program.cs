using System.IO;
using Avalonia;
using StrideGame.Hosting;

namespace StrideGame.Avalonia;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        LaunchOptions.ThreadMode = LaunchOptions.ParseArgs(args);

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                LogException("AppDomainUnhandledException", ex);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogException("UnobservedTaskException", e.Exception);
        };

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .With(new Win32PlatformOptions
            {
                RenderingMode = [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
            })
            .LogToTrace();

    internal static void LogException(string source, Exception ex)
    {
        if (string.IsNullOrEmpty(LaunchOptions.LogFilePath))
            return;

        try
        {
            File.AppendAllText(LaunchOptions.LogFilePath, $"[{DateTime.Now:HH:mm:ss.fff}] UNHANDLED ({source}): {ex}{Environment.NewLine}");
        }
        catch { }
    }
}
