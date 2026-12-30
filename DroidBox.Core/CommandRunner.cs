using System.Diagnostics;
using System.Text;

namespace DroidBox.Core;

public sealed record CommandResult(int ExitCode, string StdOut, string StdErr, bool Cancelled)
{
    public bool Success => !Cancelled && ExitCode == 0;
}

public sealed record CommandTaskState(
    bool IsRunning,
    bool IsDangerous,
    string DisplayCommand,
    double? ProgressPercent);

/// <summary>
/// Unified command execution engine for DroidBox.
/// All adb/fastboot/system commands share active platform-tools resolution,
/// environment variables, process tracking, graceful termination, and status callbacks.
///
/// Output modes:
///   1. Pipe silent mode (RunPipeAsync): clean stdout/stderr for structured parsing.
///   2. Streaming mode (RunStreamingAsync): real-time line/chunk output for the global status panel.
///   (Interactive shell uses ConPtySession running cmd.exe in the same active platform-tools dir.)
/// </summary>
public sealed class CommandRunner
{
    private readonly AppPaths _paths;
    private readonly Func<AppConfig> _configProvider;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _fastbootGate = new(1, 1);
    private readonly SemaphoreSlim _adbGate = new(1, 1);
    private Process? _activeProcess;
    private CancellationTokenSource? _activeCts;
    private bool _activeDangerous;
    private string _activeDisplayCommand = string.Empty;

    public event Action<string>? OutputReceived;
    public event Action<CommandTaskState>? StateChanged;

    public bool IsRunning
    {
        get { lock (_gate) return _activeProcess != null; }
    }

    public bool IsDangerousRunning
    {
        get { lock (_gate) return _activeProcess != null && _activeDangerous; }
    }

    public string ActiveDisplayCommand
    {
        get { lock (_gate) return _activeDisplayCommand; }
    }

    public CommandRunner(AppPaths paths, Func<AppConfig> configProvider)
    {
        _paths = paths;
        _configProvider = configProvider;
    }

    public string ActivePlatformToolsDir => _paths.ResolveActivePlatformToolsDir(_configProvider());

    public string ResolveExecutable(string toolName)
    {
        var exeName = toolName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? toolName : $"{toolName}.exe";
        var activeCandidate = Path.Combine(ActivePlatformToolsDir, exeName);
        if (File.Exists(activeCandidate))
            return activeCandidate;

        // Fall back to built-in official PlatformTools when custom vendor directory only ships adb OR fastboot.
        var officialDir = _paths.OfficialPlatformToolsDir;
        if (!string.Equals(ActivePlatformToolsDir, officialDir, StringComparison.OrdinalIgnoreCase))
        {
            var officialCandidate = Path.Combine(officialDir, exeName);
            if (File.Exists(officialCandidate))
                return officialCandidate;
        }

        return exeName;
    }

