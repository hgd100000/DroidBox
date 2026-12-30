using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DroidBox.Core;
using DroidBox.ViewModels;
using Microsoft.Win32;

namespace DroidBox.Views;

public partial class FlashView : UserControl
{
    private string _imageDir = string.Empty;
    private readonly Dictionary<string, string> _overrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<FlashRow> _rows = [];
    private List<FlashImageItem> _currentItems = [];

    public FlashView()
    {
        InitializeComponent();
        ImageListView.ItemsSource = _rows;
        Loaded += (_, _) => ColumnWidthPersistence.Restore(ImageListView, "FlashView", Vm);
        Unloaded += (_, _) => ColumnWidthPersistence.Save(ImageListView, "FlashView", Vm);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                RefreshRomList();
                UpdateCurrentSlotLabel();
            }
        };
    }

    public void SaveColumnWidths() => ColumnWidthPersistence.Save(ImageListView, "FlashView", Vm);

    private void ImageListView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        FlashContextMenu.Items.Clear();
        var selected = ImageListView.SelectedItems.Cast<FlashRow>().ToList();
        int count = selected.Count;

        MenuItem Item(string header, Action onClick, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => onClick();
            return mi;
        }

        if (count == 1)
        {
            var single = selected[0];
            FlashContextMenu.Items.Add(Item(single.IsSelected ? "取消勾选" : "勾选", () => single.IsSelected = !single.IsSelected));
            FlashContextMenu.Items.Add(Item("替换镜像...", () =>
            {
                var fakeBtn = new Button { Tag = single.PartitionName };
                OverrideRow_Click(fakeBtn, new RoutedEventArgs());
            }));
            if (_overrides.ContainsKey(single.PartitionName))
            {
                FlashContextMenu.Items.Add(Item("还原默认镜像", () =>
                {
                    _overrides.Remove(single.PartitionName);
                    RefreshList();
                }));
            }
            FlashContextMenu.Items.Add(Item("复制镜像路径", () =>
            {
                if (!string.IsNullOrEmpty(single.FilePath))
                {
                    Clipboard.SetText(single.FilePath);
                    Vm?.AppendLog($"[复制] 已复制路径：{single.FilePath}");
                }
            }, !string.IsNullOrEmpty(single.FilePath)));
            FlashContextMenu.Items.Add(Item("打开所在目录", () =>
            {
                var dir = Path.GetDirectoryName(single.FilePath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    System.Diagnostics.Process.Start("explorer.exe", dir);
            }, !string.IsNullOrEmpty(single.FilePath)));
            FlashContextMenu.Items.Add(new Separator());
        }
        else if (count > 1)
        {
            FlashContextMenu.Items.Add(Item($"批量勾选 ({count})", () => { foreach (var r in selected) r.IsSelected = true; }));
            FlashContextMenu.Items.Add(Item($"批量取消勾选 ({count})", () => { foreach (var r in selected) r.IsSelected = false; }));
            FlashContextMenu.Items.Add(new Separator());
        }

        FlashContextMenu.Items.Add(Item("全选", () => SelectAll_Click(sender, new RoutedEventArgs()), _rows.Count > 0));
        FlashContextMenu.Items.Add(Item("取消全选", () => UnselectAll_Click(sender, new RoutedEventArgs()), _rows.Count > 0));
    }

    private void UpdateCurrentSlotLabel()
    {
        if (Vm == null || CurrentSlotItem == null) return;
        var slot = Vm.DeviceProperties
            .FirstOrDefault(p => p.Label.Contains("槽位") || p.Label.Contains("current-slot", StringComparison.OrdinalIgnoreCase))
            ?.Value?.Trim().TrimStart('_').ToUpperInvariant();
        CurrentSlotItem.Content = slot is "A" or "B" ? $"当前槽位 ({slot})" : "当前槽位";
    }

    private MainViewModel? Vm => DataContext as MainViewModel;
    private string PayloadRootDir => Vm == null ? string.Empty : Vm.Paths.TempDir;

    public sealed class FlashRow : ObservableObject
    {
        private bool _isSelected;
        private string _statusText = string.Empty;
        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }

        public string PartitionName { get; init; } = string.Empty;
        public string VendorTag { get; init; } = string.Empty;
        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }
        public string FilePath { get; init; } = string.Empty;
        public bool IsIncomplete { get; init; }
        public bool IsOverride { get; init; }
        public bool IsLogical { get; init; }
    }

    private void RefreshRomList()
    {
        if (Vm == null) return;
        var roms = PayloadReader.ListExtractedRomFolders(PayloadRootDir);
        RomFolderCombo.ItemsSource = roms;
        if (roms.Count == 0)
        {
            _imageDir = string.Empty;
            _rows.Clear();
            DirSummaryText.Text = "暂无已解包 ROM，请选择镜像目录或 ZIP / payload.bin。";
            return;
        }
        if (!string.IsNullOrEmpty(_imageDir))
        {
            var match = roms.FirstOrDefault(r => string.Equals(r.FolderPath, _imageDir, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                RomFolderCombo.SelectedItem = match;
                return;
            }
        }
        RomFolderCombo.SelectedItem = roms[0];
    }

    private void RefreshRomList_Click(object sender, RoutedEventArgs e)
    {
        RefreshRomList();
        RefreshList();
    }

    private void RomFolderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RomFolderCombo.SelectedItem is RomMetadataInfo info)
        {
            _imageDir = info.FolderPath;
            DirSummaryText.Text = $"当前目录：{info.FolderName}（{info.FolderPath}）";
            RefreshList();
        }
    }

    private bool ConfirmTargetFolderOverwrite(string romDir)
    {
        if (!Directory.Exists(romDir) || !Directory.EnumerateFileSystemEntries(romDir).Any())
            return true;

        int choice = UiDialog.Choose(
            $"目标目录已存在：\n{romDir}\n\n• 清空并覆盖：先删除旧文件再解包\n• 直接覆盖：仅覆盖同名文件，保留其余已有文件",
            "文件夹已存在",
            ["清空并覆盖", "直接覆盖", "取消"],
            defaultIndex: 0,
            cancelIndex: 2);

        if (choice < 0)
            return false;

        if (choice == 0)
            TempCleaner.ClearDirectory(romDir);

        return true;
    }

    private async void OpenZipOrPayload_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var dlg = new OpenFileDialog
        {
            Title = "选择完整线刷包 (*.zip) 或 payload.bin 自动全量解包",
            Filter = "刷机包 / Payload (payload.bin;*.zip)|payload.bin;*.zip|ZIP 刷机包 (*.zip)|*.zip|payload.bin|payload.bin|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        bool isZip = dlg.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        var romName = isZip
            ? PayloadReader.SanitizeFolderName(Path.GetFileNameWithoutExtension(dlg.FileName))
            : PayloadReader.SanitizeFolderName(Path.GetFileNameWithoutExtension(Path.GetDirectoryName(dlg.FileName) ?? "payload"));
        var romDir = Path.Combine(PayloadRootDir, romName);

        if (!ConfirmTargetFolderOverwrite(romDir))
            return;

        var ct = Vm.BeginManualCancellableTask($"准备解包 {romName}...");
        try
        {
            PayloadManifest manifest;
            if (isZip)
            {
                if (!LegacyZipExtractor.ZipContainsPayload(dlg.FileName))
                {
                    DirSummaryText.Text = "未检测到 payload.bin，正在按老式 ZIP (.img / .new.dat[.br]) 解包...";
                    Vm.AppendLog($"[老式包] 未找到 payload.bin，切换至 LegacyZipExtractor：{dlg.FileName}");
                    var legacyRes = await LegacyZipExtractor.ExtractLegacyZipAsync(
                        dlg.FileName,
                        PayloadRootDir,
                        msg => Dispatcher.BeginInvoke(() => Vm.AppendLog(msg)),
                        ct);
                    if (!legacyRes.Ok)
                    {
                        Vm.AppendLog($"[解包失败] {legacyRes.Message}");
                        UiDialog.Show(legacyRes.Message, "解包失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    _imageDir = legacyRes.OutputDir;
                    RefreshRomList();
                    RefreshList();
                    Vm.AppendLog($"[解包完成] {legacyRes.Message}");
                    DirSummaryText.Text = $"老式包解包完成：{legacyRes.ExtractedImages} 个镜像";
                    return;
                }

                DirSummaryText.Text = "正在从 ZIP 提取 payload.bin 并全量解包...";
                Vm.AppendLog($"[线刷解包] 正在读取 ZIP：{dlg.FileName}");
                manifest = await PayloadReader.ReadManifestFromZipAsync(dlg.FileName, PayloadRootDir, ct);
                romDir = Path.GetDirectoryName(manifest.FilePath) ?? romDir;
            }
            else
            {
                Directory.CreateDirectory(romDir);
                manifest = PayloadReader.ReadManifest(dlg.FileName);
                PayloadReader.SaveRomMetadata(romDir, new RomMetadataInfo(romName, romDir, Path.GetFileName(dlg.FileName), string.Empty, manifest.Partitions.Count, DateTime.Now));
            }

            _imageDir = romDir;
            _rows.Clear();
            foreach (var p in manifest.Partitions.OrderBy(x => x.Name))
            {
                var imgPath = Path.Combine(romDir, $"{p.Name}.img");
                bool exists = File.Exists(imgPath);
                _rows.Add(new FlashRow
                {
                    IsSelected = true,
                    PartitionName = p.Name,
                    VendorTag = p.VendorTag,
                    StatusText = exists ? "完整" : "解包中...",
                    FilePath = imgPath,
                    IsIncomplete = !exists,
                    IsLogical = p.IsLogical
                });
            }

            Vm.SetManualProgress($"正在并行解包 {manifest.Partitions.Count} 个分区...", 0);
            var (okCount, skipCount) = await PayloadReader.ExtractPartitionsParallelAsync(
                manifest,
                manifest.Partitions,
                romDir,
                (done, total, msg) => Dispatcher.Invoke(() =>
                {
                    Vm.SetManualProgress($"并行解包中 {done}/{total} ({done * 100 / Math.Max(1, total)}%)", done * 100.0 / Math.Max(1, total));
                    Vm.AppendLog($"[线刷解包] {msg}");
                    RefreshList();
                }),
                ct);

            if (isZip && Vm.Config.DeletePayloadAfterExtract && File.Exists(manifest.FilePath))
            {
                try
                {
                    File.Delete(manifest.FilePath);
                    Vm.AppendLog("[清理] 已自动删除临时 payload.bin，节省磁盘空间。");
                }
                catch
                {
                    Vm.AppendLog("[提示] 临时 payload.bin 暂无法删除，将于退出时统一清理。");
                }
            }

            DirSummaryText.Text = $"全量解包完成并已切换：{romDir}";
            Vm.AppendLog($"[解包完成] 共 {manifest.Partitions.Count} 个分区（成功 {okCount}，跳过 {skipCount}），已切换至 {romDir}");
            RefreshRomList();
            RefreshList();
            Vm.RefreshTempStats();
        }
        catch (OperationCanceledException)
        {
            CleanupPartFiles(romDir);
            Vm.AppendLog("[已终止] 解包任务已取消，已清理未完成的 .part 临时文件。");
            RefreshList();
        }
        catch (Exception ex)
        {
            UiDialog.Show($"解包失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            Vm.AppendLog($"[线刷解包错误] {ex.Message}");
        }
        finally
        {
            Vm.EndManualTask();
        }
    }

    private static void CleanupPartFiles(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var f in Directory.EnumerateFiles(dir, "*.img.part"))
        {
            try { File.Delete(f); } catch { }
        }
    }

    private void SelectDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择包含 *.img 镜像的线刷包目录" };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _imageDir = dlg.FolderName;
            DirSummaryText.Text = $"镜像目录：{_imageDir}";
            RefreshList();
        }
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.IsSelected = true;
    }

    private void UnselectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.IsSelected = false;
    }

    private void OverrideRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string partName })
            return;
        var dlg = new OpenFileDialog
        {
            Title = $"选择用于替换分区 {partName} 的镜像文件",
            Filter = "镜像文件 (*.img)|*.img|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            _overrides[partName] = dlg.FileName;
            var existing = _rows.FirstOrDefault(r => string.Equals(r.PartitionName, partName, StringComparison.OrdinalIgnoreCase));
            if (existing != null) existing.IsSelected = true;
            RefreshList();
        }
    }

    private void ClearOverrides_Click(object sender, RoutedEventArgs e)
    {
        _overrides.Clear();
        RefreshList();
    }

    private void UpdateQueueSummary()
    {
        int incompleteCount = _rows.Count(r => r.IsIncomplete);
        int selectedCount = _rows.Count(r => r.IsSelected);
        int activeOverrides = _rows.Count(r => r.IsSelected && r.IsOverride);
        int skippedOverrides = _rows.Count(r => !r.IsSelected && r.IsOverride);

        foreach (var r in _rows)
        {
            if (r.IsOverride && !r.IsIncomplete)
                r.StatusText = r.IsSelected ? "自定义" : "自定义(跳过)";
        }

        var overrideText = skippedOverrides > 0
            ? $"自定义替换 {activeOverrides} 个，另有 {skippedOverrides} 个已跳过"
            : $"自定义替换 {activeOverrides} 个";

        QueueSummaryText.Text = incompleteCount > 0
            ? $"共 {_rows.Count} 项，已勾选 {selectedCount} 项（{incompleteCount} 项未完成，{overrideText}）"
            : $"共 {_rows.Count} 个镜像全部完整，已勾选 {selectedCount} 项（{overrideText}）";
    }

    private void AttachRowWatcher(FlashRow row)
    {
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FlashRow.IsSelected))
                UpdateQueueSummary();
        };
    }

    private void RefreshList()
    {
        // Only preserve checkbox state for ALREADY-COMPLETE rows, so a partition transitioning
        // from `.img.part` (incomplete -> false) to `.img` (complete) automatically defaults to checked!
        var prevChecks = _rows
            .Where(r => !r.IsIncomplete)
            .ToDictionary(r => r.PartitionName, r => r.IsSelected, StringComparer.OrdinalIgnoreCase);
        _currentItems = FastbootFlashService.ScanImageDirectory(_imageDir, _overrides);
        _rows.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var i in _currentItems)
        {
            seen.Add(i.PartitionName);
            bool incomplete = !File.Exists(i.FilePath) || File.Exists(i.FilePath + ".part");
            var status = incomplete ? "未完成" : (i.IsOverride ? "自定义" : "完整");
            bool isChecked = prevChecks.TryGetValue(i.PartitionName, out bool old) ? old : true;
            var row = new FlashRow
            {
                IsSelected = isChecked,
                PartitionName = i.PartitionName,
                VendorTag = i.VendorTag,
                StatusText = status,
                FilePath = i.FilePath,
                IsIncomplete = incomplete,
                IsOverride = i.IsOverride,
                IsLogical = i.IsLogical
            };
            AttachRowWatcher(row);
            _rows.Add(row);
        }

        if (Directory.Exists(_imageDir))
        {
            foreach (var partFile in Directory.EnumerateFiles(_imageDir, "*.img.part"))
            {
                var pName = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(partFile));
                if (!seen.Contains(pName))
                {
                    var row = new FlashRow
                    {
                        IsSelected = false,
                        PartitionName = pName,
                        VendorTag = PartitionCatalog.DetectVendorTag(pName),
                        StatusText = "解包中/未完",
                        FilePath = partFile,
                        IsIncomplete = true,
                        IsLogical = PartitionCatalog.IsLogicalPartition(pName)
                    };
                    AttachRowWatcher(row);
                    _rows.Add(row);
                }
            }
        }

        UpdateQueueSummary();
    }

    private List<FlashImageItem>? ApplyXblVariantGuard(List<FlashImageItem> items)
    {
        bool hasXbl = items.Any(i => i.PartitionName.Equals("xbl", StringComparison.OrdinalIgnoreCase));
        bool hasXblLp5 = items.Any(i => i.PartitionName.Equals("xbl_lp5", StringComparison.OrdinalIgnoreCase));
        if (!(hasXbl && hasXblLp5))
            return items;

        int choice = UiDialog.Choose(
            "【高风险】检测到勾选镜像同时包含 LPDDR4X 与 LPDDR5 两套 XBL 引导镜像：\n" +
            "  • xbl / xbl_config（LPDDR4X）\n" +
            "  • xbl_lp5 / xbl_config_lp5（LPDDR5）\n\n" +
            "刷错内存规格将直接黑砖进 9008！请选择处理方式：",
            "【高风险】XBL 内存版本防砖确认",
            ["全部跳过（推荐）", "刷入 LPDDR4X", "取消"],
            defaultIndex: 0,
            cancelIndex: 2,
            isWarning: true);

        if (choice < 0) return null;
        if (choice == 0)
        {
            Vm?.AppendLog("[防砖] 已跳过 xbl / xbl_config / xbl_lp5 / xbl_config_lp5。");
            return items.Where(i =>
                !i.PartitionName.Equals("xbl", StringComparison.OrdinalIgnoreCase) &&
                !i.PartitionName.Equals("xbl_config", StringComparison.OrdinalIgnoreCase) &&
                !i.PartitionName.Equals("xbl_lp5", StringComparison.OrdinalIgnoreCase) &&
                !i.PartitionName.Equals("xbl_config_lp5", StringComparison.OrdinalIgnoreCase)).ToList();
        }

        Vm?.AppendLog("[防砖] 已选择 LPDDR4X，跳过 xbl_lp5 / xbl_config_lp5。");
        return items.Where(i =>
            !i.PartitionName.Equals("xbl_lp5", StringComparison.OrdinalIgnoreCase) &&
            !i.PartitionName.Equals("xbl_config_lp5", StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private async void StartFlash_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var selectedRows = _rows.Where(r => r.IsSelected && !r.IsIncomplete).ToList();
        if (selectedRows.Count == 0)
        {
            UiDialog.Show("请至少勾选一个完整的镜像分区。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var plan = selectedRows
            .Select(r => new FlashImageItem(r.PartitionName, r.FilePath, r.IsOverride, r.IsLogical, r.VendorTag))
            .ToList();

        // Warn on any incomplete .part residues.
        var incompleteFiles = _rows.Where(r => r.IsIncomplete).Select(r => r.PartitionName).ToList();
        if (incompleteFiles.Count > 0)
        {
            if (UiDialog.Show(
                    $"检测到以下分区尚未完成/缺失：{string.Join("、", incompleteFiles)}\n本次刷入将不会包含它们，是否继续？",
                    "存在未完成分区",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }

        // If in ADB mode, prompt to reboot to Bootloader (never fail directly!).
        await Vm.ProbeDeviceAsync();
        if (Vm.CurrentDeviceMode == DeviceConnectionMode.Adb)
        {
            bool isWireless = Vm.SelectedDevice?.Serial?.Contains(':') == true;
            if (isWireless)
            {
                var w = UiDialog.Show(
                    "当前设备为网络 ADB 连接，线刷需要重启至 Bootloader 并连接 USB 数据线。\n是否立即发送重启命令？",
                    "网络 ADB 重启提示",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);
                if (w == MessageBoxResult.Yes)
                {
                    await Vm.DeviceService.RebootAsync(DeviceConnectionMode.Adb, RebootTarget.Bootloader, Vm.SelectedDevice?.Serial);
                    Vm.BoostRefreshTemporarily(35);
                    Vm.AppendLog("[提示] 已发送重启至 Bootloader 指令，请连接 USB 数据线后再次点击「开始完整线刷」。");
                }
                return;
            }

            if (UiDialog.Show("当前设备处于 ADB 系统模式，完整线刷需要重启至 Bootloader。\n是否立即重启并自动等待就绪后继续刷入？", "需要重启至 Bootloader", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            var rbRes = await Vm.DeviceService.RebootAsync(DeviceConnectionMode.Adb, RebootTarget.Bootloader, Vm.SelectedDevice?.Serial);
            if (!rbRes.Success) return;

            Vm.AppendLog("[等待] 正在等待设备进入 Bootloader...");
            var ready = await Vm.DeviceService.WaitForModeAsync(DeviceConnectionMode.Fastboot, 50, line => Dispatcher.Invoke(() => Vm.AppendLog(line)));
            if (ready == null) return;
            await Vm.ProbeDeviceAsync();
        }

        plan = ApplyXblVariantGuard(plan);
        if (plan == null) return;

        var anti = await Vm.FlashService.QueryAntiRollbackIndexAsync();
        if (anti != null && anti != "0")
        {
            if (UiDialog.Show(
                    $"ARB 防回滚警告！\n检测到设备当前 ARB 索引为 {anti}（不为 0）。\n若刷入更低版本底包可能触发防回滚导致黑砖。\n是否仍要继续？",
                    "ARB 防回滚警告",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }

        // Also inspect ROM's own MBN v6/v7 hardware ARB metadata (xbl_config / xbl / abl / tz) before flashing.
        var romArbHits = new List<string>();
        foreach (var item in plan.Where(i =>
                 {
                     var bn = PartitionCatalog.StripSlotSuffix(i.PartitionName);
                     return bn is "xbl_config" or "xbl_config_lp5" or "xbl" or "xbl_lp5" or "abl" or "tz";
                 }))
        {
            if (!File.Exists(item.FilePath)) continue;
            foreach (var entry in ArbDetectorService.InspectImageFile(item.FilePath))
            {
                if (!entry.Method.StartsWith("AVB0", StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(entry.Value, out var arbNum) && arbNum > 0)
                {
                    romArbHits.Add($"{entry.Source} [{entry.Method}] = {entry.Value}");
                }
            }
        }
        if (romArbHits.Count > 0)
        {
            if (UiDialog.Show(
                    $"检测到待刷入 ROM 包含非 0 的硬件防回滚 (ARB) 版本：\n{string.Join("\n", romArbHits)}\n\n刷入后设备可能触发熔断，日后将无法降级到更低版本底包。\n确认仍要继续刷入吗？",
                    "ROM 硬件 ARB 警告",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }

        var deviceParts = await Vm.FlashService.QueryPartitionsAsync(includePhysical: true);
        if (deviceParts.Count > 0)
        {
            var baseSet = deviceParts
                .Select(p => PartitionCatalog.StripSlotSuffix(p.Name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var missing = plan
                .Where(i => !baseSet.Contains(PartitionCatalog.StripSlotSuffix(i.PartitionName)) &&
                            !i.IsLogical &&
                            !PartitionCatalog.IsUserDataPartition(i.PartitionName))
                .ToList();

            if (missing.Count > 0)
            {
                var names = string.Join("、", missing.Select(m => m.PartitionName));
                if (UiDialog.Show($"以下镜像在当前设备分区表中未找到同名分区：\n{names}\n\n是否自动跳过这些分区继续刷入？", "发现设备不存在的分区", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes) == MessageBoxResult.Yes)
                {
                    var missSet = missing.Select(m => m.PartitionName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    plan = plan.Where(i => !missSet.Contains(i.PartitionName)).ToList();
                    Vm.AppendLog($"[预检] 已跳过设备不存在的分区：{names}");
                }
            }
        }

        var mode = FastbootdOnlyRadio.IsChecked == true ? FlashMode.FastbootdOnly : FlashMode.Standard;
        var slotTag = (SlotCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Current";
        var slot = Enum.TryParse<SlotChoice>(slotTag, out var parsedSlot) ? parsedSlot : SlotChoice.Current;
        bool wipeData = WipeDataCheck.IsChecked == true;
        bool disableAvb = DisableAvbCheck.IsChecked == true;
        bool verifyHash = VerifyHashCheck.IsChecked == true;

        if (verifyHash)
        {
            var hashes = PayloadReader.LoadPartitionHashes(_imageDir);
            if (hashes.Count > 0)
            {
                var customNames = selectedRows
                    .Where(r => r.IsOverride)
                    .Select(r => r.PartitionName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var mismatched = new List<string>();
                var ctHash = Vm.BeginManualCancellableTask("校验镜像哈希...");
                try
                {
                    int checkedCount = 0;
                    foreach (var item in plan)
                    {
                        if (ctHash.IsCancellationRequested) return;
                        if (customNames.Contains(item.PartitionName))
                        {
                            Vm.AppendLog($"[哈希校验] 跳过自定义替换镜像：{item.PartitionName}");
                            continue;
                        }
                        if (!hashes.TryGetValue(item.PartitionName, out var expectedHex))
                            continue;

                        Vm.SetManualProgress($"校验哈希 ({++checkedCount}/{plan.Count})：{item.PartitionName}", checkedCount * 100.0 / plan.Count);
                        var actualHex = await Task.Run(() =>
                        {
                            using var fs = File.OpenRead(item.FilePath);
                            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
                        }, ctHash);

                        if (!string.Equals(actualHex, expectedHex, StringComparison.OrdinalIgnoreCase))
                            mismatched.Add($"{item.PartitionName}（期望 {expectedHex[..12]}…，实际 {actualHex[..12]}…）");
                    }
                    Vm.AppendLog(mismatched.Count == 0
                        ? $"[哈希校验] 已校验 {checkedCount} 个镜像，全部一致。"
                        : $"[警告] 发现 {mismatched.Count} 个镜像哈希不一致！");
                }
                finally
                {
                    Vm.EndManualTask();
                }

                if (mismatched.Count > 0)
                {
                    var detail = string.Join("\n", mismatched);
                    if (UiDialog.Choose(
                            $"以下镜像与 payload.bin 原始 SHA-256 哈希不一致（可能解包损坏或被修改）：\n\n{detail}\n\n强行刷入存在变砖风险，确定继续吗？",
                            "镜像哈希校验失败",
                            ["仍要刷入", "取消"],
                            defaultIndex: 1,
                            cancelIndex: 1,
                            isWarning: true) != 0)
                        return;
                }
            }
            else
            {
                Vm.AppendLog("[提示] 当前目录未找到 hashes.json（非 payload 解包或旧版解包），已跳过哈希校验。");
            }
        }

        var slotLabel = slot switch
        {
            SlotChoice.Current => (CurrentSlotItem?.Content?.ToString()?.Replace("当前槽位", "Current") ?? "Current"),
            SlotChoice.A => "A",
            SlotChoice.B => "B",
            SlotChoice.Both => "A + B (双槽位)",
            _ => slot.ToString()
        };

        var warning = wipeData
            ? $"警告：你已勾选「清除数据」（目标槽位：{slotLabel}）。\n本工具采用 fastboot -w（格式化 userdata/metadata 并重建文件系统），而非写入空镜像。\n所有用户数据将被永久清空！确定继续吗？"
            : $"即将执行线刷（共勾选 {plan.Count} 个镜像，模式：{(mode == FlashMode.FastbootdOnly ? "纯 Fastbootd" : "Bootloader + Fastbootd 标准")}，槽位：{slotLabel}，vbmeta 关闭 AVB：{(disableAvb ? "是" : "否")}）。\n默认保数据，跳过 userdata/metadata/reserve1~5 等保护分区。\n确定开始刷入吗？";

        if (UiDialog.Show(warning, "线刷二次确认", MessageBoxButton.YesNo, wipeData ? MessageBoxImage.Warning : MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        if (plan.Any(i => i.IsLogical))
        {
            var cows = deviceParts.Where(p => p.IsCow).ToList();
            if (cows.Count > 0)
            {
                var names = string.Join("、", cows.Select(c => c.Name));
                if (UiDialog.Show($"检测到设备存在 COW 快照分区：{names}\n刷入动态分区前建议删除，是否自动删除？", "检测到 COW 分区", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                {
                    foreach (var cow in cows)
                        await Vm.FlashService.DeleteLogicalPartitionAsync(cow.Name);
                }
            }
        }

        var res = await Vm.FlashService.ExecuteFullFlashPlanAsync(
            plan, mode, slot, wipeData, disableAvb,
            line => Dispatcher.Invoke(() => Vm.AppendLog(line)));

        Vm.AppendLog(res.Success ? "[线刷完成] 全部流程执行完毕。" : $"[线刷失败] {res.StdErr}");
        if (res.Success && AutoRebootCheck.IsChecked == true)
        {
            Vm.AppendLog("[重启] 已勾选自动重启，正在重启至系统...");
            await Vm.DeviceService.RebootAsync(DeviceConnectionMode.Fastbootd, RebootTarget.System, Vm.SelectedDevice?.Serial);
            Vm.BoostRefreshTemporarily(35);
        }
    }
}
