using System.IO.Compression;

namespace DroidBox.Core;

public enum PatchManagerKind
{
    Unknown,
    Magisk,
    KernelSU,
    APatch
}

public sealed record PatchApkInfo(
    string FilePath,
    string DetectedKind,
    bool HasArm64Tool,
    PatchManagerKind Kind = PatchManagerKind.Unknown);

public sealed class BootPatchService
{
    private readonly CommandRunner _runner;
    private readonly FastbootFlashService _flashService;

    public BootPatchService(CommandRunner runner, FastbootFlashService flashService)
    {
        _runner = runner;
        _flashService = flashService;
    }

    private static string Prefix(string? serial) =>
        string.IsNullOrWhiteSpace(serial) ? string.Empty : $"-s {serial} ";

    public static PatchApkInfo InspectPatchApk(string apkPath)
    {
        if (!File.Exists(apkPath))
            return new PatchApkInfo(apkPath, "文件不存在", false, PatchManagerKind.Unknown);

        try
        {
            using var zip = ZipFile.OpenRead(apkPath);
            var entries = zip.Entries.Select(e => e.FullName).ToList();

            bool hasMagiskBoot = entries.Any(e => e.EndsWith("libmagiskboot.so", StringComparison.OrdinalIgnoreCase));
            bool hasMagisk = entries.Any(e => e.EndsWith("libmagisk.so", StringComparison.OrdinalIgnoreCase) ||
                                              e.EndsWith("libmagisk64.so", StringComparison.OrdinalIgnoreCase));
            bool hasKsud = entries.Any(e => e.EndsWith("libksud.so", StringComparison.OrdinalIgnoreCase));
            bool hasApatch = entries.Any(e => e.EndsWith("libkptools.so", StringComparison.OrdinalIgnoreCase) ||
                                              e.EndsWith("/kpimg", StringComparison.OrdinalIgnoreCase));

            PatchManagerKind kindEnum;
            string kind;
            if (hasKsud) { kind = "KernelSU / 分支"; kindEnum = PatchManagerKind.KernelSU; }
            else if (hasApatch) { kind = "APatch"; kindEnum = PatchManagerKind.APatch; }
            else if (hasMagiskBoot || hasMagisk) { kind = "Magisk"; kindEnum = PatchManagerKind.Magisk; }
            else { kind = "未知 APK（未检测到 magiskboot/ksud/kptools）"; kindEnum = PatchManagerKind.Unknown; }

            bool hasArm64 = entries.Any(e => e.Contains("arm64-v8a", StringComparison.OrdinalIgnoreCase));
            return new PatchApkInfo(apkPath, kind, hasArm64, kindEnum);
        }
        catch
        {
            return new PatchApkInfo(apkPath, "无效 APK / 压缩包", false, PatchManagerKind.Unknown);
        }
    }

    public static string? InferPartitionName(string imagePath)
    {
        var name = Path.GetFileNameWithoutExtension(imagePath).ToLowerInvariant();
        if (name.Contains("init_boot")) return "init_boot";
        if (name.Contains("vendor_boot")) return "vendor_boot";
        if (name.Contains("recovery")) return "recovery";
        if (name.Contains("boot")) return "boot";
        return null;
    }

