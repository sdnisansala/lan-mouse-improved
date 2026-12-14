using Microsoft.Windows.AppLifecycle;
using Microsoft.UI.Xaml;

namespace LanMouse.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var startToTray = AppInstance.GetCurrent().GetActivatedEventArgs().Kind == ExtendedActivationKind.StartupTask;
        _window = new MainWindow(startToTray);
        _window.Activate();
    }
}
