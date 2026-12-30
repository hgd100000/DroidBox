using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DroidBox.Core;
using DroidBox.ViewModels;
using Microsoft.Win32;

namespace DroidBox.Views;

public partial class AppsView : UserControl
{
    private sealed class AppRow : ObservableObject
    {
        private bool _isSelected;
        private string _appName = string.Empty;
        private BitmapImage? _iconImage;

        public required AppPackageInfo Info { get; init; }
        public string PackageName => Info.PackageName;
        public string StatusBadge => Info.StatusBadge;

        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }

        public string AppName
        {
            get => _appName;
            set => SetProperty(ref _appName, value);
        }

        public BitmapImage? IconImage
        {
            get => _iconImage;
            set => SetProperty(ref _iconImage, value);
        }
    }

    private List<AppRow> _userApps = [];
    private List<AppRow> _systemApps = [];
    private bool _userLoaded;
    private bool _systemLoaded;
    private bool _isLoading;
    private bool _syncingChecks;
    private string? _lastSerial;
    private readonly DispatcherTimer _fgTimer;

    public AppsView()
    {
        InitializeComponent();
        _fgTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _fgTimer.Tick += async (_, _) => await PollForegroundAsync();

        Loaded += (_, _) =>
        {
            ColumnWidthPersistence.Restore(UserAppsList, "AppsUser", Vm);
            ColumnWidthPersistence.Restore(SystemAppsList, "AppsSys", Vm);
            if (Vm != null)
            {
                _lastSerial = Vm.SelectedDevice?.Serial;
                Vm.PropertyChanged -= Vm_PropertyChanged;
                Vm.PropertyChanged += Vm_PropertyChanged;
            }
        };
        Unloaded += (_, _) =>
        {
            if (Vm != null)
                Vm.PropertyChanged -= Vm_PropertyChanged;
        };
        IsVisibleChanged += async (_, _) =>
        {
            if (IsVisible && Vm != null && !Vm.IsFlashing && Vm.CurrentDeviceMode == DeviceConnectionMode.Adb)
            {
                if (AutoFgCheck.IsChecked == true) _fgTimer.Start();
                if ((IsSystemTab && !_systemLoaded) || (!IsSystemTab && !_userLoaded))
                    await LoadCurrentTabAsync();
            }
            else
            {
                _fgTimer.Stop();
            }
        };
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private async void Vm_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (Vm == null || e.PropertyName != nameof(MainViewModel.SelectedDevice))
            return;

        var newSerial = Vm.SelectedDevice?.Serial;
        if (string.Equals(_lastSerial, newSerial, StringComparison.OrdinalIgnoreCase))
            return;

        _lastSerial = newSerial;
        _userLoaded = false;
        _systemLoaded = false;
        _userApps.Clear();
        _systemApps.Clear();
        UserAppsList.ItemsSource = null;
        SystemAppsList.ItemsSource = null;
        UpdateActionButtons();

        if (IsVisible && !Vm.IsFlashing && Vm.CurrentDeviceMode == DeviceConnectionMode.Adb)
            await LoadCurrentTabAsync();
    }
    private bool IsSystemTab => AppsTabControl?.SelectedIndex == 1;
    private ListView ActiveList => IsSystemTab ? SystemAppsList : UserAppsList;

    public void SaveColumnWidths()
    {
        ColumnWidthPersistence.Save(UserAppsList, "AppsUser", Vm);
        ColumnWidthPersistence.Save(SystemAppsList, "AppsSys", Vm);
    }

    private static string ResolveHelperDexPath()
    {
        var p1 = Path.Combine(AppContext.BaseDirectory, "droidbox_helper.dex");
        if (File.Exists(p1)) return p1;
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrEmpty(exeDir))
        {
            var p2 = Path.Combine(exeDir, "droidbox_helper.dex");
            if (File.Exists(p2)) return p2;
        }
        return p1;
    }

    private async Task LoadCurrentTabAsync()
    {
        if (Vm == null || Vm.IsFlashing || _isLoading) return;
        if (Vm.CurrentDeviceMode != DeviceConnectionMode.Adb)
        {
            AppsSummaryText.Text = "当前非 ADB 模式，无法读取应用列表。";
            return;
        }

        _isLoading = true;
        bool sysTab = IsSystemTab;
        AppsSummaryText.Text = sysTab ? "正在读取系统应用..." : "正在读取用户应用...";
        try
        {
            var serial = Vm.SelectedDevice?.Serial;
            var rawList = await Vm.AppsService.ListPackagesAsync(serial, sysTab);
            var rows = rawList.Select(a => new AppRow
            {
                Info = a,
                AppName = string.Empty
            }).ToList();

            if (sysTab) { _systemApps = rows; _systemLoaded = true; }
            else { _userApps = rows; _userLoaded = true; }

            ApplyFilter();

            // Fetch real labels + 40x40 PNG icons asynchronously via droidbox_helper.dex
            var helperPath = ResolveHelperDexPath();
            var appsService = Vm.AppsService;
            var vmRef = Vm;
            _ = Task.Run(async () =>
            {
                var metaMap = await appsService.FetchAppMetaViaHelperAsync(
                    serial,
                    helperPath,
                    sysTab,
                    onError: msg => Dispatcher.BeginInvoke(() => vmRef.AppendLog($"[应用元数据] {msg}")));

                if (metaMap.Count == 0)
                    return;

                await Dispatcher.BeginInvoke(() =>
                {
                    int labelCount = 0;
                    int iconCount = 0;
                    foreach (var row in rows)
                    {
                        if (!metaMap.TryGetValue(row.PackageName, out var meta)) continue;
                        if (!string.IsNullOrEmpty(meta.Label))
                        {
                            row.AppName = meta.Label;
                            labelCount++;
                        }
                        if (meta.IconPng is { Length: > 0 })
                        {
                            try
                            {
                                var bmp = new BitmapImage();
                                using var ms = new MemoryStream(meta.IconPng);
                                bmp.BeginInit();
                                bmp.CacheOption = BitmapCacheOption.OnLoad;
                                bmp.StreamSource = ms;
                                bmp.EndInit();
                                bmp.Freeze();
                                row.IconImage = bmp;
                                iconCount++;
                            }
                            catch { }
                        }
                    }

                    if (IsSystemTab == sysTab)
                    {
                        ActiveList.Items.Refresh();
                        ApplyFilter();
                    }
                    vmRef.AppendLog($"[应用管理] 已加载 {labelCount} 个应用名称、{iconCount} 个图标。");
                });
            });
        }
        finally
        {
            _isLoading = false;
            UpdateActionButtons();
        }
    }

    private void ApplyFilter()
    {
        if (SearchBox == null || StatusFilterCombo == null || AppsSummaryText == null) return;
        var q = SearchBox.Text.Trim();
        var src = IsSystemTab ? _systemApps : _userApps;
        IEnumerable<AppRow> query = src;

        if (!string.IsNullOrEmpty(q))
        {
            query = query.Where(a => a.PackageName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                     a.AppName.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        switch (StatusFilterCombo.SelectedIndex)
        {
            case 1: query = query.Where(a => !a.Info.IsDisabled && !a.Info.IsUninstalledForUser0); break;
            case 2: query = query.Where(a => a.Info.IsDisabled); break;
            case 3: query = query.Where(a => a.Info.IsUninstalledForUser0); break;
            case 4: query = query.Where(a => a.Info.IsUpdatedSystem); break;
        }

        var filtered = query.ToList();
        ActiveList.ItemsSource = filtered;
        AppsSummaryText.Text = IsSystemTab
            ? $"系统应用 {filtered.Count}/{_systemApps.Count}（已更新 {_systemApps.Count(a => a.Info.IsUpdatedSystem)} · 已冻结 {_systemApps.Count(a => a.Info.IsDisabled)}）"
            : $"用户应用 {filtered.Count}/{_userApps.Count}（已冻结 {_userApps.Count(a => a.Info.IsDisabled)}）";
    }

    private void StatusFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyFilter();
    }

    private async void AppsTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsVisible || e.Source != AppsTabControl) return;
        if ((IsSystemTab && !_systemLoaded) || (!IsSystemTab && !_userLoaded))
            await LoadCurrentTabAsync();
        else
            ApplyFilter();
        UpdateTargetBoxAndButtons();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void AppsList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not ListView lv || lv.ContextMenu is not ContextMenu menu) return;
        menu.Items.Clear();

        var targets = GetSelectedTargets();
        int count = targets.Count;
        bool hasInstalled = targets.Any(t => !t.IsUninstalledForUser0);
        bool hasNormal = targets.Any(t => !t.IsUninstalledForUser0 && !t.IsDisabled);
        bool hasFrozen = targets.Any(t => !t.IsUninstalledForUser0 && t.IsDisabled);
        bool hasUninstalled = targets.Any(t => t.IsUninstalledForUser0);
        bool connected = Vm != null && Vm.CurrentDeviceMode == DeviceConnectionMode.Adb;

        MenuItem Item(string header, Action onClick, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, IsEnabled = enabled };
            mi.Click += (_, _) => onClick();
            return mi;
        }

        if (count >= 1)
        {
            var suffix = count > 1 ? $" ({count})" : string.Empty;
            menu.Items.Add(Item($"启动{suffix}", () => Launch_Click(sender, new RoutedEventArgs()), connected && hasInstalled));
            menu.Items.Add(Item($"强行停止{suffix}", () => ForceStop_Click(sender, new RoutedEventArgs()), connected && hasInstalled));
            menu.Items.Add(Item($"冻结{suffix}", () => Freeze_Click(sender, new RoutedEventArgs()), connected && hasNormal));
            menu.Items.Add(Item($"解冻{suffix}", () => Unfreeze_Click(sender, new RoutedEventArgs()), connected && hasFrozen));
            if (targets.Any(t => t.IsUpdatedSystem && !t.IsUninstalledForUser0))
                menu.Items.Add(Item($"卸载更新{suffix}", () => UninstallUpdate_Click(sender, new RoutedEventArgs()), connected));
            menu.Items.Add(Item($"导出 APK{suffix}...", () => ExportApk_Click(sender, new RoutedEventArgs()), connected && hasInstalled));
            menu.Items.Add(Item($"卸载{suffix}", () => Uninstall_Click(sender, new RoutedEventArgs()), connected && hasInstalled));
            if (hasUninstalled)
                menu.Items.Add(Item($"重新安装{suffix}", () => Reinstall_Click(sender, new RoutedEventArgs()), connected));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item($"复制包名{suffix}", () =>
            {
                Clipboard.SetText(string.Join(Environment.NewLine, targets.Select(t => t.PackageName)));
                Vm?.AppendLog($"[复制] 已复制 {count} 个包名。");
            }));
            if (count == 1)
            {
                var row = (IsSystemTab ? _systemApps : _userApps).FirstOrDefault(r => r.PackageName == targets[0].PackageName);
                if (row != null && !string.IsNullOrEmpty(row.AppName))
                {
                    menu.Items.Add(Item("复制应用名称", () =>
                    {
                        Clipboard.SetText(row.AppName);
                        Vm?.AppendLog($"[复制] 已复制应用名称：{row.AppName}");
                    }));
                }
            }
            menu.Items.Add(new Separator());
        }

        menu.Items.Add(Item("安装 APK / APKS...", () => InstallApk_Click(sender, new RoutedEventArgs()), connected));
        menu.Items.Add(Item("读取前台 Activity", () => ReadForeground_Click(sender, new RoutedEventArgs()), connected));
        menu.Items.Add(Item("刷新列表", () => Refresh_Click(sender, new RoutedEventArgs()), connected));
    }

    private void AppsList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListView lv) return;
        var dep = e.OriginalSource as DependencyObject;
        if (FindAncestor<CheckBox>(dep) != null || FindAncestor<ScrollBar>(dep) != null || FindAncestor<GridViewColumnHeader>(dep) != null)
            return;

        if (FindAncestor<ListViewItem>(dep) == null)
        {
            // Click on empty space deselects everything.
            _syncingChecks = true;
            try
            {
                lv.UnselectAll();
                if (lv.ItemsSource is IEnumerable<AppRow> rows)
                    foreach (var r in rows) r.IsSelected = false;
            }
            finally
            {
                _syncingChecks = false;
            }
            UpdateTargetBoxAndButtons();
        }
    }

    private void AppsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingChecks || sender is not ListView lv) return;
        _syncingChecks = true;
        try
        {
            var selectedSet = lv.SelectedItems.Cast<AppRow>().ToHashSet();
            if (lv.ItemsSource is IEnumerable<AppRow> rows)
            {
                foreach (var r in rows)
                    r.IsSelected = selectedSet.Contains(r);
            }
        }
        finally
        {
            _syncingChecks = false;
        }
        UpdateTargetBoxAndButtons();
    }

    private void RowCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingChecks || sender is not CheckBox cb || cb.DataContext is not AppRow row) return;
        _syncingChecks = true;
        try
        {
            if (row.IsSelected)
            {
                if (!ActiveList.SelectedItems.Contains(row))
                    ActiveList.SelectedItems.Add(row);
            }
            else
            {
                ActiveList.SelectedItems.Remove(row);
            }
        }
        finally
        {
            _syncingChecks = false;
        }
        UpdateTargetBoxAndButtons();
    }

    private void UpdateTargetBoxAndButtons()
    {
        var selected = GetSelectedFromList();
        if (selected.Count > 1)
        {
            TargetPkgLabel.Visibility = Visibility.Collapsed;
            TargetPackageBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            TargetPkgLabel.Visibility = Visibility.Visible;
            TargetPackageBox.Visibility = Visibility.Visible;
            if (selected.Count == 1)
                TargetPackageBox.Text = selected[0].PackageName;
        }
        UpdateActionButtons();
    }

    private void TargetPackageBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateActionButtons();

    private List<AppPackageInfo> GetSelectedFromList()
    {
        var src = IsSystemTab ? _systemApps : _userApps;
        return src.Where(r => r.IsSelected).Select(r => r.Info).ToList();
    }

    private List<AppPackageInfo> GetSelectedTargets()
    {
        var targets = GetSelectedFromList();
        if (targets.Count == 0 && !string.IsNullOrWhiteSpace(TargetPackageBox.Text))
        {
            var pkg = TargetPackageBox.Text.Trim();
            var match = _systemApps.FirstOrDefault(a => a.PackageName.Equals(pkg, StringComparison.OrdinalIgnoreCase))
                        ?? _userApps.FirstOrDefault(a => a.PackageName.Equals(pkg, StringComparison.OrdinalIgnoreCase));
            targets.Add(match?.Info ?? new AppPackageInfo(pkg, string.Empty, IsSystemTab, false, false, false));
        }
        return targets.DistinctBy(t => t.PackageName).ToList();
    }

    private void UpdateActionButtons()
    {
        var targets = GetSelectedTargets();
        bool hasAny = targets.Count > 0;
        bool hasInstalled = targets.Any(t => !t.IsUninstalledForUser0);
        bool hasNormal = targets.Any(t => !t.IsUninstalledForUser0 && !t.IsDisabled);
        bool hasFrozen = targets.Any(t => !t.IsUninstalledForUser0 && t.IsDisabled);
        bool hasUninstalled = targets.Any(t => t.IsUninstalledForUser0);
        bool hasUpdatedSystem = targets.Any(t => t.IsUpdatedSystem && !t.IsUninstalledForUser0);

        LaunchBtn.IsEnabled = hasAny && hasInstalled;
        ForceStopBtn.IsEnabled = hasAny && hasInstalled;
        FreezeBtn.IsEnabled = hasAny && hasNormal;
        UnfreezeBtn.IsEnabled = hasAny && hasFrozen;
        UninstallUpdateBtn.IsEnabled = hasAny && hasUpdatedSystem;
        ExportApkBtn.IsEnabled = hasAny && hasInstalled;
        UninstallBtn.IsEnabled = hasAny && hasInstalled;
        ReinstallBtn.IsEnabled = hasAny && hasUninstalled;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadCurrentTabAsync();

    private void AutoFgCheck_Click(object sender, RoutedEventArgs e)
    {
        if (AutoFgCheck.IsChecked == true && IsVisible)
        {
            _fgTimer.Start();
            _ = PollForegroundAsync();
        }
        else
        {
            _fgTimer.Stop();
        }
    }

    private async Task PollForegroundAsync()
    {
        if (Vm == null || Vm.IsFlashing || !IsVisible || Vm.CurrentDeviceMode != DeviceConnectionMode.Adb || _isLoading)
            return;
        var fg = await Vm.AppsService.GetForegroundActivityAsync(Vm.SelectedDevice?.Serial);
        if (fg != null)
        {
            ForegroundActivityText.Text = $"{fg.PackageName}/{fg.ActivityName}";
            if (GetSelectedFromList().Count <= 1)
                TargetPackageBox.Text = fg.PackageName;
        }
    }

    private async void ReadForeground_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null || Vm.CurrentDeviceMode != DeviceConnectionMode.Adb) return;
        var fg = await Vm.AppsService.GetForegroundActivityAsync(Vm.SelectedDevice?.Serial);
        if (fg == null)
        {
            ForegroundActivityText.Text = "前台活动：未能读取";
            return;
        }
        ForegroundActivityText.Text = $"{fg.PackageName}/{fg.ActivityName}";
        if (GetSelectedFromList().Count <= 1)
            TargetPackageBox.Text = fg.PackageName;
        Vm.AppendLog($"[前台应用] {fg.PackageName}/{fg.ActivityName}");
    }

    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        foreach (var app in GetSelectedTargets())
            await Vm.AppsService.LaunchAppAsync(Vm.SelectedDevice?.Serial, app.PackageName);
    }

    private async void ForceStop_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        foreach (var app in GetSelectedTargets())
            await Vm.AppsService.ForceStopAsync(Vm.SelectedDevice?.Serial, app.PackageName);
    }

    private async Task RunWithSuFallbackAsync(
        string actionName,
        string pkg,
        Func<bool, Task<CommandResult>> action)
    {
        if (Vm == null) return;
        bool preferSu = DefaultUseSuInstallCheck.IsChecked == true;
        if (preferSu)
        {
            var suRes = await action(true);
            if (suRes.Success) return;
            Vm.AppendLog($"[应用管理] Root (su) {actionName} {pkg} 失败，回退为普通 adb...");
        }
        await action(false);
    }

    private async void Freeze_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var serial = Vm.SelectedDevice?.Serial;
        foreach (var app in GetSelectedTargets())
            await RunWithSuFallbackAsync("冻结", app.PackageName, useRoot => Vm.AppsService.DisableAsync(serial, app.PackageName, useRoot));
        await LoadCurrentTabAsync();
    }

    private async void Unfreeze_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var serial = Vm.SelectedDevice?.Serial;
        foreach (var app in GetSelectedTargets())
            await RunWithSuFallbackAsync("解冻", app.PackageName, useRoot => Vm.AppsService.EnableAsync(serial, app.PackageName, useRoot));
        await LoadCurrentTabAsync();
    }

    private static readonly HashSet<string> CriticalSystemPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "android", "com.android.systemui", "com.android.settings",
        "com.android.phone", "com.android.providers.settings",
        "com.android.providers.telephony", "com.android.providers.media",
        "com.android.keychain", "com.android.packageinstaller",
        "com.android.permissioncontroller", "com.android.shell", "com.android.nfc"
    };

    private async void ExportApk_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var targets = GetSelectedTargets().Where(t => !t.IsUninstalledForUser0).ToList();
        if (targets.Count == 0) return;

        var dlg = new OpenFolderDialog { Title = $"选择 APK 导出目录（共 {targets.Count} 个应用）" };
        if (dlg.ShowDialog() != true) return;

        var serial = Vm.SelectedDevice?.Serial;
        var ct = Vm.BeginManualCancellableTask($"导出 APK 0/{targets.Count}", isDangerous: false, indeterminate: false);
        int okApps = 0;
        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                var app = targets[i];
                Vm.SetManualProgress($"导出 APK {i + 1}/{targets.Count}：{app.PackageName}", i * 100.0 / targets.Count);
                var (ok, _, msg) = await Vm.AppsService.ExportApkAsync(
                    serial, app.PackageName, dlg.FolderName,
                    log => Dispatcher.BeginInvoke(() => Vm.AppendLog(log)), ct);
                if (ok) okApps++;
                Vm.AppendLog($"[导出 APK] {msg}");
            }
            Vm.SetManualProgress("APK 导出完成", 100);
            Vm.AppendLog($"[完成] 已导出 {okApps}/{targets.Count} 个应用的 APK 至：{dlg.FolderName}");
        }
        finally
        {
            Vm.EndManualTask();
        }
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var targets = GetSelectedTargets();
        if (targets.Count == 0) return;

        var serial = Vm.SelectedDevice?.Serial;
        var resolved = new List<AppPackageInfo>(targets.Count);
        foreach (var app in targets)
        {
            bool isSys = app.IsSystem;
            if (!isSys && !_systemLoaded)
                isSys = await Vm.AppsService.IsSystemPackageAsync(serial, app.PackageName);
            resolved.Add(isSys != app.IsSystem ? app with { IsSystem = isSys } : app);
        }

        var criticalHits = resolved.Where(t => CriticalSystemPackages.Contains(t.PackageName)).Select(t => t.PackageName).ToList();
        if (criticalHits.Count > 0)
        {
            if (UiDialog.Choose(
                    $"⚠ 极高危警告！\n\n以下包属于 Android 核心系统组件：\n{string.Join("\n", criticalHits)}\n\n卸载后极有可能导致黑屏、无法解锁、无限重启或系统崩溃！\n确定仍要继续吗？",
                    "核心系统包高危卸载警告",
                    ["仍要卸载", "取消"],
                    defaultIndex: 1,
                    cancelIndex: 1,
                    isWarning: true) != 0)
                return;
        }
        else if (resolved.Any(t => t.IsSystem))
        {
            if (UiDialog.Choose(
                    "选中的应用包含系统应用。\n系统应用将针对当前用户 (user 0) 卸载（不会删除系统分区文件，后续可随时「重新安装」）。\n确定继续吗？",
                    "卸载系统应用确认",
                    ["卸载 (user 0)", "取消"],
                    defaultIndex: 1,
                    cancelIndex: 1,
                    isWarning: true) != 0)
                return;
        }

        foreach (var app in resolved)
        {
            if (app.IsSystem)
                await RunWithSuFallbackAsync("卸载", app.PackageName, useRoot => Vm.AppsService.UninstallAsync(serial, app.PackageName, isSystem: true, useRoot));
            else
                await Vm.AppsService.UninstallAsync(serial, app.PackageName, isSystem: false, useRoot: false);
        }
        await LoadCurrentTabAsync();
    }

    private async void UninstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var targets = GetSelectedTargets().Where(t => t.IsUpdatedSystem).ToList();
        if (targets.Count == 0)
        {
            Vm.AppendLog("[提示] 当前选中的应用中没有「已更新系统」应用。");
            return;
        }

        var names = string.Join("、", targets.Select(t => t.PackageName));
        if (UiDialog.Show(
                $"即将卸载以下 {targets.Count} 个系统应用的更新，并回退到出厂预装版本：\n{names}\n\n确定继续吗？",
                "卸载更新确认",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        var serial = Vm.SelectedDevice?.Serial;
        foreach (var app in targets)
            await RunWithSuFallbackAsync("卸载更新", app.PackageName, useRoot => Vm.AppsService.UninstallUpdateAsync(serial, app.PackageName, useRoot));
        await LoadCurrentTabAsync();
    }

    private async void Reinstall_Click(object sender, RoutedEventArgs e)
    {
        if (Vm == null) return;
        var serial = Vm.SelectedDevice?.Serial;
        foreach (var app in GetSelectedTargets())
            await RunWithSuFallbackAsync("重装", app.PackageName, useRoot => Vm.AppsService.ReinstallExistingAsync(serial, app.PackageName, useRoot));
        await LoadCurrentTabAsync();
    }

    private async void InstallApk_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择要安装的 APK / APKS / XAPK",
            Filter = "安装包 (*.apk;*.apks;*.xapk;*.apkm)|*.apk;*.apks;*.xapk;*.apkm|所有文件 (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
            await InstallFilesAsync(dlg.FileNames);
    }

    private async Task InstallFilesAsync(IEnumerable<string> files)
    {
        if (Vm == null) return;
        bool preferSu = DefaultUseSuInstallCheck.IsChecked == true;
        var serial = Vm.SelectedDevice?.Serial;
        bool? isColorOs = null;

        foreach (var f in files)
        {
            var isSingleApk = Path.GetExtension(f).Equals(".apk", StringComparison.OrdinalIgnoreCase);
            var fileName = Path.GetFileName(f);

            if (preferSu && isSingleApk)
            {
                Vm.AppendLog($"[安装] 优先使用 Root (su) 安装：{fileName}...");
                var suRes = await Vm.AppsService.InstallApkViaSuAsync(serial, f);
                if (suRes.Success)
                    continue;

                isColorOs ??= await Vm.AppsService.IsColorOsDeviceAsync(serial);
                if (isColorOs == true)
                {
                    Vm.AppendLog($"[安装] su 安装失败，检测到 ColorOS，已切换推送 Download 并拉起 DocumentsUI：{fileName}...");
                    var pushRes = await Vm.AppsService.PushToDownloadAndOpenFileManagerAsync(serial, f, msg => Dispatcher.BeginInvoke(() => Vm.AppendLog(msg)));
                    if (pushRes.Success)
                        Vm.AppendLog($"[安装引导完成] 已推送至 /sdcard/Download/{fileName}，请在手机 DocumentsUI 中点击安装。");
                    continue;
                }
            }

            if (isSingleApk)
            {
                isColorOs ??= await Vm.AppsService.IsColorOsDeviceAsync(serial);
                if (isColorOs == true)
                {
                    Vm.AppendLog($"[安装] 检测到 ColorOS 非 Root 安装，推送 Download 并拉起 DocumentsUI：{fileName}...");
                    var pushRes = await Vm.AppsService.PushToDownloadAndOpenFileManagerAsync(serial, f, msg => Dispatcher.BeginInvoke(() => Vm.AppendLog(msg)));
                    if (pushRes.Success)
                        Vm.AppendLog($"[安装引导完成] 已推送至 /sdcard/Download/{fileName}，请在手机 DocumentsUI 中点击安装。");
                    continue;
                }
            }

            // Standard ADB install with a 20s timeout; on timeout automatically fall back to pushing to Download.
            Vm.AppendLog($"[安装] 标准 adb 安装（超时 20 秒）：{fileName}...");
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var stdRes = await Vm.AppsService.InstallApkOrApksAsync(serial, f, Vm.Paths.TempDir, timeoutCts.Token);
            if (!stdRes.Success)
            {
                if (stdRes.Cancelled && isSingleApk)
                {
                    Vm.AppendLog($"[安装] 标准 adb 安装超时，自动回退为推送 Download 并拉起 DocumentsUI：{fileName}...");
                    var pushRes = await Vm.AppsService.PushToDownloadAndOpenFileManagerAsync(serial, f, msg => Dispatcher.BeginInvoke(() => Vm.AppendLog(msg)));
                    if (pushRes.Success)
                        Vm.AppendLog($"[安装引导完成] 已推送至 /sdcard/Download/{fileName}，请在手机 DocumentsUI 中点击安装。");
                }
                else
                {
                    var hint = AdbAppsService.ExplainInstallError(stdRes.StdOut + "\n" + stdRes.StdErr);
                    if (!string.IsNullOrEmpty(hint))
                        Vm.AppendLog($"[安装失败原因] {hint}");
                }
            }
        }
        await LoadCurrentTabAsync();
    }

    private void AppsView_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private async void AppsView_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            var valid = files.Where(f =>
            {
                var ext = Path.GetExtension(f).ToLowerInvariant();
                return ext is ".apk" or ".apks" or ".xapk" or ".apkm";
            }).ToList();
            if (valid.Count > 0)
                await InstallFilesAsync(valid);
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T target) return target;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