    /// <summary>
    /// Extracts official binaries/scripts from a Magisk / APatch / KernelSU APK, pushes them with
    /// the target image into a temporary /data/local/tmp/ directory (no Root required), runs the
    /// patch on-device, pulls the patched image back to PC, and always cleans up /data/local/tmp/.
    /// </summary>
    public async Task<(bool Ok, string? LocalPath, string Message)> AutoPatchOnDeviceAsync(
        string? serial,
        string localImagePath,
        string apkPath,
        string outputDir,
        string? apatchSuperKey,
        Action<string> onLog,
        CancellationToken ct = default)
    {
        var info = InspectPatchApk(apkPath);
        if (info.Kind == PatchManagerKind.Unknown)
            return (false, null, $"不支持的管理器 APK：{info.DetectedKind}");
        if (!info.HasArm64Tool)
            return (false, null, "该 APK 不包含 arm64-v8a 组件，无法在 arm64 设备上自动修补。");

        Directory.CreateDirectory(outputDir);
        var p = Prefix(serial);
        var runId = Guid.NewGuid().ToString("N")[..8];
        var localStage = Path.Combine(outputDir, $".patch_stage_{runId}");
        var remoteDir = $"/data/local/tmp/droidbox_patch_{runId}";
        Directory.CreateDirectory(localStage);

        try
        {
            onLog($"[自动修补] 正在从 {Path.GetFileName(apkPath)} 提取 {info.DetectedKind} 官方组件...");
            ExtractApkPayloads(apkPath, info.Kind, localStage);

            await _runner.RunPipeAsync("adb", $"{p}shell \"rm -rf '{remoteDir}' && mkdir -p '{remoteDir}'\"", timeoutMs: 8000, cancellationToken: ct).ConfigureAwait(false);

            // Push extracted tool/script files
            foreach (var f in Directory.EnumerateFiles(localStage))
            {
                if (ct.IsCancellationRequested) return (false, null, "已取消。");
                var pushTool = await _runner.RunPipeAsync("adb", $"{p}push \"{f}\" \"{remoteDir}/{Path.GetFileName(f)}\"", timeoutMs: 60000, cancellationToken: ct).ConfigureAwait(false);
                if (!pushTool.Success)
                    return (false, null, $"推送组件 {Path.GetFileName(f)} 失败：{pushTool.StdErr}");
            }

            // Push source image as boot.img
            onLog($"[自动修补] 正在推送镜像 {Path.GetFileName(localImagePath)} 到手机临时目录...");
            var pushImg = await _runner.RunStreamingAsync("adb", $"{p}push \"{localImagePath}\" \"{remoteDir}/boot.img\"", isDangerous: false, ct).ConfigureAwait(false);
            if (!pushImg.Success)
                return (false, null, $"推送镜像失败：{pushImg.StdErr}");

            await _runner.RunPipeAsync("adb", $"{p}shell \"chmod 755 '{remoteDir}'/*\"", timeoutMs: 8000, cancellationToken: ct).ConfigureAwait(false);

            string patchCmd = info.Kind switch
            {
                PatchManagerKind.Magisk =>
                    $"cd '{remoteDir}' && KEEPVERITY=true KEEPFORCEENCRYPT=true PATCHVBMETAFLAG=false RECOVERYMODE=false sh boot_patch.sh boot.img",
                PatchManagerKind.APatch =>
                    BuildApatchCommand(remoteDir, apatchSuperKey ?? string.Empty),
                PatchManagerKind.KernelSU =>
                    $"cd '{remoteDir}' && PATH=.:$PATH ./ksud boot-patch -b boot.img",
                _ => throw new InvalidOperationException("Unsupported patch kind")
            };

            onLog($"[自动修补] 正在手机端执行 {info.DetectedKind} 修补...");
            var patchRes = await _runner.RunStreamingAsync("adb", $"{p}shell \"{patchCmd}\"", isDangerous: false, ct).ConfigureAwait(false);
            if (!patchRes.Success)
                return (false, null, $"手机端修补脚本执行失败（退出码 {patchRes.ExitCode}）。");

            // Locate output image
            var findRes = await _runner.RunPipeAsync(
                "adb",
                $"{p}shell \"ls -t '{remoteDir}'/new-boot.img '{remoteDir}'/kernelsu_patched_*.img '{remoteDir}'/*patched*.img 2>/dev/null | head -n 1\"",
                timeoutMs: 6000,
                cancellationToken: ct).ConfigureAwait(false);

            var remoteOut = findRes.StdOut.Trim();
            if (string.IsNullOrWhiteSpace(remoteOut))
                return (false, null, "修补命令已完成，但未在临时目录找到输出镜像。");

            var baseName = Path.GetFileNameWithoutExtension(localImagePath);
            var tag = info.Kind.ToString().ToLowerInvariant();
            var localOut = Path.Combine(outputDir, $"{baseName}_{tag}_patched.img");
            if (File.Exists(localOut)) File.Delete(localOut);

            onLog($"[自动修补] 正在拉回修补镜像至电脑：{localOut}");
            var pullRes = await _runner.RunStreamingAsync("adb", $"{p}pull \"{remoteOut}\" \"{localOut}\"", isDangerous: false, ct).ConfigureAwait(false);
            if (!pullRes.Success || !File.Exists(localOut))
                return (false, null, $"拉回修补镜像失败：{pullRes.StdErr}");

            return (true, localOut, $"修补成功，已输出至：{localOut}");
        }
        finally
        {
            // Always clean up /data/local/tmp residue and local stage folder!
            try
            {
                await _runner.RunPipeAsync("adb", $"{p}shell \"rm -rf '{remoteDir}'\"", timeoutMs: 6000).ConfigureAwait(false);
            }
            catch { }
            try
            {
                if (Directory.Exists(localStage))
                    Directory.Delete(localStage, recursive: true);
            }
            catch { }
        }
    }

