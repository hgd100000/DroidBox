using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

internal static class DroidBoxLauncher
{
    private const int ExitCodeFrameworkMissing = unchecked((int)0x80008096); // -2147450730
    private const int ExitCodeRuntimeNotFound = unchecked((int)0x80008083);  // -2147450749

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private const uint MB_OK = 0x00000000;
    private const uint MB_ICONERROR = 0x00000010;

    [STAThread]
    private static int Main(string[] args)
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
        string appExe = Path.Combine(baseDir, "app", "DroidBox.exe");
        string runtimeDir = Path.Combine(baseDir, "runtime");

        if (!File.Exists(appExe))
        {
            // Also allow sitting in the same folder as DroidBox.app.exe if someone repackaged it.
            string altExe = Path.Combine(baseDir, "DroidBox.app.exe");
            if (File.Exists(altExe))
            {
                appExe = altExe;
            }
            else
            {
                ShowError("未找到主程序：\n" + appExe + "\n\n请确认已完整解压压缩包。");
                return 1;
            }
        }

        bool forcePortable = false;
        List<string> forwardedArgs = new List<string>();
        if (args != null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--portable-runtime", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "--local-runtime", StringComparison.OrdinalIgnoreCase))
                {
                    forcePortable = true;
                }
                else
                {
                    forwardedArgs.Add(a);
                }
            }
        }

        string argString = BuildArguments(forwardedArgs);
        bool hasBundledRuntime = HasNet10DesktopRuntime(runtimeDir);
        bool hasSystemRuntime = !forcePortable && HasSystemNet10DesktopRuntime();

        if (forcePortable)
        {
            if (!hasBundledRuntime)
            {
                ShowError("已指定使用便携运行时（--portable-runtime），但未找到：\n" + runtimeDir);
                return 1;
            }
            return StartApp(appExe, baseDir, argString, runtimeDir, false) ? 0 : 1;
        }

        if (hasSystemRuntime)
        {
            Process proc = StartAppProcess(appExe, baseDir, argString, null);
            if (proc == null)
            {
                if (hasBundledRuntime)
                {
                    return StartApp(appExe, baseDir, argString, runtimeDir, false) ? 0 : 1;
                }
                ShowError("启动失败，请确认系统已安装 .NET 10 Desktop Runtime (x64)。");
                return 1;
            }

            // Watch briefly: if apphost immediately exits with missing-framework error, fall back to bundled runtime.
            if (hasBundledRuntime && proc.WaitForExit(1500))
            {
                int code = proc.ExitCode;
                if (code == ExitCodeFrameworkMissing || code == ExitCodeRuntimeNotFound)
                {
                    return StartApp(appExe, baseDir, argString, runtimeDir, false) ? 0 : 1;
                }
            }
            return 0;
        }

        if (hasBundledRuntime)
        {
            return StartApp(appExe, baseDir, argString, runtimeDir, false) ? 0 : 1;
        }

        ShowError("未检测到系统 .NET 10 Desktop Runtime (x64)，且程序目录下未找到内置 runtime\\ 文件夹。\n\n请安装 .NET 10 Desktop Runtime 或下载完整版压缩包。");
        return 1;
    }

    private static bool HasSystemNet10DesktopRuntime()
    {
        string envRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(envRoot) && HasNet10DesktopRuntime(envRoot))
        {
            return true;
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(programFiles))
        {
            string defaultRoot = Path.Combine(programFiles, "dotnet");
            if (HasNet10DesktopRuntime(defaultRoot))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasNet10DesktopRuntime(string dotnetRoot)
    {
        if (string.IsNullOrEmpty(dotnetRoot) || !Directory.Exists(dotnetRoot))
        {
            return false;
        }

        string fxrDir = Path.Combine(dotnetRoot, "host", "fxr");
        string desktopDir = Path.Combine(dotnetRoot, "shared", "Microsoft.WindowsDesktop.App");
        string coreDir = Path.Combine(dotnetRoot, "shared", "Microsoft.NETCore.App");

        if (!Directory.Exists(fxrDir) || !Directory.Exists(desktopDir) || !Directory.Exists(coreDir))
        {
            return false;
        }

        return HasVersion10Folder(desktopDir) && HasVersion10Folder(coreDir);
    }

    private static bool HasVersion10Folder(string sharedDir)
    {
        try
        {
            string[] dirs = Directory.GetDirectories(sharedDir, "10.*");
            return dirs != null && dirs.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool StartApp(string appExe, string workDir, string args, string dotnetRoot, bool showErr)
    {
        Process proc = StartAppProcess(appExe, workDir, args, dotnetRoot);
        if (proc == null && showErr)
        {
            ShowError("无法启动主程序：\n" + appExe);
        }
        return proc != null;
    }

    private static Process StartAppProcess(string appExe, string workDir, string args, string dotnetRoot)
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = appExe;
            psi.Arguments = args;
            psi.WorkingDirectory = workDir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = false;

            if (!string.IsNullOrEmpty(dotnetRoot))
            {
                psi.EnvironmentVariables["DOTNET_ROOT"] = dotnetRoot;
                psi.EnvironmentVariables["DOTNET_ROOT(x64)"] = dotnetRoot;
                psi.EnvironmentVariables["DOTNET_MULTILEVEL_LOOKUP"] = "0";
            }
            else
            {
                psi.EnvironmentVariables.Remove("DOTNET_MULTILEVEL_LOOKUP");
            }

            return Process.Start(psi);
        }
        catch
        {
            return null;
        }
    }

    private static string BuildArguments(List<string> args)
    {
        if (args == null || args.Count == 0)
        {
            return string.Empty;
        }

        List<string> quoted = new List<string>(args.Count);
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i] ?? string.Empty;
            if (a.Length == 0 || a.IndexOfAny(new char[] { ' ', '\t', '"' }) >= 0)
            {
                quoted.Add("\"" + a.Replace("\"", "\\\"") + "\"");
            }
            else
            {
                quoted.Add(a);
            }
        }
        return string.Join(" ", quoted.ToArray());
    }

    private static void ShowError(string message)
    {
        MessageBoxW(IntPtr.Zero, message, "卓盒 (DroidBox) 启动器", MB_OK | MB_ICONERROR);
    }
}
