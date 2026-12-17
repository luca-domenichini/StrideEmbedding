namespace StrideGame.Hosting;

/// <summary>
/// Selects which thread executes Stride's game loop (<c>Tick</c> / <c>Update</c> / <c>Draw</c>).
/// </summary>
public enum RenderThreadMode
{
    /// <summary>
    /// Dedicated background thread using <c>GameContextHeadless</c> (zero WinForms HWND).
    /// Matches SmartStore's existing <c>Stride-Thread</c> architecture.
    /// </summary>
    Background,

    /// <summary>
    /// WPF UI thread driven by <c>CompositionTarget.Rendering</c> via
    /// <c>GameContextWinforms(..., isUserManagingRun: true)</c> on an unshown, unparented control.
    /// </summary>
    Ui,
}

public static class LaunchOptions
{
    public static RenderThreadMode ThreadMode { get; set; } = RenderThreadMode.Ui;
    public static int? SmokeSeconds { get; set; }
    public static string? LogFilePath { get; set; }

    public static RenderThreadMode ParseArgs(string[] args)
    {
        RenderThreadMode mode = RenderThreadMode.Ui;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            if (arg.StartsWith("--smoke-seconds=", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(arg["--smoke-seconds=".Length..], out int seconds))
            {
                SmokeSeconds = seconds;
                continue;
            }

            if (arg.StartsWith("--log=", StringComparison.OrdinalIgnoreCase))
            {
                LogFilePath = arg["--log=".Length..];
                continue;
            }

            string? value = null;

            if (arg.StartsWith("--thread=", StringComparison.OrdinalIgnoreCase))
            {
                value = arg["--thread=".Length..];
            }
            else if (arg.Equals("--thread", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                value = args[++i];
            }

            if (value is null)
                continue;

            if (value.Equals("ui", StringComparison.OrdinalIgnoreCase))
                mode = RenderThreadMode.Ui;
            else if (value.Equals("background", StringComparison.OrdinalIgnoreCase) ||
                     value.Equals("bg", StringComparison.OrdinalIgnoreCase))
                mode = RenderThreadMode.Background;
        }

        return mode;
    }
}
