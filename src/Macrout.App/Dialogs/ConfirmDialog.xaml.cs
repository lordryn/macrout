using System.Windows;
using System.Windows.Interop;
using Macrout.Core.Interop;

namespace Macrout.App.Dialogs;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog(string title, string message, string confirmLabel = "Confirm", string? cancelLabel = "Cancel", bool isDestructive = false)
    {
        InitializeComponent();

        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        BtnPrimary.Content = confirmLabel;

        if (isDestructive)
        {
            BtnPrimary.Style = (Style)FindResource("RecordButtonStyle");
        }

        if (string.IsNullOrEmpty(cancelLabel))
        {
            BtnSecondary.Visibility = Visibility.Collapsed;
        }
        else
        {
            BtnSecondary.Content = cancelLabel;
        }

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32WindowInterop.ApplyDarkChromeAndRoundedCorners(hwnd);
        };
    }

    public static bool Ask(Window owner, string title, string message, string confirmLabel = "Continue", bool isDestructive = false)
    {
        var dlg = new ConfirmDialog(title, message, confirmLabel, "Cancel", isDestructive)
        {
            Owner = owner
        };
        return dlg.ShowDialog() == true;
    }

    public static void Alert(Window owner, string title, string message)
    {
        var dlg = new ConfirmDialog(title, message, "OK", cancelLabel: null, isDestructive: false)
        {
            Owner = owner
        };
        _ = dlg.ShowDialog();
    }

    private void BtnConfirm_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
