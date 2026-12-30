using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.Xz;

namespace DroidBox.Core;

public enum PayloadOpType
{
    Replace = 0,
    ReplaceBz = 1,
    Move = 2,
    Bsdiff = 3,
    SourceCopy = 4,
    SourceBsdiff = 5,
    ReplaceXz = 8,
    Zero = 6,
    Discard = 7,
    Zstd = 14,
    Unknown = 99
}

public sealed record PayloadExtent(ulong StartBlock, ulong NumBlocks);

public sealed record PayloadOperation(
    PayloadOpType Type,
    ulong DataOffset,
    ulong DataLength,
    IReadOnlyList<PayloadExtent> DstExtents);

public sealed record PayloadPartitionInfo(
    string Name,
    ulong SizeBytes,
    int OperationCount,
    bool HasCompressedOps,
    string DominantCompression,
    IReadOnlyList<PayloadOperation> Operations,
    string Sha256Hex = "")
{
    public string VendorTag => PartitionCatalog.DetectVendorTag(Name);
    public bool IsLogical => PartitionCatalog.IsLogicalPartition(Name);
    public string SizeDisplay => TempCleaner.FormatBytes((long)Math.Min(SizeBytes, long.MaxValue));
}

public sealed record RomMetadataInfo(
    string FolderName,
    string FolderPath,
    string SourceFileName,
    string DeviceCodename,
    int PartitionCount,
    DateTime ExtractedAt)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(DeviceCodename)
        ? $"{FolderName} ({PartitionCount} 分区)"
        : $"{FolderName} · {DeviceCodename} ({PartitionCount} 分区)";
}

public sealed record PayloadManifest(
    string FilePath,
    ulong FileFormatVersion,
    uint BlockSize,
    long DataOffset,
    IReadOnlyList<PayloadPartitionInfo> Partitions,
    string DeviceCodename = "");

