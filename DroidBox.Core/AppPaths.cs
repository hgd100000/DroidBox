namespace DroidBox.Core;

/// <summary>
/// Resolves all portable runtime directories relative to the application base directory.
/// No files are written to AppData or the Windows registry.
/// </summary>
public sealed class AppPaths
{
    public string BaseDir { get; }
    public string DataDir { get; }
    public string ConfigFile { get; }
    public string TempDir { get; }
    public string OfficialPlatformToolsDir { get; }
    public string CustomPlatformToolsDir { get; }
    public string CustomEdlToolsDir { get; }
    public string QpstDir => Path.Combine(CustomEdlToolsDir, "qpst");

    public AppPaths(string? baseDir = null)
    {
        BaseDir = ResolvePortableRoot(baseDir ?? AppContext.BaseDirectory);
        DataDir = Path.Combine(BaseDir, "data");
        ConfigFile = Path.Combine(DataDir, "config.json");
        TempDir = Path.Combine(BaseDir, "image");
        OfficialPlatformToolsDir = ResolveExistingOrDefault(BaseDir, "PlatformTools", "platform-tools");
        CustomPlatformToolsDir = ResolveExistingOrDefault(BaseDir, "CustomPlatformTools", "custom-platform-tools");
        CustomEdlToolsDir = Path.Combine(BaseDir, "CustomEdlTools");
    }

    private static string ResolveExistingOrDefault(string baseDir, string primary, string fallback)
    {
        var p1 = Path.Combine(baseDir, primary);
        if (Directory.Exists(p1)) return p1;
        var p2 = Path.Combine(baseDir, fallback);
        if (Directory.Exists(p2)) return p2;
        return p1;
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(TempDir);
        Directory.CreateDirectory(OfficialPlatformToolsDir);
        Directory.CreateDirectory(CustomPlatformToolsDir);
        Directory.CreateDirectory(QpstDir);
    }

    /// <summary>
    /// Walks up from bin/Release/net10.0-windows when running during development so it locates
    /// the portable root containing platform-tools automatically, while using BaseDir directly
    /// when distributed as a portable folder.
    /// </summary>
    private static string ResolvePortableRoot(string startDir)
    {
        var current = new DirectoryInfo(Path.GetFullPath(startDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        if (HasPlatformTools(current.FullName))
            return current.FullName;

        var probe = current;
        for (int i = 0; i < 8 && probe.Parent != null; i++)
        {
            probe = probe.Parent;
            if (HasPlatformTools(probe.FullName))
                return probe.FullName;
        }

        return current.FullName;
    }

    private static bool HasPlatformTools(string dir)
    {
        foreach (var folder in new[] { "PlatformTools", "platform-tools" })
        {
            var pt = Path.Combine(dir, folder);
            if (Directory.Exists(pt) &&
                (File.Exists(Path.Combine(pt, "adb.exe")) || File.Exists(Path.Combine(pt, "fastboot.exe"))))
                return true;
        }
        return false;
    }

    public string ResolveActivePlatformToolsDir(AppConfig config)
    {
        if (config.PlatformToolsMode == PlatformToolsMode.Custom)
        {
            if (!string.IsNullOrWhiteSpace(config.CustomPlatformToolsPath) &&
                Directory.Exists(config.CustomPlatformToolsPath))
            {
                return config.CustomPlatformToolsPath;
            }
            if (Directory.Exists(CustomPlatformToolsDir))
                return CustomPlatformToolsDir;
        }
        return OfficialPlatformToolsDir;
    }

    /// <summary>
    /// Scans custom-platform-tools\ subfolders (e.g. Lenovoplatformtools) for quick dropdown selection.
    /// </summary>
    public List<(string DisplayName, string FullPath)> ListCustomPlatformToolDirs()
    {
        var list = new List<(string, string)>();
        if (!Directory.Exists(CustomPlatformToolsDir))
            return list;

        foreach (var dir in Directory.EnumerateDirectories(CustomPlatformToolsDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(dir);
            if (!string.IsNullOrWhiteSpace(name))
                list.Add((name, dir));
        }
        return list;
    }
}
