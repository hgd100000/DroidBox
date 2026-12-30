using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DroidBox.Core;

public sealed record QpstToolStatus(
    bool IsReady,
    string QpstRootDir,
    string SaharaExePath,
    string FhLoaderExePath,
    string Message,
    bool HasPathError);

public sealed record EdlPortInfo(string ComPort, string Description);

public sealed record EdlXmlItem(string FileName, string FullPath, bool IsPatch, bool IsDefaultSelected);

public sealed record EdlFlatBuildScanResult(
    bool IsValid,
    string DirectoryPath,
    List<EdlXmlItem> RawPrograms,
    List<EdlXmlItem> Patches,
    List<string> MissingFiles,
    List<string> PathErrors);

public sealed record EdlGptPartition(
    int Lun,
    string Name,
    ulong StartSector,
    ulong NumSectors,
    int SectorSize,
    bool IsProtected)
{
    public ulong SizeBytes => NumSectors * (ulong)SectorSize;
    public string SizeText => TempCleaner.FormatBytes((long)Math.Min(SizeBytes, long.MaxValue));
    public string VendorTag => PartitionCatalog.DetectVendorTag(Name);
}

public sealed class EdlService
{
    private readonly AppPaths _paths;

    public EdlService(AppPaths paths)
    {
        _paths = paths;
    }

