using System.Text.RegularExpressions;

namespace DroidBox.Core;

public enum FlashMode
{
    /// <summary>Standard mode: bootloader partitions in fastboot, then reboot to fastbootd for logical partitions.</summary>
    Standard,
    /// <summary>Pure fastbootd mode: flash all partitions directly inside fastbootd.</summary>
    FastbootdOnly
}

public enum SlotChoice
{
    Current,
    A,
    B,
    Both
}

public sealed record FlashImageItem(
    string PartitionName,
    string FilePath,
    bool IsOverride,
    bool IsLogical,
    string VendorTag);

public sealed record DynamicPartitionEntry(
    string Name,
    string SizeText,
    bool IsLogical,
    bool IsCow,
    string VendorTag = "",
    long RawSizeBytes = 0);

public sealed record DeviceFlashLayout(
    bool IsAbDevice,
    bool HasDynamicPartitions,
    string SnapshotUpdateStatus,
    string? DeviceAntiRollback,
    HashSet<string> DevicePartitions,
    HashSet<string> DeviceLogicalPartitions)
{
    public string ArchitectureLabel => (IsAbDevice, HasDynamicPartitions) switch
    {
        (false, false) => "物理 A-only",
        (false, true) => "动态 A-only",
        (true, false) => "物理 A/B",
        (true, true) => !string.IsNullOrEmpty(SnapshotUpdateStatus) ? "VAB (Virtual A/B)" : "动态 A/B"
    };
}

public sealed class FastbootFlashService
{
    private readonly CommandRunner _runner;
    private readonly DeviceService _deviceService;

    public FastbootFlashService(CommandRunner runner, DeviceService deviceService)
    {
        _runner = runner;
        _deviceService = deviceService;
    }

    public Task<List<DynamicPartitionEntry>> QueryDynamicPartitionsAsync(CancellationToken ct = default)
        => QueryPartitionsAsync(includePhysical: false, ct);

