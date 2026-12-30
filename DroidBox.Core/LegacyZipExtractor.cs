using System.IO.Compression;
using System.Text;

namespace DroidBox.Core;

public sealed record LegacyExtractResult(
    bool Ok,
    string OutputDir,
    int ExtractedImages,
    bool IsIncrementalBlocked,
    string Message);

/// <summary>
/// Extracts legacy Android OTA / TWRP ZIP packages that do NOT contain payload.bin:
///   1. Direct *.img entries inside the ZIP (e.g. boot.img, system.img, recovery.img).
///   2. Block-based *.new.dat / *.new.dat.br (Brotli) + *.transfer.list -> raw 4096-byte-block *.img.
/// Incremental patches (bsdiff/imgdiff/move) are detected and rejected cleanly.
/// </summary>
public static class LegacyZipExtractor
{
    private const int BlockSize = 4096;

    public static bool ZipContainsPayload(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        return zip.Entries.Any(e =>
            e.Name.Equals("payload.bin", StringComparison.OrdinalIgnoreCase));
    }

    public static async Task<LegacyExtractResult> ExtractLegacyZipAsync(
        string zipPath,
        string outputRootDir,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var romName = PayloadReader.SanitizeFolderName(Path.GetFileNameWithoutExtension(zipPath));
        var romDir = Path.Combine(outputRootDir, romName);
        Directory.CreateDirectory(romDir);

        return await Task.Run(() =>
        {
            using var zip = ZipFile.OpenRead(zipPath);
            int extracted = 0;

            // 1. Direct *.img entries (skip nested META-INF/misc junk).
            var imgEntries = zip.Entries
                .Where(e => !string.IsNullOrEmpty(e.Name) &&
                            e.Name.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var entry in imgEntries)
            {
                ct.ThrowIfCancellationRequested();
                var dst = Path.Combine(romDir, entry.Name);
                log?.Invoke($"[老式包解包] 提取 {entry.Name}...");
                entry.ExtractToFile(dst, overwrite: true);
                extracted++;
            }

            // 2. Block-based <part>.new.dat[.br] + <part>.transfer.list
            var transferEntries = zip.Entries
                .Where(e => !string.IsNullOrEmpty(e.Name) &&
                            e.Name.EndsWith(".transfer.list", StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var tfEntry in transferEntries)
            {
                ct.ThrowIfCancellationRequested();
                var partName = tfEntry.Name[..^".transfer.list".Length];
                var brEntry = zip.Entries.FirstOrDefault(e =>
                    e.Name.Equals($"{partName}.new.dat.br", StringComparison.OrdinalIgnoreCase));
                var datEntry = zip.Entries.FirstOrDefault(e =>
                    e.Name.Equals($"{partName}.new.dat", StringComparison.OrdinalIgnoreCase));

                if (brEntry == null && datEntry == null)
                {
                    log?.Invoke($"[老式包跳过] 找到 {tfEntry.Name} 但缺少对应的 .new.dat / .new.dat.br。");
                    continue;
                }

                List<string> lines;
                using (var tr = new StreamReader(tfEntry.Open(), Encoding.UTF8))
                {
                    lines = [];
                    string? line;
                    while ((line = tr.ReadLine()) != null)
                        lines.Add(line.Trim());
                }

                // Reject incremental OTA ops referencing old blocks.
                if (lines.Any(l =>
                        l.StartsWith("bsdiff ", StringComparison.OrdinalIgnoreCase) ||
                        l.StartsWith("imgdiff ", StringComparison.OrdinalIgnoreCase) ||
                        l.StartsWith("move ", StringComparison.OrdinalIgnoreCase)))
                {
                    return new LegacyExtractResult(
                        false,
                        romDir,
                        extracted,
                        IsIncrementalBlocked: true,
                        Message: $"分区 {partName} 包含增量更新指令（bsdiff/imgdiff/move），无法离线还原；请使用完整卡刷包。");
                }

                var outImg = Path.Combine(romDir, $"{partName}.img");
                var outPart = outImg + ".part";
                log?.Invoke($"[老式包解包] 正在还原 {partName}.img（{(brEntry != null ? "Brotli .new.dat.br" : ".new.dat")}）...");

                try
                {
                    ConvertTransferListToImg(lines, brEntry, datEntry, outPart, ct);
                    if (File.Exists(outImg)) File.Delete(outImg);
                    File.Move(outPart, outImg);
                    extracted++;
                }
                catch
                {
                    try { if (File.Exists(outPart)) File.Delete(outPart); } catch { }
                    throw;
                }
            }

            if (extracted == 0)
            {
                return new LegacyExtractResult(
                    false,
                    romDir,
                    0,
                    IsIncrementalBlocked: false,
                    Message: "ZIP 内未找到 payload.bin、.img 或 .new.dat[.br] 镜像文件。");
            }

            // Try reading device codename from META-INF/com/android/metadata if present.
            string codename = string.Empty;
            var metaEntry = zip.Entries.FirstOrDefault(e =>
                e.FullName.Equals("META-INF/com/android/metadata", StringComparison.OrdinalIgnoreCase));
            if (metaEntry != null)
            {
                using var sr = new StreamReader(metaEntry.Open(), Encoding.UTF8);
                string? line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (line.StartsWith("pre-device=", StringComparison.OrdinalIgnoreCase))
                    {
                        codename = line["pre-device=".Length..].Trim();
                        break;
                    }
                }
            }

            PayloadReader.SaveRomMetadata(romDir, new RomMetadataInfo(
                romName,
                romDir,
                Path.GetFileName(zipPath),
                codename,
                extracted,
                DateTime.Now));

            return new LegacyExtractResult(true, romDir, extracted, false, $"已提取 {extracted} 个分区镜像至 {romDir}");
        }, ct);
    }

