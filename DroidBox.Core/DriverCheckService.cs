using System.Diagnostics;

namespace DroidBox.Core;

public static class DriverCheckService
{
    private static readonly string[] Keywords =
    [
        "Android", "Fastboot", "Bootloader", "ADB", "Qualcomm", "QUSB", "9008",
        "QDLoader", "MTP", "MediaTek", "PreLoader", "Spreadtrum", "SPRD", "UNISOC"
    ];

    /// <summary>
    /// Pure read-only Windows PnP check for missing/errored Android flashing drivers.
    /// Does not require admin privileges or modify the system.
    /// </summary>
    public static List<string> DetectProblemAndroidDrivers()
    {
        var warnings = new List<string>();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "pnputil.exe",
                Arguments = "/enum-devices /problem",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return warnings;

            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(4000);

            string? currentDesc = null;
            string? currentStatus = null;

            void Flush()
            {
                if (string.IsNullOrWhiteSpace(currentDesc)) return;
                bool isAndroidRelated = Keywords.Any(k => currentDesc.Contains(k, StringComparison.OrdinalIgnoreCase));
                if (!isAndroidRelated) return;

                var hint = currentDesc.Contains("9008", StringComparison.OrdinalIgnoreCase) ||
                           currentDesc.Contains("QUSB", StringComparison.OrdinalIgnoreCase) ||
                           currentDesc.Contains("QDLoader", StringComparison.OrdinalIgnoreCase)
                    ? "Qualcomm 9008 (EDL) 驱动未安装或异常"
                    : currentDesc.Contains("Fastboot", StringComparison.OrdinalIgnoreCase) ||
                      currentDesc.Contains("Bootloader", StringComparison.OrdinalIgnoreCase)
                        ? "Fastboot 驱动未安装或异常"
                        : "Android / ADB 设备驱动未安装或异常";

                warnings.Add($"[驱动警告] 检测到 {hint}：{currentDesc.Trim()}（请安装对应厂商驱动或检查 Windows 可选更新）");
            }

            foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (line.StartsWith("Instance ID:", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("实例 ID:", StringComparison.OrdinalIgnoreCase))
                {
                    Flush();
                    currentDesc = null;
                    currentStatus = null;
                }
                else if (line.StartsWith("Device Description:", StringComparison.OrdinalIgnoreCase) ||
                         line.StartsWith("设备描述:", StringComparison.OrdinalIgnoreCase))
                {
                    int idx = line.IndexOf(':');
                    if (idx >= 0) currentDesc = line[(idx + 1)..].Trim();
                }
                else if (line.StartsWith("Status:", StringComparison.OrdinalIgnoreCase) ||
                         line.StartsWith("状态:", StringComparison.OrdinalIgnoreCase))
                {
                    int idx = line.IndexOf(':');
                    if (idx >= 0) currentStatus = line[(idx + 1)..].Trim();
                }
            }
            Flush();
        }
        catch { }

        return warnings;
    }
}
