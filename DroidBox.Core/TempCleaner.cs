namespace DroidBox.Core;

public static class TempCleaner
{
    public static (int FileCount, long TotalBytes) GetDirectoryStats(string dirPath)
    {
        if (!Directory.Exists(dirPath))
            return (0, 0);

        int count = 0;
        long bytes = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories))
            {
                count++;
                try
                {
                    bytes += new FileInfo(file).Length;
                }
                catch
                {
                    // Skip locked/inaccessible files.
                }
            }
        }
        catch
        {
            // Ignore enumeration errors.
        }
        return (count, bytes);
    }

    public static int ClearDirectory(string dirPath)
    {
        if (!Directory.Exists(dirPath))
            return 0;

        int removed = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(dirPath))
        {
            try
            {
                if (Directory.Exists(entry))
                    Directory.Delete(entry, recursive: true);
                else
                    File.Delete(entry);
                removed++;
            }
            catch
            {
                // Best-effort cleanup; ignore files currently locked by another process.
            }
        }
        return removed;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:F1} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F1} MB";
        return $"{mb / 1024.0:F2} GB";
    }
}
