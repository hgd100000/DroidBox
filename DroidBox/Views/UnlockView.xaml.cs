using System.IO;
using System.Windows;
using System.Windows.Controls;
using DroidBox.Core;
using DroidBox.ViewModels;
using Microsoft.Win32;

namespace DroidBox.Views;

public partial class UnlockView : UserControl
{
    public UnlockView()
    {
        InitializeComponent();
        Loaded += UnlockView_Loaded;
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void UnlockView_Loaded(object sender, RoutedEventArgs e)
    {
        if (Vm == null || PresetPanel.Children.Count > 0)
            return;

        foreach (var preset in Vm.UnlockService.Presets)
        {
            var btn = new Button
            {
                Content = preset.Title,
                ToolTip = $"{preset.Description}\nfastboot {preset.FastbootArgs}",
                Style = (Style)FindResource("TonalButton"),
                Margin = new Thickness(0, 0, 8, 6),
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 12,
                Tag = preset
            };
            btn.Click += PresetButton_Click;
            PresetPanel.Children.Add(btn);
        }
    }

    private async void PresetButton_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null || sender is not Button { Tag: UnlockCommandPreset preset })
            return;

        if (preset.IsDangerous)
        {
            if (UiDialog.Show(
                    $"即将执行：fastboot {preset.FastbootArgs}\n{preset.Description}\n注意：解锁可能清空设备所有数据！确定继续吗？",
                    "解锁确认",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }

        await Vm.UnlockService.RunPresetAsync(preset);
    }

    private void SelectToken_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择解锁 token 文件",
            Filter = "解锁文件 (*.bin;*.img;*.sig)|*.bin;*.img;*.sig|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
            TokenFileBox.Text = dlg.FileName;
    }

    private async void UnlockByFile_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var path = TokenFileBox.Text.Trim();
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            Vm.AppendLog("[提示] 请先选择有效的解锁文件。");
            return;
        }
        if (UiDialog.Show($"确定使用解锁文件 {Path.GetFileName(path)} 执行解锁？此操作可能清空数据。", "危险操作确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await Vm.UnlockService.UnlockWithFileAsync(path);
    }

    private async void UnlockByCode_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var code = UnlockCodeBox.Text.Trim();
        if (string.IsNullOrEmpty(code))
        {
            Vm.AppendLog("[提示] 请输入解锁码。");
            return;
        }
        if (UiDialog.Show("确定使用输入的解锁码执行解锁？此操作可能清空数据。", "危险操作确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await Vm.UnlockService.UnlockWithCodeAsync(code);
    }
}
