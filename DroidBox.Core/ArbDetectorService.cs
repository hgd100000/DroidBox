using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace DroidBox.Core;

public sealed record ArbCheckEntry(
    string Source,
    string Method,
    string Value,
    string Note);

public sealed record ArbCheckReport(
    string TargetLabel,
    bool HasWarning,
    string Summary,
    List<ArbCheckEntry> Entries)
{
    public string FormatMultiline()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"检测对象：{TargetLabel}");
        sb.AppendLine($"结论：{Summary}");
        sb.AppendLine();
        foreach (var e in Entries)
            sb.AppendLine($"• {e.Source} [{e.Method}]：{e.Value}" + (string.IsNullOrEmpty(e.Note) ? string.Empty : $"  ({e.Note})"));
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Pure C# Anti-Rollback (ARB) detector supporting:
///   - ROM files (.img / payload.bin / .zip with selective extraction into image\arb\)
///   - Connected devices (Bootloader `getvar anti`, or booted ADB+Root pulling key partitions)
/// Temporary files are always deleted in finally blocks.
/// </summary>
public sealed class ArbDetectorService
{
    private static readonly string[] CandidatePartitions =
    [
        "xbl_config", "xbl_config_lp5", "xbl_config_4", "xbl_config_5",
        "xbl", "xbl_lp5", "xbl_4", "xbl_5",
        "abl", "vbmeta", "vbmeta_system", "vbmeta_vendor", "tz"
    ];

    private readonly CommandRunner _runner;
    private readonly FastbootFlashService _flashService;

    public ArbDetectorService(CommandRunner runner, FastbootFlashService flashService)
    {
        _runner = runner;
        _flashService = flashService;
    }

