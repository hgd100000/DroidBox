using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using DroidBox.Core;
using DroidBox.ViewModels;
using Microsoft.Win32;

namespace DroidBox.Views;

public partial class EdlView : UserControl
{
    private QpstToolStatus? _qpst;
    private readonly ObservableCollection<EdlXmlRow> _xmlRows = [];
    private readonly ObservableCollection<EdlGptRow> _gptRows = [];
    private EdlFlatBuildScanResult? _lastScan;
    private readonly System.Windows.Threading.DispatcherTimer _portPollTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private string? _firehoseReadyPort;
    private bool _isEdlBusy;
    private bool _refreshingPorts;

    public EdlView()
    {
        InitializeComponent();
        XmlListView.ItemsSource = _xmlRows;
        GptListView.ItemsSource = _gptRows;
        CollectionViewSource.GetDefaultView(_gptRows).Filter = FilterGptRow;
        _portPollTimer.Tick += async (_, _) =>
        {
            if (!IsVisible || _qpst is not { IsReady: true } || _isEdlBusy || Vm?.IsFlashing == true)
                return;
            await RefreshPortsAsync(silent: true);
        };
        Loaded += (_, _) =>
        {
            ColumnWidthPersistence.Restore(XmlListView, "EdlXmlList", Vm);
            ColumnWidthPersistence.Restore(GptListView, "EdlGptList", Vm);
            if (Vm != null) Vm.PropertyChanged += Vm_PropertyChanged;
        };
        Unloaded += (_, _) =>
        {
            _portPollTimer.Stop();
            if (Vm != null) Vm.PropertyChanged -= Vm_PropertyChanged;
            ColumnWidthPersistence.Save(XmlListView, "EdlXmlList", Vm);
            ColumnWidthPersistence.Save(GptListView, "EdlGptList", Vm);
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                CheckQpstAndPorts();
            }
            else
            {
                _portPollTimer.Stop();
            }
        };
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private sealed class PortOption(EdlPortInfo info)
    {
        public EdlPortInfo Info { get; } = info;
        public string Label => $"{Info.ComPort} · {Info.Description}";
    }

