using System.Security.Principal;
using System.Windows;

namespace KeqCctv;

public partial class App : Application
{
    private Mutex? instance;
    private bool ownsInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var smoke = e.Args.Contains("--smoke-test");
        if (!smoke)
        {
            using var identity = WindowsIdentity.GetCurrent();
            instance = new Mutex(false, $@"Local\KeqCctv-{identity.User?.Value}");
            try { ownsInstance = instance.WaitOne(0); }
            catch (AbandonedMutexException) { ownsInstance = true; }
            if (!ownsInstance)
            {
                MessageBox.Show("Keq CCTV is already open for this Windows user.", "Keq CCTV");
                Shutdown();
                return;
            }
        }
        var window = new MainWindow(smoke);
        MainWindow = window;
        window.Show();
        if (smoke)
            window.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    var preview = e.Args.SkipWhile(a => a != "--preview").Skip(1).FirstOrDefault();
                    window.SmokeTest(preview);
                    window.Close();
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(error);
                    Environment.Exit(1);
                }
            }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (ownsInstance) instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }
}
