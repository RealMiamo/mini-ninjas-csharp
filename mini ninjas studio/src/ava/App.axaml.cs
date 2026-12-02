using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace MiniNinjas.Studio.Ava;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // ⚠ A UI-THREAD EXCEPTION IS LOGGED, NOT FATAL: the studio's first crashes (a NaN camera)
        // killed the window over one bad mesh, with nothing written anywhere but the event log
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) => { Log("ui", e.Exception); e.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log("fatal", e.ExceptionObject as Exception);
    }

    /// <summary>studio_errors.log beside the exe: what went wrong, for a report.</summary>
    public static void Log(string where, Exception? e)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "studio_errors.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  [{where}] {e}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new StudioWindow(new Api());
        base.OnFrameworkInitializationCompleted();
    }
}
