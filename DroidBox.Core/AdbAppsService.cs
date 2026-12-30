using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DroidBox.Core;

public sealed record AppMetaInfo(string PackageName, string Label, byte[]? IconPng);

public sealed record AppPackageInfo(
    string PackageName,
    string AppName,
    bool IsSystem,
    bool IsUpdatedSystem,
    bool IsDisabled,
    bool IsUninstalledForUser0)
{
    public string StatusBadge
    {
        get
        {
            var tags = new List<string>();
            if (IsUninstalledForUser0) tags.Add("已卸载(user0)");
            else if (IsDisabled) tags.Add("已冻结");
            else tags.Add("正常");
            if (IsUpdatedSystem) tags.Add("已更新系统");
            return string.Join(" · ", tags);
        }
    }
}

public sealed record ForegroundActivityInfo(string PackageName, string ActivityName, string RawLine);

public sealed class AdbAppsService
{
    private readonly CommandRunner _runner;

    public AdbAppsService(CommandRunner runner)
    {
        _runner = runner;
    }

    private static string Prefix(string? serial) =>
        string.IsNullOrWhiteSpace(serial) ? string.Empty : $"-s {serial} ";

    /// <summary>
    /// Lists either ONLY user apps (systemOnly=false) or ONLY system apps (systemOnly=true),
    /// reducing shell output size and speeding up tab switches.
    /// </summary>
    public async Task<List<AppPackageInfo>> ListPackagesAsync(string? serial, bool systemOnly, CancellationToken ct = default)
    {
        var p = Prefix(serial);
        var disabledSet = await QueryPackageSetAsync($"{p}shell pm list packages -d", ct).ConfigureAwait(false);
        var result = new List<AppPackageInfo>();

        if (!systemOnly)
        {
            var userSet = await QueryPackageSetAsync($"{p}shell pm list packages -3", ct).ConfigureAwait(false);
            foreach (var pkg in userSet)
            {
                result.Add(new AppPackageInfo(
                    pkg,
                    AppName: string.Empty,
                    IsSystem: false,
                    IsUpdatedSystem: false,
                    IsDisabled: disabledSet.Contains(pkg),
                    IsUninstalledForUser0: false));
            }
        }
        else
        {
            var sysSet = await QueryPackageSetAsync($"{p}shell pm list packages -s", ct).ConfigureAwait(false);
            var allWithUninstalled = await QueryPackageSetAsync($"{p}shell pm list packages -u -s", ct).ConfigureAwait(false);
            var updatedSysSet = await QueryUpdatedSystemSetAsync(p, sysSet, ct).ConfigureAwait(false);

            foreach (var pkg in allWithUninstalled.Union(sysSet, StringComparer.OrdinalIgnoreCase))
            {
                bool uninstalled = !sysSet.Contains(pkg);
                result.Add(new AppPackageInfo(
                    pkg,
                    AppName: string.Empty,
                    IsSystem: true,
                    IsUpdatedSystem: updatedSysSet.Contains(pkg),
                    IsDisabled: disabledSet.Contains(pkg),
                    IsUninstalledForUser0: uninstalled));
            }
        }

        return result.OrderBy(a => a.PackageName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public const string RemoteHelperPath = "/data/local/tmp/droidbox_helper.dex";

    /// <summary>
    /// Pushes the tiny 4.4 KB droidbox_helper.dex temporarily, extracts real app labels and
    /// 40x40 PNG icons via `app_process`, and removes the temp dex file immediately in finally.
    /// </summary>
    public async Task<Dictionary<string, AppMetaInfo>> FetchAppMetaViaHelperAsync(
        string? serial,
        string localHelperDexPath,
        bool systemOnly,
        Action<string>? onError = null,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, AppMetaInfo>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(localHelperDexPath))
        {
            onError?.Invoke($"未找到辅助组件：{localHelperDexPath}");
            return result;
        }

        var p = Prefix(serial);
        var mode = systemOnly ? "system" : "user";
        try
        {
            var pushRes = await _runner.RunPipeAsync("adb", $"{p}push \"{localHelperDexPath}\" {RemoteHelperPath}", timeoutMs: 8000, cancellationToken: ct).ConfigureAwait(false);
            if (!pushRes.Success)
            {
                onError?.Invoke($"推送 droidbox_helper.dex 失败：{pushRes.StdErr.Trim()}");
                return result;
            }

            var runRes = await _runner.RunPipeAsync(
                "adb",
                $"{p}shell CLASSPATH={RemoteHelperPath} app_process /system/bin DroidBoxHelper {mode}",
                timeoutMs: 30000,
                cancellationToken: ct).ConfigureAwait(false);

            if (!runRes.Success && string.IsNullOrWhiteSpace(runRes.StdOut))
            {
                onError?.Invoke($"读取应用图标/名称失败（退出码 {runRes.ExitCode}）：{runRes.StdErr.Trim()}");
                return result;
            }

            foreach (var raw in runRes.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (!line.StartsWith('{')) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var pkg = root.TryGetProperty("pkg", out var pe) ? pe.GetString() ?? "" : "";
                    var label = root.TryGetProperty("label", out var le) ? le.GetString() ?? "" : "";
                    var iconB64 = root.TryGetProperty("icon", out var ie) ? ie.GetString() ?? "" : "";
                    if (string.IsNullOrEmpty(pkg)) continue;

                    byte[]? iconBytes = null;
                    if (!string.IsNullOrEmpty(iconB64))
                    {
                        try { iconBytes = Convert.FromBase64String(iconB64); } catch { }
                    }
                    result[pkg] = new AppMetaInfo(pkg, label, iconBytes);
                }
                catch
                {
                }
            }
        }
        catch (Exception ex)
        {
            onError?.Invoke($"读取应用元数据异常：{ex.Message}");
        }
        finally
        {
            await CleanupHelperAsync(serial).ConfigureAwait(false);
        }
        return result;
    }