    private sealed class EdlXmlRow : ObservableObject
    {
        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }
        public string FileName { get; init; } = string.Empty;
        public string FullPath { get; init; } = string.Empty;
        public bool IsPatch { get; init; }
        public string TypeText => IsPatch ? "Patch" : "RawProgram";
    }

    private sealed class EdlGptRow
    {
        public EdlGptPartition Partition { get; init; } = null!;
        public int Lun => Partition.Lun;
        public string Name => Partition.Name;
        public string SizeText => Partition.SizeText;
        public ulong StartSector => Partition.StartSector;
        public ulong NumSectors => Partition.NumSectors;
        public string VendorTag => Partition.VendorTag;
        public string ProtectText => Partition.IsProtected ? "⚠ 保护分区" : "-";
    }

    private bool _checkingQpst;

    private async void CheckQpstAndPorts()
    {
        if (Vm == null || _checkingQpst) return;
        _checkingQpst = true;
        try
        {
            var edl = Vm.EdlService;
            var qpst = await Task.Run(edl.DetectQpstTools);
            _qpst = qpst;

            if (qpst.IsReady)
            {
                QpstStatusBanner.Visibility = Visibility.Collapsed;
                EdlMainPanel.IsEnabled = !_isEdlBusy;
                UpdateReadyStatusText();
                await RefreshPortsAsync();
                if (IsVisible && !_isEdlBusy) _portPollTimer.Start();
            }
            else
            {
                _portPollTimer.Stop();
                QpstStatusBanner.Visibility = Visibility.Visible;
                QpstStatusText.Text = qpst.Message;
                EdlMainPanel.IsEnabled = false;
                QpstReadyText.Text = string.Empty;
                Vm.AppendLog($"[提示] {qpst.Message.Replace("\n", " ")}");
            }
        }
        finally
        {
            _checkingQpst = false;
        }
    }

    private void Vm_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsFlashing))
            EdlMainPanel.IsEnabled = !_isEdlBusy && Vm?.IsFlashing != true && (_qpst?.IsReady == true);
    }

    private void SetEdlBusy(bool busy)
    {
        _isEdlBusy = busy;
        EdlMainPanel.IsEnabled = !busy && Vm?.IsFlashing != true && (_qpst?.IsReady == true);
        if (busy) _portPollTimer.Stop();
        else if (IsVisible && _qpst?.IsReady == true && Vm?.IsFlashing != true) _portPollTimer.Start();
    }

    private void MarkFirehoseReady(string? comPort)
    {
        _firehoseReadyPort = comPort;
        bool ready = !string.IsNullOrEmpty(comPort);
        SendLoaderBeforeFlashCheck.IsChecked = !ready;
        SendLoaderBeforeGptCheck.IsChecked = !ready;
        UpdateReadyStatusText();
    }

    private void UpdateReadyStatusText()
    {
        if (_qpst is not { IsReady: true })
        {
            QpstReadyText.Text = string.Empty;
            return;
        }
        QpstReadyText.Text = !string.IsNullOrEmpty(_firehoseReadyPort)
            ? $"Firehose 已就绪 ({_firehoseReadyPort})"
            : _qpst.Message;
    }

    private void PortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var cur = (PortCombo.SelectedItem as PortOption)?.Info.ComPort;
        if (!string.IsNullOrEmpty(_firehoseReadyPort) &&
            !string.Equals(cur, _firehoseReadyPort, StringComparison.OrdinalIgnoreCase))
        {
            MarkFirehoseReady(null);
        }
    }

    private async Task RefreshPortsAsync(bool silent = false)
    {
        if (Vm == null || _refreshingPorts) return;
        _refreshingPorts = true;
        try
        {
            var prev = (PortCombo.SelectedItem as PortOption)?.Info.ComPort;
            var edl = Vm.EdlService;
            var ports = await Task.Run(() => edl.DetectEdlPorts().Select(p => new PortOption(p)).ToList());

            if (silent && ports.Count == PortCombo.Items.Count)
            {
                bool same = true;
                for (int i = 0; i < ports.Count; i++)
                {
                    if ((PortCombo.Items[i] as PortOption)?.Info.ComPort != ports[i].Info.ComPort)
                    {
                        same = false;
                        break;
                    }
                }
                if (same) return;
            }

            PortCombo.ItemsSource = ports;
            if (ports.Count > 0)
            {
                int idx = prev != null ? ports.FindIndex(p => p.Info.ComPort == prev) : -1;
                PortCombo.SelectedIndex = idx >= 0 ? idx : 0;
            }
            else if (!string.IsNullOrEmpty(_firehoseReadyPort))
            {
                MarkFirehoseReady(null);
            }
        }
        finally
        {
            _refreshingPorts = false;
        }
    }

    private string? GetSelectedComPort()
    {
        if (PortCombo.SelectedItem is PortOption opt && opt.Info.ComPort != "COM?")
            return opt.Info.ComPort;
        Vm?.AppendLog("[提示] 未检测到可用的 Qualcomm 9008 COM 端口，请检查数据线与驱动。");
        return null;
    }

    private string GetMemoryName() =>
        (MemoryCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "ufs";

    private int GetImageId() =>
        int.TryParse(ImageIdBox.Text.Trim(), out var id) && id >= 0 ? id : 13;

    private bool ValidateLoaderPath(out string loaderPath)
    {
        loaderPath = LoaderPathBox.Text.Trim();
        if (string.IsNullOrEmpty(loaderPath) || !File.Exists(loaderPath))
        {
            Vm?.AppendLog("[提示] 请先选择有效的 Loader 文件（.elf / .mbn / .melf）。");
            return false;
        }
        var check = EdlService.ValidatePathForQpst(loaderPath, "Loader 文件");
        if (!check.Ok)
        {
            UiDialog.Show(check.Error, "Loader 路径不兼容", MessageBoxButton.OK, MessageBoxImage.Warning);
            Vm?.AppendLog($"[路径警告] {check.Error.Replace("\n", " ")}");
            return false;
        }
        return true;
    }

    private void ShowDisclaimer_Click(object sender, RoutedEventArgs e)
    {
        UiDialog.Show(
            "EDL (9008) 高危操作说明与注意事项：\n\n" +
            "1. 本工具不内置、不分发任何 QPST 工具、厂商 Loader 或在线授权。\n" +
            "2. 请将 QSaharaServer.exe 与 fh_loader.exe（或整个 QPST\\bin 目录）放入 CustomEdlTools\\qpst\\（目录名须为英文 qpst）。\n" +
            "3. 由于高通旧版工具限制，DroidBox 自身路径、QPST 目录、Loader 文件、Flat Build ROM 目录及 XML/镜像文件名均不得包含中文、空格或特殊符号。\n" +
            "4. 仅支持免授权 Loader 或自带有效签名的机型；需在线 VIP/Auth 授权的新机无法通过公版工具刷入。\n" +
            "5. QPST 需安装 Qualcomm HS-USB QDLoader 9008 串口驱动（勿与 WinUSB/Zadig 混用）。\n" +
            "6. 强烈建议刷整包前先用「读取 GPT 分区表」验证链路与授权是否正常。\n" +
            "7. 误选存储类型（UFS/eMMC）、Loader 或擦写 persist / gpt 等核心分区可能导致永久变砖。",
            "EDL (9008) 免责与注意事项",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private void OpenQpstDir_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        Directory.CreateDirectory(Vm.Paths.QpstDir);
        Process.Start(new ProcessStartInfo("explorer.exe", Vm.Paths.QpstDir) { UseShellExecute = true });
    }

    private void RecheckQpst_Click(object sender, RoutedEventArgs e) => CheckQpstAndPorts();
    private async void RefreshPorts_Click(object sender, RoutedEventArgs e) => await RefreshPortsAsync();

    private void PickLoader_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择高通 Firehose Loader 文件",
            Filter = "Loader 文件 (*.elf;*.mbn;*.melf)|*.elf;*.mbn;*.melf|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        var check = EdlService.ValidatePathForQpst(dlg.FileName, "Loader 文件");
        if (!check.Ok)
        {
            UiDialog.Show(check.Error, "路径不兼容（不允许使用）", MessageBoxButton.OK, MessageBoxImage.Warning);
            Vm?.AppendLog($"[失败] {check.Error.Replace("\n", " ")}");
            return;
        }
        LoaderPathBox.Text = dlg.FileName;
    }

    private static readonly System.Text.RegularExpressions.Regex FirehosePercentRegex =
        new(@"\{percent files transferred\s+([0-9]+(?:\.[0-9]+)?)%\}", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private void LogEdlProgress(string msg, string taskLabel)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Vm == null) return;
            Vm.AppendLog(msg);
            var m = FirehosePercentRegex.Match(msg);
            if (m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pct))
                Vm.SetManualProgress($"{taskLabel} ({pct:F1}%)", pct);
        });
    }

    private async void SendLoaderOnly_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null || _qpst is not { IsReady: true } || _isEdlBusy) return;
        var com = GetSelectedComPort();
        if (com == null || !ValidateLoaderPath(out var loader)) return;

        SetEdlBusy(true);
        var ct = Vm.BeginManualCancellableTask("EDL 下发 Loader...", isDangerous: true, indeterminate: true);
        try
        {
            var (ok, _) = await Vm.EdlService.RunSaharaLoaderAsync(
                _qpst.SaharaExePath, com, loader, GetImageId(),
                msg => Dispatcher.BeginInvoke(() => Vm.AppendLog(msg)), ct);
            if (ok) MarkFirehoseReady(com);
            Vm.AppendLog(ok ? "[完成] Loader 下发成功，设备已进入 Firehose 模式（后续操作已自动取消「先下发 Loader」）。" : "[失败] Loader 下发失败，请检查驱动、Loader 或是否需要厂商授权。");
        }
        finally
        {
            Vm.EndManualTask();
            SetEdlBusy(false);
        }
    }

    private void SelectAllXml_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _xmlRows) r.IsSelected = true;
    }

    private void ClearSelectXml_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _xmlRows) r.IsSelected = false;
    }

    private void PickRomDir_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var dlg = new OpenFolderDialog { Title = "选择高通 Flat Build ROM 目录（含 rawprogram*.xml / patch*.xml）" };
        if (dlg.ShowDialog() != true) return;

        var scan = Vm.EdlService.ScanFlatBuildDirectory(dlg.FolderName);
        _lastScan = scan;
        _xmlRows.Clear();
        foreach (var item in scan.RawPrograms.Concat(scan.Patches))
            _xmlRows.Add(new EdlXmlRow { IsSelected = item.IsDefaultSelected, FileName = item.FileName, FullPath = item.FullPath, IsPatch = item.IsPatch });

        RomDirBox.Text = scan.PathErrors.Count > 0 ? string.Empty : dlg.FolderName;
        if (scan.PathErrors.Count > 0)
        {
            var msg = string.Join("\n\n", scan.PathErrors.Take(5));
            FlatBuildSummaryText.Text = "路径或文件名不兼容，已阻止刷入。";
            UiDialog.Show(msg, "ROM 路径不兼容（不允许使用）", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (scan.MissingFiles.Count > 0)
        {
            FlatBuildSummaryText.Text = $"警告：缺少 {scan.MissingFiles.Count} 个引用镜像（如 {scan.MissingFiles[0]}）";
            Vm.AppendLog($"[警告] Flat Build 目录缺少镜像：{string.Join("、", scan.MissingFiles.Take(10))}");
        }
        else
        {
            UpdateFlatBuildSummary();
        }
    }

    private void KeepDataCheck_Click(object sender, RoutedEventArgs e) => UpdateFlatBuildSummary();

    private void UpdateFlatBuildSummary()
    {
        if (_lastScan == null || _lastScan.PathErrors.Count > 0 || _lastScan.MissingFiles.Count > 0) return;
        var modeHint = KeepDataCheck.IsChecked == true
            ? "（保留数据已开启：刷入时自动跳过 userdata / metadata / persist 等）"
            : "（⚠ 已关闭保留数据：将按原 XML 全量写入！）";
        FlatBuildSummaryText.Text = $"已识别 RawProgram {_lastScan.RawPrograms.Count} 个、Patch {_lastScan.Patches.Count} 个，预检通过 {modeHint}";
    }

    private async void StartFlatBuild_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null || _qpst is not { IsReady: true } || _isEdlBusy) return;
        var com = GetSelectedComPort();
        bool needLoader = SendLoaderBeforeFlashCheck.IsChecked == true;
        string loader = string.Empty;
        if (com == null || (needLoader && !ValidateLoaderPath(out loader))) return;

        var romDir = RomDirBox.Text.Trim();
        if (string.IsNullOrEmpty(romDir) || _lastScan == null || !_lastScan.IsValid)
        {
            Vm.AppendLog("[提示] 请先选择合规的 Flat Build ROM 目录。");
            return;
        }
        if (_lastScan.MissingFiles.Count > 0)
        {
            UiDialog.Show($"目录中缺少以下镜像文件，已阻止刷入：\n{string.Join("、", _lastScan.MissingFiles.Take(12))}", "缺少镜像文件", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var selectedXmlItems = _xmlRows.Where(x => x.IsSelected).ToList();
        if (selectedXmlItems.Count == 0)
        {
            Vm.AppendLog("[提示] 请至少勾选一个 rawprogram/patch XML 文件。");
            return;
        }

        var mem = GetMemoryName();
        bool reset = AutoResetCheck.IsChecked == true;
        bool keepData = KeepDataCheck.IsChecked == true;
        var loaderLine = needLoader ? Path.GetFileName(loader) : "跳过（复用当前 Firehose 会话）";
        var dataLine = keepData ? "保留数据（临时过滤 userdata / metadata / persist 等）" : "⚠ 清除/全量写入（按原 XML 刷入全部包含分区）";
        if (UiDialog.Choose(
                $"高危确认：即将通过 EDL (9008) 刷入 Flat Build 整包！\n\n端口：{com}\n存储类型：{mem}\nLoader：{loaderLine}\n数据策略：{dataLine}\nXML 数量：{selectedXmlItems.Count}\n刷完自动重启：{(reset ? "是" : "否")}\n\n确认继续吗？",
                "EDL Flat Build 刷入确认",
                ["开始刷入", "取消"],
                defaultIndex: 1,
                cancelIndex: 1,
                isWarning: true) != 0)
            return;

        List<string> xmlArgsToSend;
        if (keepData)
        {
            var (filteredPaths, skippedLabels) = Vm.EdlService.PrepareKeepDataXmls(selectedXmlItems.Select(x => x.FullPath));
            xmlArgsToSend = filteredPaths;
            Vm.AppendLog(skippedLabels.Count > 0
                ? $"[防砖] EDL 保留数据已自动跳过：{string.Join(" / ", skippedLabels)}"
                : "[提示] EDL 保留数据已启用，但所选 XML 中未检测到 userdata / 保护分区。");
        }
        else
        {
            xmlArgsToSend = selectedXmlItems.Select(x => x.FileName).ToList();
        }

        SetEdlBusy(true);
        var ct = Vm.BeginManualCancellableTask("EDL Flat Build 刷入中...", isDangerous: true, indeterminate: true);
        try
        {
            if (needLoader)
            {
                var (saharaOk, _) = await Vm.EdlService.RunSaharaLoaderAsync(
                    _qpst.SaharaExePath, com, loader, GetImageId(),
                    msg => Dispatcher.BeginInvoke(() => Vm.AppendLog(msg)), ct);
                if (!saharaOk)
                {
                    Vm.AppendLog("[失败] Sahara 下发 Loader 失败，已中止刷入。");
                    return;
                }
                MarkFirehoseReady(com);
            }

            var (fhOk, _) = await Vm.EdlService.RunFirehoseFlatBuildAsync(
                _qpst.FhLoaderExePath, com, romDir, xmlArgsToSend, mem, reset,
                msg => LogEdlProgress(msg, "EDL Flat Build 刷入中"), ct);
            if (fhOk && reset) MarkFirehoseReady(null);
            Vm.AppendLog(fhOk ? "[完成] EDL Flat Build 刷入完成！" : "[失败] EDL Firehose 刷入失败，请查看上方日志。");
        }
        finally
        {
            Vm.EndManualTask();
            SetEdlBusy(false);
        }
    }

    private async void ReadGpt_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null || _qpst is not { IsReady: true } || _isEdlBusy) return;
        var com = GetSelectedComPort();
        if (com == null) return;

        var mem = GetMemoryName();
        SetEdlBusy(true);
        var ct = Vm.BeginManualCancellableTask("EDL 读取 GPT...", isDangerous: true, indeterminate: true);
        try
        {
            if (SendLoaderBeforeGptCheck.IsChecked == true)
            {
                if (!ValidateLoaderPath(out var loader)) return;
                var (ok, _) = await Vm.EdlService.RunSaharaLoaderAsync(
                    _qpst.SaharaExePath, com, loader, GetImageId(),
                    msg => Dispatcher.BeginInvoke(() => Vm.AppendLog(msg)), ct);
                if (!ok)
                {
                    Vm.AppendLog("[失败] Loader 下发失败，无法读取 GPT。");
                    return;
                }
                MarkFirehoseReady(com);
            }

            var parts = await Vm.EdlService.ReadGptAsync(
                _qpst.FhLoaderExePath, com, mem,
                msg => Dispatcher.BeginInvoke(() => Vm.AppendLog(msg)), ct);

            _gptRows.Clear();
            foreach (var p in parts)
                _gptRows.Add(new EdlGptRow { Partition = p });

            GptSummaryText.Text = parts.Count > 0
                ? $"已读取 {parts.Count} 个 GPT 分区（{mem}）"
                : "未读取到 GPT 分区，请检查 Loader / 存储类型 / 端口状态。";
        }
        finally
        {
            Vm.EndManualTask();
            SetEdlBusy(false);
        }
    }

    private bool FilterGptRow(object obj)
    {
        if (obj is not EdlGptRow row) return false;
        var q = GptSearchBox?.Text.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(q) && !row.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            return false;
        int lunIdx = LunFilterCombo?.SelectedIndex ?? 0;
        if (lunIdx > 0 && row.Lun != lunIdx - 1)
            return false;
        return true;
    }

    private void GptFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        CollectionViewSource.GetDefaultView(_gptRows).Refresh();
    }

    private async void BackupSelected_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null || _qpst is not { IsReady: true }) return;
        var com = GetSelectedComPort();
        var selected = GptListView.SelectedItems.Cast<EdlGptRow>().ToList();
        if (com == null || selected.Count == 0) return;

        var dlg = new OpenFolderDialog { Title = "选择分区备份输出目录（需纯英文无空格路径）" };
        if (dlg.ShowDialog() != true) return;
        var check = EdlService.ValidatePathForQpst(dlg.FolderName, "备份输出目录");
        if (!check.Ok)
        {
            UiDialog.Show(check.Error, "路径不兼容", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var mem = GetMemoryName();
        SetEdlBusy(true);
        var ct = Vm.BeginManualCancellableTask($"EDL 备份 0/{selected.Count}", isDangerous: true, indeterminate: true);
        try
        {
            for (int i = 0; i < selected.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                var part = selected[i].Partition;
                Vm.SetManualProgress($"备份 {i + 1}/{selected.Count}：{part.Name}", i * 100.0 / selected.Count);
                await Vm.EdlService.BackupPartitionAsync(
                    _qpst.FhLoaderExePath, com, mem, part, dlg.FolderName,
                    msg => Dispatcher.BeginInvoke(() => Vm.AppendLog(msg)), ct);
            }
            Vm.SetManualProgress("备份完成", 100);
        }
        finally
        {
            Vm.EndManualTask();
            SetEdlBusy(false);
        }
    }

    private async void WriteSelected_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null || _qpst is not { IsReady: true }) return;
        var com = GetSelectedComPort();
        if (com == null || GptListView.SelectedItem is not EdlGptRow row) return;

        var dlg = new OpenFileDialog
        {
            Title = $"选择要写入分区 {row.Name} 的镜像（需纯英文无空格路径）",
            Filter = "镜像文件 (*.img;*.bin)|*.img;*.bin|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        var check = EdlService.ValidatePathForQpst(dlg.FileName, "镜像文件");
        if (!check.Ok)
        {
            UiDialog.Show(check.Error, "路径不兼容", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var extra = row.Partition.IsProtected ? "\n\n⚠ 该分区属于关键保护/用户数据分区，误写可能丢失串号/校准数据或无法开机！" : string.Empty;
        if (UiDialog.Choose(
                $"确定将 {Path.GetFileName(dlg.FileName)} 写入 LUN{row.Lun} 分区 {row.Name}？{extra}",
                "EDL 写入分区确认",
                ["确认写入", "取消"],
                defaultIndex: 1,
                cancelIndex: 1,
                isWarning: true) != 0)
            return;

        SetEdlBusy(true);
        var ct = Vm.BeginManualCancellableTask($"EDL 写入 {row.Name}...", isDangerous: true, indeterminate: true);
        try
        {
            await Vm.EdlService.WritePartitionAsync(
                _qpst.FhLoaderExePath, com, GetMemoryName(), row.Partition, dlg.FileName,
                msg => LogEdlProgress(msg, $"EDL 写入 {row.Name}"), ct);
        }
        finally
        {
            Vm.EndManualTask();
            SetEdlBusy(false);
        }
    }

    private async void EraseSelected_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null || _qpst is not { IsReady: true }) return;
        var com = GetSelectedComPort();
        var selected = GptListView.SelectedItems.Cast<EdlGptRow>().ToList();
        if (com == null || selected.Count == 0) return;

        var names = string.Join("、", selected.Select(s => $"{s.Name}(LUN{s.Lun})"));
        var hasProt = selected.Any(s => s.Partition.IsProtected);
        var extra = hasProt ? "\n\n⚠ 选中项包含关键保护分区，擦除后可能导致无法开机或丢失串号！" : string.Empty;
        if (UiDialog.Choose(
                $"高危确认：确定擦除以下分区？\n{names}{extra}",
                "EDL 擦除分区确认",
                ["确认擦除", "取消"],
                defaultIndex: 1,
                cancelIndex: 1,
                isWarning: true) != 0)
            return;

        SetEdlBusy(true);
        var ct = Vm.BeginManualCancellableTask("EDL 擦除分区...", isDangerous: true, indeterminate: true);
        try
        {
            foreach (var row in selected)
            {
                if (ct.IsCancellationRequested) break;
                await Vm.EdlService.ErasePartitionAsync(
                    _qpst.FhLoaderExePath, com, GetMemoryName(), row.Partition,
                    msg => Dispatcher.BeginInvoke(() => Vm.AppendLog(msg)), ct);
            }
        }
        finally
        {
            Vm.EndManualTask();
            SetEdlBusy(false);
        }
    }
}
