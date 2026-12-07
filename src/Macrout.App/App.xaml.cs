using System.IO;
using System.Windows;
using System.Windows.Threading;
using Macrout.App.Dialogs;
using Macrout.Core.Input;
using Macrout.Core.Models;

namespace Macrout.App;

public partial class App : Application
{
    private bool _isVerifyMode;

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _isVerifyMode = e.Args.Contains("--verify-startup", StringComparer.OrdinalIgnoreCase);

        var mainWindow = new MainWindow();
        MainWindow = mainWindow;

        if (_isVerifyMode)
        {
            var hkDialog = new HotkeyDialog(HotkeyBinding.DefaultRecord, HotkeyBinding.DefaultPlay);
            var trDialog = new TransparencyDialog(90, _ => { });

            mainWindow.Show();
            mainWindow.UpdateLayout();

            var verifyPath = Path.Combine(Path.GetTempPath(), "macrout_verify.txt");
            File.WriteAllText(verifyPath, $"VERIFY_OK:{mainWindow.Title}");

            hkDialog.Close();
            trDialog.Close();
            mainWindow.Close();
            Shutdown(0);
            return;
        }

        mainWindow.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Macrout");
            Directory.CreateDirectory(logDir);
            File.AppendAllText(
                Path.Combine(logDir, "crash.log"),
                $"[{DateTimeOffset.Now:O}] {e.Exception}\n\n");
        }
        catch
        {
        }

        if (_isVerifyMode)
        {
            e.Handled = true;
            Shutdown(1);
            return;
        }

        MessageBox.Show(
            $"An unexpected UI error occurred:\n{e.Exception.Message}",
            "Macrout Error",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
