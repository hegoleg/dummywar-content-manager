using System;
using System.Windows;
using DWCM.Core;

namespace DWCM.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("UI exception", args.Exception);
            MessageBox.Show("Ошибка: " + args.Exception.Message + "\n\nПодробности в журнале:\n" + Log.FilePath,
                "DummyWar Content Manager", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        try
        {
            var services = new AppServices();
            var startupUpdateError = UpdateHelper.TakeStartupError(AppContext.BaseDirectory);
            if (startupUpdateError != null)
                Log.Warn("Обновления: предыдущая установка не удалась (" + startupUpdateError.Code + ").");

            var window = new MainWindow(services, startupUpdateError);
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            Log.Error("startup", ex);
            MessageBox.Show("Не удалось запустить менеджер: " + ex.Message, "DWCM",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
