using System.Windows;
using System.Windows.Controls;

namespace LiquidTimer.Desktop.Dialogs;

/// <summary>Confirmation dialog replacing WinUI ContentDialog for destructive actions.</summary>
public static class ConfirmDialog
{
    public static bool Show(Window owner, string title, string message, string confirmText)
    {
        var dialog = new Window
        {
            Owner = owner,
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize,
        };
        Ui.SetBrush(dialog, Control.BackgroundProperty, Ui.SolidBackgroundKey, SystemColors.WindowBrush);

        var root = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(20) };
        root.Children.Add(Ui.Text(title, 18, bold: true).WithMargin(new Thickness(0, 0, 0, 10)));
        root.Children.Add(Ui.Text(message, 14).WithMargin(new Thickness(0, 0, 0, 16)));

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var cancel = Ui.Button("Cancel");
        cancel.Margin = new Thickness(0, 0, 8, 0);
        cancel.IsCancel = true;
        cancel.Click += (_, _) => dialog.DialogResult = false;
        buttons.Children.Add(cancel);

        var confirm = Ui.Button(confirmText, accent: true);
        confirm.IsDefault = true;
        confirm.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(confirm);
        root.Children.Add(buttons);

        dialog.Content = root;
        return dialog.ShowDialog() == true;
    }
}
