using System.Text.RegularExpressions;

namespace DroidBox.Core;

public sealed record RemoteFileItem(
    string Name,
    string FullPath,
    bool IsDirectory,
    string Permissions,
    string SizeText,
    string ModifiedText)
{
    public string TypeText => IsDirectory ? "文件夹" : "文件";
}

public sealed class AdbFilesService
{
    private readonly CommandRunner _runner;

    public AdbFilesService(CommandRunner runner)
    {
        _runner = runner;
    }

    private static string Prefix(string? serial) =>
        string.IsNullOrWhiteSpace(serial) ? string.Empty : $"-s {serial} ";

    /// <summary>
    /// POSIX single-quote escaping so spaces and special characters survive `adb shell` argument joining.
    /// </summary>
    private static string ShellQuote(string value) =>
        "'" + value.Replace("'", "'\"'\"'") + "'";

    public static string NormalizeRemotePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/sdcard";
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.Contains("//", StringComparison.Ordinal))
            normalized = normalized.Replace("//", "/", StringComparison.Ordinal);
        if (!normalized.StartsWith('/'))
            normalized = "/" + normalized;
        if (normalized.Length > 1)
            normalized = normalized.TrimEnd('/');
        return normalized;
    }

    public static string CombineRemotePath(string dir, string name)
    {
        var baseDir = NormalizeRemotePath(dir);
        var cleanName = name.Trim().TrimStart('/');
        if (baseDir == "/") return "/" + cleanName;
        return baseDir + "/" + cleanName;
    }

    public static string GetParentRemotePath(string dir)
    {
        var trimmed = NormalizeRemotePath(dir);
        if (trimmed == "/") return "/";
        int idx = trimmed.LastIndexOf('/');
        return idx <= 0 ? "/" : trimmed[..idx];
    }

    public async Task<(List<RemoteFileItem> Items, string ErrorMessage)> ListDirectoryWithStatusAsync(
        string? serial,
        string remoteDir,
        bool useSu,
        CancellationToken ct = default)
    {
        var normalized = NormalizeRemotePath(remoteDir);
        // Trailing slash dereferences symlinks (e.g. /sdcard -> /storage/self/primary) so toybox lists contents.
        var lsTarget = normalized == "/" ? "/" : normalized + "/";
        var cmd = $"ls -la {ShellQuote(lsTarget)}";
        CommandResult res;
        if (useSu)
        {
            res = await _runner.RunAdbSuScriptAsync(serial, cmd, isDangerous: false, ct).ConfigureAwait(false);
        }
        else
        {
            res = await _runner.RunPipeAsync("adb", $"{Prefix(serial)}shell {cmd}", timeoutMs: 7000, cancellationToken: ct).ConfigureAwait(false);
        }

        var items = new List<RemoteFileItem>();
        // Flexible toybox `ls -la` matcher (handles regular files, dirs, symlinks, and block/char `major, minor`).
        var regex = new Regex(@"^([dlcbps\-][rwxstST\-]{9})\s+\d+\s+\S+\s+\S+\s+(?:\d+,\s*\d+|\d*)\s*(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2})\s+(.+)$");
        foreach (var raw in res.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.StartsWith("total ", StringComparison.OrdinalIgnoreCase)) continue;
            var m = regex.Match(line);
            if (!m.Success) continue;

            var perms = m.Groups[1].Value;
            var date = m.Groups[2].Value;
            var namePart = m.Groups[3].Value.Trim();

            if (namePart == "." || namePart == "..") continue;
            bool isDir = perms.StartsWith('d');
            if (perms.StartsWith('l'))
            {
                int arrow = namePart.IndexOf(" -> ", StringComparison.Ordinal);
                if (arrow > 0) namePart = namePart[..arrow].Trim();
                isDir = true;
            }

            // Safety guard: never allow an echoed absolute path (e.g. "/sdcard") to become "/sdcard/sdcard".
            if (namePart.StartsWith('/')) continue;

            string sizeDisplay = "-";
            if (!isDir)
            {
                var sm = Regex.Match(line, @"^\S+\s+\d+\s+\S+\s+\S+\s+(\d+)\s+\d{4}-\d{2}-\d{2}");
                if (sm.Success && long.TryParse(sm.Groups[1].Value, out var bytes))
                    sizeDisplay = TempCleaner.FormatBytes(bytes);
            }

            items.Add(new RemoteFileItem(namePart, CombineRemotePath(normalized, namePart), isDir, perms, sizeDisplay, date));
        }

        var error = !res.Success ? (string.IsNullOrWhiteSpace(res.StdErr) ? res.StdOut.Trim() : res.StdErr.Trim()) : string.Empty;
        var sorted = items.OrderByDescending(i => i.IsDirectory).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return (sorted, error);
    }

    public async Task<List<RemoteFileItem>> ListDirectoryAsync(string? serial, string remoteDir, bool useSu, CancellationToken ct = default)
        => (await ListDirectoryWithStatusAsync(serial, remoteDir, useSu, ct).ConfigureAwait(false)).Items;

    public Task<CommandResult> PushAsync(string? serial, string localPath, string remoteDir, CancellationToken ct = default, Action<string>? onLine = null)
        => _runner.RunStreamingAsync("adb", $"{Prefix(serial)}push \"{localPath}\" \"{remoteDir}\"", false, ct, onLine);

    public Task<CommandResult> PullAsync(string? serial, string remotePath, string localDest, CancellationToken ct = default, Action<string>? onLine = null)
        => _runner.RunStreamingAsync("adb", $"{Prefix(serial)}pull \"{remotePath}\" \"{localDest}\"", false, ct, onLine);

    public async Task<long?> GetRemoteSizeBytesAsync(string? serial, string remotePath, bool useSu, CancellationToken ct = default)
    {
        var cmd = $"du -sk {ShellQuote(remotePath)} 2>/dev/null";
        CommandResult res = useSu
            ? await _runner.RunAdbSuScriptAsync(serial, cmd, isDangerous: false, ct).ConfigureAwait(false)
            : await _runner.RunPipeAsync("adb", $"{Prefix(serial)}shell {cmd}", timeoutMs: 12000, cancellationToken: ct).ConfigureAwait(false);

        if (!res.Success || string.IsNullOrWhiteSpace(res.StdOut))
            return null;

        var firstToken = res.StdOut.Trim().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (long.TryParse(firstToken, out var kb) && kb >= 0)
            return kb * 1024L;
        return null;
    }

    public Task<CommandResult> MakeDirectoryAsync(string? serial, string remotePath, bool useSu, CancellationToken ct = default)
        => ExecShellAsync(serial, $"mkdir -p {ShellQuote(remotePath)}", useSu, ct);

    public Task<CommandResult> DeleteAsync(string? serial, string remotePath, bool useSu, CancellationToken ct = default)
        => ExecShellAsync(serial, $"rm -rf {ShellQuote(remotePath)}", useSu, ct);

    public Task<CommandResult> RenameOrMoveAsync(string? serial, string srcPath, string dstPath, bool useSu, CancellationToken ct = default)
        => ExecShellAsync(serial, $"mv {ShellQuote(srcPath)} {ShellQuote(dstPath)}", useSu, ct);

    public Task<CommandResult> CopyAsync(string? serial, string srcPath, string dstPath, bool useSu, CancellationToken ct = default)
        => ExecShellAsync(serial, $"cp -r {ShellQuote(srcPath)} {ShellQuote(dstPath)}", useSu, ct);

    public Task<CommandResult> ChmodAsync(string? serial, string remotePath, string octalMode, bool recursive, bool useSu, CancellationToken ct = default)
    {
        var rFlag = recursive ? "-R " : string.Empty;
        return ExecShellAsync(serial, $"chmod {rFlag}{octalMode} {ShellQuote(remotePath)}", useSu, ct);
    }

    private Task<CommandResult> ExecShellAsync(string? serial, string cmd, bool useSu, CancellationToken ct)
    {
        if (useSu)
            return _runner.RunAdbSuScriptAsync(serial, cmd, isDangerous: false, ct);
        return _runner.RunStreamingAsync("adb", $"{Prefix(serial)}shell {cmd}", false, ct);
    }

    public static string PermissionsToOctal(string perms)
    {
        if (perms.Length < 10) return "0644";
        int Calc(char r, char w, char x) => (r == 'r' ? 4 : 0) + (w == 'w' ? 2 : 0) + (x is 'x' or 's' or 't' ? 1 : 0);
        int o = Calc(perms[1], perms[2], perms[3]);
        int g = Calc(perms[4], perms[5], perms[6]);
        int t = Calc(perms[7], perms[8], perms[9]);
        return $"0{o}{g}{t}";
    }
}
