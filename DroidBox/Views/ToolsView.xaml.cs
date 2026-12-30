using System.IO;
using System.Windows;
using System.Windows.Controls;
using DroidBox.Core;
using DroidBox.ViewModels;
using Microsoft.Win32;

namespace DroidBox.Views;

public partial class ToolsView : UserControl
{
    public ToolsView()
    {
        InitializeComponent();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private async void CheckRomArb_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var dlg = new OpenFileDialog
        {
            Title = "选择要检测 ARB 的镜像 / payload.bin / ZIP 刷机包",
            Filter = "支持的文件 (*.img;*.bin;*.zip)|*.img;*.bin;*.zip|镜像文件 (*.img)|*.img|Payload (payload.bin)|payload.bin|ZIP 刷机包 (*.zip)|*.zip|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        var arbDir = Path.Combine(Vm.Paths.TempDir, "arb");
        CheckRomArbBtn.IsEnabled = false;
        CheckDeviceArbBtn.IsEnabled = false;
        ArbResultBox.Text = $"正在检测 {Path.GetFileName(dlg.FileName)} ...\n临时解包目录：{arbDir}（完成后自动清理）";

        try
        {
            var report = await Vm.ArbService.CheckRomAsync(
                dlg.FileName,
                arbDir,
                msg => Dispatcher.BeginInvoke(() => Vm.AppendLog(msg)));

            var text = report.FormatMultiline();
            ArbResultBox.Text = text;
            Vm.AppendLog($"[ARB 检测完成] {report.TargetLabel}：{report.Summary}");

            if (report.HasWarning)
            {
                UiDialog.Show(
                    text,
                    "ARB 检测警告",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            ArbResultBox.Text = $"检测失败：{ex.Message}";
            Vm.AppendLog($"[ARB 检测失败] {ex.Message}");
        }
        finally
        {
            CheckRomArbBtn.IsEnabled = true;
            CheckDeviceArbBtn.IsEnabled = true;
        }
    }

    private async void CheckDeviceArb_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        if (Vm.SelectedDevice == null || Vm.CurrentDeviceMode == DeviceConnectionMode.Disconnected)
        {
            Vm.AppendLog("[提示] 未检测到已连接设备，无法检测手机 ARB 状态。");
            ArbResultBox.Text = "未检测到已连接设备。";
            return;
        }

        var arbDir = Path.Combine(Vm.Paths.TempDir, "arb");
        CheckRomArbBtn.IsEnabled = false;
        CheckDeviceArbBtn.IsEnabled = false;
        ArbResultBox.Text = $"正在检测设备 {Vm.SelectedDevice.Summary} ...\n临时目录：{arbDir}（完成后自动清理）";

        try
        {
            var report = await Vm.ArbService.CheckDeviceAsync(
                Vm.SelectedDevice,
                arbDir,
                msg => Dispatcher.BeginInvoke(() => Vm.AppendLog(msg)));

            var text = report.FormatMultiline();
            ArbResultBox.Text = text;
            Vm.AppendLog($"[ARB 检测完成] {report.TargetLabel}：{report.Summary}");

            if (report.HasWarning)
            {
                UiDialog.Show(
                    text,
                    "ARB 检测警告",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            ArbResultBox.Text = $"检测失败：{ex.Message}";
            Vm.AppendLog($"[ARB 检测失败] {ex.Message}");
        }
        finally
        {
            CheckRomArbBtn.IsEnabled = true;
            CheckDeviceArbBtn.IsEnabled = true;
        }
    }

    private async void Sideload_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var dlg = new OpenFileDialog
        {
            Title = "选择要通过 ADB Sideload 刷入的 ZIP 卡刷包",
            Filter = "ZIP 卡刷包 (*.zip)|*.zip|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        var zipName = Path.GetFileName(dlg.FileName);
        if (UiDialog.Show(
                $"即将通过 ADB Sideload 推送刷入：\n{zipName}\n\n请确认手机已进入 Recovery 并开启 Sideload 接收模式。\n刷入期间请勿拔线或重启，确定继续吗？",
                "ADB Sideload 确认",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        var serial = Vm.SelectedDevice?.Serial;
        var prefix = string.IsNullOrWhiteSpace(serial) ? string.Empty : $"-s {serial} ";
        Vm.AppendLog($"[Sideload] 开始推送 {zipName} ...");
        var res = await Vm.Runner.RunStreamingAsync("adb", $"{prefix}sideload \"{dlg.FileName}\"", isDangerous: true);
        Vm.AppendLog(res.Success
            ? $"[Sideload] 命令已完成：{zipName}（请在手机端确认刷入结果）"
            : $"[Sideload] 失败（退出码 {res.ExitCode}）：请确认设备处于 sideload 模式。");
    }
}
