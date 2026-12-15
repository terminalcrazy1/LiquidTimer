using System.Windows;
using LiquidTimer.Core;

namespace LiquidTimer.Desktop;

public partial class App : Application
{
    public static new App Current => (App)Application.Current;

    public TimerStore Store { get; }
    public JsonSyncConfigStore ConfigStore { get; }
    public SyncService Sync { get; }

    public App()
    {
        Store = new TimerStore(new JsonStateFileStore());
        ConfigStore = new JsonSyncConfigStore();
        Sync = new SyncService(Store, ConfigStore.Load(), ConfigStore);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Sync.Dispose();
        base.OnExit(e);
    }
}
