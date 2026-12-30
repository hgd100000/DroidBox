using System.IO;
using System.Windows;
using System.Windows.Controls;
using DroidBox.Core;
using DroidBox.ViewModels;
using Microsoft.Win32;

namespace DroidBox.Views;

public partial class PatchView : UserControl
{
    private PatchApkInfo? _selectedApkInfo;

    public PatchView()
    {
        InitializeComponent();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void SelectBootImg_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择 boot / init_boot / vendor_boot / recovery 镜像",
            Filter = "镜像文件 (*.img)|*.img|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            BootImgBox.Text = dlg.FileName;
            SelectInferredPartition(dlg.FileName);
        }
    }

    private void SelectInferredPartition(string path)
    {
        var inferred = BootPatchService.InferPartitionName(path);
        if (string.IsNullOrEmpty(inferred)) return;
        foreach (ComboBoxItem item in FlashPartCombo.Items)
        {
            if (string.Equals(item.Content?.ToString(), inferred, StringComparison.OrdinalIgnoreCase))
            {
                FlashPartCombo.SelectedItem = item;
                break;
            }
        }
    }

    private void SelectPatchApk_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择 Magisk / KernelSU / APatch 安装包",
            Filter = "APK 文件 (*.apk)|*.apk|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        PatchApkBox.Text = dlg.FileName;
        var info = BootPatchService.InspectPatchApk(dlg.FileName);
        _selectedApkInfo = info;
        ApkInspectText.Text = $"已识别：{info.DetectedKind} · arm64 支持：{(info.HasArm64Tool ? "是" : "否")}";
        SuperKeyRow.Visibility = info.Kind == PatchManagerKind.APatch ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task<string> InstallApkWithAutoFallbackAsync(string apkPath)
    {
        if (Vm == null) return "未执行（未连接设备）";
        var serial = Vm.SelectedDevice?.Serial;

        // 1. Always try Root (su) install first
        Vm.AppendLog($"[修补安装] 优先尝试 Root (su) 安装 {Path.GetFileName(apkPath)} ...");
        var suRes = await Vm.AppsService.InstallApkViaSuAsync(serial, apkPath);
        if (suRes.Success)
        {
            Vm.AppendLog("[安装成功] 已通过 Root (su) 安装管理器 APK。");
            return "已通过 Root (su) 安装";
        }

        // 2. Fallback to standard adb install (20s timeout)
        Vm.AppendLog("[修补安装] Root (su) 不可用或失败，尝试标准 adb install ...");
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var stdRes = await Vm.AppsService.InstallApkOrApksAsync(serial, apkPath, Vm.Paths.TempDir, timeoutCts.Token);
            if (stdRes.Success)
            {
                Vm.AppendLog("[安装成功] 已通过标准 adb install 安装管理器 APK。");
                return "已通过标准 adb 安装";
            }
        }
        catch { }

        // 3. Final fallback: push to /sdcard/Download/ and open DocumentsUI
        Vm.AppendLog("[修补安装] 标准安装失败/超时，回退至推送到 Download 目录并拉起文件管理...");
        var fbRes = await Vm.AppsService.PushToDownloadAndOpenFileManagerAsync(
            serial,
            apkPath,
            log => Dispatcher.BeginInvoke(() => Vm.AppendLog(log)));
        Vm.AppendLog(fbRes.Success ? $"[安装引导] {fbRes.StdOut}" : $"[失败] {fbRes.StdErr}");
        return fbRes.Success ? "已推送至手机 Download，请手动点击安装" : "安装与推送均失败（详见控制台）";
    }

    private async void AutoPatch_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        if (Vm.CurrentDeviceMode != DeviceConnectionMode.Adb)
        {
            Vm.AppendLog("[提示] 自动修补需要连接处于 ADB 开机模式的 arm64 手机（无需 Root）。");
            return;
        }

        var img = BootImgBox.Text.Trim();
        var apk = PatchApkBox.Text.Trim();
        if (string.IsNullOrEmpty(img) || !File.Exists(img))
        {
            UiDialog.Show("请先选择原始 boot / init_boot 镜像。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (string.IsNullOrEmpty(apk) || !File.Exists(apk))
        {
            UiDialog.Show("请先选择 Magisk / KernelSU / APatch APK。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var info = _selectedApkInfo ?? BootPatchService.InspectPatchApk(apk);
        if (info.Kind == PatchManagerKind.APatch && string.IsNullOrWhiteSpace(SuperKeyBox.Text))
        {
            UiDialog.Show("APatch 修补需要填写 SuperKey。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var outDir = Path.Combine(Vm.Paths.TempDir, "patched");
        AutoPatchBtn.IsEnabled = false;
        var ct = Vm.BeginManualCancellableTask($"自动修补 ({info.DetectedKind})...", isDangerous: false, indeterminate: true);
        string? patchedPath = null;
        try
        {
            var (ok, localPath, msg) = await Vm.PatchService.AutoPatchOnDeviceAsync(
                Vm.SelectedDevice?.Serial,
                img,
                apk,
                outDir,
                SuperKeyBox.Text.Trim(),
                log => Dispatcher.BeginInvoke(() => Vm.AppendLog(log)),
                ct);

            Vm.AppendLog(ok ? $"[修补] {msg}" : $"[失败] {msg}");
            if (!ok || string.IsNullOrEmpty(localPath)) return;

            patchedPath = localPath;
            BootImgBox.Text = localPath;
            SelectInferredPartition(localPath);
            Vm.RefreshTempStats();
        }
        finally
        {
            Vm.EndManualTask();
            AutoPatchBtn.IsEnabled = true;
        }

        // Automatically try installing manager APK (su -> adb install -> Download fallback)
        var installStatus = await InstallApkWithAutoFallbackAsync(apk);

        // Prompt to flash with inferred partition, slot & explicit target device serial
        var part = (FlashPartCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "boot";
        var slotItem = FlashSlotCombo.SelectedItem as ComboBoxItem;
        var slotLabel = slotItem?.Content?.ToString() ?? "当前槽位";
        var slotTag = slotItem?.Tag as string ?? "Current";
        var slot = Enum.TryParse<SlotChoice>(slotTag, out var s) ? s : SlotChoice.Current;
        var targetSerial = Vm.SelectedDevice?.Serial ?? "未知";

        if (UiDialog.Choose(
                $"自动修补已完成！\n\n输出镜像：{patchedPath}\n管理器 APK：{installStatus}\n目标设备：{targetSerial}\n\n是否立即将修补镜像刷入「{part}」（槽位：{slotLabel}）？\n（当前处于 ADB 模式时会自动重启至 Bootloader 后刷入。）",
                "修补完成 - 是否立即刷入",
                ["立即重启刷入", "稍后再刷"],
                defaultIndex: 1,
                cancelIndex: 1,
                isWarning: false) == 0)
        {
            await FlashWithModeCheckAsync(part, patchedPath, slot);
        }
    }

    private async void PushImg_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var path = BootImgBox.Text.Trim();
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            UiDialog.Show("请先选择镜像文件。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await Vm.PatchService.PushImageForDevicePatchAsync(path);
    }

    private async void InstallApk_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var apk = PatchApkBox.Text.Trim();
        if (string.IsNullOrEmpty(apk) || !File.Exists(apk))
        {
            UiDialog.Show("请先选择 Magisk / KernelSU / APatch APK。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await InstallApkWithAutoFallbackAsync(apk);
    }

    private async void PullPatched_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var outDir = Path.Combine(Vm.Paths.TempDir, "patched");
        var (ok, localPath, msg) = await Vm.PatchService.PullLatestPatchedImageAsync(outDir);
        Vm.AppendLog(ok ? $"[修补] {msg}" : $"[修补] {msg}");
        if (ok && !string.IsNullOrEmpty(localPath))
        {
            BootImgBox.Text = localPath;
            SelectInferredPartition(localPath);
            Vm.RefreshTempStats();
        }
    }

    private async void QuickFlash_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var img = BootImgBox.Text.Trim();
        if (string.IsNullOrEmpty(img) || !File.Exists(img))
        {
            UiDialog.Show("请先选择或拉取要刷入的镜像。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var part = (FlashPartCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "boot";
        var slotTag = (FlashSlotCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Current";
        var slot = Enum.TryParse<SlotChoice>(slotTag, out var s) ? s : SlotChoice.Current;

        var serialHint = Vm.SelectedDevice?.Serial ?? "未知";
        if (UiDialog.Choose(
                $"确定将 {Path.GetFileName(img)} 刷入设备 {serialHint} 的「{part}」分区（槽位：{slot}）吗？",
                "快捷刷入确认",
                ["立即刷入", "取消"],
                defaultIndex: 1,
                cancelIndex: 1,
                isWarning: true) != 0)
            return;

        await FlashWithModeCheckAsync(part, img, slot);
    }

    private async Task FlashWithModeCheckAsync(string part, string img, SlotChoice slot)
    {
        if (Vm == null) return;
        var mode = Vm.CurrentDeviceMode;
        if (mode == DeviceConnectionMode.Disconnected)
        {
            Vm.AppendLog("[提示] 未检测到已连接设备，无法刷入。");
            return;
        }

        if (mode == DeviceConnectionMode.Adb)
        {
            Vm.AppendLog("[提示] 当前处于 ADB 系统模式，正在自动重启至 Bootloader 后刷入...");
            await Vm.DeviceService.RebootAsync(DeviceConnectionMode.Adb, RebootTarget.Bootloader, Vm.SelectedDevice?.Serial);
            var ready = await Vm.DeviceService.WaitForModeAsync(
                DeviceConnectionMode.Fastboot,
                timeoutSeconds: 45,
                log: msg => Dispatcher.BeginInvoke(() => Vm.AppendLog(msg)));
            if (ready == null)
            {
                Vm.AppendLog("[失败] 等待设备进入 Bootloader 超时，已中止刷入。");
                return;
            }
            await Vm.ProbeDeviceAsync();
        }

        await Vm.PatchService.FlashPatchedImageAsync(part, img, slot);
    }
}
