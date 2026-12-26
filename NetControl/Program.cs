using Avalonia;
using NetControl.Updates;
using System;
using System.Threading;

namespace NetControl;

class Program
{
    // Held for the whole process so a second copy sees the instance is taken.
    private static Mutex _singleInstance;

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

        // One copy at a time: two instances both ARP-spoofing fight over the network and can
        // overwrite each other's saved data. If we can't tell (locked down platform), start anyway.
        if (!TryBecomeSingleInstance()) return;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    private static bool TryBecomeSingleInstance()
    {
        try
        {
            _singleInstance = new Mutex(initiallyOwned: true, "NetControl.SingleInstance", out bool createdNew);
            return createdNew;
        }
        catch
        {
            return true; // couldn't check — don't block the user from launching
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