    /// <summary>
    /// Reads Anti-Rollback index (`fastboot getvar anti`). Returns null if unavailable or empty.
    /// </summary>
    public async Task<string?> QueryAntiRollbackIndexAsync(CancellationToken ct = default)
    {
        var res = await _runner.RunPipeAsync("fastboot", "getvar anti", timeoutMs: 3500, cancellationToken: ct).ConfigureAwait(false);
        var text = res.StdOut + "\n" + res.StdErr;
        var m = Regex.Match(text, @"\banti:\s*([^\r\n\s]+)", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            var val = m.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(val) && !val.Equals("FAILED", StringComparison.OrdinalIgnoreCase))
                return val;
        }
        return null;
    }

    public async Task<List<DynamicPartitionEntry>> QueryPartitionsAsync(bool includePhysical = true, CancellationToken ct = default)
    {
        var res = await _runner.RunPipeAsync("fastboot", "getvar all", timeoutMs: 8000, cancellationToken: ct).ConfigureAwait(false);
        var text = res.StdOut + "\n" + res.StdErr;
        var logicalMap = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var sizeMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rawSizeMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.StartsWith("(bootloader)", StringComparison.OrdinalIgnoreCase))
                line = line["(bootloader)".Length..].Trim();

            // Lines look like:
            //   is-logical:vm-system_a:no
            //   partition-size:system_a:0x31d70000
            // Split on the LAST colon so colons inside the variable name are preserved!
            int lastColon = line.LastIndexOf(':');
            if (lastColon <= 0 || lastColon >= line.Length - 1)
                continue;

            string key = line[..lastColon].Trim();
            string val = line[(lastColon + 1)..].Trim();

            if (key.StartsWith("is-logical:", StringComparison.OrdinalIgnoreCase))
            {
                var pName = key["is-logical:".Length..].Trim();
                if (!string.IsNullOrEmpty(pName))
                    logicalMap[pName] = val.Equals("yes", StringComparison.OrdinalIgnoreCase);
            }
            else if (key.StartsWith("partition-size:", StringComparison.OrdinalIgnoreCase))
            {
                var pName = key["partition-size:".Length..].Trim();
                if (!string.IsNullOrEmpty(pName))
                {
                    sizeMap[pName] = FormatHexSize(val);
                    if (val.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                        long.TryParse(val[2..], System.Globalization.NumberStyles.HexNumber, null, out var rawBytes))
                        rawSizeMap[pName] = rawBytes;
                }
            }
        }

        var list = new List<DynamicPartitionEntry>();
        foreach (var name in logicalMap.Keys.Union(sizeMap.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(n => n))
        {
            bool isLogical = logicalMap.GetValueOrDefault(name) || PartitionCatalog.IsLogicalPartition(name);
            bool isCow = PartitionCatalog.IsCowPartition(name);
            if (!includePhysical && !isLogical && !isCow) continue;
            list.Add(new DynamicPartitionEntry(
                name,
                sizeMap.GetValueOrDefault(name, "-"),
                isLogical,
                isCow,
                PartitionCatalog.DetectVendorTag(name),
                rawSizeMap.GetValueOrDefault(name, 0)));
        }
        return list;
    }

    /// <summary>
    /// Probes `getvar all` once to classify the connected device across all 5 architectures:
    /// Physical A-only, Dynamic A-only, Physical A/B, Dynamic A/B, and Virtual A/B (VAB).
    /// </summary>
    public async Task<DeviceFlashLayout> QueryDeviceLayoutAsync(CancellationToken ct = default)
    {
        var res = await _runner.RunPipeAsync("fastboot", "getvar all", timeoutMs: 8000, cancellationToken: ct).ConfigureAwait(false);
        var text = res.StdOut + "\n" + res.StdErr;
        var allParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var logicalParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool isAb = false;
        bool hasSuper = false;
        string snapStatus = string.Empty;
        string? anti = null;

        foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.StartsWith("(bootloader)", StringComparison.OrdinalIgnoreCase))
                line = line["(bootloader)".Length..].Trim();

            int lastColon = line.LastIndexOf(':');
            if (lastColon <= 0 || lastColon >= line.Length - 1) continue;
            string key = line[..lastColon].Trim();
            string val = line[(lastColon + 1)..].Trim();

            if (key.Equals("slot-count", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, out int sc) && sc >= 2)
                isAb = true;
            else if (key.Equals("snapshot-update-status", StringComparison.OrdinalIgnoreCase))
                snapStatus = val;
            else if (key.Equals("anti", StringComparison.OrdinalIgnoreCase) && !val.Equals("FAILED", StringComparison.OrdinalIgnoreCase))
                anti = val;
            else if (key.StartsWith("is-logical:", StringComparison.OrdinalIgnoreCase))
            {
                var pName = key["is-logical:".Length..].Trim();
                if (!string.IsNullOrEmpty(pName))
                {
                    allParts.Add(pName);
                    if (pName.EndsWith("_a", StringComparison.OrdinalIgnoreCase) || pName.EndsWith("_b", StringComparison.OrdinalIgnoreCase))
                        isAb = true;
                    if (val.Equals("yes", StringComparison.OrdinalIgnoreCase))
                        logicalParts.Add(pName);
                }
            }
            else if (key.StartsWith("partition-size:", StringComparison.OrdinalIgnoreCase))
            {
                var pName = key["partition-size:".Length..].Trim();
                if (!string.IsNullOrEmpty(pName))
                {
                    allParts.Add(pName);
                    if (pName.EndsWith("_a", StringComparison.OrdinalIgnoreCase) || pName.EndsWith("_b", StringComparison.OrdinalIgnoreCase))
                        isAb = true;
                    if (pName.Equals("super", StringComparison.OrdinalIgnoreCase))
                        hasSuper = true;
                }
            }
        }

        return new DeviceFlashLayout(isAb, hasSuper || logicalParts.Count > 0, snapStatus, anti, allParts, logicalParts);
    }

    public async Task<CommandResult> FlashSinglePartitionAsync(
        string partitionName,
        string imagePath,
        SlotChoice slot,
        bool isDangerous = true,
        bool disableAvb = false,
        CancellationToken ct = default,
        DeviceFlashLayout? layout = null)
    {
        var targets = ResolveSlotPartitionNames(partitionName, slot, layout);
        var avbFlags = disableAvb ? "--disable-verity --disable-verification " : string.Empty;
        CommandResult last = new(0, string.Empty, string.Empty, false);
        foreach (var target in targets)
        {
            last = await _runner.RunStreamingAsync("fastboot", $"{avbFlags}flash {target} \"{imagePath}\"", isDangerous, ct).ConfigureAwait(false);
            if (!last.Success)
                return last;
        }
        return last;
    }

    public async Task<CommandResult> ExecuteFullFlashPlanAsync(
        IReadOnlyList<FlashImageItem> items,
        FlashMode mode,
        SlotChoice slot,
        bool wipeData,
        bool disableVbmetaAvb = false,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var alwaysSkipped = items
            .Where(i => PartitionCatalog.IsAlwaysProtectedPartition(i.PartitionName))
            .Select(i => i.PartitionName)
            .ToList();
        if (alwaysSkipped.Count > 0)
            log?.Invoke($"[保护跳过] 始终保护以下分区不被整包覆盖：{string.Join(", ", alwaysSkipped)}");

        var filtered = items
            .Where(i => !PartitionCatalog.IsAlwaysProtectedPartition(i.PartitionName) &&
                        (wipeData || !PartitionCatalog.IsUserDataPartition(i.PartitionName)))
            .ToList();

        if (filtered.Count == 0)
            return new CommandResult(-1, string.Empty, "没有可刷入的分区镜像。", false);

        var snap = await _deviceService.ProbeAsync(ct).ConfigureAwait(false);
        if (snap.Mode is not (DeviceConnectionMode.Fastboot or DeviceConnectionMode.Fastbootd))
            return new CommandResult(-1, string.Empty, "请先将设备连接至 Bootloader 或 Fastbootd 模式。", false);

        // Single adaptive `getvar all` probe covering Physical A-only / Dynamic A-only / Physical A/B / Dynamic A/B / VAB.
        var layout = await QueryDeviceLayoutAsync(ct).ConfigureAwait(false);
        log?.Invoke($"[架构探测] 识别为：{layout.ArchitectureLabel}（检测到 {layout.DevicePartitions.Count} 个分区，动态 {layout.DeviceLogicalPartitions.Count} 个）。");

        if (!layout.IsAbDevice && slot != SlotChoice.Current)
        {
            log?.Invoke("[槽位适配] 当前设备为 A-only 无槽位架构，已自动忽略 A/B 槽位参数。");
            slot = SlotChoice.Current;
        }

        // Filter out images that do not exist in the connected device's partition table (e.g. reserve, mismatched lp5).
        if (layout.DevicePartitions.Count > 0)
        {
            var kept = new List<FlashImageItem>();
            var skipped = new List<string>();
            foreach (var item in filtered)
            {
                var baseName = PartitionCatalog.StripSlotSuffix(item.PartitionName);
                bool exists = layout.DevicePartitions.Contains(item.PartitionName) ||
                              layout.DevicePartitions.Contains(baseName) ||
                              layout.DevicePartitions.Contains(baseName + "_a") ||
                              layout.DevicePartitions.Contains(baseName + "_b");
                if (exists) kept.Add(item);
                else skipped.Add(item.PartitionName);
            }
            if (skipped.Count > 0)
                log?.Invoke($"[分区过滤] 已自动跳过设备不存在的 {skipped.Count} 个分区：{string.Join(", ", skipped)}");
            filtered = kept;
        }

        if (filtered.Count == 0)
            return new CommandResult(-1, string.Empty, "过滤设备不存在的分区后，没有可刷入的镜像。", false);

        // Set active slot when explicitly chosen on A/B devices.
        if (layout.IsAbDevice && slot is SlotChoice.A or SlotChoice.B)
        {
            var slotArg = slot == SlotChoice.A ? "a" : "b";
            log?.Invoke($"[线刷] 设置目标槽位为 {slotArg}...");
            var setRes = await _runner.RunStreamingAsync("fastboot", $"--set-active={slotArg}", isDangerous: true, ct).ConfigureAwait(false);
            if (!setRes.Success)
                return setRes;
        }

        bool IsVbmeta(string n) => PartitionCatalog.StripSlotSuffix(n).StartsWith("vbmeta", StringComparison.OrdinalIgnoreCase);
        bool IsBootTail(string n) => PartitionCatalog.StripSlotSuffix(n) is "boot" or "init_boot" or "vendor_boot";

        bool isOplus = filtered.Any(i =>
        {
            var bn = PartitionCatalog.StripSlotSuffix(i.PartitionName);
            return bn.StartsWith("my_", StringComparison.OrdinalIgnoreCase) ||
                   bn.Equals("oem_cust1", StringComparison.OrdinalIgnoreCase) ||
                   bn.Equals("oplusstanvbk", StringComparison.OrdinalIgnoreCase) ||
                   bn.Equals("mdm_oem_stanvbk", StringComparison.OrdinalIgnoreCase);
        });

        bool IsOplusBootloaderStage(string n)
        {
            var bn = PartitionCatalog.StripSlotSuffix(n);
            return bn.Equals("modem", StringComparison.OrdinalIgnoreCase) || IsVbmeta(n);
        }

        // Virtual A/B safety: cancel pending snapshot update before flashing dynamic partitions.
        async Task CancelPendingSnapshotIfNeededAsync()
        {
            if (!layout.HasDynamicPartitions) return;
            var status = layout.SnapshotUpdateStatus;
            if (!string.IsNullOrEmpty(status) && !status.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                log?.Invoke($"[VAB 快照] 检测到未完成的快照状态（{status}），正在执行 snapshot-update cancel...");
                await _runner.RunStreamingAsync("fastboot", "snapshot-update cancel", isDangerous: true, ct).ConfigureAwait(false);
            }
        }

        bool IsLogicalOnDevice(FlashImageItem i)
        {
            var bn = PartitionCatalog.StripSlotSuffix(i.PartitionName);
            return i.IsLogical ||
                   layout.DeviceLogicalPartitions.Contains(i.PartitionName) ||
                   layout.DeviceLogicalPartitions.Contains(bn) ||
                   layout.DeviceLogicalPartitions.Contains(bn + "_a") ||
                   layout.DeviceLogicalPartitions.Contains(bn + "_b");
        }

        bool needLogicalInQueue = filtered.Any(IsLogicalOnDevice);

        if (mode == FlashMode.FastbootdOnly)
        {
            if (snap.Mode != DeviceConnectionMode.Fastbootd)
            {
                log?.Invoke("[线刷] 纯 Fastbootd 模式：正在重启至 Fastbootd...");
                var rb = await _runner.RunStreamingAsync("fastboot", "reboot fastboot", isDangerous: false, ct).ConfigureAwait(false);
                if (!rb.Success) return rb;
                await WaitForFastbootdAsync(log, ct).ConfigureAwait(false);
            }

            await CancelPendingSnapshotIfNeededAsync().ConfigureAwait(false);
            foreach (var item in filtered.OrderBy(i => IsBootTail(i.PartitionName)))
            {
                ct.ThrowIfCancellationRequested();
                bool avb = disableVbmetaAvb && IsVbmeta(item.PartitionName);
                var res = await FlashSinglePartitionAsync(item.PartitionName, item.FilePath, slot, true, avb, ct, layout).ConfigureAwait(false);
                if (!res.Success) return res;
            }
        }
        else
        {
            List<FlashImageItem> blItems;
            List<FlashImageItem> fastbootdItems;
            List<FlashImageItem> tailBootItems = [];

            if (isOplus)
            {
                log?.Invoke("[线刷] 已识别欧加真 (OPPO/OnePlus/realme) 固件：按欧加真安全顺序执行（Bootloader 仅刷 modem / vbmeta* → 自动进 Fastbootd 刷剩余物理与动态分区）。");
                blItems = filtered.Where(i => IsOplusBootloaderStage(i.PartitionName)).ToList();
                fastbootdItems = filtered.Where(i => !IsOplusBootloaderStage(i.PartitionName))
                    .OrderBy(i => i.IsLogical)
                    .ThenBy(i => IsBootTail(i.PartitionName))
                    .ThenBy(i => i.PartitionName)
                    .ToList();
            }
            else
            {
                // Standard Xiaomi / Pixel / AOSP flow: hold boot/init_boot/vendor_boot until the very end.
                tailBootItems = filtered.Where(i => IsBootTail(i.PartitionName)).ToList();
                var rest = filtered.Where(i => !IsBootTail(i.PartitionName)).ToList();
                blItems = rest.Where(i => !IsLogicalOnDevice(i)).ToList();
                fastbootdItems = rest.Where(IsLogicalOnDevice).ToList();
                if (!needLogicalInQueue)
                    log?.Invoke("[线刷] 当前任务不含动态分区，全程在 Bootloader 阶段完成，无需进入 Fastbootd。");
            }

            foreach (var item in blItems)
            {
                ct.ThrowIfCancellationRequested();
                bool avb = disableVbmetaAvb && IsVbmeta(item.PartitionName);
                var res = await FlashSinglePartitionAsync(item.PartitionName, item.FilePath, slot, true, avb, ct, layout).ConfigureAwait(false);
                if (!res.Success)
                {
                    if ((res.StdOut + res.StdErr).Contains("Critical Partitions", StringComparison.OrdinalIgnoreCase))
                        log?.Invoke($"[提示] 分区 {item.PartitionName} 在 Bootloader 下被禁止写入，请切换至 Fastbootd 模式重试。");
                    return res;
                }
            }

            if (fastbootdItems.Count > 0)
            {
                var current = await _deviceService.ProbeAsync(ct).ConfigureAwait(false);
                if (current.Mode != DeviceConnectionMode.Fastbootd)
                {
                    log?.Invoke("[线刷] 引导阶段完成，正在自动重启至 Fastbootd 刷入剩余物理与动态分区...");
                    var rb = await _runner.RunStreamingAsync("fastboot", "reboot fastboot", isDangerous: false, ct).ConfigureAwait(false);
                    if (!rb.Success) return rb;
                    await WaitForFastbootdAsync(log, ct).ConfigureAwait(false);
                }

                await CancelPendingSnapshotIfNeededAsync().ConfigureAwait(false);
                foreach (var item in fastbootdItems)
                {
                    ct.ThrowIfCancellationRequested();
                    bool avb = disableVbmetaAvb && IsVbmeta(item.PartitionName);
                    var res = await FlashSinglePartitionAsync(item.PartitionName, item.FilePath, slot, true, avb, ct, layout).ConfigureAwait(false);
                    if (!res.Success) return res;
                }
            }

            // Flash boot / init_boot / vendor_boot LAST so an interrupted flash never boots a half-baked system.
            foreach (var item in tailBootItems)
            {
                ct.ThrowIfCancellationRequested();
                var res = await FlashSinglePartitionAsync(item.PartitionName, item.FilePath, slot, true, false, ct, layout).ConfigureAwait(false);
                if (!res.Success) return res;
            }
        }

        // Re-assert active slot only on A/B devices.
        if (layout.IsAbDevice && slot is SlotChoice.A or SlotChoice.B)
        {
            var slotArg = slot == SlotChoice.A ? "a" : "b";
            log?.Invoke($"[线刷] 收尾确认活动槽位为 {slotArg}...");
            await _runner.RunStreamingAsync("fastboot", $"--set-active={slotArg}", isDangerous: true, ct).ConfigureAwait(false);
        }

        if (wipeData)
        {
            log?.Invoke("[线刷] 清除数据模式：正在执行 fastboot -w...");
            var wipeRes = await _runner.RunStreamingAsync("fastboot", "-w", isDangerous: true, ct).ConfigureAwait(false);
            if (!wipeRes.Success)
            {
                log?.Invoke("[线刷] fastboot -w 失败，自动兜底执行 erase metadata 与 erase userdata...");
                await _runner.RunStreamingAsync("fastboot", "erase metadata", isDangerous: true, ct).ConfigureAwait(false);
                await _runner.RunStreamingAsync("fastboot", "erase userdata", isDangerous: true, ct).ConfigureAwait(false);
            }
        }

        return new CommandResult(0, "线刷流程完成。", string.Empty, false);
    }

    public Task<CommandResult> DeleteLogicalPartitionAsync(string name, CancellationToken ct = default)
        => _runner.RunStreamingAsync("fastboot", $"delete-logical-partition {name}", isDangerous: true, ct);

    /// <summary>
    /// Cancels pending Virtual A/B snapshot updates (if non-none) and deletes all *-cow partitions.
    /// Does NOT damage the currently active system slot; only discards an unfinished OTA update.
    /// </summary>
    public async Task CancelSnapshotAndDeleteCowsAsync(DeviceFlashLayout layout, Action<string>? log = null, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(layout.SnapshotUpdateStatus) &&
            !layout.SnapshotUpdateStatus.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            log?.Invoke($"[VAB 快照] 正在取消未完成快照（{layout.SnapshotUpdateStatus}）...");
            await _runner.RunStreamingAsync("fastboot", "snapshot-update cancel", isDangerous: true, ct).ConfigureAwait(false);
        }

        var cows = layout.DevicePartitions.Where(PartitionCatalog.IsCowPartition).OrderBy(n => n).ToList();
        foreach (var cow in cows)
        {
            log?.Invoke($"[COW 清理] 正在删除快照分区：{cow}...");
            await DeleteLogicalPartitionAsync(cow, ct).ConfigureAwait(false);
        }
    }

    public Task<CommandResult> CreateLogicalPartitionAsync(string name, long sizeBytes, CancellationToken ct = default)
        => _runner.RunStreamingAsync("fastboot", $"create-logical-partition {name} {sizeBytes}", isDangerous: true, ct);

    public Task<CommandResult> ResizeLogicalPartitionAsync(string name, long sizeBytes, CancellationToken ct = default)
        => _runner.RunStreamingAsync("fastboot", $"resize-logical-partition {name} {sizeBytes}", isDangerous: true, ct);

    public Task<CommandResult> FormatPartitionAsync(string name, CancellationToken ct = default)
        => _runner.RunStreamingAsync("fastboot", $"erase {name}", isDangerous: true, ct);

    public static List<FlashImageItem> ScanImageDirectory(string dirPath, IReadOnlyDictionary<string, string>? overrides = null)
    {
        var map = new Dictionary<string, FlashImageItem>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(dirPath))
        {
            foreach (var file in Directory.EnumerateFiles(dirPath, "*.img", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                map[name] = new FlashImageItem(
                    name,
                    file,
                    IsOverride: false,
                    IsLogical: PartitionCatalog.IsLogicalPartition(name),
                    VendorTag: PartitionCatalog.DetectVendorTag(name));
            }
        }

        if (overrides != null)
        {
            foreach (var kv in overrides)
            {
                map[kv.Key] = new FlashImageItem(
                    kv.Key,
                    kv.Value,
                    IsOverride: true,
                    IsLogical: PartitionCatalog.IsLogicalPartition(kv.Key),
                    VendorTag: PartitionCatalog.DetectVendorTag(kv.Key));
            }
        }

        return map.Values.OrderBy(i => i.IsLogical).ThenBy(i => i.PartitionName).ToList();
    }

    private static IReadOnlyList<string> ResolveSlotPartitionNames(string partitionName, SlotChoice slot, DeviceFlashLayout? layout = null)
    {
        var baseName = PartitionCatalog.StripSlotSuffix(partitionName);

        // On A-only devices, never append _a/_b.
        if (layout != null && !layout.IsAbDevice)
            return [baseName];

        // On A/B devices, if layout reports partition table and baseName is non-slotted (e.g. misc/metadata/userdata/super), flash baseName directly.
        if (layout != null && layout.DevicePartitions.Count > 0)
        {
            bool hasA = layout.DevicePartitions.Contains($"{baseName}_a");
            bool hasB = layout.DevicePartitions.Contains($"{baseName}_b");
            if (!hasA && !hasB && layout.DevicePartitions.Contains(baseName))
                return [baseName];
        }

        return slot switch
        {
            SlotChoice.A => [$"{baseName}_a"],
            SlotChoice.B => [$"{baseName}_b"],
            SlotChoice.Both => [$"{baseName}_a", $"{baseName}_b"],
            _ => [partitionName]
        };
    }

    private async Task WaitForFastbootdAsync(Action<string>? log, CancellationToken ct)
    {
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(1500, ct).ConfigureAwait(false);
            var snap = await _deviceService.ProbeAsync(ct).ConfigureAwait(false);
            if (snap.Mode == DeviceConnectionMode.Fastbootd)
            {
                log?.Invoke("[线刷] 设备已进入 Fastbootd。");
                return;
            }
        }
        log?.Invoke("[警告] 等待 Fastbootd 超时，请检查设备屏幕或 USB 连接。");
    }

    private static string FormatHexSize(string raw)
    {
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            long.TryParse(raw[2..], System.Globalization.NumberStyles.HexNumber, null, out var bytes))
        {
            return TempCleaner.FormatBytes(bytes);
        }
        return raw;
    }
}
