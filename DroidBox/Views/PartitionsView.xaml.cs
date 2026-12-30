using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DroidBox.Core;
using DroidBox.ViewModels;
using Microsoft.Win32;

namespace DroidBox.Views;

public partial class PartitionsView : UserControl
{
    private readonly ObservableCollection<PartitionRow> _rows = [];
    private bool _syncingChecks;
    private bool _updatingSizeUi;
    private bool _isManualSizeEdit;
    private long _baseSizeBytes;
    private DeviceConnectionMode _lastKnownMode = DeviceConnectionMode.Disconnected;

    public PartitionsView()
    {
        InitializeComponent();
        PartitionListView.ItemsSource = _rows;
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(_rows);
        view.Filter = FilterPartitionRow;
        Loaded += (_, _) =>
        {
            ColumnWidthPersistence.Restore(PartitionListView, "PartitionsView", Vm);
            if (Vm != null)
            {
                Vm.PropertyChanged += Vm_PropertyChanged;
                _lastKnownMode = Vm.CurrentDeviceMode;
            }
        };
        Unloaded += (_, _) =>
        {
            ColumnWidthPersistence.Save(PartitionListView, "PartitionsView", Vm);
            if (Vm != null)
                Vm.PropertyChanged -= Vm_PropertyChanged;
        };
        IsVisibleChanged += PartitionsView_IsVisibleChanged;
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    public sealed class PartitionRow : ObservableObject
    {
        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }

        public string Name { get; init; } = string.Empty;
        public string SizeText { get; init; } = "-";
        public long RawSizeBytes { get; init; }
        public bool IsLogical { get; init; }
        public bool IsCow { get; init; }
        public string VendorTag { get; init; } = string.Empty;
    }

    public void SaveColumnWidths() => ColumnWidthPersistence.Save(PartitionListView, "PartitionsView", Vm);

    private bool FilterPartitionRow(object obj)
    {
        if (obj is not PartitionRow row) return false;
        var q = PartitionSearchBox?.Text.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(q) && !row.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            return false;
        return (PartitionFilterCombo?.SelectedIndex ?? 0) switch
        {
            1 => !row.IsLogical && !row.IsCow,
            2 => row.IsLogical,
            3 => row.IsCow,
            _ => true
        };
    }