    public static (bool Ok, string Error) ValidatePathForQpst(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path))
            return (false, $"{label} 路径为空。");

        var badChars = new List<char>();
        foreach (char c in path)
        {
            bool allowed =
                (c >= 'a' && c <= 'z') ||
                (c >= 'A' && c <= 'Z') ||
                (c >= '0' && c <= '9') ||
                c is '_' or '-' or '.' or '\\' or '/' or ':';

            if (!allowed && !badChars.Contains(c))
                badChars.Add(c);
        }

        if (badChars.Count > 0)
        {
            var sample = string.Join(" ", badChars.Take(6).Select(c => c == ' ' ? "[空格]" : c.ToString()));
            return (false, $"{label} 完整路径包含不兼容字符（{sample}）：{path}\nQPST 工具仅支持纯英文、数字、下划线、连字符，请移至无中文/无空格/无特殊符号的路径。");
        }

        return (true, string.Empty);
    }

    public QpstToolStatus DetectQpstTools()
    {
        var qpstDir = _paths.QpstDir;
        try { Directory.CreateDirectory(qpstDir); } catch { }

        // First validate DroidBox + CustomEdlTools\qpst\ full path strictly
        var rootCheck = ValidatePathForQpst(qpstDir, "EDL 工具目录");
        if (!rootCheck.Ok)
            return new QpstToolStatus(false, qpstDir, string.Empty, string.Empty, rootCheck.Error, HasPathError: true);

        var candidates = new List<string> { qpstDir, Path.Combine(qpstDir, "bin") };
        if (Directory.Exists(qpstDir))
        {
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(qpstDir))
                {
                    candidates.Add(sub);
                    candidates.Add(Path.Combine(sub, "bin"));
                }
            }
            catch { }
        }

        foreach (var dir in candidates)
        {
            if (!Directory.Exists(dir)) continue;
            var sahara = Path.Combine(dir, "QSaharaServer.exe");
            var fh = Path.Combine(dir, "fh_loader.exe");
            if (File.Exists(sahara) && File.Exists(fh))
            {
                var c1 = ValidatePathForQpst(sahara, "QSaharaServer.exe");
                if (!c1.Ok) return new QpstToolStatus(false, qpstDir, sahara, fh, c1.Error, HasPathError: true);
                var c2 = ValidatePathForQpst(fh, "fh_loader.exe");
                if (!c2.Ok) return new QpstToolStatus(false, qpstDir, sahara, fh, c2.Error, HasPathError: true);

                return new QpstToolStatus(true, dir, sahara, fh, $"已就绪：{dir}", HasPathError: false);
            }
        }

        // Check for misnamed exe files to provide a clearer hint
        var misnamed = new List<string>();
        try
        {
            foreach (var dir in candidates.Where(Directory.Exists))
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*.exe"))
                {
                    var fn = Path.GetFileName(f);
                    if ((fn.Contains("sahara", StringComparison.OrdinalIgnoreCase) && !fn.Equals("QSaharaServer.exe", StringComparison.OrdinalIgnoreCase)) ||
                        (fn.Contains("fh_loader", StringComparison.OrdinalIgnoreCase) && !fn.Equals("fh_loader.exe", StringComparison.OrdinalIgnoreCase)))
                    {
                        misnamed.Add(fn);
                    }
                }
            }
        }
        catch { }

        if (misnamed.Count > 0)
        {
            return new QpstToolStatus(
                false,
                qpstDir,
                string.Empty,
                string.Empty,
                $"检测到命名不匹配的可执行文件：{string.Join("、", misnamed.Distinct())}。必须准确命名为 QSaharaServer.exe 与 fh_loader.exe。",
                HasPathError: false);
        }

        return new QpstToolStatus(
            false,
            qpstDir,
            string.Empty,
            string.Empty,
            $"未检测到外置 QPST 工具（需要 QSaharaServer.exe 与 fh_loader.exe）。\n请将其（或整个 QPST\\bin 目录）放入：{qpstDir}（文件夹名须为英文 qpst，路径不含中文/空格/特殊符号）。",
            HasPathError: false);
    }

    public List<EdlPortInfo> DetectEdlPorts()
    {
        var ports = new List<EdlPortInfo>();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "pnputil.exe",
                Arguments = "/enum-devices /connected",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return ports;
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(4000);

            string currentId = string.Empty;
            string currentDesc = string.Empty;

            void Flush()
            {
                if (string.IsNullOrEmpty(currentId) && string.IsNullOrEmpty(currentDesc)) return;
                bool is9008 =
                    currentId.Contains("VID_05C6&PID_9008", StringComparison.OrdinalIgnoreCase) ||
                    currentDesc.Contains("9008", StringComparison.OrdinalIgnoreCase) ||
                    currentDesc.Contains("QDLoader", StringComparison.OrdinalIgnoreCase);
                if (!is9008) return;

                var m = Regex.Match(currentDesc, @"\((COM\d+)\)", RegexOptions.IgnoreCase);
                var com = m.Success ? m.Groups[1].Value.ToUpperInvariant() : "COM?";
                if (!ports.Any(p => p.ComPort.Equals(com, StringComparison.OrdinalIgnoreCase) && p.Description == currentDesc))
                    ports.Add(new EdlPortInfo(com, currentDesc.Trim()));
            }

            foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = raw.Trim();
                if (line.StartsWith("Instance ID:", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("实例 ID:", StringComparison.OrdinalIgnoreCase))
                {
                    Flush();
                    currentId = line[(line.IndexOf(':') + 1)..].Trim();
                    currentDesc = string.Empty;
                }
                else if (line.StartsWith("Device Description:", StringComparison.OrdinalIgnoreCase) ||
                         line.StartsWith("设备描述:", StringComparison.OrdinalIgnoreCase))
                {
                    currentDesc = line[(line.IndexOf(':') + 1)..].Trim();
                }
            }
            Flush();
        }
        catch { }

        return ports;
    }

    public EdlFlatBuildScanResult ScanFlatBuildDirectory(string dir)
    {
        var rawPrograms = new List<EdlXmlItem>();
        var patches = new List<EdlXmlItem>();
        var missing = new List<string>();
        var pathErrors = new List<string>();

        var dirCheck = ValidatePathForQpst(dir, "Flat Build 目录");
        if (!dirCheck.Ok)
        {
            pathErrors.Add(dirCheck.Error);
            return new EdlFlatBuildScanResult(false, dir, rawPrograms, patches, missing, pathErrors);
        }

        if (!Directory.Exists(dir))
        {
            pathErrors.Add($"目录不存在：{dir}");
            return new EdlFlatBuildScanResult(false, dir, rawPrograms, patches, missing, pathErrors);
        }

        var allNames = Directory.EnumerateFiles(dir, "*.xml")
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrEmpty(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var file in Directory.EnumerateFiles(dir, "*.xml").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith("rawprogram", StringComparison.OrdinalIgnoreCase))
            {
                var check = ValidatePathForQpst(file, $"XML ({name})");
                if (!check.Ok) pathErrors.Add(check.Error);

                // Only skip rawprogram_unsparse<N>.xml by default when a paired rawprogram<N>.xml also exists.
                bool defaultSel = true;
                var m = Regex.Match(name, @"^rawprogram_unsparse(\d+)\.xml$", RegexOptions.IgnoreCase);
                if (m.Success && allNames.Contains($"rawprogram{m.Groups[1].Value}.xml"))
                    defaultSel = false;

                rawPrograms.Add(new EdlXmlItem(name, file, IsPatch: false, IsDefaultSelected: defaultSel));
            }
            else if (name.StartsWith("patch", StringComparison.OrdinalIgnoreCase))
            {
                var check = ValidatePathForQpst(file, $"XML ({name})");
                if (!check.Ok) pathErrors.Add(check.Error);
                patches.Add(new EdlXmlItem(name, file, IsPatch: true, IsDefaultSelected: true));
            }
        }

        foreach (var xml in rawPrograms.Where(r => r.IsDefaultSelected))
        {
            try
            {
                var doc = XDocument.Load(xml.FullPath);
                foreach (var prog in doc.Descendants("program"))
                {
                    var fn = prog.Attribute("filename")?.Value?.Trim();
                    if (string.IsNullOrEmpty(fn)) continue;
                    var imgPath = Path.Combine(dir, fn);
                    var imgCheck = ValidatePathForQpst(imgPath, $"镜像 ({fn})");
                    if (!imgCheck.Ok && !pathErrors.Contains(imgCheck.Error))
                        pathErrors.Add(imgCheck.Error);
                    if (!File.Exists(imgPath) && !missing.Contains(fn))
                        missing.Add(fn);
                }
            }
            catch (Exception ex)
            {
                pathErrors.Add($"解析 {xml.FileName} 失败：{ex.Message}");
            }
        }

        bool valid = rawPrograms.Count > 0 && pathErrors.Count == 0;
        return new EdlFlatBuildScanResult(valid, dir, rawPrograms, patches, missing, pathErrors);
    }

    public async Task<(bool Ok, int ExitCode)> RunSaharaLoaderAsync(
        string saharaExe,
        string comPort,
        string loaderPath,
        int imageId,
        Action<string> onLog,
        CancellationToken ct = default)
    {
        var args = $"-p \\\\.\\{comPort} -s {imageId}:\"{loaderPath}\"";
        return await RunExeStreamingAsync(saharaExe, args, Path.GetDirectoryName(saharaExe) ?? _paths.QpstDir, onLog, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates temporary copies of rawprogram*.xml inside image\edl_tmp\keepdata\ with user-data
    /// and always-protected partitions stripped out so original ROM XML files are never modified.
    /// </summary>
    public (List<string> XmlPathsToSend, List<string> SkippedLabels) PrepareKeepDataXmls(
        IEnumerable<string> selectedXmlFullPaths)
    {
        var tmpDir = Path.Combine(_paths.TempDir, "edl_tmp", "keepdata");
        Directory.CreateDirectory(tmpDir);
        foreach (var old in Directory.EnumerateFiles(tmpDir, "*.xml"))
        {
            try { File.Delete(old); } catch { }
        }

        var resultPaths = new List<string>();
        var skipped = new List<string>();

        foreach (var srcPath in selectedXmlFullPaths)
        {
            var fileName = Path.GetFileName(srcPath);
            if (!fileName.StartsWith("rawprogram", StringComparison.OrdinalIgnoreCase))
            {
                resultPaths.Add(srcPath);
                continue;
            }

            var doc = XDocument.Load(srcPath);
            var toRemove = new List<XElement>();
            foreach (var prog in doc.Descendants("program"))
            {
                var label = prog.Attribute("label")?.Value?.Trim();
                if (string.IsNullOrEmpty(label)) continue;
                if (PartitionCatalog.IsUserDataPartition(label) || PartitionCatalog.IsAlwaysProtectedPartition(label))
                {
                    toRemove.Add(prog);
                    if (!skipped.Contains(label, StringComparer.OrdinalIgnoreCase))
                        skipped.Add(label);
                }
            }

            foreach (var node in toRemove)
                node.Remove();

            var dstPath = Path.Combine(tmpDir, fileName);
            doc.Save(dstPath);
            resultPaths.Add(dstPath);
        }

        return (resultPaths, skipped);
    }

    public async Task<(bool Ok, int ExitCode)> RunFirehoseFlatBuildAsync(
        string fhLoaderExe,
        string comPort,
        string romDir,
        IEnumerable<string> xmlFileNamesOrPaths,
        string memoryName,
        bool autoReset,
        Action<string> onLog,
        CancellationToken ct = default)
    {
        var xmlArg = string.Join(",", xmlFileNamesOrPaths);
        var resetArg = autoReset ? " --reset" : string.Empty;
        var args = $"--port=\\\\.\\{comPort} --search_path=\"{romDir}\" --sendxml={xmlArg} --memoryname={memoryName} --noprompt --showpercentagecomplete{resetArg}";
        return await RunExeStreamingAsync(fhLoaderExe, args, romDir, onLog, ct).ConfigureAwait(false);
    }

    public async Task<List<EdlGptPartition>> ReadGptAsync(
        string fhLoaderExe,
        string comPort,
        string memoryName,
        Action<string> onLog,
        CancellationToken ct = default)
    {
        var result = new List<EdlGptPartition>();
        int sectorSize = memoryName.Equals("emmc", StringComparison.OrdinalIgnoreCase) ? 512 : 4096;
        int maxLun = memoryName.Equals("emmc", StringComparison.OrdinalIgnoreCase) ? 1 : 6;
        var tmpDir = Path.Combine(_paths.TempDir, "edl_gpt");
        Directory.CreateDirectory(tmpDir);

        for (int lun = 0; lun < maxLun; lun++)
        {
            if (ct.IsCancellationRequested) break;
            var xmlPath = Path.Combine(tmpDir, $"read_gpt_lun{lun}.xml");
            var binName = $"gpt_lun{lun}.bin";
            var binPath = Path.Combine(tmpDir, binName);
            if (File.Exists(binPath)) try { File.Delete(binPath); } catch { }

            var readSectors = sectorSize == 4096 ? 6 : 34;
            var xml = $"<?xml version=\"1.0\" ?>\n<data>\n  <read SECTOR_SIZE_IN_BYTES=\"{sectorSize}\" filename=\"{binName}\" label=\"PrimaryGPT\" num_partition_sectors=\"{readSectors}\" physical_partition_number=\"{lun}\" start_sector=\"0\" />\n</data>\n";
            await File.WriteAllTextAsync(xmlPath, xml, Encoding.ASCII, ct).ConfigureAwait(false);

            var args = $"--port=\\\\.\\{comPort} --search_path=\"{tmpDir}\" --sendxml=read_gpt_lun{lun}.xml --memoryname={memoryName} --noprompt";
            var (ok, _) = await RunExeStreamingAsync(fhLoaderExe, args, tmpDir, onLog, ct).ConfigureAwait(false);
            if (!ok || !File.Exists(binPath)) continue;

            var data = await File.ReadAllBytesAsync(binPath, ct).ConfigureAwait(false);
            result.AddRange(ParseGptEntries(data, lun, sectorSize));
        }

        return result;
    }

    public async Task<(bool Ok, int ExitCode)> BackupPartitionAsync(
        string fhLoaderExe,
        string comPort,
        string memoryName,
        EdlGptPartition part,
        string outputDir,
        Action<string> onLog,
        CancellationToken ct = default)
    {
        var tmpDir = Path.Combine(_paths.TempDir, "edl_tmp");
        Directory.CreateDirectory(tmpDir);
        var outFile = $"{part.Name}_lun{part.Lun}.img";
        var xmlPath = Path.Combine(tmpDir, "read_part.xml");
        var xml = $"<?xml version=\"1.0\" ?>\n<data>\n  <read SECTOR_SIZE_IN_BYTES=\"{part.SectorSize}\" filename=\"{outFile}\" label=\"{part.Name}\" num_partition_sectors=\"{part.NumSectors}\" physical_partition_number=\"{part.Lun}\" start_sector=\"{part.StartSector}\" />\n</data>\n";
        await File.WriteAllTextAsync(xmlPath, xml, Encoding.ASCII, ct).ConfigureAwait(false);

        var args = $"--port=\\\\.\\{comPort} --search_path=\"{outputDir}\" --sendxml=\"{xmlPath}\" --memoryname={memoryName} --noprompt --showpercentagecomplete";
        return await RunExeStreamingAsync(fhLoaderExe, args, tmpDir, onLog, ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, int ExitCode)> WritePartitionAsync(
        string fhLoaderExe,
        string comPort,
        string memoryName,
        EdlGptPartition part,
        string imgPath,
        Action<string> onLog,
        CancellationToken ct = default)
    {
        var tmpDir = Path.Combine(_paths.TempDir, "edl_tmp");
        Directory.CreateDirectory(tmpDir);
        var imgDir = Path.GetDirectoryName(imgPath) ?? tmpDir;
        var imgName = Path.GetFileName(imgPath);
        var xmlPath = Path.Combine(tmpDir, "write_part.xml");
        var xml = $"<?xml version=\"1.0\" ?>\n<data>\n  <program SECTOR_SIZE_IN_BYTES=\"{part.SectorSize}\" filename=\"{imgName}\" label=\"{part.Name}\" num_partition_sectors=\"{part.NumSectors}\" physical_partition_number=\"{part.Lun}\" start_sector=\"{part.StartSector}\" sparse=\"false\" />\n</data>\n";
        await File.WriteAllTextAsync(xmlPath, xml, Encoding.ASCII, ct).ConfigureAwait(false);

        var args = $"--port=\\\\.\\{comPort} --search_path=\"{imgDir}\" --sendxml=\"{xmlPath}\" --memoryname={memoryName} --noprompt --showpercentagecomplete";
        return await RunExeStreamingAsync(fhLoaderExe, args, imgDir, onLog, ct).ConfigureAwait(false);
    }

    public async Task<(bool Ok, int ExitCode)> ErasePartitionAsync(
        string fhLoaderExe,
        string comPort,
        string memoryName,
        EdlGptPartition part,
        Action<string> onLog,
        CancellationToken ct = default)
    {
        var tmpDir = Path.Combine(_paths.TempDir, "edl_tmp");
        Directory.CreateDirectory(tmpDir);
        var xmlPath = Path.Combine(tmpDir, "erase_part.xml");
        var xml = $"<?xml version=\"1.0\" ?>\n<data>\n  <erase SECTOR_SIZE_IN_BYTES=\"{part.SectorSize}\" label=\"{part.Name}\" num_partition_sectors=\"{part.NumSectors}\" physical_partition_number=\"{part.Lun}\" start_sector=\"{part.StartSector}\" />\n</data>\n";
        await File.WriteAllTextAsync(xmlPath, xml, Encoding.ASCII, ct).ConfigureAwait(false);

        var args = $"--port=\\\\.\\{comPort} --search_path=\"{tmpDir}\" --sendxml=\"{xmlPath}\" --memoryname={memoryName} --noprompt";
        return await RunExeStreamingAsync(fhLoaderExe, args, tmpDir, onLog, ct).ConfigureAwait(false);
    }

    private static List<EdlGptPartition> ParseGptEntries(byte[] data, int lun, int sectorSize)
    {
        var list = new List<EdlGptPartition>();
        int hdrOffset = sectorSize; // LBA 1
        if (data.Length < hdrOffset + 92) return list;
        if (Encoding.ASCII.GetString(data, hdrOffset, 8) != "EFI PART") return list;

        ulong entriesLba = BitConverter.ToUInt64(data, hdrOffset + 72);
        uint numEntries = BitConverter.ToUInt32(data, hdrOffset + 80);
        uint entrySize = BitConverter.ToUInt32(data, hdrOffset + 84);
        if (entrySize < 128 || numEntries == 0) return list;

        long baseOff = (long)(entriesLba * (ulong)sectorSize);
        for (uint i = 0; i < numEntries; i++)
        {
            long off = baseOff + i * entrySize;
            if (off + 128 > data.Length) break;

            bool emptyGuid = true;
            for (int b = 0; b < 16; b++)
            {
                if (data[off + b] != 0) { emptyGuid = false; break; }
            }
            if (emptyGuid) continue;

            ulong startLba = BitConverter.ToUInt64(data, (int)off + 32);
            ulong endLba = BitConverter.ToUInt64(data, (int)off + 40);
            if (endLba < startLba) continue;

            var nameRaw = Encoding.Unicode.GetString(data, (int)off + 56, 72);
            int nullIdx = nameRaw.IndexOf('\0');
            var name = (nullIdx >= 0 ? nameRaw[..nullIdx] : nameRaw).Trim();
            if (string.IsNullOrEmpty(name)) continue;

            bool isProtected = PartitionCatalog.IsAlwaysProtectedPartition(name) || PartitionCatalog.IsUserDataPartition(name);
            list.Add(new EdlGptPartition(lun, name, startLba, endLba - startLba + 1, sectorSize, isProtected));
        }

        return list;
    }

    private static async Task<(bool Ok, int ExitCode)> RunExeStreamingAsync(
        string exePath,
        string arguments,
        string workDir,
        Action<string> onLog,
        CancellationToken ct)
    {
        onLog($"> {Path.GetFileName(exePath)} {arguments}");
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = arguments,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) onLog(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) onLog(e.Data); };

        if (!proc.Start())
            return (false, -1);

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            onLog("[已终止] EDL 命令已被用户取消。");
            return (false, -1);
        }

        onLog($"[完成] 退出码：{proc.ExitCode}");
        return (proc.ExitCode == 0, proc.ExitCode);
    }
}
