using System.Windows;

namespace FullHouseAudio;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length > 0 && e.Args[0] == "--selftest")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            await SelfTest.RunAsync(e.Args);
            Shutdown();
            return;
        }
        new MainWindow().Show();
    }
}