    private void PartitionFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        System.Windows.Data.CollectionViewSource.GetDefaultView(_rows).Refresh();
    }

    private void PartitionListView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        PartitionsContextMenu.Items.Clear();
        var checkedRows = _rows.Where(r => r.IsSelected).ToList();
        int count = checkedRows.Count;
        bool isAdb = Vm?.CurrentDeviceMode == DeviceConnectionMode.Adb;

        MenuItem Item(string header, Action onClick, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => onClick();
            return mi;
        }

        if (count >= 1)
        {
            var suffix = count > 1 ? $" ({count})" : string.Empty;
            PartitionsContextMenu.Items.Add(Item($"刷入镜像{suffix}...", () => FlashImage_Click(sender, new RoutedEventArgs())));
            PartitionsContextMenu.Items.Add(Item($"导出镜像{suffix}...", () => ExportImage_Click(sender, new RoutedEventArgs()), isAdb));
            PartitionsContextMenu.Items.Add(Item($"复制分区名{suffix}", () =>
            {
                Clipboard.SetText(string.Join(Environment.NewLine, checkedRows.Select(r => r.Name)));
                Vm?.AppendLog($"[复制] 已复制 {count} 个分区名。");
            }));
            PartitionsContextMenu.Items.Add(new Separator());
            PartitionsContextMenu.Items.Add(Item($"删除 COW{suffix}", () => DeleteCow_Click(sender, new RoutedEventArgs())));
            PartitionsContextMenu.Items.Add(Item($"删除分区{suffix}", () => Delete_Click(sender, new RoutedEventArgs())));
            PartitionsContextMenu.Items.Add(Item($"格式化{suffix}", () => Format_Click(sender, new RoutedEventArgs())));
            PartitionsContextMenu.Items.Add(new Separator());
        }

        PartitionsContextMenu.Items.Add(Item("全选", () => { foreach (var r in _rows) r.IsSelected = true; UpdateActionButtons(); }, _rows.Count > 0));
        PartitionsContextMenu.Items.Add(Item("取消全选", () => { foreach (var r in _rows) r.IsSelected = false; PartitionListView.UnselectAll(); UpdateActionButtons(); }, count > 0));
        PartitionsContextMenu.Items.Add(Item("刷新分区", () => Refresh_Click(sender, new RoutedEventArgs())));
    }

    private async void Vm_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (Vm == null || e.PropertyName != nameof(MainViewModel.DeviceStatusText))
            return;

        var mode = Vm.CurrentDeviceMode;
        if (mode == _lastKnownMode)
            return;

        _lastKnownMode = mode;
        if (!IsVisible)
            return;

        if (mode == DeviceConnectionMode.Disconnected)
        {
            _rows.Clear();
            UpdateActionButtons();
            StatusText.Text = "设备已断开连接，等待重新连接后自动刷新...";
        }
        else
        {
            // Give newly connected USB/Fastbootd a brief moment to stabilize, then load.
            await Task.Delay(600);
            await LoadForCurrentModeAsync();
        }
    }

    private async void PartitionsView_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible && Vm != null && !Vm.IsFlashing)
            await LoadForCurrentModeAsync();
    }

    private void UpdateActionButtons()
    {
        var selected = _rows.Where(r => r.IsSelected).ToList();
        bool isFastbootd = Vm?.CurrentDeviceMode == DeviceConnectionMode.Fastbootd;
        FlashImageBtn.IsEnabled = selected.Count > 0;
        ExportImageBtn.IsEnabled = selected.Count > 0 && Vm?.CurrentDeviceMode == DeviceConnectionMode.Adb;

        var single = selected.Count == 1 ? selected[0] : null;
        bool canResize = single != null && single.IsLogical && isFastbootd;
        SizeInput.IsEnabled = canResize;
        // Always keep unit selector enabled so users can convert sizes anytime.
        SizeUnitCombo.IsEnabled = true;
        ResizeBtn.IsEnabled = canResize;

        if (single != null && single.RawSizeBytes > 0)
        {
            _baseSizeBytes = single.RawSizeBytes;
            _isManualSizeEdit = false;
            FillFriendlySize(_baseSizeBytes);
        }
        else
        {
            _baseSizeBytes = 0;
            _isManualSizeEdit = false;
            _updatingSizeUi = true;
            SizeInput.Text = string.Empty;
            _updatingSizeUi = false;
        }
        UpdateComputedBytesText();
    }

    private void FillFriendlySize(long bytes)
    {
        _updatingSizeUi = true;
        try
        {
            if (bytes >= 1024L * 1024 * 1024)
            {
                SizeUnitCombo.SelectedIndex = 0; // GB
                SizeInput.Text = $"{bytes / (1024.0 * 1024 * 1024):0.##}";
            }
            else if (bytes >= 1024L * 1024)
            {
                SizeUnitCombo.SelectedIndex = 1; // MB
                SizeInput.Text = $"{bytes / (1024.0 * 1024):0.##}";
            }
            else if (bytes >= 1024L)
            {
                SizeUnitCombo.SelectedIndex = 2; // KB
                SizeInput.Text = $"{bytes / 1024.0:0.##}";
            }
            else
            {
                SizeUnitCombo.SelectedIndex = 3; // B
                SizeInput.Text = bytes.ToString();
            }
        }
        finally
        {
            _updatingSizeUi = false;
        }
    }

    private void FormatBaseBytesForCurrentUnit()
    {
        if (_baseSizeBytes <= 0) return;
        _updatingSizeUi = true;
        try
        {
            SizeInput.Text = SizeUnitCombo.SelectedIndex switch
            {
                0 => $"{_baseSizeBytes / (1024.0 * 1024 * 1024):0.####}",
                1 => $"{_baseSizeBytes / (1024.0 * 1024):0.##}",
                2 => $"{_baseSizeBytes / 1024.0:0.##}",
                _ => _baseSizeBytes.ToString()
            };
        }
        finally
        {
            _updatingSizeUi = false;
        }
    }

    private long? TryComputeSizeBytes()
    {
        if (!double.TryParse(SizeInput.Text.Trim(), out var val) || val <= 0)
            return null;
        double mult = SizeUnitCombo.SelectedIndex switch
        {
            0 => 1024.0 * 1024 * 1024,
            1 => 1024.0 * 1024,
            2 => 1024.0,
            _ => 1.0
        };
        return (long)Math.Round(val * mult);
    }

    private void UpdateComputedBytesText()
    {
        if (ComputedBytesText == null) return;
        if (!_isManualSizeEdit && _baseSizeBytes > 0)
        {
            var note = ResizeBtn.IsEnabled ? string.Empty : "（当前不可调整）";
            ComputedBytesText.Text = $"= {_baseSizeBytes:N0} 字节{note}";
            return;
        }
        var bytes = TryComputeSizeBytes();
        ComputedBytesText.Text = bytes.HasValue
            ? $"= {bytes.Value:N0} 字节"
            : (_baseSizeBytes == 0 ? "= - 字节" : "= 无效数值");
    }

    private void SizeInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_updatingSizeUi)
            _isManualSizeEdit = true;
        UpdateComputedBytesText();
    }

    private void SizeUnitCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingSizeUi) return;
        if (!_isManualSizeEdit && _baseSizeBytes > 0)
            FormatBaseBytesForCurrentUnit();
        UpdateComputedBytesText();
    }

    private void PartitionListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingChecks) return;
        _syncingChecks = true;
        try
        {
            bool ctrlDown = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
            if (!ctrlDown)
            {
                // Single-click row selects ONLY that row's checkbox.
                var selectedSet = PartitionListView.SelectedItems.Cast<PartitionRow>().ToHashSet();
                foreach (var r in _rows)
                    r.IsSelected = selectedSet.Contains(r);
            }
            else
            {
                foreach (var item in e.AddedItems.OfType<PartitionRow>())
                    item.IsSelected = true;
                foreach (var item in e.RemovedItems.OfType<PartitionRow>())
                    item.IsSelected = false;
            }
        }
        finally
        {
            _syncingChecks = false;
        }
        UpdateActionButtons();
    }

    private void RowCheckBox_Click(object sender, RoutedEventArgs e) => UpdateActionButtons();

    private async Task LoadForCurrentModeAsync()
    {
        if (Vm == null) return;
        var mode = Vm.CurrentDeviceMode;
        _lastKnownMode = mode;

        if (mode == DeviceConnectionMode.Adb)
        {
            AdbBanner.Visibility = Visibility.Visible;
            StatusText.Text = "当前为 ADB 模式，可点击「尝试 su 读取」或重启至 Bootloader / Fastbootd。";
            UpdateActionButtons();
            return;
        }

        AdbBanner.Visibility = Visibility.Collapsed;
        if (mode is DeviceConnectionMode.Fastboot or DeviceConnectionMode.Fastbootd)
        {
            var list = await Vm.FlashService.QueryPartitionsAsync(includePhysical: true);
            _rows.Clear();
            foreach (var p in list)
            {
                _rows.Add(new PartitionRow
                {
                    IsSelected = false,
                    Name = p.Name,
                    SizeText = p.SizeText,
                    RawSizeBytes = p.RawSizeBytes,
                    IsLogical = p.IsLogical,
                    IsCow = p.IsCow,
                    VendorTag = p.VendorTag
                });
            }
            int logical = _rows.Count(p => p.IsLogical);
            int cows = _rows.Count(p => p.IsCow);
            StatusText.Text = $"已加载 {_rows.Count} 个分区（动态 {logical} · COW 快照 {cows} · {DeviceService.ModeDisplayName(mode)}）";
        }
        else
        {
            _rows.Clear();
            StatusText.Text = "未检测到已连接设备。";
        }
        UpdateActionButtons();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        await Vm.ProbeDeviceAsync();
        await LoadForCurrentModeAsync();
    }

    private async void ReadViaSu_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var script =
            "for f in /dev/block/by-name/* /dev/block/mapper/*; do\n" +
            "  [ -e \"$f\" ] || continue\n" +
            "  n=${f##*/}\n" +
            "  [ \"$n\" = \"userdata_exp\" ] && continue\n" +
            "  s=$(blockdev --getsize64 \"$f\" 2>/dev/null)\n" +
            "  echo \"$n|$s\"\n" +
            "done";

        var res = await Vm.Runner.RunAdbSuScriptAsync(Vm.SelectedDevice?.Serial, script, isDangerous: false);
        if (!res.Success || string.IsNullOrWhiteSpace(res.StdOut))
        {
            Vm.AppendLog("[提示] 未能通过 su 读取分区列表，请确认设备已获取 Root 权限并授权 shell。");
            return;
        }

        var sizeMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in res.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            int bar = line.IndexOf('|');
            if (bar <= 0) continue;
            var name = line[..bar].Trim();
            if (string.IsNullOrEmpty(name)) continue;
            long bytes = 0;
            long.TryParse(line[(bar + 1)..].Trim(), out bytes);
            if (!sizeMap.TryGetValue(name, out var existing) || bytes > existing)
                sizeMap[name] = bytes;
        }

        _rows.Clear();
        foreach (var kv in sizeMap.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            var n = kv.Key;
            var b = kv.Value;
            _rows.Add(new PartitionRow
            {
                IsSelected = false,
                Name = n,
                SizeText = b > 0 ? TempCleaner.FormatBytes(b) : "-",
                RawSizeBytes = b,
                IsLogical = PartitionCatalog.IsLogicalPartition(n),
                IsCow = PartitionCatalog.IsCowPartition(n),
                VendorTag = PartitionCatalog.DetectVendorTag(n)
            });
        }
        StatusText.Text = $"已通过 su 读取 {_rows.Count} 个分区（含大小；调整/刷写请在 Fastbootd 下执行）。";
        UpdateActionButtons();
    }

    private async void RebootFastbootd_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        _rows.Clear();
        UpdateActionButtons();
        StatusText.Text = "正在重启至 Fastbootd，连接稳定后将自动刷新分区列表...";
        await Vm.DeviceService.RebootAsync(Vm.CurrentDeviceMode, RebootTarget.Fastbootd, Vm.SelectedDevice?.Serial);
        Vm.BoostRefreshTemporarily(35);
    }

    private async void FlashImage_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var selected = _rows.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0)
            return;

        var plan = new List<(PartitionRow Part, string FilePath)>();
        var knownExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".img", ".bin", ".elf", ".mbn" };

        string? PickAndValidateFile(string title, string targetLabel)
        {
            var dlg = new OpenFileDialog
            {
                Title = title,
                Filter = "常见镜像文件 (*.img;*.bin;*.elf;*.mbn)|*.img;*.bin;*.elf;*.mbn|IMG 镜像 (*.img)|*.img|BIN 镜像 (*.bin)|*.bin|所有文件 (*.*)|*.*"
            };
            if (dlg.ShowDialog() != true) return null;

            var ext = Path.GetExtension(dlg.FileName);
            if (!knownExts.Contains(ext))
            {
                if (UiDialog.Show(
                        $"文件扩展名（{ext}）不是常见分区镜像格式（.img/.bin/.elf/.mbn）。\n文件：{dlg.FileName}\n\n确定仍要将其刷入 {targetLabel} 吗？",
                        "扩展名不匹配警告",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning,
                        MessageBoxResult.No) != MessageBoxResult.Yes)
                    return null;
            }
            return dlg.FileName;
        }

        // Group by base partition name to detect A/B pairs (e.g. boot_a + boot_b, recovery_a + recovery_b).
        var grouped = selected
            .GroupBy(p => PartitionCatalog.StripSlotSuffix(p.Name), StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var g in grouped)
        {
            var parts = g.ToList();
            if (parts.Count == 2 &&
                parts.Any(p => p.Name.EndsWith("_a", StringComparison.OrdinalIgnoreCase)) &&
                parts.Any(p => p.Name.EndsWith("_b", StringComparison.OrdinalIgnoreCase)))
            {
                int sameChoice = UiDialog.Choose(
                    $"检测到同时选中了 {g.Key}_a 与 {g.Key}_b。\n是否为它们刷入同一个镜像文件？",
                    $"A/B 同名分区提示 ({g.Key})",
                    ["刷入同一镜像", "分别选择镜像", "取消"],
                    defaultIndex: 0,
                    cancelIndex: 2);

                if (sameChoice < 0) return;
                if (sameChoice == 0)
                {
                    var file = PickAndValidateFile($"选择用于 {g.Key}_a 和 {g.Key}_b 的镜像文件", $"{g.Key}_a / {g.Key}_b");
                    if (file == null) return;
                    foreach (var p in parts) plan.Add((p, file));
                    continue;
                }
            }

            foreach (var part in parts)
            {
                var file = PickAndValidateFile($"选择要刷入分区 {part.Name} 的镜像文件", part.Name);
                if (file == null) return;
                plan.Add((part, file));
            }
        }

        // Single vs multi confirmation dialog.
        string confirmMsg;
        if (plan.Count == 1)
        {
            var (p, f) = plan[0];
            confirmMsg = $"确认刷入以下文件到分区 {p.Name} 吗？\n\n{f}";
        }
        else
        {
            var sb = new StringBuilder();
            sb.AppendLine($"确认依次刷入以下 {plan.Count} 个分区吗？\n");
            foreach (var (p, f) in plan)
                sb.AppendLine($"• {p.Name}  ←  {f}");
            confirmMsg = sb.ToString();
        }

        if (UiDialog.Show(confirmMsg, "刷入确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        // Global COW / VAB snapshot guard when flashing ANY dynamic partition in Fastbootd.
        if (Vm.CurrentDeviceMode == DeviceConnectionMode.Fastbootd && plan.Any(x => x.Part.IsLogical))
        {
            var layout = await Vm.FlashService.QueryDeviceLayoutAsync();
            var cows = layout.DevicePartitions.Where(PartitionCatalog.IsCowPartition).OrderBy(n => n).ToList();
            bool hasPendingSnap = !string.IsNullOrEmpty(layout.SnapshotUpdateStatus) &&
                                  !layout.SnapshotUpdateStatus.Equals("none", StringComparison.OrdinalIgnoreCase);
            if (cows.Count > 0 || hasPendingSnap)
            {
                var detail = cows.Count > 0 ? $"COW 分区：{string.Join("、", cows)}" : $"快照状态：{layout.SnapshotUpdateStatus}";
                int cowChoice = UiDialog.Choose(
                    $"检测到设备存在 Virtual A/B 快照 / COW（{detail}）。\n\n" +
                    "• 清理快照后刷入（推荐）：执行 snapshot-update cancel 并删除全部 COW（不损坏当前系统，仅放弃未完成的 OTA 更新）\n" +
                    "• 直接刷入：跳过清理，强行覆盖写入（仅适用于分区损坏等特殊情况）\n" +
                    "• 取消：中止本次刷入（如需保留 OTA 更新请先开机等自动合并完成）",
                    "检测到 COW / VAB 快照",
                    ["清理快照后刷入", "直接刷入", "取消"],
                    defaultIndex: 0,
                    cancelIndex: 2,
                    isWarning: true);
                if (cowChoice < 0) return;
                if (cowChoice == 0)
                    await Vm.FlashService.CancelSnapshotAndDeleteCowsAsync(layout, msg => Dispatcher.Invoke(() => Vm.AppendLog(msg)));
                else
                    Vm.AppendLog("[警告] 用户选择直接刷入（跳过 COW 清理）。");
            }
        }

        foreach (var (p, f) in plan)
        {
            bool disableAvb = false;
            var baseName = PartitionCatalog.StripSlotSuffix(p.Name);
            if (baseName.StartsWith("vbmeta", StringComparison.OrdinalIgnoreCase))
            {
                int avb = UiDialog.Choose(
                    $"检测到正在刷入 {p.Name}。\n\n• 关闭 AVB 并刷入：附加 --disable-verity --disable-verification（常用于去校验/Root）\n• 直接刷入：保留原始 AVB 校验参数",
                    "vbmeta AVB 选项",
                    ["关闭 AVB 并刷入", "直接刷入", "取消"],
                    defaultIndex: 1,
                    cancelIndex: 2);
                if (avb < 0) return;
                disableAvb = avb == 0;
            }

            var res = await Vm.FlashService.FlashSinglePartitionAsync(p.Name, f, SlotChoice.Current, isDangerous: true, disableAvb: disableAvb);
            if (!res.Success) break;
        }
    }

    private async void ExportImage_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null || Vm.CurrentDeviceMode != DeviceConnectionMode.Adb)
        {
            UiDialog.Show("导出分区镜像仅支持在 ADB + Root (su) 模式下使用。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var selected = _rows.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0) return;

        var dlg = new OpenFolderDialog { Title = $"选择导出目录（共 {selected.Count} 个分区）" };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        var prefix = string.IsNullOrWhiteSpace(Vm.SelectedDevice?.Serial) ? string.Empty : $"-s {Vm.SelectedDevice.Serial} ";
        int okCount = 0;

        foreach (var part in selected)
        {
            var remoteTmp = $"/sdcard/Download/{part.Name}.img";
            var localOut = Path.Combine(dlg.FolderName, $"{part.Name}.img");
            Vm.AppendLog($"[导出] 正在通过 su 备份分区 {part.Name}...");

            var primary = part.IsLogical ? $"/dev/block/mapper/{part.Name}" : $"/dev/block/by-name/{part.Name}";
            var fallback = part.IsLogical ? $"/dev/block/by-name/{part.Name}" : $"/dev/block/mapper/{part.Name}";
            var script = $"""
if [ -e "{primary}" ]; then
  dd if="{primary}" of="{remoteTmp}" bs=4M
elif [ -e "{fallback}" ]; then
  dd if="{fallback}" of="{remoteTmp}" bs=4M
else
  echo "ERR: partition block not found: {part.Name}" >&2
  exit 2
fi
""";

            var ddRes = await Vm.Runner.RunAdbSuScriptAsync(Vm.SelectedDevice?.Serial, script, isDangerous: false);
            if (!ddRes.Success)
            {
                Vm.AppendLog($"[导出失败] {part.Name} 读取失败（退出码 {ddRes.ExitCode}，请确认 su 授权或分区是否存在）。");
                continue;
            }

            try
            {
                var pullRes = await Vm.Runner.RunStreamingAsync("adb", $"{prefix}pull \"{remoteTmp}\" \"{localOut}\"", isDangerous: false);
                if (pullRes.Success)
                {
                    okCount++;
                    Vm.AppendLog($"[导出成功] {localOut}");
                }
            }
            finally
            {
                await Vm.Runner.RunPipeAsync("adb", $"{prefix}shell rm -f \"{remoteTmp}\"", timeoutMs: 4000);
            }
        }

        Vm.AppendLog($"[导出完成] 成功导出 {okCount}/{selected.Count} 个分区至 {dlg.FolderName}");
    }

    private async void DeleteCow_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var cows = _rows.Where(p => p.IsCow).ToList();
        if (cows.Count == 0)
        {
            UiDialog.Show("当前未检测到 COW 快照分区。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var names = string.Join("、", cows.Select(c => c.Name));
        if (UiDialog.Show($"确定删除以下 COW 分区？\n{names}", "危险操作确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        foreach (var cow in cows)
            await Vm.FlashService.DeleteLogicalPartitionAsync(cow.Name);
        await LoadForCurrentModeAsync();
    }

    private async void Resize_Click(object sender, RoutedEventArgs e)
    {
        var entry = _rows.FirstOrDefault(r => r.IsSelected && r.IsLogical);
        if (Vm == null || entry == null) return;
        var sizeBytes = TryComputeSizeBytes();
        if (!sizeBytes.HasValue || sizeBytes.Value <= 0)
        {
            UiDialog.Show("请输入有效的大小数值。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (UiDialog.Show($"确定将动态分区 {entry.Name} 大小调整为 {sizeBytes.Value:N0} 字节？", "危险操作确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await Vm.FlashService.ResizeLogicalPartitionAsync(entry.Name, sizeBytes.Value);
        await LoadForCurrentModeAsync();
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var entry = _rows.FirstOrDefault(r => r.IsSelected);
        if (Vm == null || entry == null) return;
        if (PartitionCatalog.IsProtectedReservePartition(entry.Name))
        {
            if (UiDialog.Show($"高危警告：{entry.Name} 属于出厂底层保留分区，删除可能导致设备异常或丢失校准数据！\n确定仍要删除？", "出厂保留分区警告", MessageBoxButton.YesNo, MessageBoxImage.Error, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }
        else if (UiDialog.Show($"确定永久删除动态分区 {entry.Name}？", "危险操作确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await Vm.FlashService.DeleteLogicalPartitionAsync(entry.Name);
        await LoadForCurrentModeAsync();
    }

    private async void Format_Click(object sender, RoutedEventArgs e)
    {
        var entry = _rows.FirstOrDefault(r => r.IsSelected);
        if (Vm == null || entry == null) return;
        if (PartitionCatalog.IsProtectedReservePartition(entry.Name))
        {
            if (UiDialog.Show($"高危警告：{entry.Name} 属于出厂底层保留分区，格式化可能造成不可逆损坏！\n确定仍要格式化？", "出厂保留分区警告", MessageBoxButton.YesNo, MessageBoxImage.Error, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }
        else if (UiDialog.Show($"警告：确定擦除/格式化分区 {entry.Name}？此操作不可逆！", "格式化二次确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await Vm.FlashService.FormatPartitionAsync(entry.Name);
    }
}
