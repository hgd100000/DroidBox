using System.Windows;
using System.Windows.Controls;
using DroidBox.ViewModels;

namespace DroidBox.Views;

public partial class OverviewView : UserControl
{
    public OverviewView()
    {
        InitializeComponent();
    }

    private async void PairWireless_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;

        var defaultEndpoint = vm.WirelessAdbPairEndpoint;
        if (string.IsNullOrWhiteSpace(defaultEndpoint) && !string.IsNullOrWhiteSpace(vm.WirelessAdbEndpoint))
        {
            var ep = vm.WirelessAdbEndpoint.Trim();
            int colon = ep.LastIndexOf(':');
            defaultEndpoint = colon > 0 ? ep[..colon] + ":" : ep + ":";
        }

        var win = new Window
        {
            Title = "无线 ADB 配对（Android 11+）",
            Width = 380,
            Height = 215,
            Owner = Application.Current?.MainWindow,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize
        };

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = "请在手机「开发者选项 → 无线调试 → 使用配对码配对设备」中查看：",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        });
        panel.Children.Add(new TextBlock { Text = "配对 IP:端口（注意与连接端口不同）：", Margin = new Thickness(0, 0, 0, 3) });
        var epBox = new TextBox { Text = defaultEndpoint ?? string.Empty, Padding = new Thickness(5, 3, 5, 3), Margin = new Thickness(0, 0, 0, 8) };
        panel.Children.Add(epBox);

        panel.Children.Add(new TextBlock { Text = "6 位配对码：", Margin = new Thickness(0, 0, 0, 3) });
        var codeBox = new TextBox { Text = vm.WirelessAdbPairCode ?? string.Empty, Padding = new Thickness(5, 3, 5, 3), Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(codeBox);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var okBtn = new Button { Content = "配对", Width = 74, Margin = new Thickness(0, 0, 6, 0), IsDefault = true };
        var cancelBtn = new Button { Content = "取消", Width = 74, IsCancel = true };
        okBtn.Click += (_, _) => win.DialogResult = true;
        btnRow.Children.Add(okBtn);
        btnRow.Children.Add(cancelBtn);
        panel.Children.Add(btnRow);
        win.Content = panel;

        if (win.ShowDialog() != true) return;
        vm.WirelessAdbPairEndpoint = epBox.Text.Trim();
        vm.WirelessAdbPairCode = codeBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(vm.WirelessAdbPairEndpoint) || string.IsNullOrWhiteSpace(vm.WirelessAdbPairCode))
        {
            vm.AppendLog("[无线配对] 请输入配对 IP:端口 与 6 位配对码。");
            return;
        }
        await vm.DeviceService.PairWirelessAdbAsync(vm.WirelessAdbPairEndpoint, vm.WirelessAdbPairCode);
    }

    private void CopyItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string value && !string.IsNullOrEmpty(value))
        {
            Clipboard.SetText(value);
            if (DataContext is MainViewModel vm)
                vm.AppendLog($"[复制] 已复制：{value}");
        }
    }
}