    private static void ConvertTransferListToImg(
        List<string> lines,
        ZipArchiveEntry? brEntry,
        ZipArchiveEntry? datEntry,
        string outPath,
        CancellationToken ct)
    {
        if (lines.Count < 2 || !long.TryParse(lines[1], out long totalBlocks) || totalBlocks <= 0)
            throw new InvalidDataException("transfer.list 格式无效或 total_blocks 异常。");

        using var outFs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None);
        outFs.SetLength(totalBlocks * BlockSize);

        using var rawStream = brEntry != null ? brEntry.Open() : datEntry!.Open();
        using Stream dataStream = brEntry != null
            ? new BrotliStream(rawStream, CompressionMode.Decompress)
            : rawStream;

        var buf = new byte[BlockSize];
        int startLine = lines.Count >= 4 && int.TryParse(lines[0], out int ver) && ver >= 2 ? 4 : 2;

        for (int i = startLine; i < lines.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var line = lines[i];
            if (string.IsNullOrEmpty(line)) continue;

            if (line.StartsWith("new ", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var (startBlk, endBlk) in ParseRanges(line["new ".Length..]))
                {
                    outFs.Seek(startBlk * BlockSize, SeekOrigin.Begin);
                    for (long b = startBlk; b < endBlk; b++)
                    {
                        ReadExactly(dataStream, buf);
                        outFs.Write(buf, 0, BlockSize);
                    }
                }
            }
            // zero / erase ranges are already zero-filled by SetLength.
        }
    }

    private static IEnumerable<(long Start, long End)> ParseRanges(string rangeText)
    {
        var tokens = rangeText.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 3 || !int.TryParse(tokens[0], out int count))
            yield break;

        for (int i = 1; i + 1 < tokens.Length && (i - 1) < count; i += 2)
        {
            if (long.TryParse(tokens[i], out long s) && long.TryParse(tokens[i + 1], out long e) && e > s)
                yield return (s, e);
        }
    }

    private static void ReadExactly(Stream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = stream.Read(buffer, offset, buffer.Length - offset);
            if (n <= 0)
            {
                Array.Clear(buffer, offset, buffer.Length - offset);
                return;
            }
            offset += n;
        }
    }
}
