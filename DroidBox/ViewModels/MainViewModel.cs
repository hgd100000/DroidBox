using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using DroidBox.Core;
using DroidBox.Themes;

namespace DroidBox.ViewModels;

public enum NavPage
{
    Overview,
    Flash,
    Edl,
    Payload,
    Partitions,
    Unlock,
    Patch,
    Apps,
    Files,
    Tools,
    Terminal,
    Settings
}

public sealed record NavItem(NavPage Page, string Title, string Subtitle);

public sealed record ToolFolderOption(string DisplayName, string FullPath, bool IsOfficial);

public sealed class MainViewModel : ObservableObject
{
    private readonly AppPaths _paths;
    private readonly AppConfig _config;
    private readonly CommandRunner _runner;
    private readonly DeviceService _deviceService;
    private readonly FastbootFlashService _flashService;
    private readonly UnlockService _unlockService;
    private readonly BootPatchService _patchService;
    private readonly AdbAppsService _appsService;
    private readonly AdbFilesService _filesService;
    private readonly ArbDetectorService _arbService;
    private readonly EdlService _edlService;
    private readonly StringBuilder _logBuilder = new();
    private readonly DispatcherTimer _pollTimer;
    private DateTime _boostUntilUtc = DateTime.MinValue;
    private bool _isPolling;
    private bool _isFetchingDetails;
    private int _consecutiveMisses;
    private string _lastDeviceSignature = string.Empty;
    private string _lastAdbStateHint = string.Empty;

    private NavPage _selectedPage = NavPage.Overview;
    private string _deviceStatusText = "未检测到已连接设备";
    private DeviceConnectionMode _deviceMode = DeviceConnectionMode.Disconnected;
    private DeviceSnapshot? _selectedDevice;
    private string _wirelessAdbEndpoint = string.Empty;
    private string _wirelessAdbPairEndpoint = string.Empty;
    private string _wirelessAdbPairCode = string.Empty;
    private ToolFolderOption? _selectedToolOption;
    private string _overviewUpdatedText = "点击「重新抓取」读取设备详细属性";
    private string _statusOutput = string.Empty;
    private string _activeCommandText = "空闲";
    private bool _isTaskRunning;
    private bool _isTaskDangerous;
    private int _cancelClickCount;
    private string _cancelButtonText = "终止 (Ctrl+C)";
    private readonly DispatcherTimer _cancelResetTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private double _progressPercent;
    private bool _isProgressIndeterminate;
    private CancellationTokenSource? _manualCts;
    private string _tempStatsText = "0 个文件 · 0 B";

    public ObservableCollection<DevicePropertyItem> DeviceProperties { get; } = [];
    public ObservableCollection<DeviceSnapshot> ConnectedDevices { get; } = [];
    public ObservableCollection<ToolFolderOption> PlatformToolOptions { get; } = [];

    public ObservableCollection<NavItem> NavItems { get; } =
    [
        new(NavPage.Overview, "概览", "设备信息与状态"),
        new(NavPage.Flash, "Fastboot", "标准 / 纯 Fastbootd 线刷"),
        new(NavPage.Edl, "EDL (9008)", "高通 Flat Build 与 GPT"),
        new(NavPage.Payload, "ROM 解包", "分区解包与刷入"),
        new(NavPage.Partitions, "分区管理", "全部物理与动态分区"),
        new(NavPage.Unlock, "Bootloader 解锁", "BL 解锁命令与文件"),
        new(NavPage.Patch, "Boot 修补", "Magisk / KSU 修补刷入"),
        new(NavPage.Apps, "应用管理", "ADB · 按需加载"),
        new(NavPage.Files, "文件管理", "ADB · 拖拽与权限"),
        new(NavPage.Tools, "实用工具", "ARB 防回滚检测等"),
        new(NavPage.Terminal, "终端", "ConPTY · cmd.exe"),
        new(NavPage.Settings, "设置", "主题与工具链")
    ];

