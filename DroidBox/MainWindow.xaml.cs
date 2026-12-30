using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DroidBox.Themes;
using DroidBox.ViewModels;

namespace DroidBox;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private bool _cleanupDone;
    private double _savedStatusHeight = 180;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        if (_vm.Config.RememberWindowSize)
        {
            if (_vm.Config.WindowWidth >= MinWidth) Width = _vm.Config.WindowWidth;
            if (_vm.Config.WindowHeight >= MinHeight) Height = _vm.Config.WindowHeight;
            _savedStatusHeight = Math.Max(125, _vm.Config.StatusPanelHeight);
            StatusRow.Height = new GridLength(_savedStatusHeight);
        }

        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.IsStatusPanelVisible))
                UpdateStatusRowLayout();
        };
        DataContext = _vm;
    }

    private void StatusSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (_vm.IsStatusPanelVisible && StatusRow.ActualHeight >= 125)
        {
            _savedStatusHeight = StatusRow.ActualHeight;
            if (_vm.Config.RememberWindowSize)
            {
                _vm.Config.StatusPanelHeight = _savedStatusHeight;
                _vm.Config.Save(_vm.Paths.ConfigFile);
            }
        }
    }

    private void UpdateStatusRowLayout()
    {
        if (_vm.IsStatusPanelVisible)
        {
            StatusRow.MinHeight = 125;
            StatusRow.Height = new GridLength(_savedStatusHeight >= 125 ? _savedStatusHeight : 190);
        }
        else
        {
            if (StatusRow.ActualHeight >= 125)
                _savedStatusHeight = StatusRow.ActualHeight;
            StatusRow.MinHeight = 0;
            StatusRow.Height = new GridLength(0);
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.Apply(_vm.ThemeMode, this);

        if (!_vm.Config.DisclaimerAccepted)
        {
            if (!ShowFirstLaunchDisclaimerDialog())
            {
                _cleanupDone = true;
                Application.Current.Shutdown();
                return;
            }

            _vm.Config.DisclaimerAccepted = true;
            _vm.Config.Save(_vm.Paths.ConfigFile);
        }

        _vm.StartPolling();
        _ = _vm.ProbeDeviceAsync();
    }

    private bool ShowFirstLaunchDisclaimerDialog()
    {
        var win = new Window
        {
            Title = "使用须知与免责声明",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Background = Resources["AppBgBrush"] as Brush ?? Application.Current.Resources["AppBgBrush"] as Brush
        };

        var textPrimary = Application.Current.Resources["TextPrimaryBrush"] as Brush ?? Brushes.Black;
        var textSecondary = Application.Current.Resources["TextSecondaryBrush"] as Brush ?? Brushes.Gray;
        var borderBrush = Application.Current.Resources["BorderBrushSubtle"] as Brush ?? Brushes.Gray;
        var accentSoft = Application.Current.Resources["AccentSoftBrush"] as Brush ?? Brushes.LightBlue;
        var accent = Application.Current.Resources["AccentBrush"] as Brush ?? Brushes.SteelBlue;

        var root = new StackPanel { Margin = new Thickness(22) };

        // Author header with circular avatar & clickable GitHub link
        var header = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var avatarBorder = new Border
        {
            Width = 48,
            Height = 48,
            CornerRadius = new CornerRadius(24),
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 12, 0),
            ClipToBounds = true
        };
        try
        {
            avatarBorder.Child = new Image
            {
                Source = new BitmapImage(new Uri("pack://application:,,,/author_avatar.png")),
                Stretch = Stretch.UniformToFill
            };
        }
        catch { }
        Grid.SetColumn(avatarBorder, 0);
        header.Children.Add(avatarBorder);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = $"卓盒 (DroidBox) v{_vm.AppVersion}",
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = textPrimary
        });
        var authorLine = new TextBlock { FontSize = 12, Foreground = textSecondary, Margin = new Thickness(0, 2, 0, 0) };
        authorLine.Inlines.Add(new Run("作者：蓬莱ニート (@hgd100000) · "));
        var link = new Hyperlink(new Run("github.com/hgd100000")) { NavigateUri = new Uri("https://github.com/hgd100000") };
        link.RequestNavigate += (_, args) =>
        {
            try { Process.Start(new ProcessStartInfo(args.Uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
            args.Handled = true;
        };
        authorLine.Inlines.Add(link);
        info.Children.Add(authorLine);
        Grid.SetColumn(info, 1);
        header.Children.Add(info);
        root.Children.Add(header);

        // Anti-resale notice box
        root.Children.Add(new Border
        {
            Background = accentSoft,
            BorderBrush = accent,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 10),
            Child = new TextBlock
            {
                Text = "防倒卖声明：本软件完全免费，严禁任何形式的倒卖、付费代发或捆绑分发。如你通过付费渠道购得本软件，请立即退款并举报。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = textPrimary
            }
        });

        // Disclaimer text
        root.Children.Add(new TextBlock
        {
            Text = "免责声明：刷机、解锁 Bootloader、调整分区及 Root 操作均存在变砖、失去保修或数据永久丢失的风险。" +
                   "本工具仅作为 adb / fastboot 命令的图形化辅助封装，操作前请务必自行核对机型与镜像并备份重要数据。" +
                   "因使用本工具导致的任何设备损坏或数据丢失，作者不承担任何责任。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.8,
            LineHeight = 18,
            Foreground = textSecondary,
            Margin = new Thickness(0, 0, 0, 16)
        });

        // Buttons
        bool accepted = false;
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var okBtn = new Button
        {
            Content = "我已阅读并同意",
            Style = Application.Current.Resources["PrimaryButton"] as Style,
            Padding = new Thickness(14, 4, 14, 4),
            MinHeight = 26,
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true
        };
        okBtn.Click += (_, _) => { accepted = true; win.DialogResult = true; };
        var exitBtn = new Button
        {
            Content = "退出程序",
            Style = Application.Current.Resources["TonalButton"] as Style,
            Padding = new Thickness(12, 4, 12, 4),
            MinHeight = 26,
            IsCancel = true
        };
        exitBtn.Click += (_, _) => win.DialogResult = false;
        btnRow.Children.Add(okBtn);
        btnRow.Children.Add(exitBtn);
        root.Children.Add(btnRow);

        win.Content = root;
        win.ShowDialog();
        return accepted;
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (_cleanupDone)
            return;

        if (!_vm.ConfirmExit())
        {
            e.Cancel = true;
            return;
        }

        if (_vm.Config.RememberWindowSize)
        {
            if (WindowState == WindowState.Normal)
            {
                _vm.Config.WindowWidth = ActualWidth;
                _vm.Config.WindowHeight = ActualHeight;
            }
            if (_vm.IsStatusPanelVisible && StatusRow.ActualHeight >= 125)
                _vm.Config.StatusPanelHeight = StatusRow.ActualHeight;
            FlashPage.SaveColumnWidths();
            PayloadPage.SaveColumnWidths();
            PartitionsPage.SaveColumnWidths();
            AppsPage.SaveColumnWidths();
            FilesPage.SaveColumnWidths();
            _vm.Config.Save(_vm.Paths.ConfigFile);
        }

        // Hide the window immediately for instant exit responsiveness, then clean up temp/adb in background.
        _cleanupDone = true;
        e.Cancel = true;
        Hide();
        TerminalPage.StopSession();

        _ = Task.Run(async () =>
        {
            try
            {
                await _vm.CleanupOnExitAsync();
            }
            finally
            {
                Environment.Exit(0);
            }
        });
    }
}
