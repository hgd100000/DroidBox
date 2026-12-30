using System.Text.RegularExpressions;

namespace DroidBox.Core;

public enum DeviceConnectionMode
{
    Disconnected,
    Adb,
    Fastboot,
    Fastbootd
}

public enum RebootTarget
{
    System,
    Bootloader,
    Fastbootd,
    Recovery,
    Edl
}

public sealed record DeviceSnapshot(
    DeviceConnectionMode Mode,
    string Serial,
    string Summary);

public sealed record DevicePropertyItem(
    string Group,
    string Label,
    string Value);

public sealed record DeviceDetails(
    DeviceSnapshot Snapshot,
    IReadOnlyList<DevicePropertyItem> Items,
    DateTime UpdatedAt);

public sealed class DeviceService
{
    private readonly CommandRunner _runner;
    public string LastAdbStateHint { get; private set; } = string.Empty;

    public DeviceService(CommandRunner runner)
    {
        _runner = runner;
    }

    public async Task<DeviceSnapshot> ProbeAsync(CancellationToken ct = default)
    {
        var all = await ProbeAllAsync(ct).ConfigureAwait(false);
        return all.Count > 0
            ? all[0]
            : new DeviceSnapshot(DeviceConnectionMode.Disconnected, string.Empty, "未检测到已连接设备");
    }

    public async Task<List<DeviceSnapshot>> ProbeAllAsync(CancellationToken ct = default)
    {
        var result = new List<DeviceSnapshot>();

        await _runner.EnsureAdbServerStartedAsync(timeoutMs: 12000, ct: ct).ConfigureAwait(false);
        var adbRes = await _runner.RunPipeAsync("adb", "devices", timeoutMs: 5000, cancellationToken: ct).ConfigureAwait(false);
        if (!adbRes.Success && (adbRes.StdErr + adbRes.StdOut).Contains("protocol fault", StringComparison.OrdinalIgnoreCase))
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
            await _runner.EnsureAdbServerStartedAsync(timeoutMs: 12000, ct: ct).ConfigureAwait(false);
            adbRes = await _runner.RunPipeAsync("adb", "devices", timeoutMs: 5000, cancellationToken: ct).ConfigureAwait(false);
        }
        if (adbRes.Success)
        {
            var rawAdb = ParseAllDeviceLines(adbRes.StdOut, "device");
            bool hasManualTcp = rawAdb.Any(s => s.Contains(':'));

            foreach (var serial in rawAdb)
            {
                bool isMdnsTls = serial.Contains("._adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase);
                // When user manually connected via IP:port, skip redundant mDNS TLS entry for the same phone.
                if (isMdnsTls && hasManualTcp)
                    continue;

                bool isWifi = serial.Contains(':') || isMdnsTls;
                var displaySerial = isMdnsTls ? ExtractMdnsSerialHint(serial) : serial;
                var label = isWifi ? $"ADB 无线 · {displaySerial}" : $"ADB · {displaySerial}";
                result.Add(new DeviceSnapshot(DeviceConnectionMode.Adb, serial, label));
            }

            foreach (var slSerial in ParseAllDeviceLines(adbRes.StdOut, "sideload"))
            {
                result.Add(new DeviceSnapshot(DeviceConnectionMode.Adb, slSerial, $"ADB Sideload · {slSerial}"));
            }

            var offlineList = ParseAllDeviceLines(adbRes.StdOut, "offline");
            var unauthList = ParseAllDeviceLines(adbRes.StdOut, "unauthorized");
            if (offlineList.Count > 0)
                LastAdbStateHint = $"检测到 ADB 设备处于 offline 状态（{string.Join("、", offlineList)}）：请尝试拔插数据线或在开发者选项中开关一次 USB 调试。";
            else if (unauthList.Count > 0)
                LastAdbStateHint = $"检测到 ADB 设备未授权（{string.Join("、", unauthList)}）：请在手机屏幕上勾选并允许 USB 调试授权。";
            else
                LastAdbStateHint = string.Empty;
        }
        else
        {
            LastAdbStateHint = string.Empty;
        }

        var fbRes = await _runner.RunPipeAsync("fastboot", "devices", timeoutMs: 4000, cancellationToken: ct).ConfigureAwait(false);
        if (fbRes.Success)
        {
            foreach (var serial in ParseAllDeviceLines(fbRes.StdOut, "fastboot"))
            {
                var isUserspace = await _runner.RunPipeAsync("fastboot", $"-s {serial} getvar is-userspace", timeoutMs: 3000, cancellationToken: ct).ConfigureAwait(false);
                bool inFastbootd = (isUserspace.StdOut + isUserspace.StdErr)
                    .Contains("is-userspace: yes", StringComparison.OrdinalIgnoreCase);
                result.Add(inFastbootd
                    ? new DeviceSnapshot(DeviceConnectionMode.Fastbootd, serial, $"Fastbootd · {serial}")
                    : new DeviceSnapshot(DeviceConnectionMode.Fastboot, serial, $"Bootloader · {serial}"));
            }
        }

        return result;
    }