    private static string BuildApatchCommand(string remoteDir, string superKey)
    {
        var escapedKey = superKey.Replace("'", "'\\''");
        return $"cd '{remoteDir}' && ./magiskboot unpack boot.img && mv kernel kernel-b && ./kptools -p --image kernel-b --skey '{escapedKey}' --kpimg kpimg --out kernel && ./magiskboot repack boot.img new-boot.img";
    }

    private static void ExtractApkPayloads(string apkPath, PatchManagerKind kind, string stageDir)
    {
        using var zip = ZipFile.OpenRead(apkPath);
        void ExtractIfPresent(string entryPath, string outName, bool normalizeLf = false)
        {
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.Equals(entryPath, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return;
            var dst = Path.Combine(stageDir, outName);
            if (normalizeLf)
            {
                using var sr = new StreamReader(entry.Open());
                var text = sr.ReadToEnd().Replace("\r\n", "\n");
                File.WriteAllText(dst, text, new System.Text.UTF8Encoding(false));
            }
            else
            {
                entry.ExtractToFile(dst, overwrite: true);
            }
        }

        // Common arm64 magiskboot
        ExtractIfPresent("lib/arm64-v8a/libmagiskboot.so", "magiskboot");

        if (kind == PatchManagerKind.Magisk)
        {
            ExtractIfPresent("lib/arm64-v8a/libmagiskinit.so", "magiskinit");
            ExtractIfPresent("lib/arm64-v8a/libmagisk.so", "magisk");
            ExtractIfPresent("lib/arm64-v8a/libmagisk64.so", "magisk64");
            ExtractIfPresent("lib/arm64-v8a/libmagisk32.so", "magisk32");
            ExtractIfPresent("lib/arm64-v8a/libmagiskpolicy.so", "magiskpolicy");
            ExtractIfPresent("lib/arm64-v8a/libinit-ld.so", "init-ld");
            ExtractIfPresent("assets/boot_patch.sh", "boot_patch.sh", normalizeLf: true);
            ExtractIfPresent("assets/util_functions.sh", "util_functions.sh", normalizeLf: true);
            ExtractIfPresent("assets/stub.apk", "stub.apk");
        }
        else if (kind == PatchManagerKind.APatch)
        {
            ExtractIfPresent("lib/arm64-v8a/libkptools.so", "kptools");
            ExtractIfPresent("assets/kpimg", "kpimg");
            if (!File.Exists(Path.Combine(stageDir, "kpimg")))
                ExtractIfPresent("assets/kpimg-android", "kpimg");
        }
        else if (kind == PatchManagerKind.KernelSU)
        {
            ExtractIfPresent("lib/arm64-v8a/libksud.so", "ksud");
        }
    }

    public async Task<CommandResult> PushImageForDevicePatchAsync(string localImagePath, CancellationToken ct = default)
    {
        const string remoteDir = "/sdcard/Download/DroidBox";
        await _runner.RunPipeAsync("adb", $"shell mkdir -p {remoteDir}", timeoutMs: 5000, cancellationToken: ct).ConfigureAwait(false);
        var remotePath = $"{remoteDir}/{Path.GetFileName(localImagePath)}";
        return await _runner.RunStreamingAsync("adb", $"push \"{localImagePath}\" \"{remotePath}\"", isDangerous: false, ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, string? LocalPath, string Message)> PullLatestPatchedImageAsync(string localTempDir, CancellationToken ct = default)
    {
        Directory.CreateDirectory(localTempDir);
        var listRes = await _runner.RunPipeAsync(
            "adb",
            "shell \"ls -t /sdcard/Download/*patched*.img /sdcard/Download/DroidBox/*patched*.img 2>/dev/null | head -n 1\"",
            timeoutMs: 5000,
            cancellationToken: ct).ConfigureAwait(false);

        var remote = listRes.StdOut.Trim();
        if (string.IsNullOrWhiteSpace(remote))
            return (false, null, "未在设备 /sdcard/Download/ 下找到 *patched*.img 文件。");

        var localPath = Path.Combine(localTempDir, Path.GetFileName(remote));
        var pullRes = await _runner.RunStreamingAsync("adb", $"pull \"{remote}\" \"{localPath}\"", isDangerous: false, ct).ConfigureAwait(false);
        return pullRes.Success
            ? (true, localPath, $"已拉取修补镜像：{localPath}")
            : (false, null, $"拉取失败：{pullRes.StdErr}");
    }

    public Task<CommandResult> FlashPatchedImageAsync(string partitionName, string imagePath, SlotChoice slot, CancellationToken ct = default)
        => _flashService.FlashSinglePartitionAsync(partitionName, imagePath, slot, isDangerous: true, disableAvb: false, ct);
}
