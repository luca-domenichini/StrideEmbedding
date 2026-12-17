using System.IO;
using System.Windows;
using StrideGame.Hosting;

namespace StrideGame.Wpf;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        LaunchOptions.ThreadMode = LaunchOptions.ParseArgs(e.Args);

        DispatcherUnhandledException += (_, args) =>
        {
            LogException("DispatcherUnhandledException", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                LogException("AppDomainUnhandledException", ex);
        };

        MainWindow window = new(LaunchOptions.ThreadMode);
        MainWindow = window;
        window.Show();
    }

    private static void LogException(string source, Exception ex)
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