    public Task<CommandResult> ConnectWirelessAdbAsync(string endpoint, CancellationToken ct = default)
        => _runner.RunStreamingAsync("adb", $"connect {endpoint.Trim()}", isDangerous: false, cancellationToken: ct);

    public Task<CommandResult> PairWirelessAdbAsync(string endpoint, string pairingCode, CancellationToken ct = default)
        => _runner.RunStreamingAsync("adb", $"pair {endpoint.Trim()} {pairingCode.Trim()}", isDangerous: false, cancellationToken: ct);

    public Task<CommandResult> DisconnectWirelessAdbAsync(string endpoint = "", CancellationToken ct = default)
    {
        var args = string.IsNullOrWhiteSpace(endpoint) ? "disconnect" : $"disconnect {endpoint.Trim()}";
        return _runner.RunStreamingAsync("adb", args, isDangerous: false, cancellationToken: ct);
    }

    public async Task<DeviceSnapshot?> WaitForModeAsync(
        DeviceConnectionMode targetMode,
        int timeoutSeconds = 45,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        int maxAttempts = Math.Max(1, timeoutSeconds / 2);
        for (int i = 0; i < maxAttempts; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(2000, ct).ConfigureAwait(false);
            var devices = await ProbeAllAsync(ct).ConfigureAwait(false);
            var match = devices.FirstOrDefault(d => d.Mode == targetMode);
            if (match != null)
            {
                log?.Invoke($"[设备就绪] 已检测到目标模式：{match.Summary}");
                return match;
            }
        }
        log?.Invoke($"[超时] 等待设备进入 {ModeDisplayName(targetMode)} 超时（{timeoutSeconds}s）。");
        return null;
    }

