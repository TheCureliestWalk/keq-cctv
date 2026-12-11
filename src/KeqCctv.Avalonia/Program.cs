using System.Security.Principal;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace KeqCctv.Desktop;

internal static class Program
{
    internal static bool RecorderAvailable { get; private set; }

    [STAThread]
    private static int Main(string[] args)
    {
        using var user = WindowsIdentity.GetCurrent();
        using var instance = new Mutex(false, $@"Local\KeqCctv-{user.User?.Value}");
        var demo = args.Contains("--demo") || args.Contains("--smoke-test");
        var owns = false;
        if (!demo)
        {
            try { owns = instance.WaitOne(0); }
            catch (AbandonedMutexException) { owns = true; }
        }
        RecorderAvailable = owns;
        try
        {
            return AppBuilder.Configure<WorkspaceApp>().UsePlatformDetect()
                .StartWithClassicDesktopLifetime(args);
        }
        finally { if (owns) instance.ReleaseMutex(); }
    }
}

public sealed partial class WorkspaceApp : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var args = desktop.Args ?? [];
            var smoke = args.Contains("--smoke-test");
            var workspace = new WorkspaceWindow(smoke || args.Contains("--demo"), Program.RecorderAvailable);
            desktop.MainWindow = workspace;
            if (smoke) workspace.Opened += async (_, _) => desktop.Shutdown(await workspace.CheckDemo(args));
        }
        base.OnFrameworkInitializationCompleted();
    }
}