    public async Task CleanupHelperAsync(string? serial)
    {
        try
        {
            await _runner.RunPipeAsync("adb", $"{Prefix(serial)}shell rm -f {RemoteHelperPath}", timeoutMs: 3000).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async Task<ForegroundActivityInfo?> GetForegroundActivityAsync(string? serial, CancellationToken ct = default)
    {
        var p = Prefix(serial);
        var res = await _runner.RunPipeAsync("adb", $"{p}shell dumpsys activity activities", timeoutMs: 6000, cancellationToken: ct).ConfigureAwait(false);
        var m = Regex.Match(res.StdOut, @"(?:mResumedActivity|topResumedActivity|ResumedActivity)[:=].*?([a-zA-Z0-9._]+)/([a-zA-Z0-9._$]+)");
        if (m.Success)
            return new ForegroundActivityInfo(m.Groups[1].Value, m.Groups[2].Value, m.Value.Trim());

        var winRes = await _runner.RunPipeAsync("adb", $"{p}shell dumpsys window", timeoutMs: 5000, cancellationToken: ct).ConfigureAwait(false);
        var m2 = Regex.Match(winRes.StdOut, @"mCurrentFocus=.*?\s+([a-zA-Z0-9._]+)/([a-zA-Z0-9._$]+)");
        if (m2.Success)
            return new ForegroundActivityInfo(m2.Groups[1].Value, m2.Groups[2].Value, m2.Value.Trim());

        return null;
    }

    public Task<CommandResult> LaunchAppAsync(string? serial, string pkg, CancellationToken ct = default)
        => _runner.RunStreamingAsync("adb", $"{Prefix(serial)}shell monkey -p {pkg} -c android.intent.category.LAUNCHER 1", false, ct);

    public Task<CommandResult> ForceStopAsync(string? serial, string pkg, CancellationToken ct = default)
        => _runner.RunStreamingAsync("adb", $"{Prefix(serial)}shell am force-stop {pkg}", false, ct);

    public Task<CommandResult> DisableAsync(string? serial, string pkg, bool useRoot = false, CancellationToken ct = default)
        => useRoot
            ? _runner.RunAdbSuScriptAsync(serial, $"pm disable-user --user 0 {pkg}", isDangerous: false, ct)
            : _runner.RunStreamingAsync("adb", $"{Prefix(serial)}shell pm disable-user --user 0 {pkg}", false, ct);

    public Task<CommandResult> EnableAsync(string? serial, string pkg, bool useRoot = false, CancellationToken ct = default)
        => useRoot
            ? _runner.RunAdbSuScriptAsync(serial, $"pm enable {pkg}", isDangerous: false, ct)
            : _runner.RunStreamingAsync("adb", $"{Prefix(serial)}shell pm enable {pkg}", false, ct);

    public async Task<bool> IsSystemPackageAsync(string? serial, string pkg, CancellationToken ct = default)
    {
        var res = await _runner.RunPipeAsync("adb", $"{Prefix(serial)}shell pm list packages -s {pkg}", timeoutMs: 4000, cancellationToken: ct).ConfigureAwait(false);
        return res.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Any(line => string.Equals(line.Trim(), $"package:{pkg}", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Exports installed APK(s) for a package (including split APKs) to a local directory.
    /// </summary>
    public async Task<(bool Ok, int FileCount, string Message)> ExportApkAsync(
        string? serial,
        string pkg,
        string outputRootDir,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var p = Prefix(serial);
        var pathRes = await _runner.RunPipeAsync("adb", $"{p}shell pm path {pkg}", timeoutMs: 6000, cancellationToken: ct).ConfigureAwait(false);
        var paths = pathRes.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("package:", StringComparison.OrdinalIgnoreCase))
            .Select(l => l["package:".Length..].Trim())
            .Where(l => !string.IsNullOrEmpty(l))
            .ToList();

        if (paths.Count == 0)
            return (false, 0, $"未找到 {pkg} 的 APK 路径。");

        Directory.CreateDirectory(outputRootDir);
        bool isSplit = paths.Count > 1;
        string targetDir = isSplit ? Path.Combine(outputRootDir, pkg) : outputRootDir;
        Directory.CreateDirectory(targetDir);

        int okCount = 0;
        foreach (var remoteApk in paths)
        {
            if (ct.IsCancellationRequested) break;
            var fileName = isSplit ? Path.GetFileName(remoteApk) : $"{pkg}.apk";
            var localDst = Path.Combine(targetDir, fileName);
            log?.Invoke($"[导出 APK] {pkg}：{remoteApk} → {localDst}");
            var pull = await _runner.RunStreamingAsync("adb", $"{p}pull \"{remoteApk}\" \"{localDst}\"", isDangerous: false, ct).ConfigureAwait(false);
            if (pull.Success) okCount++;
        }

        return okCount > 0
            ? (true, okCount, $"已导出 {pkg}（{okCount}/{paths.Count} 个 APK）至 {targetDir}")
            : (false, 0, $"导出 {pkg} 失败。");
    }

    public Task<CommandResult> UninstallAsync(string? serial, string pkg, bool isSystem, bool useRoot = false, CancellationToken ct = default)
    {
        if (useRoot && isSystem)
            return _runner.RunAdbSuScriptAsync(serial, $"pm uninstall --user 0 {pkg}", isDangerous: false, ct);

        var args = isSystem
            ? $"{Prefix(serial)}shell pm uninstall --user 0 {pkg}"
            : $"{Prefix(serial)}uninstall {pkg}";
        return _runner.RunStreamingAsync("adb", args, isDangerous: false, ct);
    }

    /// <summary>
    /// Removes user-installed updates from an updated system app and restores the factory APK.
    /// </summary>
    public Task<CommandResult> UninstallUpdateAsync(string? serial, string pkg, bool useRoot = false, CancellationToken ct = default)
        => useRoot
            ? _runner.RunAdbSuScriptAsync(serial, $"pm uninstall {pkg}", isDangerous: false, ct)
            : _runner.RunStreamingAsync("adb", $"{Prefix(serial)}shell pm uninstall {pkg}", isDangerous: false, ct);

    public Task<CommandResult> ReinstallExistingAsync(string? serial, string pkg, bool useRoot = false, CancellationToken ct = default)
        => useRoot
            ? _runner.RunAdbSuScriptAsync(serial, $"cmd package install-existing {pkg}", isDangerous: false, ct)
            : _runner.RunStreamingAsync("adb", $"{Prefix(serial)}shell cmd package install-existing {pkg}", false, ct);

    /// <summary>
    /// Detects official ColorOS / RealmeUI / OxygenOS ROMs (NOT custom ROMs like crDroid/LineageOS
    /// running on OnePlus hardware, which leave ro.build.version.oplusrom empty).
    /// </summary>
    public async Task<bool> IsColorOsDeviceAsync(string? serial, CancellationToken ct = default)
    {
        var p = Prefix(serial);
        var res = await _runner.RunPipeAsync("adb", $"{p}shell getprop ro.build.version.oplusrom", timeoutMs: 4000, cancellationToken: ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(res.StdOut))
            return true;

        var opRes = await _runner.RunPipeAsync("adb", $"{p}shell getprop ro.build.version.opporom", timeoutMs: 4000, cancellationToken: ct).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(opRes.StdOut);
    }

    /// <summary>
    /// Pushes an APK to /sdcard/Download/, triggers MediaScanner, and opens DocumentsUI
    /// directly inside Download (fresh restart via -S so it never stays at storage root).
    /// </summary>
    public async Task<CommandResult> PushToDownloadAndOpenFileManagerAsync(
        string? serial,
        string apkPath,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var p = Prefix(serial);
        var fileName = Path.GetFileName(apkPath);
        var remotePath = $"/sdcard/Download/{fileName}";
        log?.Invoke($"[安装引导] 正在推送 {fileName} 至手机 /sdcard/Download/...");

        var pushRes = await _runner.RunStreamingAsync("adb", $"{p}push \"{apkPath}\" \"{remotePath}\"", false, ct).ConfigureAwait(false);
        if (!pushRes.Success)
            return pushRes;

        // Escape single quotes safely for Android /system/bin/sh.
        var escapedUri = $"file://{remotePath}".Replace("'", "'\\''", StringComparison.Ordinal);
        await _runner.RunPipeAsync(
            "adb",
            $"{p}shell am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d '{escapedUri}'",
            timeoutMs: 4000,
            cancellationToken: CancellationToken.None).ConfigureAwait(false);

        const string downloadUri = "content://com.android.externalstorage.documents/document/primary%3ADownload";
        var docCheck = await _runner.RunPipeAsync("adb", $"{p}shell pm list packages com.android.documentsui", timeoutMs: 3000, cancellationToken: ct).ConfigureAwait(false);
        var pkgArg = docCheck.StdOut.Contains("com.android.documentsui", StringComparison.OrdinalIgnoreCase)
            ? "-p com.android.documentsui "
            : string.Empty;

        log?.Invoke($"[安装引导] 正在拉起 {(pkgArg.Length > 0 ? "DocumentsUI" : "系统文件管理")} 并定位至 Download...");
        await _runner.RunPipeAsync("adb", $"{p}shell am start -S {pkgArg}-a android.intent.action.VIEW -d {downloadUri} -t vnd.android.document/directory", timeoutMs: 5000, cancellationToken: ct).ConfigureAwait(false);

        return new CommandResult(0, $"已推送至 {remotePath} 并打开 Download 目录。", string.Empty, false);
    }

    /// <summary>
    /// Maps common adb install error tokens to concise Chinese explanations.
    /// </summary>
    public static string? ExplainInstallError(string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput)) return null;
        if (rawOutput.Contains("INSTALL_FAILED_VERSION_DOWNGRADE", StringComparison.OrdinalIgnoreCase))
            return "安装包版本低于手机当前已安装版本（需先卸载或使用降级选项）。";
        if (rawOutput.Contains("INSTALL_FAILED_USER_RESTRICTED", StringComparison.OrdinalIgnoreCase))
            return "被手机系统限制安装（请检查开发者选项「USB 安装」或使用 Root 安装）。";
        if (rawOutput.Contains("INSTALL_FAILED_INSUFFICIENT_STORAGE", StringComparison.OrdinalIgnoreCase))
            return "手机存储空间不足。";
        if (rawOutput.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase))
            return "签名与已安装应用不一致（需先卸载旧版本再安装）。";
        if (rawOutput.Contains("INSTALL_FAILED_NO_MATCHING_ABIS", StringComparison.OrdinalIgnoreCase))
            return "安装包 CPU 架构 (ABI) 与当前设备不兼容。";
        if (rawOutput.Contains("INSTALL_FAILED_OLDER_SDK", StringComparison.OrdinalIgnoreCase))
            return "安装包所需 Android 版本高于当前系统版本。";
        if (rawOutput.Contains("INSTALL_FAILED_TEST_ONLY", StringComparison.OrdinalIgnoreCase))
            return "该包为测试版 APK（需加 -t 参数安装）。";
        if (rawOutput.Contains("INSTALL_PARSE_FAILED_NOT_APK", StringComparison.OrdinalIgnoreCase) ||
            rawOutput.Contains("INSTALL_PARSE_FAILED_UNEXPECTED_EXCEPTION", StringComparison.OrdinalIgnoreCase))
            return "APK 文件损坏或解析失败。";
        return null;
    }

    public async Task<CommandResult> InstallApkViaSuAsync(string? serial, string apkPath, CancellationToken ct = default)
    {
        var remoteTmp = $"/data/local/tmp/droidbox_{Guid.NewGuid():N}.apk";
        var p = Prefix(serial);
        var pushRes = await _runner.RunStreamingAsync("adb", $"{p}push \"{apkPath}\" \"{remoteTmp}\"", false, ct).ConfigureAwait(false);
        if (!pushRes.Success) return pushRes;
        try
        {
            return await _runner.RunAdbSuScriptAsync(serial, $"pm install -r -t \"{remoteTmp}\"", false, ct).ConfigureAwait(false);
        }
        finally
        {
            await _runner.RunPipeAsync("adb", $"{p}shell rm -f \"{remoteTmp}\"", timeoutMs: 4000, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<CommandResult> InstallApkOrApksAsync(string? serial, string filePath, string tempDir, CancellationToken ct = default)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext == ".apks" || ext == ".xapk" || ext == ".apkm")
        {
            var extractDir = Path.Combine(tempDir, "apks_" + Path.GetFileNameWithoutExtension(filePath));
            if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
            Directory.CreateDirectory(extractDir);
            ZipFile.ExtractToDirectory(filePath, extractDir);

            var apks = Directory.EnumerateFiles(extractDir, "*.apk", SearchOption.AllDirectories)
                .Select(f => $"\"{f}\"")
                .ToList();
            if (apks.Count == 0)
                return new CommandResult(-1, string.Empty, "压缩包内未找到任何 .apk 文件。", false);

            try
            {
                return await _runner.RunStreamingAsync("adb", $"{Prefix(serial)}install-multiple -r {string.Join(" ", apks)}", false, ct).ConfigureAwait(false);
            }
            finally
            {
                try { Directory.Delete(extractDir, true); } catch { }
            }
        }

        return await _runner.RunStreamingAsync("adb", $"{Prefix(serial)}install -r \"{filePath}\"", false, ct).ConfigureAwait(false);
    }

    private async Task<HashSet<string>> QueryPackageSetAsync(string args, CancellationToken ct)
    {
        var res = await _runner.RunPipeAsync("adb", args, timeoutMs: 8000, cancellationToken: ct).ConfigureAwait(false);
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in res.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.StartsWith("package:", StringComparison.OrdinalIgnoreCase))
                set.Add(line["package:".Length..].Trim());
        }
        return set;
    }

    private async Task<HashSet<string>> QueryUpdatedSystemSetAsync(string prefix, HashSet<string> sysSet, CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var res = await _runner.RunPipeAsync("adb", $"{prefix}shell pm list packages -f -s", timeoutMs: 8000, cancellationToken: ct).ConfigureAwait(false);
        foreach (var raw in res.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (!line.StartsWith("package:/data/app/", StringComparison.OrdinalIgnoreCase)) continue;
            int eq = line.LastIndexOf('=');
            if (eq > 0 && eq < line.Length - 1)
            {
                var pkg = line[(eq + 1)..].Trim();
                if (sysSet.Contains(pkg))
                    set.Add(pkg);
            }
        }
        return set;
    }
}