    public async Task<DeviceDetails> FetchDetailsAsync(DeviceSnapshot snapshot, CancellationToken ct = default)
    {
        var items = new List<DevicePropertyItem>();

        if (snapshot.Mode == DeviceConnectionMode.Disconnected)
            return new DeviceDetails(snapshot, items, DateTime.Now);

        items.Add(new("基础信息", "连接模式", ModeDisplayName(snapshot.Mode)));
        bool isWirelessTransport = snapshot.Serial.Contains(':') ||
                                   snapshot.Serial.Contains("._adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase);
        if (!isWirelessTransport)
            items.Add(new("基础信息", "序列号 (Serial)", snapshot.Serial));
        else
            items.Add(new("基础信息", "无线连接地址", snapshot.Serial));

        if (snapshot.Mode == DeviceConnectionMode.Adb)
        {
            await PopulateAdbDetailsAsync(snapshot.Serial, isWirelessTransport, items, ct).ConfigureAwait(false);
        }
        else
        {
            await PopulateFastbootDetailsAsync(snapshot.Serial, items, ct).ConfigureAwait(false);
        }

        return new DeviceDetails(snapshot, items, DateTime.Now);
    }

    private async Task PopulateAdbDetailsAsync(string serial, bool isWirelessTransport, List<DevicePropertyItem> items, CancellationToken ct)
    {
        var prefix = string.IsNullOrWhiteSpace(serial) ? string.Empty : $"-s {serial} ";
        var propRes = await _runner.RunPipeAsync("adb", $"{prefix}shell getprop", timeoutMs: 6000, cancellationToken: ct).ConfigureAwait(false);
        var props = ParseGetProp(propRes.StdOut);

        if (isWirelessTransport)
        {
            var realSerial = props.GetValueOrDefault("ro.serialno") ?? props.GetValueOrDefault("ro.boot.serialno");
            if (!string.IsNullOrWhiteSpace(realSerial))
                items.Insert(1, new("基础信息", "序列号 (Serial)", realSerial));
        }

        AddIfPresent(items, "基础信息", "品牌 / 厂商", CombineBrandModel(props.GetValueOrDefault("ro.product.brand"), props.GetValueOrDefault("ro.product.manufacturer")));
        AddIfPresent(items, "基础信息", "设备型号", props.GetValueOrDefault("ro.product.model"));
        AddIfPresent(items, "基础信息", "设备代号 (Codename)", props.GetValueOrDefault("ro.product.device") ?? props.GetValueOrDefault("ro.product.name"));
        AddIfPresent(items, "基础信息", "硬件平台 / SoC", props.GetValueOrDefault("ro.soc.model") ?? props.GetValueOrDefault("ro.board.platform") ?? props.GetValueOrDefault("ro.hardware"));

        AddIfPresent(items, "系统与分区", "Android 版本", props.GetValueOrDefault("ro.build.version.release"));
        AddIfPresent(items, "系统与分区", "SDK 版本", props.GetValueOrDefault("ro.build.version.sdk"));
        AddIfPresent(items, "系统与分区", "安全补丁", props.GetValueOrDefault("ro.build.version.security_patch"));
        AddIfPresent(items, "系统与分区", "系统版本号 (Build)", props.GetValueOrDefault("ro.build.display.id"));
        AddIfPresent(items, "系统与分区", "架构 (ABI)", props.GetValueOrDefault("ro.product.cpu.abi"));
        AddIfPresent(items, "系统与分区", "当前槽位", NormalizeSlot(props.GetValueOrDefault("ro.boot.slot_suffix")));
        AddIfPresent(items, "系统与分区", "动态分区 (Super)", props.GetValueOrDefault("ro.boot.dynamic_partitions"));
        AddIfPresent(items, "系统与分区", "A/B 更新支持", props.GetValueOrDefault("ro.build.ab_update"));

        var flashLocked = props.GetValueOrDefault("ro.boot.flash.locked");
        var lockedLabel = flashLocked switch
        {
            "0" => "已解锁 (unlocked)",
            "1" => "已锁定 (locked)",
            _ => flashLocked
        };
        AddIfPresent(items, "Bootloader 与状态", "BL 锁定状态", lockedLabel);
        AddIfPresent(items, "Bootloader 与状态", "Verified Boot 状态", props.GetValueOrDefault("ro.boot.verifiedbootstate"));
        AddIfPresent(items, "Bootloader 与状态", "指纹 (Fingerprint)", props.GetValueOrDefault("ro.build.fingerprint"));

        var kernelRes = await _runner.RunPipeAsync("adb", $"{prefix}shell uname -r", timeoutMs: 3000, cancellationToken: ct).ConfigureAwait(false);
        if (kernelRes.Success)
            AddIfPresent(items, "系统与分区", "内核版本", kernelRes.StdOut.Trim());

        var seRes = await _runner.RunPipeAsync("adb", $"{prefix}shell getenforce", timeoutMs: 3000, cancellationToken: ct).ConfigureAwait(false);
        if (seRes.Success)
            AddIfPresent(items, "Bootloader 与状态", "SELinux", seRes.StdOut.Trim());

        var batRes = await _runner.RunPipeAsync("adb", $"{prefix}shell dumpsys battery", timeoutMs: 3000, cancellationToken: ct).ConfigureAwait(false);
        if (batRes.Success)
        {
            var level = MatchLineValue(batRes.StdOut, "level:");
            var tempRaw = MatchLineValue(batRes.StdOut, "temperature:");
            if (!string.IsNullOrEmpty(level))
            {
                var display = $"{level}%";
                if (int.TryParse(tempRaw, out var t))
                    display += $" ({t / 10.0:F1} °C)";
                items.Add(new("Bootloader 与状态", "电池电量", display));
            }
        }
    }

    private async Task PopulateFastbootDetailsAsync(string serial, List<DevicePropertyItem> items, CancellationToken ct)
    {
        var prefix = string.IsNullOrWhiteSpace(serial) ? string.Empty : $"-s {serial} ";
        var allRes = await _runner.RunPipeAsync("fastboot", $"{prefix}getvar all", timeoutMs: 6000, cancellationToken: ct).ConfigureAwait(false);
        var vars = ParseFastbootVars(allRes.StdOut + "\n" + allRes.StdErr);

        AddIfPresent(items, "基础信息", "产品代号 (product)", vars.GetValueOrDefault("product"));
        AddIfPresent(items, "基础信息", "平台 / variant", vars.GetValueOrDefault("variant"));
        AddIfPresent(items, "基础信息", "硬件版本 (hw-revision)", vars.GetValueOrDefault("hw-revision"));

        AddIfPresent(items, "系统与分区", "当前槽位 (current-slot)", vars.GetValueOrDefault("current-slot"));
        AddIfPresent(items, "系统与分区", "槽位数量 (slot-count)", vars.GetValueOrDefault("slot-count"));
        AddIfPresent(items, "系统与分区", "Userspace 模式", vars.GetValueOrDefault("is-userspace"));
        AddIfPresent(items, "系统与分区", "Super 分区名", vars.GetValueOrDefault("super-partition-name"));
        AddIfPresent(items, "系统与分区", "最大下载大小", vars.GetValueOrDefault("max-download-size"));
        AddIfPresent(items, "系统与分区", "基带版本", vars.GetValueOrDefault("version-baseband"));
        AddIfPresent(items, "系统与分区", "Bootloader 版本", vars.GetValueOrDefault("version-bootloader"));

        var unlocked = vars.GetValueOrDefault("unlocked");
        var unlockedLabel = unlocked switch
        {
            "yes" => "已解锁 (yes)",
            "no" => "已锁定 (no)",
            _ => unlocked
        };
        AddIfPresent(items, "Bootloader 与状态", "BL 解锁状态 (unlocked)", unlockedLabel);
        AddIfPresent(items, "Bootloader 与状态", "Secure Boot", vars.GetValueOrDefault("secure"));
        AddIfPresent(items, "Bootloader 与状态", "电池电压", vars.GetValueOrDefault("battery-voltage"));
        AddIfPresent(items, "Bootloader 与状态", "电量状态 (battery-soc-ok)", vars.GetValueOrDefault("battery-soc-ok"));
        AddIfPresent(items, "Bootloader 与状态", "反回滚索引 (anti)", vars.GetValueOrDefault("anti"));
    }

    public async Task<CommandResult> RebootAsync(DeviceConnectionMode currentMode, RebootTarget target, string? serial = null, CancellationToken ct = default)
    {
        var prefix = string.IsNullOrWhiteSpace(serial) ? string.Empty : $"-s {serial} ";
        if (currentMode == DeviceConnectionMode.Adb)
        {
            var arg = target switch
            {
                RebootTarget.System => "reboot",
                RebootTarget.Bootloader => "reboot bootloader",
                RebootTarget.Fastbootd => "reboot fastboot",
                RebootTarget.Recovery => "reboot recovery",
                RebootTarget.Edl => "reboot edl",
                _ => "reboot"
            };
            return await _runner.RunStreamingAsync("adb", $"{prefix}{arg}", isDangerous: false, cancellationToken: ct).ConfigureAwait(false);
        }

        if (currentMode is DeviceConnectionMode.Fastboot or DeviceConnectionMode.Fastbootd)
        {
            var arg = target switch
            {
                RebootTarget.System => "reboot",
                RebootTarget.Bootloader => "reboot bootloader",
                RebootTarget.Fastbootd => "reboot fastboot",
                RebootTarget.Recovery => "reboot recovery",
                RebootTarget.Edl => "oem edl",
                _ => "reboot"
            };
            return await _runner.RunStreamingAsync("fastboot", $"{prefix}{arg}", isDangerous: false, cancellationToken: ct).ConfigureAwait(false);
        }

        return new CommandResult(-1, string.Empty, "未检测到已连接设备，无法执行重启。", false);
    }

    public static string ModeDisplayName(DeviceConnectionMode mode) => mode switch
    {
        DeviceConnectionMode.Adb => "ADB 系统",
        DeviceConnectionMode.Fastboot => "Bootloader",
        DeviceConnectionMode.Fastbootd => "Fastbootd",
        _ => "未连接"
    };

    private static string ExtractMdnsSerialHint(string mdnsName)
    {
        // e.g. adb-ABCDEF123456-X46GJv._adb-tls-connect._tcp -> ABCDEF123456
        if (mdnsName.StartsWith("adb-", StringComparison.OrdinalIgnoreCase))
        {
            var rest = mdnsName[4..];
            int dash = rest.IndexOf('-');
            if (dash > 0) return rest[..dash];
        }
        return mdnsName;
    }

    private static List<string> ParseAllDeviceLines(string output, string requiredState)
    {
        var list = new List<string>();
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) || line.StartsWith("*"))
                continue;
            var parts = line.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[1].Equals(requiredState, StringComparison.OrdinalIgnoreCase))
                list.Add(parts[0]);
        }
        return list;
    }

    private static Dictionary<string, string> ParseGetProp(string output)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var regex = new Regex(@"^\[([^\]]+)\]:\s*\[(.*)\]$");
        foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var m = regex.Match(raw.Trim());
            if (m.Success)
                dict[m.Groups[1].Value] = m.Groups[2].Value;
        }
        return dict;
    }

    private static Dictionary<string, string> ParseFastbootVars(string output)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var regex = new Regex(@"^\(bootloader\)\s*([^:\s]+):\s*(.*)$");
        foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            var m = regex.Match(line);
            if (m.Success)
            {
                dict[m.Groups[1].Value] = m.Groups[2].Value.Trim();
                continue;
            }
            var idx = line.IndexOf(':');
            if (idx > 0 && !line.StartsWith("Finished", StringComparison.OrdinalIgnoreCase))
            {
                var k = line[..idx].Trim();
                var v = line[(idx + 1)..].Trim();
                if (!dict.ContainsKey(k) && !string.IsNullOrEmpty(v))
                    dict[k] = v;
            }
        }
        return dict;
    }

    private static string? MatchLineValue(string output, string key)
    {
        foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                return line[key.Length..].Trim();
        }
        return null;
    }

    private static string? CombineBrandModel(string? brand, string? manufacturer)
    {
        if (string.IsNullOrWhiteSpace(brand)) return manufacturer;
        if (string.IsNullOrWhiteSpace(manufacturer) || brand.Equals(manufacturer, StringComparison.OrdinalIgnoreCase))
            return brand;
        return $"{brand} ({manufacturer})";
    }

    private static string? NormalizeSlot(string? slot)
    {
        if (string.IsNullOrWhiteSpace(slot)) return null;
        return slot.TrimStart('_').ToUpperInvariant();
    }

    private static void AddIfPresent(List<DevicePropertyItem> items, string group, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            items.Add(new(group, label, value.Trim()));
    }
}