    public AppPaths Paths => _paths;
    public AppConfig Config => _config;
    public CommandRunner Runner => _runner;
    public DeviceService DeviceService => _deviceService;
    public FastbootFlashService FlashService => _flashService;
    public UnlockService UnlockService => _unlockService;
    public BootPatchService PatchService => _patchService;
    public AdbAppsService AppsService => _appsService;
    public AdbFilesService FilesService => _filesService;
    public ArbDetectorService ArbService => _arbService;
    public EdlService EdlService => _edlService;
    public DeviceConnectionMode CurrentDeviceMode => _deviceMode;

    public string AppVersion { get; } = FormatAssemblyVersion();

    private static string FormatAssemblyVersion()
    {
        var v = typeof(MainViewModel).Assembly.GetName().Version;
        return v == null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    public int SelectedTabIndex
    {
        get => (int)SelectedPage;
        set
        {
            if (value >= 0 && value <= (int)NavPage.Settings)
                SelectedPage = (NavPage)value;
        }
    }

    public NavPage SelectedPage
    {
        get => _selectedPage;
        set
        {
            if (SetProperty(ref _selectedPage, value))
            {
                OnPropertyChanged(nameof(SelectedTabIndex));
                OnPropertyChanged(nameof(IsStatusPanelVisible));
                OnPropertyChanged(nameof(CurrentPageTitle));
                OnPropertyChanged(nameof(CurrentPageSubtitle));
                OnPropertyChanged(nameof(IsOverviewPage));
                OnPropertyChanged(nameof(IsFlashPage));
                OnPropertyChanged(nameof(IsPayloadPage));
                OnPropertyChanged(nameof(IsPartitionsPage));
                OnPropertyChanged(nameof(IsUnlockPage));
                OnPropertyChanged(nameof(IsPatchPage));
                OnPropertyChanged(nameof(IsTerminalPage));
                OnPropertyChanged(nameof(IsSettingsPage));
                OnPropertyChanged(nameof(IsPlaceholderPage));
                if (value == NavPage.Settings)
                    RefreshTempStats();
            }
        }
    }

    public bool IsStatusPanelVisible => SelectedPage != NavPage.Terminal;
    public bool IsOverviewPage => SelectedPage == NavPage.Overview;
    public bool IsFlashPage => SelectedPage == NavPage.Flash;
    public bool IsPayloadPage => SelectedPage == NavPage.Payload;
    public bool IsPartitionsPage => SelectedPage == NavPage.Partitions;
    public bool IsUnlockPage => SelectedPage == NavPage.Unlock;
    public bool IsPatchPage => SelectedPage == NavPage.Patch;
    public bool IsFilesPage => SelectedPage == NavPage.Files;
    public bool IsToolsPage => SelectedPage == NavPage.Tools;
    public bool IsEdlPage => SelectedPage == NavPage.Edl;
    public bool IsTerminalPage => SelectedPage == NavPage.Terminal;
    public bool IsSettingsPage => SelectedPage == NavPage.Settings;
    public bool IsPlaceholderPage => SelectedPage is not (NavPage.Overview or NavPage.Flash or NavPage.Payload or NavPage.Partitions or NavPage.Unlock or NavPage.Patch or NavPage.Terminal or NavPage.Settings);

    public string DeviceModeBadge => DeviceService.ModeDisplayName(_deviceMode);
    public bool IsDeviceDisconnected => _deviceMode == DeviceConnectionMode.Disconnected;
    public bool HasDeviceProperties => DeviceProperties.Count > 0;
    public bool HasMultipleDevices => ConnectedDevices.Count > 0;
    public bool IsSelectedDeviceWireless =>
        _selectedDevice != null &&
        _selectedDevice.Mode == DeviceConnectionMode.Adb &&
        (_selectedDevice.Serial.Contains(':') ||
         _selectedDevice.Serial.Contains("._adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase));

    public DeviceSnapshot? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (SetProperty(ref _selectedDevice, value))
            {
                OnPropertyChanged(nameof(IsSelectedDeviceWireless));
                if (value != null)
                {
                    _deviceMode = value.Mode;
                    DeviceStatusText = value.Summary;
                    OnPropertyChanged(nameof(DeviceModeBadge));
                    OnPropertyChanged(nameof(IsDeviceDisconnected));
                    _ = FetchDetailsForDeviceAsync(value);
                }
            }
        }
    }

    public string WirelessAdbEndpoint
    {
        get => _wirelessAdbEndpoint;
        set => SetProperty(ref _wirelessAdbEndpoint, value);
    }

    public string WirelessAdbPairEndpoint
    {
        get => _wirelessAdbPairEndpoint;
        set => SetProperty(ref _wirelessAdbPairEndpoint, value);
    }

    public string WirelessAdbPairCode
    {
        get => _wirelessAdbPairCode;
        set => SetProperty(ref _wirelessAdbPairCode, value);
    }

    public ToolFolderOption? SelectedToolOption
    {
        get => _selectedToolOption;
        set
        {
            if (SetProperty(ref _selectedToolOption, value) && value != null)
            {
                if (value.IsOfficial)
                {
                    _config.PlatformToolsMode = PlatformToolsMode.Official;
                }
                else
                {
                    _config.CustomPlatformToolsPath = value.FullPath;
                    _config.PlatformToolsMode = PlatformToolsMode.Custom;
                }
                _config.Save(_paths.ConfigFile);
                OnPropertyChanged(nameof(PlatformToolsMode));
                OnPropertyChanged(nameof(CustomPlatformToolsPath));
                OnPropertyChanged(nameof(ActivePlatformToolsDir));
                AppendLog($"[工具链] 已切换为：{ActivePlatformToolsDir}");
                AppendLog($"[工具链] adb={_runner.ResolveExecutable("adb")}");
                AppendLog($"[工具链] fastboot={_runner.ResolveExecutable("fastboot")}");
            }
        }
    }

    public string OverviewUpdatedText
    {
        get => _overviewUpdatedText;
        private set => SetProperty(ref _overviewUpdatedText, value);
    }

    public string CurrentPageTitle => NavItems.FirstOrDefault(x => x.Page == SelectedPage)?.Title ?? "概览";
    public string CurrentPageSubtitle => NavItems.FirstOrDefault(x => x.Page == SelectedPage)?.Subtitle ?? string.Empty;

    public string DeviceStatusText
    {
        get => _deviceStatusText;
        private set => SetProperty(ref _deviceStatusText, value);
    }

    public string StatusOutput
    {
        get => _statusOutput;
        private set => SetProperty(ref _statusOutput, value);
    }

    public string ActiveCommandText
    {
        get => _activeCommandText;
        private set => SetProperty(ref _activeCommandText, value);
    }

    public bool IsTaskRunning
    {
        get => _isTaskRunning;
        private set
        {
            if (SetProperty(ref _isTaskRunning, value))
            {
                OnPropertyChanged(nameof(IsFlashing));
                OnPropertyChanged(nameof(CanOperateDevice));
            }
        }
    }

    public bool IsTaskDangerous
    {
        get => _isTaskDangerous;
        private set
        {
            if (SetProperty(ref _isTaskDangerous, value))
            {
                OnPropertyChanged(nameof(IsFlashing));
                OnPropertyChanged(nameof(CanOperateDevice));
            }
        }
    }

    public bool IsFlashing => _isTaskRunning && _isTaskDangerous;
    public bool CanOperateDevice => !IsFlashing;

    public string CancelButtonText
    {
        get => _cancelButtonText;
        private set => SetProperty(ref _cancelButtonText, value);
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetProperty(ref _progressPercent, value);
    }

    public bool IsProgressIndeterminate
    {
        get => _isProgressIndeterminate;
        private set => SetProperty(ref _isProgressIndeterminate, value);
    }

    public CancellationToken BeginManualCancellableTask(string label, bool isDangerous = false, bool indeterminate = false)
    {
        _manualCancellableReset();
        _manualCts?.Cancel();
        _manualCts?.Dispose();
        _manualCts = new CancellationTokenSource();
        IsTaskRunning = true;
        IsTaskDangerous = isDangerous;
        IsProgressIndeterminate = indeterminate;
        ProgressPercent = 0;
        ActiveCommandText = label;
        return _manualCts.Token;
    }

    private void _manualCancellableReset() => ResetCancelClicks();

    public void EndManualTask()
    {
        _manualCts?.Dispose();
        _manualCts = null;
        if (!_runner.IsRunning)
        {
            IsTaskRunning = false;
            IsTaskDangerous = false;
            IsProgressIndeterminate = false;
            ProgressPercent = 0;
            ActiveCommandText = "空闲";
        }
    }

    public void SetManualProgress(string label, double? percent)
    {
        ActiveCommandText = label;
        if (percent.HasValue)
        {
            IsProgressIndeterminate = false;
            ProgressPercent = Math.Clamp(percent.Value, 0, 100);
        }
        else
        {
            IsProgressIndeterminate = true;
            ProgressPercent = 0;
        }
    }

    public bool RememberWindowSize
    {
        get => _config.RememberWindowSize;
        set
        {
            if (_config.RememberWindowSize != value)
            {
                _config.RememberWindowSize = value;
                _config.Save(_paths.ConfigFile);
                OnPropertyChanged();
            }
        }
    }

    public string ActivePlatformToolsDir => _paths.ResolveActivePlatformToolsDir(_config);

    public string TempStatsText
    {
        get => _tempStatsText;
        private set => SetProperty(ref _tempStatsText, value);
    }

    public AppThemeMode ThemeMode
    {
        get => _config.ThemeMode;
        set
        {
            if (_config.ThemeMode != value)
            {
                _config.ThemeMode = value;
                _config.Save(_paths.ConfigFile);
                OnPropertyChanged();
                ThemeManager.Apply(value, Application.Current.MainWindow);
            }
        }
    }

    public PlatformToolsMode PlatformToolsMode
    {
        get => _config.PlatformToolsMode;
        set
        {
            if (_config.PlatformToolsMode != value)
            {
                _config.PlatformToolsMode = value;
                _config.Save(_paths.ConfigFile);
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePlatformToolsDir));
                AppendLog($"[工具链] 已切换为：{ActivePlatformToolsDir}");
            }
        }
    }

    public string CustomPlatformToolsPath
    {
        get => _config.CustomPlatformToolsPath;
        set
        {
            if (_config.CustomPlatformToolsPath != value)
            {
                _config.CustomPlatformToolsPath = value;
                _config.Save(_paths.ConfigFile);
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivePlatformToolsDir));
            }
        }
    }

    public bool KillAdbOnExit
    {
        get => _config.KillAdbOnExit;
        set
        {
            if (_config.KillAdbOnExit != value)
            {
                _config.KillAdbOnExit = value;
                _config.Save(_paths.ConfigFile);
                OnPropertyChanged();
            }
        }
    }

    public bool AutoClearTempOnExit
    {
        get => _config.AutoClearTempOnExit;
        set
        {
            if (_config.AutoClearTempOnExit != value)
            {
                _config.AutoClearTempOnExit = value;
                _config.Save(_paths.ConfigFile);
                OnPropertyChanged();
            }
        }
    }

    public bool DeletePayloadAfterExtract
    {
        get => _config.DeletePayloadAfterExtract;
        set
        {
            if (_config.DeletePayloadAfterExtract != value)
            {
                _config.DeletePayloadAfterExtract = value;
                _config.Save(_paths.ConfigFile);
                OnPropertyChanged();
            }
        }
    }

    public RelayCommand SelectPageCommand { get; }
    public RelayCommand RefreshDeviceCommand { get; }
    public RelayCommand ConnectWirelessAdbCommand { get; }
    public RelayCommand DisconnectWirelessAdbCommand { get; }
    public RelayCommand RefreshToolFoldersCommand { get; }
    public RelayCommand CopyAllDeviceInfoCommand { get; }
    public RelayCommand CopyStatusOutputCommand { get; }
    public RelayCommand ClearStatusOutputCommand { get; }
    public RelayCommand CancelTaskCommand { get; }
    public RelayCommand ClearTempCommand { get; }
    public RelayCommand RebootCommand { get; }

    public MainViewModel()
    {
        _paths = new AppPaths();
        _paths.EnsureDirectories();
        _config = AppConfig.Load(_paths.ConfigFile);
        _runner = new CommandRunner(_paths, () => _config);
        _deviceService = new DeviceService(_runner);
        _flashService = new FastbootFlashService(_runner, _deviceService);
        _unlockService = new UnlockService(_runner);
        _patchService = new BootPatchService(_runner, _flashService);
        _appsService = new AdbAppsService(_runner);
        _filesService = new AdbFilesService(_runner);
        _arbService = new ArbDetectorService(_runner, _flashService);
        _edlService = new EdlService(_paths);

        _runner.OutputReceived += line =>
            Application.Current.Dispatcher.Invoke(() => AppendLog(line));
        _runner.StateChanged += state =>
            Application.Current.Dispatcher.Invoke(() =>
            {
                IsTaskRunning = state.IsRunning;
                IsTaskDangerous = state.IsDangerous;
                IsProgressIndeterminate = state.IsRunning;
                if (!state.IsRunning)
                {
                    ProgressPercent = 0;
                    ResetCancelClicks();
                }
                ActiveCommandText = state.IsRunning ? state.DisplayCommand : "空闲";
            });
        _cancelResetTimer.Tick += (_, _) => ResetCancelClicks();

        SelectPageCommand = new RelayCommand(p =>
        {
            if (p is NavPage page)
                SelectedPage = page;
        });
        RefreshDeviceCommand = new RelayCommand(async () => await ProbeDeviceAsync());
        ConnectWirelessAdbCommand = new RelayCommand(async () =>
        {
            if (string.IsNullOrWhiteSpace(WirelessAdbEndpoint))
            {
                AppendLog("[网络ADB] 请输入 IP:端口（例如 192.168.1.50:5555）。");
                return;
            }
            await _deviceService.ConnectWirelessAdbAsync(WirelessAdbEndpoint);
            await ProbeDeviceAsync();
        });
        DisconnectWirelessAdbCommand = new RelayCommand(async () =>
        {
            if (!IsSelectedDeviceWireless || _selectedDevice == null)
                return;
            await _deviceService.DisconnectWirelessAdbAsync(_selectedDevice.Serial);
            await ProbeDeviceAsync();
        });
        RefreshToolFoldersCommand = new RelayCommand(RefreshPlatformToolOptions);
        CopyAllDeviceInfoCommand = new RelayCommand(() =>
        {
            if (DeviceProperties.Count == 0)
            {
                AppendLog("[提示] 当前没有可复制的设备信息。");
                return;
            }
            var sb = new StringBuilder();
            foreach (var item in DeviceProperties)
                sb.AppendLine($"[{item.Group}] {item.Label}: {item.Value}");
            Clipboard.SetText(sb.ToString());
            AppendLog($"[复制] 已复制全部 {DeviceProperties.Count} 项设备信息。");
        });
        CopyStatusOutputCommand = new RelayCommand(() =>
        {
            if (!string.IsNullOrEmpty(StatusOutput))
                Clipboard.SetText(StatusOutput);
        });
        ClearStatusOutputCommand = new RelayCommand(() =>
        {
            _logBuilder.Clear();
            StatusOutput = string.Empty;
        });
        CancelTaskCommand = new RelayCommand(CancelActiveTaskWithGuard, () => IsTaskRunning);
        ClearTempCommand = new RelayCommand(() =>
        {
            var removed = TempCleaner.ClearDirectory(_paths.TempDir);
            RefreshTempStats();
            AppendLog($"[清理] 已清空 temp 目录（移除 {removed} 项）。");
        });
        RebootCommand = new RelayCommand(async p =>
        {
            if (p is string targetStr && Enum.TryParse<RebootTarget>(targetStr, out var target))
                await RebootAsync(target);
        });

        AppendLog($"[启动] 卓盒 (DroidBox) v{AppVersion} 已就绪。");
        AppendLog($"[工具链] 当前生效目录：{ActivePlatformToolsDir}");
        var fallbackNotice = _runner.GetToolFallbackNotice();
        if (!string.IsNullOrEmpty(fallbackNotice))
            AppendLog($"[提示] 自定义工具链不完整：{fallbackNotice}");
        RefreshPlatformToolOptions();
        RefreshTempStats();

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _pollTimer.Tick += async (_, _) => await PollTickAsync();
    }

    public void StartPolling()
    {
        if (!_pollTimer.IsEnabled)
        {
            _pollTimer.Start();
            _ = Task.Run(() =>
            {
                var driverWarnings = DriverCheckService.DetectProblemAndroidDrivers();
                if (driverWarnings.Count > 0)
                {
                    Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        foreach (var w in driverWarnings)
                            AppendLog(w);
                    });
                }
            });
        }
    }

    public void BoostRefreshTemporarily(int seconds = 30)
    {
        _boostUntilUtc = DateTime.UtcNow.AddSeconds(seconds);
        _pollTimer.Interval = TimeSpan.FromSeconds(1.5);
    }

    private async Task PollTickAsync()
    {
        if (_isPolling || _isFetchingDetails || _runner.IsRunning)
            return;

        if (DateTime.UtcNow > _boostUntilUtc && _pollTimer.Interval != TimeSpan.FromSeconds(5))
            _pollTimer.Interval = TimeSpan.FromSeconds(5);

        // Never run background USB probing during active flashing/dangerous tasks.
        if (IsFlashing)
            return;

        // On Fastbootd/Partitions/Flash tabs, avoid aggressive background USB probing that fights user ops.
        if (SelectedPage is NavPage.Partitions or NavPage.Flash or NavPage.Payload &&
            _deviceMode is DeviceConnectionMode.Fastboot or DeviceConnectionMode.Fastbootd &&
            DateTime.UtcNow > _boostUntilUtc)
            return;

        _isPolling = true;
        try
        {
            await ProbeDeviceAsync(silent: true);
        }
        finally
        {
            _isPolling = false;
        }
    }

    public void RefreshPlatformToolOptions()
    {
        var active = ActivePlatformToolsDir;
        PlatformToolOptions.Clear();
        PlatformToolOptions.Add(new ToolFolderOption("官方内置 (PlatformTools)", _paths.OfficialPlatformToolsDir, true));
        foreach (var (name, fullPath) in _paths.ListCustomPlatformToolDirs())
            PlatformToolOptions.Add(new ToolFolderOption($"自定义：{name}", fullPath, false));

        if (!string.IsNullOrWhiteSpace(_config.CustomPlatformToolsPath) &&
            !PlatformToolOptions.Any(o => string.Equals(o.FullPath, _config.CustomPlatformToolsPath, StringComparison.OrdinalIgnoreCase)))
        {
            PlatformToolOptions.Add(new ToolFolderOption($"外部路径：{System.IO.Path.GetFileName(_config.CustomPlatformToolsPath)}", _config.CustomPlatformToolsPath, false));
        }

        _selectedToolOption = PlatformToolOptions.FirstOrDefault(o =>
            string.Equals(o.FullPath, active, StringComparison.OrdinalIgnoreCase)) ?? PlatformToolOptions.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedToolOption));
    }

    public async Task ProbeDeviceAsync(bool silent = false)
    {
        try
        {
            var previousSerial = _selectedDevice?.Serial;
            var all = await _deviceService.ProbeAllAsync();
            var hint = _deviceService.LastAdbStateHint;
            if (!string.Equals(hint, _lastAdbStateHint, StringComparison.Ordinal))
            {
                _lastAdbStateHint = hint;
                if (!string.IsNullOrEmpty(hint))
                    AppendLog($"[提示] {hint}");
            }
            var sig = string.Join("|", all.Select(d => $"{d.Mode}:{d.Serial}"));
            bool changed = !string.Equals(sig, _lastDeviceSignature, StringComparison.Ordinal);
            _lastDeviceSignature = sig;

            if (silent && !changed)
                return;

            ConnectedDevices.Clear();
            foreach (var d in all)
                ConnectedDevices.Add(d);
            OnPropertyChanged(nameof(HasMultipleDevices));

            if (all.Count == 0)
            {
                if (silent && _deviceMode != DeviceConnectionMode.Disconnected)
                {
                    _consecutiveMisses++;
                    if (_consecutiveMisses < 2)
                        return; // Debounce transient empty fastboot poll.
                }
                _consecutiveMisses = 0;
                _lastDeviceSignature = string.Empty;
                _selectedDevice = null;
                _deviceMode = DeviceConnectionMode.Disconnected;
                DeviceStatusText = "未检测到已连接设备";
                OverviewUpdatedText = "未连接设备";
                DeviceProperties.Clear();
                OnPropertyChanged(nameof(SelectedDevice));
                OnPropertyChanged(nameof(IsSelectedDeviceWireless));
                OnPropertyChanged(nameof(DeviceModeBadge));
                OnPropertyChanged(nameof(IsDeviceDisconnected));
                OnPropertyChanged(nameof(HasDeviceProperties));
                if (!silent || changed)
                    AppendLog("[探测] 未检测到已连接设备");
                return;
            }
            _consecutiveMisses = 0;

            var target = all.FirstOrDefault(d => d.Serial == previousSerial) ?? all[0];
            _selectedDevice = target;
            _deviceMode = target.Mode;
            DeviceStatusText = target.Summary;
            OnPropertyChanged(nameof(SelectedDevice));
            OnPropertyChanged(nameof(IsSelectedDeviceWireless));
            OnPropertyChanged(nameof(DeviceModeBadge));
            OnPropertyChanged(nameof(IsDeviceDisconnected));

            await FetchDetailsForDeviceAsync(target);
            if (!silent || changed)
                AppendLog($"[探测] 共检测到 {all.Count} 台设备，当前：{target.Summary}");
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                DeviceStatusText = "设备探测失败";
                OverviewUpdatedText = "读取失败";
                AppendLog($"[错误] 探测失败：{ex.Message}");
            }
        }
    }

    private async Task FetchDetailsForDeviceAsync(DeviceSnapshot snapshot)
    {
        if (_isFetchingDetails) return;
        _isFetchingDetails = true;
        try
        {
            DeviceProperties.Clear();
            var details = await _deviceService.FetchDetailsAsync(snapshot);
            foreach (var item in details.Items)
                DeviceProperties.Add(item);
            OverviewUpdatedText = $"上次更新：{details.UpdatedAt:HH:mm:ss} · 共 {details.Items.Count} 项属性";
            OnPropertyChanged(nameof(HasDeviceProperties));
        }
        catch (Exception ex)
        {
            OverviewUpdatedText = "读取失败";
            AppendLog($"[错误] 读取设备详情失败：{ex.Message}");
        }
        finally
        {
            _isFetchingDetails = false;
        }
    }

    private async Task RebootAsync(RebootTarget target)
    {
        if (_deviceMode == DeviceConnectionMode.Disconnected)
        {
            await ProbeDeviceAsync();
            if (_deviceMode == DeviceConnectionMode.Disconnected)
            {
                AppendLog("[提示] 未检测到已连接设备，无法执行重启。");
                return;
            }
        }

        bool isWirelessAdb = _deviceMode == DeviceConnectionMode.Adb &&
                             (_selectedDevice?.Serial?.Contains(':') == true);
        if (isWirelessAdb && target != RebootTarget.System)
        {
            AppendLog($"[提示] 当前为网络 ADB，重启至 {target} 后无线连接将断开，请连接 USB 数据线。");
        }

        await _deviceService.RebootAsync(_deviceMode, target, _selectedDevice?.Serial);
        // Never block waiting on wireless ADB reboot — just boost background polling gently.
        BoostRefreshTemporarily(35);
    }

    private void ResetCancelClicks()
    {
        _cancelResetTimer.Stop();
        _cancelClickCount = 0;
        CancelButtonText = "终止 (Ctrl+C)";
    }

    private void CancelActiveTaskWithGuard()
    {
        if (_manualCts != null && !_runner.IsRunning)
        {
            if (_isTaskDangerous)
            {
                _cancelClickCount++;
                int remaining = 3 - _cancelClickCount;
                if (remaining > 0)
                {
                    CancelButtonText = $"再点 {remaining} 次终止 (3s)";
                    _cancelResetTimer.Stop();
                    _cancelResetTimer.Start();
                    AppendLog($"[防误触] 危险操作进行中：请在 3 秒内再点击 {remaining} 次「终止」以强制停止。");
                    return;
                }
            }

            ResetCancelClicks();
            _manualCts.Cancel();
            AppendLog("[已终止] 正在取消当前任务...");
            return;
        }

        if (!_runner.IsRunning)
        {
            ResetCancelClicks();
            return;
        }

        if (_runner.IsDangerousRunning)
        {
            _cancelClickCount++;
            int remaining = 3 - _cancelClickCount;
            if (remaining > 0)
            {
                CancelButtonText = $"再点 {remaining} 次终止 (3s)";
                _cancelResetTimer.Stop();
                _cancelResetTimer.Start();
                AppendLog($"[防误触] 危险操作进行中：请在 3 秒内再点击 {remaining} 次「终止」以强制停止。");
                return;
            }
        }

        ResetCancelClicks();
        _runner.CancelActiveTask();
    }

    public void RefreshTempStats()
    {
        var (count, bytes) = TempCleaner.GetDirectoryStats(_paths.TempDir);
        TempStatsText = $"{count} 个文件 · {TempCleaner.FormatBytes(bytes)}";
    }

    public void AppendLog(string line)
    {
        _logBuilder.AppendLine(line);
        StatusOutput = _logBuilder.ToString();
    }

    public bool ConfirmExit()
    {
        if (_runner.IsRunning)
        {
            var res = MessageBox.Show(
                $"当前仍有任务正在执行：\n{_runner.ActiveDisplayCommand}\n\n确定要终止任务并退出吗？",
                "退出确认",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (res != MessageBoxResult.Yes)
                return false;
            _runner.CancelActiveTask();
        }
        return true;
    }

    public async Task CleanupOnExitAsync()
    {
        if (_deviceMode == DeviceConnectionMode.Adb)
        {
            try { await _appsService.CleanupHelperAsync(_selectedDevice?.Serial); } catch { }
        }

        if (_config.AutoClearTempOnExit)
            TempCleaner.ClearDirectory(_paths.TempDir);

        if (_config.KillAdbOnExit)
        {
            try { await _runner.KillAdbServerAsync(); } catch { }
        }
    }
}
