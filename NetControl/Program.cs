using Avalonia;
using NetControl.Updates;
using System;

namespace NetControl;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == UpdateInstaller.VersionArg)
        {
            Console.WriteLine(AppVersion.Current);
            return;
        }
        UpdateInstaller.WaitForPrevious(args);

        if (!SingleInstance.TryAcquire())
        {
            SingleInstance.AskRunningCopyToShow();
            return;
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