    public async Task<ArbCheckReport> CheckRomAsync(
        string filePath,
        string arbTempDir,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var entries = new List<ArbCheckEntry>();
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        bool createdTemp = false;

        try
        {
            if (ext is ".img" or ".bin" && !Path.GetFileName(filePath).Equals("payload.bin", StringComparison.OrdinalIgnoreCase))
            {
                log?.Invoke($"[ARB 检测] 正在解析单个镜像：{Path.GetFileName(filePath)}");
                entries.AddRange(InspectImageFile(filePath));
            }
            else if (ext == ".zip" || Path.GetFileName(filePath).Equals("payload.bin", StringComparison.OrdinalIgnoreCase))
            {
                SafeCleanDir(arbTempDir);
                Directory.CreateDirectory(arbTempDir);
                createdTemp = true;

                PayloadManifest manifest;
                if (ext == ".zip")
                {
                    var stored = PayloadReader.TryReadStoredManifestFromZip(filePath);
                    if (stored != null)
                    {
                        log?.Invoke("[ARB 检测] 已零拷贝流式定位 ZIP 内 payload.bin（无需解包数 GB 整包）...");
                        manifest = stored;
                    }
                    else
                    {
                        log?.Invoke($"[ARB 检测] 正在读取 ZIP 包清单（仅临时解包 ARB 相关分区至 image\\arb\\）...");
                        manifest = await PayloadReader.ReadManifestFromZipAsync(filePath, arbTempDir, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    log?.Invoke($"[ARB 检测] 正在读取 payload.bin 清单...");
                    manifest = PayloadReader.ReadManifest(filePath);
                }

                // Extract ONLY small ARB candidate partitions instead of the entire multi-GB ROM.
                var targets = manifest.Partitions
                    .Where(p => CandidatePartitions.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
                    .ToList();

                bool hasXblConfig = targets.Any(t => t.Name.Equals("xbl_config", StringComparison.OrdinalIgnoreCase) ||
                                                     t.Name.Equals("xbl_config_lp5", StringComparison.OrdinalIgnoreCase));
                if (!hasXblConfig)
                {
                    entries.Add(new ArbCheckEntry(
                        "xbl_config",
                        "缺失",
                        "未包含该分区",
                        "常见于不含底层固件的第三方 ROM，无法核对硬件 ARB；刷机时不会覆盖底包分区"));
                }

                if (targets.Count == 0)
                {
                    entries.Add(new ArbCheckEntry(Path.GetFileName(filePath), "payload 清单", "未找到其他候选分区", "包内不包含 xbl / abl / vbmeta / tz"));
                }
                else
                {
                    log?.Invoke($"[ARB 检测] 命中 {targets.Count} 个候选分区：{string.Join(", ", targets.Select(t => t.Name))}");
                    await PayloadReader.ExtractPartitionsParallelAsync(
                        manifest,
                        targets,
                        arbTempDir,
                        (done, total, msg) => log?.Invoke($"[ARB 解包 {done}/{total}] {msg}"),
                        ct).ConfigureAwait(false);

                    foreach (var t in targets)
                    {
                        var imgPath = Path.Combine(arbTempDir, t.Name + ".img");
                        if (File.Exists(imgPath))
                            entries.AddRange(InspectImageFile(imgPath));
                    }
                }
            }
            else
            {
                entries.Add(new ArbCheckEntry(Path.GetFileName(filePath), "文件类型", "不支持", "请选择 .img / payload.bin / .zip"));
            }
        }
        finally
        {
            if (createdTemp)
                SafeCleanDir(arbTempDir);
        }

        return BuildReport(Path.GetFileName(filePath), entries);
    }

    public async Task<ArbCheckReport> CheckDeviceAsync(
        DeviceSnapshot? device,
        string arbTempDir,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        if (device == null)
            return new ArbCheckReport("未连接设备", false, "未检测到已连接设备。", []);

        var entries = new List<ArbCheckEntry>();

        if (device.Mode == DeviceConnectionMode.Fastboot)
        {
            log?.Invoke("[ARB 检测] 正在 Bootloader 下查询 fastboot getvar anti...");
            var anti = await _flashService.QueryAntiRollbackIndexAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(anti))
            {
                entries.Add(new ArbCheckEntry("Bootloader", "getvar anti", anti, anti != "0" ? "非 0，降级需谨慎" : "为 0"));
            }
            else
            {
                entries.Add(new ArbCheckEntry("Bootloader", "getvar anti", "未暴露 / 空", "欧加真等部分机型不通过 fastboot 暴露 ARB，可开机后用 Root 模式读取 xbl_config/vbmeta 检测"));
            }

            return BuildReport($"Bootloader · {device.Serial}", entries);
        }

        if (device.Mode == DeviceConnectionMode.Fastbootd)
        {
            entries.Add(new ArbCheckEntry("Fastbootd", "模式限制", "不支持直接读取", "请重启至 Bootloader（查询 getvar anti）或开机 ADB (Root) 后检测。"));
            return BuildReport($"Fastbootd · {device.Serial}", entries);
        }

        // Booted ADB mode: pull key partitions via Root (su) into image\arb\ and inspect.
        var serial = device.Serial;
        var p = string.IsNullOrWhiteSpace(serial) ? string.Empty : $"-s {serial} ";
        var slotRes = await _runner.RunPipeAsync("adb", $"{p}shell getprop ro.boot.slot_suffix", timeoutMs: 4000, cancellationToken: ct).ConfigureAwait(false);
        var slotSuffix = slotRes.StdOut.Trim();
        log?.Invoke($"[ARB 检测] 当前活跃槽位后缀：{(string.IsNullOrEmpty(slotSuffix) ? "无 (A-only)" : slotSuffix)}");

        SafeCleanDir(arbTempDir);
        Directory.CreateDirectory(arbTempDir);
        var remoteTmpFiles = new List<string>();
        try
        {
            foreach (var baseName in new[] { "xbl_config", "vbmeta", "abl", "tz" })
            {
                var partName = string.IsNullOrEmpty(slotSuffix) ? baseName : baseName + slotSuffix;
                var remoteTmp = $"/data/local/tmp/arb_{partName}.img";
                var localTmp = Path.Combine(arbTempDir, $"{partName}.img");

                var ddCmd =
                    $"if [ -e /dev/block/by-name/{partName} ]; then dd if=/dev/block/by-name/{partName} of={remoteTmp} bs=1M count=8 2>/dev/null; " +
                    $"elif [ -e /dev/block/by-name/{baseName} ]; then dd if=/dev/block/by-name/{baseName} of={remoteTmp} bs=1M count=8 2>/dev/null; " +
                    $"else exit 2; fi";

                var ddRes = await _runner.RunAdbSuScriptAsync(serial, ddCmd, isDangerous: false, ct).ConfigureAwait(false);
                if (!ddRes.Success)
                {
                    if (ddRes.ExitCode == 2 && baseName.Equals("xbl_config", StringComparison.OrdinalIgnoreCase))
                    {
                        entries.Add(new ArbCheckEntry(
                            "xbl_config",
                            "缺失",
                            "设备未找到该分区",
                            "无法从 xbl_config 读取底层硬件 ARB 信息"));
                    }
                    else if (ddRes.ExitCode != 2)
                    {
                        log?.Invoke($"[ARB 检测] 跳过 {partName}（读取失败或未授权 Root）。");
                    }
                    continue;
                }

                remoteTmpFiles.Add(remoteTmp);
                var pullRes = await _runner.RunPipeAsync("adb", $"{p}pull \"{remoteTmp}\" \"{localTmp}\"", timeoutMs: 12000, cancellationToken: ct).ConfigureAwait(false);
                if (pullRes.Success && File.Exists(localTmp))
                {
                    entries.AddRange(InspectImageFile(localTmp));
                }
            }

            if (entries.Count == 0)
            {
                entries.Add(new ArbCheckEntry("ADB Root", "分区读取", "未能读取任何关键分区", "请确认手机已获取 Root 权限并授权 su；或重启至 Bootloader 后检测。"));
            }
        }
        finally
        {
            foreach (var rf in remoteTmpFiles)
            {
                try { await _runner.RunPipeAsync("adb", $"{p}shell rm -f \"{rf}\"", timeoutMs: 3000).ConfigureAwait(false); } catch { }
            }
            SafeCleanDir(arbTempDir);
        }

        return BuildReport($"ADB · {device.Serial}", entries);
    }

    public static List<ArbCheckEntry> InspectImageFile(string filePath)
    {
        var fileName = Path.GetFileName(filePath);
        var entries = new List<ArbCheckEntry>();

        byte[] data;
        try
        {
            // Read up to first 8 MB (AVB header and ELF/MBN hash segments are near the beginning).
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            int toRead = (int)Math.Min(fs.Length, 8L * 1024 * 1024);
            data = new byte[toRead];
            int read = 0;
            while (read < toRead)
            {
                int n = fs.Read(data, read, toRead - read);
                if (n <= 0) break;
                read += n;
            }
            if (read != toRead) Array.Resize(ref data, read);
        }
        catch (Exception ex)
        {
            entries.Add(new ArbCheckEntry(fileName, "文件读取", "失败", ex.Message));
            return entries;
        }

        // 1. AVB0 header (AvbVBMetaImageHeader, big-endian):
        //    magic "AVB0" @ 0, rollback_index (uint64) @ 112, flags (uint32) @ 120.
        if (data.Length >= 124 && data[0] == 'A' && data[1] == 'V' && data[2] == 'B' && data[3] == '0')
        {
            ulong rollbackIndex = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(112, 8));
            uint flags = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(120, 4));
            var flagNote = (flags & 0x03) != 0 ? "；已禁用 AVB 校验" : string.Empty;
            entries.Add(new ArbCheckEntry(
                fileName,
                "AVB0 rollback_index",
                rollbackIndex.ToString(),
                $"仅在回锁 Bootloader 时校验，不影响解锁刷机{flagNote}"));
        }

        // 2. Qualcomm ELF32/ELF64 MBN v6/v7 Hash Segment parser (real hardware ARB / OEM metadata).
        bool isElf = data.Length >= 64 && data[0] == 0x7F && data[1] == 'E' && data[2] == 'L' && data[3] == 'F';
        if (isElf)
        {
            var mbnEntry = TryParseQualcommMbnArb(fileName, data);
            if (mbnEntry != null)
                entries.Add(mbnEntry);
        }

        // 3. Fallback ASCII metadata markers for non-MBN firmware images.
        if (entries.Count == 0)
        {
            var ascii = Encoding.ASCII.GetString(data);
            var arbMatch = Regex.Match(ascii, @"(?:anti[_-]?rollback|arb[_-]?version|SW_ID)\s*[:=]\s*([0-9]+)", RegexOptions.IgnoreCase);
            if (arbMatch.Success)
            {
                var val = arbMatch.Groups[1].Value;
                entries.Add(new ArbCheckEntry(
                    fileName,
                    "固件元数据标记",
                    val,
                    val != "0" ? "检测到非 0 ARB 标记" : "为 0"));
            }
        }

        if (entries.Count == 0)
        {
            entries.Add(new ArbCheckEntry(
                fileName,
                isElf ? "ELF / MBN 扫描" : "二进制扫描",
                "未暴露 ARB",
                "未找到 MBN v6/v7 hash_seg 或明文 ARB 字段"));
        }

        return entries;
    }

