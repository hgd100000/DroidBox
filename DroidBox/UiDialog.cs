using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DroidBox;

/// <summary>
/// Centers MessageBox popups and provides theme-aware custom semantic button choice dialogs.
/// </summary>
public static class UiDialog
{
    public static MessageBoxResult Show(
        string message,
        string title,
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage icon = MessageBoxImage.Information,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        var owner = Application.Current?.MainWindow;
        if (owner != null && owner.IsVisible)
            return MessageBox.Show(owner, message, title, buttons, icon, defaultResult);
        return MessageBox.Show(message, title, buttons, icon, defaultResult);
    }

    /// <summary>
    /// Shows a centered, theme-aware dialog with custom button labels.
    /// Returns the 0-based index of the clicked button, or -1 if closed/cancelled via X/Esc.
    /// </summary>
    public static int Choose(
        string message,
        string title,
        IReadOnlyList<string> options,
        int defaultIndex = 0,
        int cancelIndex = -1,
        bool isWarning = false)
    {
        var owner = Application.Current?.MainWindow;
        var win = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            MaxHeight = 520,
            Owner = owner != null && owner.IsVisible ? owner : null,
            WindowStartupLocation = owner != null && owner.IsVisible
                ? WindowStartupLocation.CenterOwner
                : WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false
        };
        if (Application.Current?.Resources["AppBgBrush"] is Brush bg)
            win.Background = bg;

        int picked = -1;
        var root = new StackPanel { Margin = new Thickness(16) };

        var msgBlock = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            LineHeight = 19,
            Margin = new Thickness(0, 0, 0, 16)
        };
        if (Application.Current?.Resources["TextPrimaryBrush"] is Brush fg)
            msgBlock.Foreground = fg;
        root.Children.Add(msgBlock);

        var btnPanel = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        for (int i = 0; i < options.Count; i++)
        {
            int idx = i;
            var btn = new Button
            {
                Content = options[i],
                Padding = new Thickness(12, 4, 12, 4),
                MinHeight = 26,
                MinWidth = 72,
                Margin = new Thickness(6, 4, 0, 0),
                IsDefault = i == defaultIndex,
                IsCancel = i == cancelIndex
            };

            string styleKey = i == defaultIndex
                ? (isWarning ? "DangerButton" : "PrimaryButton")
                : "TonalButton";
            if (Application.Current?.Resources[styleKey] is Style st)
                btn.Style = st;

            btn.Click += (_, _) =>
            {
                picked = idx;
                win.DialogResult = idx != cancelIndex;
            };
            btnPanel.Children.Add(btn);
        }

        root.Children.Add(btnPanel);
        win.Content = root;
        win.ShowDialog();
        return picked == cancelIndex ? -1 : picked;
    }
}
