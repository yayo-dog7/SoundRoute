using System.Windows;
using System.Windows.Threading;
using SoundRoute.Services;

namespace SoundRoute;

public partial class App : Application
{
    public static LocalLogger Logger { get; } = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnCurrentDomainUnhandledException;

        // Remove the previous exe left by a one-click update.
        UpdateCheckService.CleanupOldExe();

        Logger.Info("SoundRoute starting.");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Logger.Info($"SoundRoute exiting with code {e.ApplicationExitCode}.");
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Logger.Error("Unhandled UI exception.", e.Exception);
        e.Handled = true;
        MessageBox.Show(
            $"予期しないエラーが発生しました。\nログ: {Logger.CurrentLogPath}\n\n{e.Exception.Message}",
            "SoundRoute",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private void OnCurrentDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            Logger.Error("Unhandled domain exception.", ex);
        }
        else
        {
            Logger.Error($"Unhandled non-Exception domain error: {e.ExceptionObject}");
        }
    }
}
