using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using System.Linq;

namespace NetControl;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Not "last window": closing the small monitor must not quit an app that lives in the tray.
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            var window = new MainWindow();
            if (desktop.Args?.Contains(StartWithWindows.TrayArg) == true)
            {
                // Avalonia shows whatever is the main window when it starts, so set it just after.
                Dispatcher.UIThread.Post(() =>
                {
                    desktop.MainWindow = window;
                    window.StartInTray();
                });
            }
            else
            {
                desktop.MainWindow = window;
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}