namespace DroidBox.Core;

public sealed record UnlockCommandPreset(
    string Title,
    string Description,
    string FastbootArgs,
    bool IsDangerous);

public sealed class UnlockService
{
    private readonly CommandRunner _runner;

    public IReadOnlyList<UnlockCommandPreset> Presets { get; } =
    [
        new("标准解锁 (flashing unlock)", "适用于 AOSP / 一加 / Pixel 等新机型", "flashing unlock", true),
        new("关键分区解锁 (unlock_critical)", "解锁 bootloader 关键分区（高危）", "flashing unlock_critical", true),
        new("OEM 解锁 (oem unlock)", "适用于较旧机型或部分厂商设备", "oem unlock", true),
        new("OEM 免确认解锁 (oem unlock-go)", "部分联发科 / 高通机型直接解锁", "oem unlock-go", true),
        new("查询解锁能力 (get_unlock_ability)", "只读查询当前是否允许解锁", "flashing get_unlock_ability", false),
        new("读取解锁数据 (get_unlock_data)", "只读获取设备解锁校验数据", "oem get_unlock_data", false)
    ];

    public UnlockService(CommandRunner runner)
    {
        _runner = runner;
    }

    public Task<CommandResult> RunPresetAsync(UnlockCommandPreset preset, CancellationToken ct = default)
        => _runner.RunStreamingAsync("fastboot", preset.FastbootArgs, isDangerous: preset.IsDangerous, cancellationToken: ct);

    public Task<CommandResult> UnlockWithFileAsync(string tokenFilePath, string method = "flash unlock", CancellationToken ct = default)
    {
        var args = method.Equals("oem unlock", StringComparison.OrdinalIgnoreCase)
            ? $"oem unlock \"{tokenFilePath}\""
            : $"flash unlock \"{tokenFilePath}\"";
        return _runner.RunStreamingAsync("fastboot", args, isDangerous: true, cancellationToken: ct);
    }

    public Task<CommandResult> UnlockWithCodeAsync(string code, bool useFlashingSyntax = false, CancellationToken ct = default)
    {
        var trimmed = code.Trim();
        var args = useFlashingSyntax
            ? $"flashing unlock {trimmed}"
            : $"oem unlock {trimmed}";
        return _runner.RunStreamingAsync("fastboot", args, isDangerous: true, cancellationToken: ct);
    }
}