    private static ArbCheckEntry? TryParseQualcommMbnArb(string fileName, byte[] data)
    {
        try
        {
            bool is64 = data[4] == 2;
            ulong ePhoff = is64
                ? BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(32, 8))
                : BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(28, 4));
            ushort ePhentsize = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(is64 ? 54 : 42, 2));
            ushort ePhnum = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(is64 ? 56 : 44, 2));

            if (ePhentsize < 32 || ePhnum == 0 || ePhnum > 64)
                return null;

            for (int i = 0; i < ePhnum; i++)
            {
                long phOff = (long)ePhoff + i * ePhentsize;
                if (phOff + ePhentsize > data.Length) break;

                uint pType = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)phOff, 4));
                uint pFlags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)phOff + (is64 ? 4 : 24), 4));
                ulong pOffset = is64
                    ? BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan((int)phOff + 8, 8))
                    : BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)phOff + 4, 4));
                ulong pFilesz = is64
                    ? BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan((int)phOff + 32, 8))
                    : BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)phOff + 16, 4));

                // Qualcomm MI_PBT_HASH_SEGMENT: PT_NULL (0) with flags segment-type 0x02000000.
                if (pType != 0 || (pFlags & 0x07000000) != 0x02000000) continue;
                if (pFilesz < 64 || pOffset + 64 > (ulong)data.Length) continue;

                int seg = (int)pOffset;
                uint mbnVer = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(seg + 4, 4));
                if (mbnVer == 7)
                {
                    uint commonSz = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(seg + 8, 4));
                    uint qtiSz = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(seg + 12, 4));
                    uint oemSz = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(seg + 16, 4));
                    int oemOff = seg + 40 + (int)commonSz + (int)qtiSz;
                    if (oemSz >= 12 && oemOff + 12 <= data.Length)
                    {
                        uint oemMajor = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(oemOff, 4));
                        uint oemMinor = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(oemOff + 4, 4));
                        uint arb = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(oemOff + 8, 4));
                        string swNote = commonSz >= 12 && seg + 40 + 12 <= data.Length
                            ? $"sw_id=0x{BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(seg + 40 + 8, 4)):X}, "
                            : string.Empty;
                        return new ArbCheckEntry(
                            fileName,
                            "MBNv7 OEM 元数据",
                            arb.ToString(),
                            $"{swNote}oem_meta v{oemMajor}.{oemMinor}；{(arb > 0 ? "⚠ 存在硬件防回滚版本（降级可能熔断变砖）" : "未触发硬件 ARB")}");
                    }
                }
                else if (mbnVer == 6)
                {
                    // MBNv6 layout: header is 48 bytes (0x30).
                    // qti_metadata_size @ +0x28, oem_metadata_size @ +0x2C.
                    uint qtiSz = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(seg + 0x28, 4));
                    uint oemSz = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(seg + 0x2C, 4));
                    int oemOff = seg + 0x30 + (int)qtiSz;
                    if (oemSz >= 12 && oemOff + 12 <= data.Length)
                    {
                        uint oemMajor = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(oemOff, 4));
                        uint oemMinor = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(oemOff + 4, 4));
                        // In MBNv6 oem_metadata v0.0, offset +0x08 is sw_id (NOT anti_rollback_version).
                        // Only v1.0+ shifts/exposes anti_rollback_version explicitly.
                        if (oemMajor >= 1 && oemSz >= 0x10 && oemOff + 0x10 <= data.Length)
                        {
                            uint arb = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(oemOff + 0x08, 4));
                            if (arb <= 64)
                            {
                                return new ArbCheckEntry(
                                    fileName,
                                    "MBNv6 OEM 元数据",
                                    arb.ToString(),
                                    $"oem_meta v{oemMajor}.{oemMinor}；{(arb > 0 ? "⚠ 存在硬件防回滚版本（降级可能熔断变砖）" : "未触发硬件 ARB")}");
                            }
                        }
                        else
                        {
                            uint swId = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(oemOff + 0x08, 4));
                            return new ArbCheckEntry(
                                fileName,
                                "MBNv6 OEM 元数据",
                                "未知",
                                $"sw_id=0x{swId:X}, oem_meta v{oemMajor}.{oemMinor}（该版本结构未含独立 ARB 字段，不代表无 ARB）");
                        }
                    }
                }
            }
        }
        catch { }

        return null;
    }

    private static ArbCheckReport BuildReport(string label, List<ArbCheckEntry> entries)
    {
        // Only warn on true hardware ARB indicators (getvar anti / firmware metadata), NOT AVB0 rollback_index.
        bool hasHardwareArb = entries.Any(e =>
            !e.Method.StartsWith("AVB0", StringComparison.OrdinalIgnoreCase) &&
            long.TryParse(e.Value, out var num) && num > 0);
        string summary = hasHardwareArb
            ? "⚠ 检测到非 0 的硬件防回滚 (ARB) 索引，跨大版本或降级刷入前请务必核对！"
            : "未在已知字段中检测到非 0 的硬件 ARB 索引（仅供参考，不能保证可安全降级，请结合机型公告核对）。";
        return new ArbCheckReport(label, hasHardwareArb, summary, entries);
    }

    public static void SafeCleanDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }
}