    public string GetToolFallbackNotice()
    {
        var active = ActivePlatformToolsDir;
        var official = _paths.OfficialPlatformToolsDir;
        if (string.Equals(active, official, StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        bool hasAdb = File.Exists(Path.Combine(active, "adb.exe"));
        bool hasFb = File.Exists(Path.Combine(active, "fastboot.exe"));
        var notices = new List<string>();
        if (!hasAdb && File.Exists(Path.Combine(official, "adb.exe")))
            notices.Add("adb.exe 已自动回退至内置 PlatformTools");
        if (!hasFb && File.Exists(Path.Combine(official, "fastboot.exe")))
            notices.Add("fastboot.exe 已自动回退至内置 PlatformTools");
        return string.Join("；", notices);
    }

    private ProcessStartInfo BuildStartInfo(string fileName, string arguments)
    {
        var toolsDir = ActivePlatformToolsDir;
        var officialDir = _paths.OfficialPlatformToolsDir;
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = Directory.Exists(toolsDir) ? toolsDir : _paths.BaseDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var prefix = new List<string>();
        if (Directory.Exists(toolsDir)) prefix.Add(toolsDir);
        if (Directory.Exists(officialDir) && !string.Equals(toolsDir, officialDir, StringComparison.OrdinalIgnoreCase))
            prefix.Add(officialDir);
        if (prefix.Count > 0)
            psi.Environment["PATH"] = $"{string.Join(';', prefix)};{currentPath}";

        return psi;
    }

    /// <summary>
    /// Mode 1: Silent Pipe execution for background structured parsing (overview, app list, file list, chmod).
    /// </summary>
    /// <summary>
    /// Starts the adb server daemon cleanly WITHOUT redirecting stdio handles,
    /// so the forked `adb fork-server server` never inherits pipes or gets killed on client timeout.
    /// </summary>
    public async Task EnsureAdbServerStartedAsync(int timeoutMs = 15000, CancellationToken ct = default)
    {
        await _adbGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var exe = ResolveExecutable("adb");
            var toolsDir = ActivePlatformToolsDir;
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "start-server",
                WorkingDirectory = Directory.Exists(toolsDir) ? toolsDir : _paths.BaseDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                RedirectStandardInput = false
            };

            using var proc = Process.Start(psi);
            if (proc == null) return;

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeoutMs);
            try
            {
                await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Do NOT kill process tree — leave the daemon alive to finish binding 5037.
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: false); } catch { }
            }
        }
        catch
        {
        }
        finally
        {
            _adbGate.Release();
        }
    }

    public async Task<CommandResult> RunPipeAsync(
        string tool,
        string arguments,
        int timeoutMs = 15000,
        CancellationToken cancellationToken = default)
    {
        bool isFastboot = tool.Equals("fastboot", StringComparison.OrdinalIgnoreCase);
        bool isAdb = tool.Equals("adb", StringComparison.OrdinalIgnoreCase);
        if (isFastboot)
            await _fastbootGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        else if (isAdb)
            await _adbGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunPipeCoreAsync(tool, arguments, timeoutMs, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (isFastboot)
                _fastbootGate.Release();
            else if (isAdb)
                _adbGate.Release();
        }
    }

    private async Task<CommandResult> RunPipeCoreAsync(
        string tool,
        string arguments,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var exe = ResolveExecutable(tool);
        var psi = BuildStartInfo(exe, arguments);
        using var proc = new Process { StartInfo = psi };

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeoutMs > 0)
            linked.CancelAfter(timeoutMs);

        try
        {
            if (!proc.Start())
                return new CommandResult(-1, string.Empty, "无法启动进程", false);

            // Read stdout/stderr streams to EOF in parallel so large bursts (e.g. app icon JSON) are never truncated.
            var outTask = proc.StandardOutput.ReadToEndAsync(linked.Token);
            var errTask = proc.StandardError.ReadToEndAsync(linked.Token);
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            var stdOut = await outTask.ConfigureAwait(false);
            var stdErr = await errTask.ConfigureAwait(false);
            return new CommandResult(proc.ExitCode, stdOut, stdErr, false);
        }
        catch (OperationCanceledException)
        {
            // Never kill entireProcessTree for short pipe probes, so adb fork-server is not killed mid-startup.
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: false); } catch { }
            return new CommandResult(-1, string.Empty, "命令执行超时或已取消", true);
        }
        catch (Exception ex)
        {
            return new CommandResult(-1, string.Empty, ex.Message, false);
        }
    }

    /// <summary>
    /// Mode 2: Streaming execution hooked to the global status panel with live output and cancel support.
    /// </summary>
    public async Task<CommandResult> RunStreamingAsync(
        string tool,
        string arguments,
        bool isDangerous = false,
        CancellationToken cancellationToken = default,
        Action<string>? onLine = null)
    {
        var exe = ResolveExecutable(tool);
        var display = $"{Path.GetFileName(exe)} {arguments}".Trim();
        var psi = BuildStartInfo(exe, arguments);
        var stdOut = new StringBuilder();
        var stdErr = new StringBuilder();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        using var proc = new Process { StartInfo = psi };

        lock (_gate)
        {
            if (_activeProcess != null)
                return new CommandResult(-1, string.Empty, "当前已有正在执行的任务，请等待完成或先终止。", false);
            _activeProcess = proc;
            _activeCts = cts;
            _activeDangerous = isDangerous;
            _activeDisplayCommand = display;
        }

        EmitState(new CommandTaskState(true, isDangerous, display, null));
        EmitOutput($"> {display}");

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            stdOut.AppendLine(e.Data);
            EmitOutput(e.Data);
            onLine?.Invoke(e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            stdErr.AppendLine(e.Data);
            EmitOutput(e.Data);
            onLine?.Invoke(e.Data);
        };

        try
        {
            if (!proc.Start())
            {
                EmitOutput("[错误] 无法启动命令进程");
                return new CommandResult(-1, string.Empty, "无法启动命令进程", false);
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            EmitOutput($"[完成] 退出码：{proc.ExitCode}");
            return new CommandResult(proc.ExitCode, stdOut.ToString(), stdErr.ToString(), false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(proc);
            EmitOutput("[已终止] 用户已取消当前命令。");
            return new CommandResult(-1, stdOut.ToString(), stdErr.ToString(), true);
        }
        catch (Exception ex)
        {
            EmitOutput($"[异常] {ex.Message}");
            return new CommandResult(-1, stdOut.ToString(), ex.Message, false);
        }
        finally
        {
            lock (_gate)
            {
                _activeProcess = null;
                _activeCts = null;
                _activeDangerous = false;
                _activeDisplayCommand = string.Empty;
            }
            cts.Dispose();
            EmitState(new CommandTaskState(false, false, string.Empty, null));
        }
    }

    /// <summary>
    /// Executes shell script commands directly through `adb [-s serial] shell su` stdin.
    /// Avoids all `su -c` Windows/Android double-quoting and semicolon splitting bugs.
    /// </summary>
    public async Task<CommandResult> RunAdbSuScriptAsync(
        string? serial,
        string script,
        bool isDangerous = false,
        CancellationToken cancellationToken = default)
    {
        var prefix = string.IsNullOrWhiteSpace(serial) ? string.Empty : $"-s {serial} ";
        var arguments = $"{prefix}shell su";
        var exe = ResolveExecutable("adb");
        var display = $"adb {arguments}  [script]";
        var psi = BuildStartInfo(exe, arguments);
        var stdOut = new StringBuilder();
        var stdErr = new StringBuilder();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        using var proc = new Process { StartInfo = psi };

        lock (_gate)
        {
            if (_activeProcess != null)
                return new CommandResult(-1, string.Empty, "当前已有正在执行的任务，请等待完成或先终止。", false);
            _activeProcess = proc;
            _activeCts = cts;
            _activeDangerous = isDangerous;
            _activeDisplayCommand = display;
        }

        EmitState(new CommandTaskState(true, isDangerous, display, null));
        EmitOutput($"> {display}");

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            stdOut.AppendLine(e.Data);
            EmitOutput(e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            stdErr.AppendLine(e.Data);
            EmitOutput(e.Data);
        };

        try
        {
            if (!proc.Start())
                return new CommandResult(-1, string.Empty, "无法启动 adb su 进程", false);

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            var normalized = script.Replace("\r\n", "\n").TrimEnd() + "\nexit $?\n";
            await proc.StandardInput.WriteAsync(normalized).ConfigureAwait(false);
            await proc.StandardInput.FlushAsync().ConfigureAwait(false);
            proc.StandardInput.Close();

            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            EmitOutput($"[完成] 退出码：{proc.ExitCode}");
            return new CommandResult(proc.ExitCode, stdOut.ToString(), stdErr.ToString(), false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(proc);
            EmitOutput("[已终止] 用户已取消当前命令。");
            return new CommandResult(-1, stdOut.ToString(), stdErr.ToString(), true);
        }
        catch (Exception ex)
        {
            EmitOutput($"[异常] {ex.Message}");
            return new CommandResult(-1, stdOut.ToString(), ex.Message, false);
        }
        finally
        {
            lock (_gate)
            {
                _activeProcess = null;
                _activeCts = null;
                _activeDangerous = false;
                _activeDisplayCommand = string.Empty;
            }
            cts.Dispose();
            EmitState(new CommandTaskState(false, false, string.Empty, null));
        }
    }

    public void CancelActiveTask()
    {
        CancellationTokenSource? cts;
        Process? proc;
        lock (_gate)
        {
            cts = _activeCts;
            proc = _activeProcess;
        }
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
        if (proc != null)
        {
            TryKillProcessTree(proc);
        }
    }

    public Task<CommandResult> KillAdbServerAsync() => RunPipeAsync("adb", "kill-server", timeoutMs: 5000);

    private void EmitOutput(string line) => OutputReceived?.Invoke(line);

    private void EmitState(CommandTaskState state) => StateChanged?.Invoke(state);

    private static void TryKillProcessTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Process may already have exited.
        }
    }
}