/// <summary>
/// Zero-dependency CrAU payload.bin header and protobuf manifest reader.
/// Supports extracting uncompressed REPLACE / ZERO partitions directly into image\.
/// Compressed ops (XZ / BZ2 / ZSTD) are detected accurately and reported without emitting corrupt images.
/// </summary>
public static class PayloadReader
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("CrAU");

    /// <summary>
    /// Extracts payload.bin from a full OTA ZIP package into a ROM-named temp subfolder,
    /// parses device metadata (META-INF/com/android/metadata), and writes rom_info.json.
    /// </summary>
    public static async Task<PayloadManifest> ReadManifestFromZipAsync(
        string zipPath,
        string payloadRootDir,
        CancellationToken ct = default)
    {
        var romName = SanitizeFolderName(Path.GetFileNameWithoutExtension(zipPath));
        var romDir = Path.Combine(payloadRootDir, romName);
        Directory.CreateDirectory(romDir);
        var extractedPayload = Path.Combine(romDir, "payload.bin");
        string codename = string.Empty;

        await Task.Run(() =>
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var metaEntry = zip.Entries.FirstOrDefault(e =>
                e.FullName.Equals("META-INF/com/android/metadata", StringComparison.OrdinalIgnoreCase));
            if (metaEntry != null)
            {
                using var ms = new StreamReader(metaEntry.Open(), Encoding.UTF8);
                var text = ms.ReadToEnd();
                foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.StartsWith("pre-device=", StringComparison.OrdinalIgnoreCase))
                    {
                        codename = line["pre-device=".Length..].Trim();
                        break;
                    }
                }
            }

            var entry = zip.Entries.FirstOrDefault(e =>
                e.Name.Equals("payload.bin", StringComparison.OrdinalIgnoreCase));
            if (entry == null)
                throw new InvalidDataException("ZIP 刷机包内未找到 payload.bin。");

            using var src = entry.Open();
            using var dst = new FileStream(extractedPayload, FileMode.Create, FileAccess.Write, FileShare.None);
            var buf = new byte[256 * 1024];
            int read;
            while ((read = src.Read(buf, 0, buf.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                dst.Write(buf, 0, read);
            }
        }, ct).ConfigureAwait(false);

        var manifest = ReadManifest(extractedPayload) with { DeviceCodename = codename };
        SaveRomMetadata(romDir, new RomMetadataInfo(
            romName,
            romDir,
            Path.GetFileName(zipPath),
            codename,
            manifest.Partitions.Count,
            DateTime.Now));
        return manifest;
    }

    public static void SaveRomMetadata(string romDir, RomMetadataInfo info)
    {
        Directory.CreateDirectory(romDir);
        var json = JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(romDir, "rom_info.json"), json, Encoding.UTF8);
    }

    public static List<RomMetadataInfo> ListExtractedRomFolders(string payloadRootDir)
    {
        var list = new List<RomMetadataInfo>();
        if (!Directory.Exists(payloadRootDir))
            return list;

        foreach (var dir in Directory.EnumerateDirectories(payloadRootDir).OrderByDescending(Directory.GetLastWriteTime))
        {
            var metaFile = Path.Combine(dir, "rom_info.json");
            if (File.Exists(metaFile))
            {
                try
                {
                    var info = JsonSerializer.Deserialize<RomMetadataInfo>(File.ReadAllText(metaFile, Encoding.UTF8));
                    if (info != null)
                    {
                        list.Add(info with { FolderPath = dir });
                        continue;
                    }
                }
                catch
                {
                }
            }

            if (File.Exists(Path.Combine(dir, "payload.bin")) || Directory.EnumerateFiles(dir, "*.img").Any())
            {
                list.Add(new RomMetadataInfo(
                    Path.GetFileName(dir),
                    dir,
                    string.Empty,
                    string.Empty,
                    Directory.EnumerateFiles(dir, "*.img").Count(),
                    Directory.GetLastWriteTime(dir)));
            }
        }
        return list;
    }

    public static string SanitizeFolderName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "ROM_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") : cleaned;
    }

    public static PayloadManifest ReadManifest(string payloadPath) => ReadManifestAtOffset(payloadPath, 0);

    /// <summary>
    /// Reads a payload.bin manifest directly from an arbitrary byte offset inside a file
    /// (enables zero-copy streaming of Stored payload.bin entries inside multi-GB OTA ZIPs).
    /// </summary>
    public static PayloadManifest ReadManifestAtOffset(string filePath, long baseOffset)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        fs.Seek(baseOffset, SeekOrigin.Begin);
        Span<byte> header = stackalloc byte[24];
        if (fs.Read(header) < 24)
            throw new InvalidDataException("文件过小，不是有效的 payload.bin。");

        if (!header[..4].SequenceEqual(Magic))
            throw new InvalidDataException("文件头不匹配 CrAU，不是有效的 Android OTA payload.bin。");

        ulong fileFormatVersion = BinaryPrimitives.ReadUInt64BigEndian(header.Slice(4, 8));
        ulong manifestSize = BinaryPrimitives.ReadUInt64BigEndian(header.Slice(12, 8));
        uint metadataSigSize = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(20, 4));

        if (manifestSize == 0 || manifestSize > 256 * 1024 * 1024)
            throw new InvalidDataException($"Manifest 大小异常：{manifestSize}");

        var manifestBytes = new byte[manifestSize];
        fs.ReadExactly(manifestBytes);
        long dataOffset = baseOffset + 24L + (long)manifestSize + metadataSigSize;

        var (blockSize, partitions) = ParseDeltaArchiveManifest(manifestBytes);
        return new PayloadManifest(filePath, fileFormatVersion, blockSize, dataOffset, partitions);
    }

    /// <summary>
    /// Locates an uncompressed (Stored) payload.bin entry inside a ZIP (ZIP32 or ZIP64)
    /// without extracting gigabytes to disk. Returns null if missing or Deflate-compressed.
    /// </summary>
    public static PayloadManifest? TryReadStoredManifestFromZip(string zipPath)
    {
        try
        {
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            long fileLen = fs.Length;
            int tailLen = (int)Math.Min(fileLen, 65558);
            byte[] tail = new byte[tailLen];
            fs.Seek(fileLen - tailLen, SeekOrigin.Begin);
            fs.ReadExactly(tail);

            // Find End of Central Directory (PK\x05\x06)
            int eocdIdx = -1;
            for (int i = tailLen - 22; i >= 0; i--)
            {
                if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
                {
                    eocdIdx = i;
                    break;
                }
            }
            if (eocdIdx < 0) return null;

            long cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdIdx + 16, 4));
            ushort entryCount = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocdIdx + 10, 2));

            // Check ZIP64 EOCD Locator right before EOCD (PK\x06\x07)
            if (cdOffset == 0xFFFFFFFF && eocdIdx >= 20 &&
                tail[eocdIdx - 20] == 0x50 && tail[eocdIdx - 19] == 0x4B &&
                tail[eocdIdx - 18] == 0x06 && tail[eocdIdx - 17] == 0x07)
            {
                long z64EocdOff = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(eocdIdx - 12, 8));
                fs.Seek(z64EocdOff, SeekOrigin.Begin);
                Span<byte> z64 = stackalloc byte[56];
                fs.ReadExactly(z64);
                if (z64[0] == 0x50 && z64[1] == 0x4B && z64[2] == 0x06 && z64[3] == 0x06)
                {
                    entryCount = (ushort)Math.Min(ushort.MaxValue, BinaryPrimitives.ReadUInt64LittleEndian(z64.Slice(32, 8)));
                    cdOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(z64.Slice(48, 8));
                }
            }

            fs.Seek(cdOffset, SeekOrigin.Begin);
            Span<byte> cdHdr = stackalloc byte[46];
            for (int e = 0; e < entryCount; e++)
            {
                if (fs.Read(cdHdr) < 46) break;
                if (cdHdr[0] != 0x50 || cdHdr[1] != 0x4B || cdHdr[2] != 0x01 || cdHdr[3] != 0x02) break;

                ushort method = BinaryPrimitives.ReadUInt16LittleEndian(cdHdr.Slice(10, 2));
                ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cdHdr.Slice(28, 2));
                ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cdHdr.Slice(30, 2));
                ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cdHdr.Slice(32, 2));
                long localHdrOff = BinaryPrimitives.ReadUInt32LittleEndian(cdHdr.Slice(42, 4));

                byte[] nameBytes = new byte[nameLen];
                fs.ReadExactly(nameBytes);
                byte[] extraBytes = extraLen > 0 ? new byte[extraLen] : [];
                if (extraLen > 0) fs.ReadExactly(extraBytes);
                if (commentLen > 0) fs.Seek(commentLen, SeekOrigin.Current);

                var name = Encoding.UTF8.GetString(nameBytes);
                if (!Path.GetFileName(name).Equals("payload.bin", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (method != 0) // Not Stored (e.g. Deflate) -> fall back to temp extraction.
                    return null;

                // Resolve ZIP64 local header offset if needed.
                if (localHdrOff == 0xFFFFFFFF && extraBytes.Length >= 4)
                {
                    int exPos = 0;
                    while (exPos + 4 <= extraBytes.Length)
                    {
                        ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(extraBytes.AsSpan(exPos, 2));
                        ushort sz = BinaryPrimitives.ReadUInt16LittleEndian(extraBytes.AsSpan(exPos + 2, 2));
                        if (tag == 0x0001)
                        {
                            // For ZIP64 extra field, fields appear in order: origSize, compSize, localHdrOff (each 8 bytes when 0xFFFFFFFF in CD).
                            int offInExtra = exPos + 4;
                            uint uncomp32 = BinaryPrimitives.ReadUInt32LittleEndian(cdHdr.Slice(24, 4));
                            uint comp32 = BinaryPrimitives.ReadUInt32LittleEndian(cdHdr.Slice(20, 4));
                            if (uncomp32 == 0xFFFFFFFF) offInExtra += 8;
                            if (comp32 == 0xFFFFFFFF) offInExtra += 8;
                            if (offInExtra + 8 <= exPos + 4 + sz)
                                localHdrOff = (long)BinaryPrimitives.ReadUInt64LittleEndian(extraBytes.AsSpan(offInExtra, 8));
                            break;
                        }
                        exPos += 4 + sz;
                    }
                }

                // Read Local File Header to get exact data start offset.
                fs.Seek(localHdrOff, SeekOrigin.Begin);
                Span<byte> lfHdr = stackalloc byte[30];
                fs.ReadExactly(lfHdr);
                if (lfHdr[0] != 0x50 || lfHdr[1] != 0x4B || lfHdr[2] != 0x03 || lfHdr[3] != 0x04)
                    return null;
                ushort lfNameLen = BinaryPrimitives.ReadUInt16LittleEndian(lfHdr.Slice(26, 2));
                ushort lfExtraLen = BinaryPrimitives.ReadUInt16LittleEndian(lfHdr.Slice(28, 2));
                long payloadDataStart = localHdrOff + 30 + lfNameLen + lfExtraLen;
                return ReadManifestAtOffset(zipPath, payloadDataStart);
            }
        }
        catch { }

        return null;
    }

    public static async Task<(bool Ok, string Message, string? OutputPath)> ExtractPartitionAsync(
        PayloadManifest manifest,
        PayloadPartitionInfo partition,
        string outputDir,
        Action<double>? progressCallback = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDir);
        var outPath = Path.Combine(outputDir, $"{partition.Name}.img");
        var tempPartPath = outPath + ".part";

        // Verify all ops are supported before writing.
        var unsupported = partition.Operations
            .FirstOrDefault(op => op.Type is not (
                PayloadOpType.Replace or
                PayloadOpType.ReplaceBz or
                PayloadOpType.ReplaceXz or
                PayloadOpType.Zero or
                PayloadOpType.Discard));
        if (unsupported != null)
        {
            return (false,
                $"分区 {partition.Name} 包含暂不支持的操作（{unsupported.Type}），请确认使用完整包或改用外部解包工具。",
                null);
        }

        await Task.Run(() =>
        {
            using var inFs = new FileStream(manifest.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using (var outFs = new FileStream(tempPartPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                if (partition.SizeBytes > 0 && partition.SizeBytes <= long.MaxValue)
                    outFs.SetLength((long)partition.SizeBytes);

                var copyBuf = new byte[256 * 1024];
                var zeroBuf = new byte[64 * 1024];
                long bs = manifest.BlockSize > 0 ? manifest.BlockSize : 4096;

                for (int i = 0; i < partition.Operations.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var op = partition.Operations[i];

                    if (op.Type == PayloadOpType.Replace)
                    {
                        inFs.Seek(manifest.DataOffset + (long)op.DataOffset, SeekOrigin.Begin);
                        ulong remaining = op.DataLength;
                        foreach (var ext in op.DstExtents)
                        {
                            outFs.Seek((long)ext.StartBlock * bs, SeekOrigin.Begin);
                            ulong extBytes = Math.Min(remaining, ext.NumBlocks * (ulong)bs);
                            while (extBytes > 0)
                            {
                                int toRead = (int)Math.Min((ulong)copyBuf.Length, extBytes);
                                int read = inFs.Read(copyBuf, 0, toRead);
                                if (read <= 0) break;
                                outFs.Write(copyBuf, 0, read);
                                extBytes -= (ulong)read;
                                remaining -= (ulong)read;
                            }
                        }
                    }
                    else if (op.Type is PayloadOpType.ReplaceXz or PayloadOpType.ReplaceBz)
                    {
                        inFs.Seek(manifest.DataOffset + (long)op.DataOffset, SeekOrigin.Begin);
                        var rawSlice = new byte[op.DataLength];
                        inFs.ReadExactly(rawSlice);

                        using var mem = new MemoryStream(rawSlice, writable: false);
                        using Stream decomp = op.Type switch
                        {
                            PayloadOpType.ReplaceXz => new XZStream(mem),
                            PayloadOpType.ReplaceBz => BZip2Stream.Create(mem, SharpCompress.Compressors.CompressionMode.Decompress, false),
                            _ => mem
                        };

                        foreach (var ext in op.DstExtents)
                        {
                            outFs.Seek((long)ext.StartBlock * bs, SeekOrigin.Begin);
                            ulong extBytes = ext.NumBlocks * (ulong)bs;
                            while (extBytes > 0)
                            {
                                int toRead = (int)Math.Min((ulong)copyBuf.Length, extBytes);
                                int read = decomp.Read(copyBuf, 0, toRead);
                                if (read <= 0) break;
                                outFs.Write(copyBuf, 0, read);
                                extBytes -= (ulong)read;
                            }
                        }
                    }
                    else if (op.Type == PayloadOpType.Zero)
                    {
                        foreach (var ext in op.DstExtents)
                        {
                            outFs.Seek((long)ext.StartBlock * bs, SeekOrigin.Begin);
                            ulong extBytes = ext.NumBlocks * (ulong)bs;
                            while (extBytes > 0)
                            {
                                int toWrite = (int)Math.Min((ulong)zeroBuf.Length, extBytes);
                                outFs.Write(zeroBuf, 0, toWrite);
                                extBytes -= (ulong)toWrite;
                            }
                        }
                    }

                    progressCallback?.Invoke((i + 1) * 100.0 / Math.Max(1, partition.Operations.Count));
                }
            }

            // Atomically promote .part -> .img only after full successful extraction.
            if (File.Exists(outPath)) File.Delete(outPath);
            File.Move(tempPartPath, outPath);
        }, ct).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(partition.Sha256Hex))
            SavePartitionHashes(outputDir, [partition]);

        return (true, $"已解包至 {outPath}", outPath);
    }

    private const string HashesFileName = "hashes.json";

    public static void SavePartitionHashes(string romDir, IEnumerable<PayloadPartitionInfo> partitions)
    {
        try
        {
            Directory.CreateDirectory(romDir);
            var existing = LoadPartitionHashes(romDir);
            bool changed = false;
            foreach (var p in partitions)
            {
                if (!string.IsNullOrWhiteSpace(p.Sha256Hex))
                {
                    existing[p.Name] = p.Sha256Hex.ToLowerInvariant();
                    changed = true;
                }
            }
            if (!changed) return;
            var json = System.Text.Json.JsonSerializer.Serialize(existing, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(romDir, HashesFileName), json, Encoding.UTF8);
        }
        catch { }
    }

    public static Dictionary<string, string> LoadPartitionHashes(string romDir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var path = Path.Combine(romDir, HashesFileName);
            if (!File.Exists(path)) return map;
            var parsed = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path, Encoding.UTF8));
            if (parsed != null)
            {
                foreach (var kv in parsed)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                        map[kv.Key] = kv.Value.Trim().ToLowerInvariant();
                }
            }
        }
        catch { }
        return map;
    }

    /// <summary>
    /// Extracts multiple partitions in parallel across CPU cores (greatly accelerates XZ/BZ2 payloads).
    /// </summary>
    public static async Task<(int OkCount, int SkipCount)> ExtractPartitionsParallelAsync(
        PayloadManifest manifest,
        IReadOnlyList<PayloadPartitionInfo> partitions,
        string outputDir,
        Action<int, int, string>? progressCallback = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDir);
        SavePartitionHashes(outputDir, partitions);
        int total = partitions.Count;
        int done = 0;
        int okCount = 0;
        int skipCount = 0;

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 6),
            CancellationToken = ct
        };

        await Parallel.ForEachAsync(partitions, options, async (part, token) =>
        {
            var (ok, msg, _) = await ExtractPartitionAsync(manifest, part, outputDir, null, token).ConfigureAwait(false);
            if (ok) Interlocked.Increment(ref okCount);
            else Interlocked.Increment(ref skipCount);
            int cur = Interlocked.Increment(ref done);
            progressCallback?.Invoke(cur, total, ok ? $"已完成 {part.Name} ({cur}/{total})" : $"跳过 {part.Name}：{msg}");
        }).ConfigureAwait(false);

        return (okCount, skipCount);
    }

    private static (uint BlockSize, List<PayloadPartitionInfo> Partitions) ParseDeltaArchiveManifest(ReadOnlySpan<byte> data)
    {
        uint blockSize = 4096;
        var partitions = new List<PayloadPartitionInfo>();
        int pos = 0;

        while (pos < data.Length)
        {
            var (field, wire) = ReadTag(data, ref pos);
            if (field == 3 && wire == 0) // block_size
            {
                blockSize = (uint)ReadVarint(data, ref pos);
            }
            else if (field == 13 && wire == 2) // partitions (repeated PartitionUpdate)
            {
                var slice = ReadLengthDelimited(data, ref pos);
                var p = ParsePartitionUpdate(slice);
                if (p != null)
                    partitions.Add(p);
            }
            else
            {
                SkipField(data, wire, ref pos);
            }
        }

        return (blockSize, partitions);
    }

    private static PayloadPartitionInfo? ParsePartitionUpdate(ReadOnlySpan<byte> data)
    {
        string name = string.Empty;
        ulong sizeBytes = 0;
        string sha256Hex = string.Empty;
        var ops = new List<PayloadOperation>();
        int pos = 0;

        while (pos < data.Length)
        {
            var (field, wire) = ReadTag(data, ref pos);
            if (field == 1 && wire == 2) // partition_name
            {
                name = Encoding.UTF8.GetString(ReadLengthDelimited(data, ref pos));
            }
            else if (field == 7 && wire == 2) // new_partition_info
            {
                (sizeBytes, sha256Hex) = ParsePartitionInfo(ReadLengthDelimited(data, ref pos));
            }
            else if (field == 8 && wire == 2) // operations
            {
                ops.Add(ParseInstallOperation(ReadLengthDelimited(data, ref pos)));
            }
            else
            {
                SkipField(data, wire, ref pos);
            }
        }

        if (string.IsNullOrWhiteSpace(name))
            return null;

        var compressedTypes = ops
            .Where(o => o.Type is not (PayloadOpType.Replace or PayloadOpType.Zero or PayloadOpType.Discard))
            .GroupBy(o => o.Type)
            .OrderByDescending(g => g.Count())
            .FirstOrDefault();

        bool hasCompressed = compressedTypes != null;
        string compression = compressedTypes == null ? "无压缩" : compressedTypes.Key.ToString();

        return new PayloadPartitionInfo(name, sizeBytes, ops.Count, hasCompressed, compression, ops, sha256Hex);
    }

    private static (ulong Size, string Sha256Hex) ParsePartitionInfo(ReadOnlySpan<byte> data)
    {
        ulong size = 0;
        string hashHex = string.Empty;
        int pos = 0;
        while (pos < data.Length)
        {
            var (field, wire) = ReadTag(data, ref pos);
            if (field == 1 && wire == 0)
                size = ReadVarint(data, ref pos);
            else if (field == 2 && wire == 2)
                hashHex = Convert.ToHexString(ReadLengthDelimited(data, ref pos)).ToLowerInvariant();
            else
                SkipField(data, wire, ref pos);
        }
        return (size, hashHex);
    }

    private static PayloadOperation ParseInstallOperation(ReadOnlySpan<byte> data)
    {
        var type = PayloadOpType.Unknown;
        ulong dataOffset = 0;
        ulong dataLength = 0;
        var dstExtents = new List<PayloadExtent>();
        int pos = 0;

        while (pos < data.Length)
        {
            var (field, wire) = ReadTag(data, ref pos);
            if (field == 1 && wire == 0)
            {
                var rawType = (int)ReadVarint(data, ref pos);
                type = Enum.IsDefined(typeof(PayloadOpType), rawType)
                    ? (PayloadOpType)rawType
                    : PayloadOpType.Unknown;
            }
            else if (field == 2 && wire == 0)
            {
                dataOffset = ReadVarint(data, ref pos);
            }
            else if (field == 3 && wire == 0)
            {
                dataLength = ReadVarint(data, ref pos);
            }
            else if (field == 6 && wire == 2) // dst_extents
            {
                dstExtents.Add(ParseExtent(ReadLengthDelimited(data, ref pos)));
            }
            else
            {
                SkipField(data, wire, ref pos);
            }
        }

        return new PayloadOperation(type, dataOffset, dataLength, dstExtents);
    }

    private static PayloadExtent ParseExtent(ReadOnlySpan<byte> data)
    {
        ulong start = 0;
        ulong count = 0;
        int pos = 0;
        while (pos < data.Length)
        {
            var (field, wire) = ReadTag(data, ref pos);
            if (field == 1 && wire == 0) start = ReadVarint(data, ref pos);
            else if (field == 2 && wire == 0) count = ReadVarint(data, ref pos);
            else SkipField(data, wire, ref pos);
        }
        return new PayloadExtent(start, count);
    }

    private static (int Field, int Wire) ReadTag(ReadOnlySpan<byte> data, ref int pos)
    {
        ulong tag = ReadVarint(data, ref pos);
        return ((int)(tag >> 3), (int)(tag & 0x7));
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int pos)
    {
        ulong result = 0;
        int shift = 0;
        while (pos < data.Length)
        {
            byte b = data[pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
            shift += 7;
        }
        throw new InvalidDataException("Protobuf varint 读取越界。");
    }

    private static ReadOnlySpan<byte> ReadLengthDelimited(ReadOnlySpan<byte> data, ref int pos)
    {
        int len = (int)ReadVarint(data, ref pos);
        var slice = data.Slice(pos, len);
        pos += len;
        return slice;
    }

    private static void SkipField(ReadOnlySpan<byte> data, int wire, ref int pos)
    {
        switch (wire)
        {
            case 0: ReadVarint(data, ref pos); break;
            case 1: pos += 8; break;
            case 2:
                int len = (int)ReadVarint(data, ref pos);
                pos += len;
                break;
            case 5: pos += 4; break;
            default:
                throw new InvalidDataException($"不支持的 Protobuf wire type: {wire}");
        }
    }
}
