using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DroidBox.Core;

/// <summary>
/// Windows ConPTY pseudo-console wrapper hosting cmd.exe inside the active platform-tools folder.
/// Because the underlying shell is cmd.exe, users can run `fastboot flash xxx` or `adb devices`
/// directly without PowerShell's `.\` prefix.
/// </summary>
public sealed class ConPtySession : IDisposable
{
    private IntPtr _hPseudoConsole = IntPtr.Zero;
    private SafeFileHandle? _inWrite;
    private SafeFileHandle? _outRead;
    private IntPtr _processHandle = IntPtr.Zero;
    private IntPtr _threadHandle = IntPtr.Zero;
    private IntPtr _attributeList = IntPtr.Zero;
    private CancellationTokenSource? _readCts;
    private bool _disposed;

    public event Action<string>? OutputReceived;
    public event Action? Exited;

    public bool IsRunning => _hPseudoConsole != IntPtr.Zero && !_disposed;

    public void Start(string workingDirectory, short cols = 100, short rows = 28, string? fallbackToolsDir = null)
    {
        if (IsRunning)
            return;

        if (!CreatePipe(out var inRead, out _inWrite, IntPtr.Zero, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (stdin) failed.");
        if (!CreatePipe(out _outRead, out var outWrite, IntPtr.Zero, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (stdout) failed.");

        var size = new COORD { X = cols, Y = rows };
        int hr = CreatePseudoConsole(size, inRead, outWrite, 0, out _hPseudoConsole);
        inRead.Dispose();
        outWrite.Dispose();
        if (hr != 0)
            throw new Win32Exception(hr, "CreatePseudoConsole failed (requires Windows 10 1809+).");

        var startupInfo = new STARTUPINFOEX();
        startupInfo.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();

        IntPtr lpSize = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref lpSize);
        _attributeList = Marshal.AllocHGlobal(lpSize);
        if (!InitializeProcThreadAttributeList(_attributeList, 1, 0, ref lpSize))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList failed.");

        if (!UpdateProcThreadAttribute(
                _attributeList,
                0,
                PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                _hPseudoConsole,
                (IntPtr)IntPtr.Size,
                IntPtr.Zero,
                IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute failed.");
        }

        startupInfo.lpAttributeList = _attributeList;

        // CreateProcess sets lpCurrentDirectory directly; chcp 65001 aligns cmd.exe output with UTF-8 reader.
        var safeDir = workingDirectory.Replace("\"", string.Empty);
        var pathParts = safeDir;
        if (!string.IsNullOrWhiteSpace(fallbackToolsDir) &&
            Directory.Exists(fallbackToolsDir) &&
            !string.Equals(workingDirectory, fallbackToolsDir, StringComparison.OrdinalIgnoreCase))
        {
            pathParts = $"{safeDir};{fallbackToolsDir.Replace("\"", string.Empty)}";
        }
        var cmdLine = new StringBuilder($"cmd.exe /K \"chcp 65001 >nul && set \"PATH={pathParts};%PATH%\"\"");
        bool created = CreateProcess(
            null,
            cmdLine,
            IntPtr.Zero,
            IntPtr.Zero,
            false,
            EXTENDED_STARTUPINFO_PRESENT,
            IntPtr.Zero,
            workingDirectory,
            ref startupInfo,
            out var pi);

        if (!created)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcess (cmd.exe) failed.");

        _processHandle = pi.hProcess;
        _threadHandle = pi.hThread;

        _readCts = new CancellationTokenSource();
        var token = _readCts.Token;
        _ = Task.Run(() => ReadLoop(token), token);
    }

    public void SendText(string text)
    {
        if (!IsRunning || _inWrite == null || _inWrite.IsInvalid)
            return;
        var bytes = Encoding.UTF8.GetBytes(text);
        WriteFile(_inWrite, bytes, (uint)bytes.Length, out _, IntPtr.Zero);
    }

    public void SendCtrlC() => SendText("\x03");

    public void Resize(short cols, short rows)
    {
        if (_hPseudoConsole != IntPtr.Zero)
            ResizePseudoConsole(_hPseudoConsole, new COORD { X = cols, Y = rows });
    }

    private void ReadLoop(CancellationToken ct)
    {
        var buffer = new byte[4096];
        while (!ct.IsCancellationRequested && _outRead != null && !_outRead.IsInvalid)
        {
            if (!ReadFile(_outRead, buffer, (uint)buffer.Length, out uint read, IntPtr.Zero) || read == 0)
                break;
            var text = Encoding.UTF8.GetString(buffer, 0, (int)read);
            OutputReceived?.Invoke(text);
        }
        Exited?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _readCts?.Cancel(); } catch { }
        _readCts?.Dispose();

        if (_hPseudoConsole != IntPtr.Zero)
        {
            ClosePseudoConsole(_hPseudoConsole);
            _hPseudoConsole = IntPtr.Zero;
        }
        if (_attributeList != IntPtr.Zero)
        {
            DeleteProcThreadAttributeList(_attributeList);
            Marshal.FreeHGlobal(_attributeList);
            _attributeList = IntPtr.Zero;
        }
        _inWrite?.Dispose();
        _outRead?.Dispose();

        if (_threadHandle != IntPtr.Zero) { CloseHandle(_threadHandle); _threadHandle = IntPtr.Zero; }
        if (_processHandle != IntPtr.Zero) { CloseHandle(_processHandle); _processHandle = IntPtr.Zero; }
    }

    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private static readonly IntPtr PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = new(0x00020016);

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD { public short X; public short Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, IntPtr lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(IntPtr hPC, COORD size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOEX lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle hFile, [Out] byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
