using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DroidBox.Core;
using DroidBox.ViewModels;
using Microsoft.Win32;

namespace DroidBox.Views;

public partial class PayloadView : UserControl
{
    private PayloadManifest? _manifest;
    private string _currentRomDir = string.Empty;
    private string _currentRomCodename = string.Empty;
    private readonly ObservableCollection<PayloadRow> _rows = [];
    private bool _syncingChecks;

    public PayloadView()
    {
        InitializeComponent();
        PayloadListView.ItemsSource = _rows;
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(_rows);
        view.Filter = FilterPayloadRow;
        Loaded += (_, _) =>
        {
            ColumnWidthPersistence.Restore(PayloadListView, "PayloadView", Vm);
            RefreshRomList();
        };
        Unloaded += (_, _) => ColumnWidthPersistence.Save(PayloadListView, "PayloadView", Vm);
        IsVisibleChanged += (_, _) => { if (IsVisible) RefreshRomList(); };
    }

    private MainViewModel? Vm => DataContext as MainViewModel;
    private string PayloadRootDir => Vm == null ? string.Empty : Vm.Paths.TempDir;

    public sealed class PayloadRow : ObservableObject
    {
        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }

        public string Name { get; init; } = string.Empty;
        public string VendorTag { get; init; } = string.Empty;
        public string SizeDisplay { get; init; } = string.Empty;
        public string StatusDisplay { get; init; } = string.Empty;
        public int OperationCount { get; init; }
        public bool IsIncomplete { get; init; }
        public PayloadPartitionInfo? PartitionInfo { get; init; }
        public string? ExistingImagePath { get; init; }
    }

    public void SaveColumnWidths() => ColumnWidthPersistence.Save(PayloadListView, "PayloadView", Vm);

    private bool FilterPayloadRow(object obj)
    {
        if (obj is not PayloadRow row) return false;
        var q = PayloadSearchBox?.Text.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(q) && !row.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            return false;
        return (PayloadFilterCombo?.SelectedIndex ?? 0) switch
        {
            1 => !row.IsIncomplete && !string.IsNullOrEmpty(row.ExistingImagePath),
            2 => !row.IsIncomplete && string.IsNullOrEmpty(row.ExistingImagePath),
            3 => row.IsIncomplete,
            _ => true
        };
    }

    private void PayloadFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        System.Windows.Data.CollectionViewSource.GetDefaultView(_rows).Refresh();
    }

    private void PayloadListView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        PayloadContextMenu.Items.Clear();
        var checkedRows = _rows.Where(r => r.IsSelected).ToList();
        int count = checkedRows.Count;

        MenuItem Item(string header, Action onClick, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => onClick();
            return mi;
        }

        if (count >= 1)
        {
            var suffix = count > 1 ? $" ({count})" : string.Empty;
            PayloadContextMenu.Items.Add(Item($"解包选中{suffix}", () => ExtractSelected_Click(sender, new RoutedEventArgs())));
            PayloadContextMenu.Items.Add(Item($"刷入选中分区{suffix}", () => FlashExtracted_Click(sender, new RoutedEventArgs())));
            PayloadContextMenu.Items.Add(Item($"复制分区名{suffix}", () =>
            {
                Clipboard.SetText(string.Join(Environment.NewLine, checkedRows.Select(r => r.Name)));
                Vm?.AppendLog($"[复制] 已复制 {count} 个分区名。");
            }));
            PayloadContextMenu.Items.Add(new Separator());
        }

        PayloadContextMenu.Items.Add(Item("全选", () => SelectAll_Click(sender, new RoutedEventArgs()), _rows.Count > 0));
        PayloadContextMenu.Items.Add(Item("取消全选", () => ClearSelect_Click(sender, new RoutedEventArgs()), count > 0));
        PayloadContextMenu.Items.Add(Item("全部解包", () => ExtractAll_Click(sender, new RoutedEventArgs()), _manifest != null));
    }

    private void RefreshRomList()
    {
        if (Vm == null) return;
        var roms = PayloadReader.ListExtractedRomFolders(PayloadRootDir);
        RomFolderCombo.ItemsSource = roms;
        if (roms.Count == 0)
        {
            _currentRomDir = string.Empty;
            _currentRomCodename = string.Empty;
            _manifest = null;
            _rows.Clear();
            PayloadSummaryText.Text = "暂无已解包 ROM，请先打开 ZIP 或 payload.bin。";
            return;
        }
        if (!string.IsNullOrEmpty(_currentRomDir))
        {
            var match = roms.FirstOrDefault(r => string.Equals(r.FolderPath, _currentRomDir, StringComparison.OrdinalIgnoreCase));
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
        if (RomFolderCombo.SelectedItem is RomMetadataInfo info)
            LoadSelectedRom(info);
    }

    private void RomFolderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RomFolderCombo.SelectedItem is RomMetadataInfo info)
            LoadSelectedRom(info);
    }

    private void LoadSelectedRom(RomMetadataInfo info)
    {

        _currentRomDir = info.FolderPath;
        _currentRomCodename = info.DeviceCodename;
        _rows.Clear();
        var codeLabel = string.IsNullOrWhiteSpace(info.DeviceCodename) ? "未识别机型" : info.DeviceCodename;

        var payloadPath = Path.Combine(info.FolderPath, "payload.bin");
        if (File.Exists(payloadPath))
        {
            try
            {
                _manifest = PayloadReader.ReadManifest(payloadPath) with { DeviceCodename = info.DeviceCodename };
                PopulateFromManifest(_manifest);
                PayloadSummaryText.Text = $"当前 ROM：{info.FolderName} · 机型：{codeLabel} · {_manifest.Partitions.Count} 个分区（来源：payload.bin）";
                return;
            }
            catch (Exception ex)
            {
                Vm?.AppendLog($"[Payload 错误] 切换 ROM 读取失败：{ex.Message}");
            }
        }

        // Fallback when payload.bin was already deleted after full extraction: load all *.img directly!
        _manifest = null;
        if (Directory.Exists(info.FolderPath))
        {
            foreach (var img in Directory.EnumerateFiles(info.FolderPath, "*.img").OrderBy(f => f))
            {
                var pName = Path.GetFileNameWithoutExtension(img);
                bool incomplete = File.Exists(img + ".part");
                long size = 0;
                try { size = new FileInfo(img).Length; } catch { }
                _rows.Add(new PayloadRow
                {
                    IsSelected = false,
                    Name = pName,
                    VendorTag = PartitionCatalog.DetectVendorTag(pName),
                    SizeDisplay = TempCleaner.FormatBytes(size),
                    StatusDisplay = incomplete ? "未完成" : "已解包镜像",
                    OperationCount = 0,
                    IsIncomplete = incomplete,
                    ExistingImagePath = img
                });
            }
        }
        PayloadSummaryText.Text = $"当前 ROM：{info.FolderName} · 机型：{codeLabel} · {_rows.Count} 个已解包镜像（payload.bin 已清理）";
    }

    private void PopulateFromManifest(PayloadManifest manifest)
    {
        _rows.Clear();
        foreach (var p in manifest.Partitions.OrderBy(x => x.Name))
        {
            var imgPath = Path.Combine(_currentRomDir, $"{p.Name}.img");
            bool extracted = File.Exists(imgPath);
            bool incomplete = File.Exists(imgPath + ".part");
            _rows.Add(new PayloadRow
            {
                IsSelected = false, // Default unchecked per user requirement.
                Name = p.Name,
                VendorTag = p.VendorTag,
                SizeDisplay = p.SizeDisplay,
                StatusDisplay = incomplete ? "未完成" : (extracted ? "已解包" : p.DominantCompression),
                OperationCount = p.OperationCount,
                IsIncomplete = incomplete,
                PartitionInfo = p,
                ExistingImagePath = extracted ? imgPath : null
            });
        }
    }

    private async void OpenPayload_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var dlg = new OpenFileDialog
        {
            Title = "选择 Android OTA 刷机包 (*.zip) 或 payload.bin",
            Filter = "刷机包 / Payload (payload.bin;*.zip)|payload.bin;*.zip|ZIP 刷机包 (*.zip)|*.zip|payload.bin|payload.bin|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        bool isZip = dlg.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        var romName = isZip
            ? PayloadReader.SanitizeFolderName(Path.GetFileNameWithoutExtension(dlg.FileName))
            : PayloadReader.SanitizeFolderName(Path.GetFileNameWithoutExtension(Path.GetDirectoryName(dlg.FileName) ?? "payload"));
        var targetDir = Path.Combine(PayloadRootDir, romName);

        if (isZip && Directory.Exists(targetDir) && Directory.EnumerateFileSystemEntries(targetDir).Any())
        {
            int ov = UiDialog.Choose(
                $"目标目录已存在：\n{targetDir}\n\n• 清空并覆盖：先删除旧文件再解包\n• 直接覆盖：仅覆盖同名文件，保留其余已有文件",
                "文件夹已存在",
                ["清空并覆盖", "直接覆盖", "取消"],
                defaultIndex: 0,
                cancelIndex: 2);
            if (ov < 0) return;
            if (ov == 0) TempCleaner.ClearDirectory(targetDir);
        }

        var ct = Vm.BeginManualCancellableTask($"读取 {romName}...");
        try
        {
            if (isZip)
            {
                if (!LegacyZipExtractor.ZipContainsPayload(dlg.FileName))
                {
                    PayloadSummaryText.Text = "未检测到 payload.bin，正在按老式 ZIP (.img / .new.dat[.br]) 解包...";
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
                    _currentRomDir = legacyRes.OutputDir;
                    RefreshRomList();
                    Vm.AppendLog($"[解包完成] {legacyRes.Message}");
                    PayloadSummaryText.Text = $"老式包解包完成：{legacyRes.ExtractedImages} 个镜像";
                    return;
                }

                PayloadSummaryText.Text = "正在从 ZIP 提取 payload.bin 并写入 ROM 信息...";
                Vm.AppendLog($"[Payload] 正在读取 ZIP：{dlg.FileName}");
                _manifest = await PayloadReader.ReadManifestFromZipAsync(dlg.FileName, PayloadRootDir, ct);
                _currentRomDir = Path.GetDirectoryName(_manifest.FilePath) ?? targetDir;
                _currentRomCodename = _manifest.DeviceCodename;
            }
            else
            {
                _currentRomDir = targetDir;
                Directory.CreateDirectory(_currentRomDir);
                _manifest = PayloadReader.ReadManifest(dlg.FileName);
                _currentRomCodename = string.Empty;
                PayloadReader.SaveRomMetadata(_currentRomDir, new RomMetadataInfo(
                    romName, _currentRomDir, Path.GetFileName(dlg.FileName), string.Empty, _manifest.Partitions.Count, DateTime.Now));
            }

            PopulateFromManifest(_manifest);
            var codeText = string.IsNullOrWhiteSpace(_currentRomCodename) ? "未识别机型" : _currentRomCodename;
            PayloadSummaryText.Text = $"已解析：{_manifest.Partitions.Count} 个分区 · 目标机型：{codeText} · 目录：{Path.GetFileName(_currentRomDir)}";
            Vm.AppendLog($"[Payload] 已解析 {dlg.FileName}（机型：{codeText}，共 {_manifest.Partitions.Count} 个分区）");
            RefreshRomList();
            Vm.RefreshTempStats();
        }
        catch (OperationCanceledException)
        {
            Vm.AppendLog("[已终止] 已取消读取 payload.bin。");
        }
        catch (Exception ex)
        {
            UiDialog.Show($"解析失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            Vm.AppendLog($"[Payload 错误] {ex.Message}");
        }
        finally
        {
            Vm.EndManualTask();
        }
    }

    private void PayloadListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingChecks) return;
        _syncingChecks = true;
        try
        {
            bool ctrlDown = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == System.Windows.Input.ModifierKeys.Control;
            if (!ctrlDown)
            {
                var selectedSet = PayloadListView.SelectedItems.Cast<PayloadRow>().ToHashSet();
                foreach (var r in _rows)
                    r.IsSelected = selectedSet.Contains(r);
            }
            else
            {
                foreach (var item in e.AddedItems.OfType<PayloadRow>())
                    item.IsSelected = true;
                foreach (var item in e.RemovedItems.OfType<PayloadRow>())
                    item.IsSelected = false;
            }
        }
        finally
        {
            _syncingChecks = false;
        }
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.IsSelected = true;
    }

    private void ClearSelect_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.IsSelected = false;
    }

    private async void ExtractAll_Click(object sender, RoutedEventArgs e)
    {
        if (_manifest == null)
        {
            UiDialog.Show("当前 ROM 的 payload.bin 已清理，请重新打开 ZIP / payload.bin。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await ExtractPartitionsAsync(_manifest.Partitions.ToList());
    }

    private async void ExtractSelected_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null || _manifest == null)
        {
            Vm?.AppendLog("[提示] 当前 ROM 的 payload.bin 已清理，请重新打开 ZIP / payload.bin 以解包其他分区。");
            return;
        }
        var selected = _rows.Where(r => r.IsSelected && r.PartitionInfo != null).Select(r => r.PartitionInfo!).ToList();
        if (selected.Count == 0)
        {
            Vm.AppendLog("[提示] 请先勾选至少一个要解包的分区。");
            return;
        }

        // Prompt if any selected partition already has a complete extracted .img.
        var outDir = string.IsNullOrEmpty(_currentRomDir) ? Path.Combine(PayloadRootDir, "default") : _currentRomDir;
        var alreadyExtracted = selected
            .Where(p => File.Exists(Path.Combine(outDir, $"{p.Name}.img")) && !File.Exists(Path.Combine(outDir, $"{p.Name}.img.part")))
            .ToList();
        if (alreadyExtracted.Count > 0)
        {
            var names = string.Join("、", alreadyExtracted.Select(p => p.Name));
            int choice = UiDialog.Choose(
                $"以下 {alreadyExtracted.Count} 个分区已存在解包镜像：\n{names}\n\n• 覆盖重新解包：全部重新解包覆盖\n• 仅解包缺失项：跳过已存在镜像",
                "重新解包确认",
                ["覆盖重新解包", "仅解包缺失项", "取消"],
                defaultIndex: 0,
                cancelIndex: 2);
            if (choice < 0) return;
            if (choice == 1)
            {
                var skipSet = alreadyExtracted.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                selected = selected.Where(p => !skipSet.Contains(p.Name)).ToList();
                if (selected.Count == 0)
                {
                    Vm.AppendLog("[提示] 选中分区均已解包，本次无新增任务。");
                    return;
                }
            }
        }

        await ExtractPartitionsAsync(selected);
    }

    private async Task ExtractPartitionsAsync(List<PayloadPartitionInfo> targetPartitions)
    {
        if (Vm == null || _manifest == null || targetPartitions.Count == 0)
            return;

        var outDir = string.IsNullOrEmpty(_currentRomDir) ? Path.Combine(PayloadRootDir, "default") : _currentRomDir;
        var ct = Vm.BeginManualCancellableTask($"正在并行解包 {targetPartitions.Count} 个分区...");
        try
        {
            var (okCount, skipCount) = await PayloadReader.ExtractPartitionsParallelAsync(
                _manifest,
                targetPartitions,
                outDir,
                (done, total, msg) => Dispatcher.Invoke(() =>
                {
                    Vm.SetManualProgress($"并行解包中 {done}/{total} ({done * 100 / Math.Max(1, total)}%)", done * 100.0 / Math.Max(1, total));
                    Vm.AppendLog($"[Payload] {msg}");
                }),
                ct);
            Vm.AppendLog($"[解包完成] 已处理 {targetPartitions.Count} 个分区（成功 {okCount}，跳过 {skipCount}）。");
            PopulateFromManifest(_manifest);
            Vm.RefreshTempStats();
        }
        catch (OperationCanceledException)
        {
            Vm.AppendLog("[已终止] 已取消解包任务。");
        }
        finally
        {
            Vm.EndManualTask();
        }
    }

    private async void FlashExtracted_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var selected = _rows.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0)
        {
            Vm.AppendLog("[提示] 请先勾选至少一个要刷入的分区。");
            return;
        }

        if (!ConfirmDeviceCompatibility(_currentRomCodename, Path.GetFileName(_currentRomDir), isManualFile: false))
            return;

        var outDir = string.IsNullOrEmpty(_currentRomDir) ? Path.Combine(PayloadRootDir, "default") : _currentRomDir;
        var toFlash = new List<(string Name, string ImgPath)>();
        foreach (var row in selected)
        {
            var imgPath = row.ExistingImagePath ?? Path.Combine(outDir, $"{row.Name}.img");
            if (!File.Exists(imgPath))
            {
                if (_manifest == null || row.PartitionInfo == null)
                {
                    Vm.AppendLog($"[缺失镜像] 未找到镜像文件：{imgPath}");
                    return;
                }
                Vm.AppendLog($"[Payload] 刷入前自动解包 {row.Name} ({row.SizeDisplay})...");
                var (ok, msg, extracted) = await PayloadReader.ExtractPartitionAsync(_manifest, row.PartitionInfo, outDir);
                Vm.AppendLog(ok ? $"[Payload] {msg}" : $"[Payload 失败] {msg}");
                if (!ok || string.IsNullOrEmpty(extracted))
                    return;
                imgPath = extracted;
            }
            toFlash.Add((row.Name, imgPath));
        }
        Vm.RefreshTempStats();

        var names = string.Join("、", toFlash.Select(x => x.Name));
        if (UiDialog.Show($"已就绪 {toFlash.Count} 个分区：{names}\n确定依次刷入吗？", "刷入确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        bool needFastbootd = toFlash.Any(x => PartitionCatalog.IsLogicalPartition(x.Name));
        var targetMode = needFastbootd ? DeviceConnectionMode.Fastbootd : DeviceConnectionMode.Fastboot;
        if (!await EnsureDeviceModeAsync(targetMode))
            return;

        // Detect device layout so A/B partitions prompt the user for target slot (Current / A / B / Both / Cancel).
        var layout = await Vm.FlashService.QueryDeviceLayoutAsync();
        var chosenSlot = SlotChoice.Current;
        bool hasSlottedTarget = layout.IsAbDevice && toFlash.Any(x =>
        {
            var bn = PartitionCatalog.StripSlotSuffix(x.Name);
            return layout.DevicePartitions.Contains($"{bn}_a") || layout.DevicePartitions.Contains($"{bn}_b");
        });
        if (hasSlottedTarget)
        {
            var curSlotText = Vm.DeviceProperties
                .FirstOrDefault(p => p.Label.Contains("槽位") || p.Label.Contains("current-slot", StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim().TrimStart('_').ToUpperInvariant();
            var slotChoiceResult = ShowSlotChoiceDialog(
                toFlash.Select(x => x.Name).ToList(),
                curSlotText is "A" or "B" ? curSlotText : string.Empty);
            if (slotChoiceResult == null)
                return;
            chosenSlot = slotChoiceResult.Value;
        }

        // Global COW / VAB snapshot guard when flashing ANY dynamic partition.
        bool flashingAnyLogical = toFlash.Any(x => PartitionCatalog.IsLogicalPartition(x.Name) ||
            layout.DeviceLogicalPartitions.Contains(x.Name) ||
            layout.DeviceLogicalPartitions.Contains(PartitionCatalog.StripSlotSuffix(x.Name) + "_a"));
        if (flashingAnyLogical)
        {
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

        foreach (var (name, imgPath) in toFlash)
        {
            if (!await ConfirmArbSafeAsync(name)) return;
            var (proceed, disableAvb) = ResolveVbmetaChoice(name);
            if (!proceed) return;
            var res = await Vm.FlashService.FlashSinglePartitionAsync(name, imgPath, chosenSlot, isDangerous: true, disableAvb: disableAvb, layout: layout);
            if (!res.Success) break;
        }
    }

    private static SlotChoice? ShowSlotChoiceDialog(List<string> partNames, string currentSlot)
    {
        bool curIsA = currentSlot.Equals("A", StringComparison.OrdinalIgnoreCase);
        bool curIsB = currentSlot.Equals("B", StringComparison.OrdinalIgnoreCase);
        var aLabel = curIsA ? "A 槽位（当前）" : "A 槽位";
        var bLabel = curIsB ? "B 槽位（当前）" : "B 槽位";
        var tip = !string.IsNullOrEmpty(currentSlot) ? $"（当前活动槽位：{currentSlot}）" : string.Empty;

        int picked = UiDialog.Choose(
            $"检测到 {partNames.Count} 个 A/B 分区（{string.Join("、", partNames)}）{tip}。\n请选择要刷入的目标槽位：",
            "选择目标槽位",
            [aLabel, bLabel, "双槽位 (A+B)", "取消"],
            defaultIndex: curIsB ? 1 : 0,
            cancelIndex: 3);

        return picked switch
        {
            0 => SlotChoice.A,
            1 => SlotChoice.B,
            2 => SlotChoice.Both,
            _ => null
        };
    }

    private async Task<bool> ConfirmArbSafeAsync(string partitionName)
    {
        if (Vm == null || !PartitionCatalog.IsArbSensitivePartition(partitionName))
            return true;

        var anti = await Vm.FlashService.QueryAntiRollbackIndexAsync();
        if (anti != null && anti != "0")
        {
            return UiDialog.Show(
                $"ARB 防回滚警告！\n检测到设备防回滚索引 (anti) = {anti}（不为 0）。\n向关键分区 {partitionName} 降级刷入可能触发防回滚导致无法开机。\n\n是否仍要继续刷入？",
                "ARB 防回滚警告",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes;
        }
        return true;
    }

    private async void FlashLocalImage_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var dlg = new OpenFileDialog
        {
            Title = "选择本地分区镜像 (*.img)",
            Filter = "镜像文件 (*.img)|*.img|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        var partName = Path.GetFileNameWithoutExtension(dlg.FileName);
        if (!ConfirmDeviceCompatibility(string.Empty, Path.GetFileName(dlg.FileName), isManualFile: true))
            return;

        var (proceed, disableAvb) = ResolveVbmetaChoice(partName);
        if (!proceed) return;

        bool isLogical = PartitionCatalog.IsLogicalPartition(partName);
        var targetMode = isLogical ? DeviceConnectionMode.Fastbootd : DeviceConnectionMode.Fastboot;
        if (!await EnsureDeviceModeAsync(targetMode))
            return;

        await Vm.FlashService.FlashSinglePartitionAsync(partName, dlg.FileName, SlotChoice.Current, isDangerous: true, disableAvb: disableAvb);
    }

    private static readonly HashSet<string> QualcommPlatformNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "kona", "lahaina", "taro", "kalama", "pineapple", "sun", "msmnile",
        "sdm845", "sm8150", "sm8250", "sm8350", "sm8450", "sm8550", "sm8650", "sm8750",
        "bengal", "lito", "holi", "cape", "crow", "volcano", "parrot"
    };

    private bool ConfirmDeviceCompatibility(string romCodename, string label, bool isManualFile)
    {
        if (Vm == null) return false;
        var devCodename = Vm.DeviceProperties
            .FirstOrDefault(p => p.Label.Contains("codename", StringComparison.OrdinalIgnoreCase) || p.Label.Contains("product", StringComparison.OrdinalIgnoreCase))
            ?.Value ?? string.Empty;

        // Bootloader `getvar product` often returns the generic Qualcomm SoC platform name (e.g. "kona" on OnePlus 8T).
        // Avoid false mismatch warnings against the device's marketing/OTA codename.
        if (!string.IsNullOrWhiteSpace(romCodename) && QualcommPlatformNames.Contains(devCodename.Trim()))
        {
            Vm.AppendLog($"[提示] 当前 Bootloader 返回平台代号 ({devCodename})，与 ROM 机型 ({romCodename}) 口径不同，已跳过误报。");
            return true;
        }

        if (isManualFile || string.IsNullOrWhiteSpace(romCodename))
        {
            var devDisplay = string.IsNullOrWhiteSpace(devCodename) ? Vm.DeviceStatusText : devCodename;
            return UiDialog.Show(
                $"无法自动校验镜像与机型是否匹配。\n镜像：{label}\n当前设备：{devDisplay}\n\n请确认机型与版本一致，确定继续刷入？",
                "请确认机型与版本",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        if (!string.IsNullOrWhiteSpace(devCodename) && !devCodename.Equals(romCodename, StringComparison.OrdinalIgnoreCase))
        {
            return UiDialog.Show(
                $"机型不匹配警告！\nROM 目标机型：{romCodename}\n当前连接设备：{devCodename}\n\n强行刷入可能导致无法开机，是否仍要继续？",
                "机型不匹配",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        return true;
    }

    private static (bool Proceed, bool DisableAvb) ResolveVbmetaChoice(string partitionName)
    {
        var baseName = PartitionCatalog.StripSlotSuffix(partitionName);
        if (!baseName.StartsWith("vbmeta", StringComparison.OrdinalIgnoreCase))
            return (true, false);

        int res = UiDialog.Choose(
            $"检测到正在刷入 {partitionName}。\n\n• 关闭 AVB 并刷入：附加 --disable-verity --disable-verification（常用于去校验/Root）\n• 直接刷入：保留原始 AVB 校验参数",
            "vbmeta AVB 选项",
            ["关闭 AVB 并刷入", "直接刷入", "取消"],
            defaultIndex: 1,
            cancelIndex: 2);

        return res switch
        {
            0 => (true, true),
            1 => (true, false),
            _ => (false, false)
        };
    }

    private async Task<bool> EnsureDeviceModeAsync(DeviceConnectionMode targetMode)
    {
        if (Vm == null) return false;
        await Vm.ProbeDeviceAsync();
        var current = Vm.CurrentDeviceMode;

        if (current == targetMode) return true;
        if (targetMode == DeviceConnectionMode.Fastboot && current == DeviceConnectionMode.Fastbootd) return true;

        var targetName = DeviceService.ModeDisplayName(targetMode);
        if (current == DeviceConnectionMode.Disconnected)
        {
            UiDialog.Show($"未检测到已连接设备，请先连接并进入 {targetName} 后重试。", "设备未连接", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        bool isWireless = current == DeviceConnectionMode.Adb && (Vm.SelectedDevice?.Serial?.Contains(':') == true);
        if (isWireless)
        {
            var wPrompt = UiDialog.Show(
                $"当前设备为网络 ADB 连接，重启至 {targetName} 后无线连接将断开。\n重启后请连接 USB 数据线，然后重新点击刷入。\n是否立即发送重启命令？",
                "网络 ADB 重启提示",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            if (wPrompt == MessageBoxResult.Yes)
            {
                var rt = targetMode == DeviceConnectionMode.Fastbootd ? RebootTarget.Fastbootd : RebootTarget.Bootloader;
                await Vm.DeviceService.RebootAsync(current, rt, Vm.SelectedDevice?.Serial);
                Vm.BoostRefreshTemporarily(35);
                Vm.AppendLog($"[提示] 已发送重启至 {targetName} 指令，请连接 USB 数据线后再执行刷入。");
            }
            return false;
        }

        if (UiDialog.Show($"当前设备处于 {DeviceService.ModeDisplayName(current)}，本次刷入需要 {targetName}。\n是否立即重启到 {targetName} 并自动等待后继续执行？", "需要切换设备模式", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return false;

        var rebootTarget = targetMode == DeviceConnectionMode.Fastbootd ? RebootTarget.Fastbootd : RebootTarget.Bootloader;
        var rb = await Vm.DeviceService.RebootAsync(current, rebootTarget, Vm.SelectedDevice?.Serial);
        if (!rb.Success) return false;

        Vm.AppendLog($"[等待] 正在等待设备进入 {targetName}...");
        var ready = await Vm.DeviceService.WaitForModeAsync(targetMode, timeoutSeconds: 50, line => Dispatcher.Invoke(() => Vm.AppendLog(line)));
        if (ready == null) return false;

        await Vm.ProbeDeviceAsync();
        return true;
    }
}
