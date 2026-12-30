namespace DroidBox.Core;

public static class PartitionCatalog
{
    /// <summary>
    /// Standard AOSP + Oplus (OPPO/OnePlus/realme) + Xiaomi dynamic/logical partitions.
    /// Actual device logical state is always merged with `fastboot getvar all` when connected.
    /// </summary>
    private static readonly HashSet<string> DefaultLogicalPartitions = new(StringComparer.OrdinalIgnoreCase)
    {
        // AOSP
        "system", "system_ext", "product", "vendor", "odm",
        "system_dlkm", "vendor_dlkm", "odm_dlkm",
        // Oplus (OPPO / OnePlus / realme) my_* partitions
        "my_product", "my_engineering", "my_stock", "my_heytap",
        "my_carrier", "my_region", "my_bigball", "my_manifest",
        "my_preload", "my_company", "my_reserve", "my_custom",
        // Xiaomi / Redmi / POCO
        "mi_ext", "cust"
    };

    /// <summary>
    /// User data partitions skipped in keep-data flashing mode (wiped via `fastboot -w` when wipeData=true).
    /// </summary>
    private static readonly HashSet<string> UserDataPartitions = new(StringComparer.OrdinalIgnoreCase)
    {
        "userdata", "metadata", "cache", "dataext"
    };

    /// <summary>
    /// Hardware calibration, RF/IMEI, unlock-state, factory reserve, and partition-table partitions
    /// that must ALWAYS be skipped during full-package flashing (even when wiping user data).
    /// Manual single-partition flashing remains allowed for user backup restoration.
    /// </summary>
    private static readonly HashSet<string> AlwaysProtectedPartitions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Hardware calibration / RF / IMEI / DRM
        "persist", "persistbak", "modemst1", "modemst2", "fsg", "fsc", "ssd",
        "cdt", "ddr", "sec", "secdata", "sec1", "gsort",
        // Oplus factory reserves / dynamic NV backup
        "opconfig", "oplusdycnvbk",
        "reserve1", "reserve2", "reserve3", "reserve4", "reserve5",
        "oplusreserve1", "oplusreserve2", "oplusreserve3", "oplusreserve4", "oplusreserve5",
        // MediaTek RF / NV / unlock state
        "nvdata", "nvram", "nvcfg", "protect1", "protect2", "proinfo", "otp", "seccfg",
        // Pixel / Samsung / Exynos unique partitions
        "efs", "efs_backup", "cpefs", "nv_protected", "modem_userdata",
        // Unlock state / FRP / rescue / security / GPT
        "devinfo", "frp", "rescue", "rpmb", "gpt", "primary", "backup"
    };

    public static bool IsAlwaysProtectedPartition(string name)
        => AlwaysProtectedPartitions.Contains(StripSlotSuffix(name));

    /// <summary>
    /// Factory reserve partitions that must never be casually formatted or deleted.
    /// </summary>
    public static bool IsProtectedReservePartition(string name)
    {
        var baseName = StripSlotSuffix(name);
        return baseName.StartsWith("reserve", StringComparison.OrdinalIgnoreCase) && baseName.Length > 7 ||
               baseName.StartsWith("oplusreserve", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Partitions that may carry or enforce Anti-Rollback (ARB) version checks.
    /// </summary>
    private static readonly HashSet<string> ArbSensitivePartitions = new(StringComparer.OrdinalIgnoreCase)
    {
        "xbl", "xbl_config", "abl", "aop", "aop_config", "tz", "hyp",
        "keymaster", "keymint", "devcfg", "featenabler", "uefisecapp",
        "uefi", "shrm", "cpucp", "qupfw", "multiimgoem", "multiimgqti",
        "vbmeta", "vbmeta_system", "vbmeta_vendor", "boot", "init_boot",
        "vendor_boot", "recovery", "dtbo"
    };

    public static bool IsArbSensitivePartition(string name)
        => ArbSensitivePartitions.Contains(StripSlotSuffix(name));

    /// <summary>
    /// Common physical/bootloader partitions flashed before switching to fastbootd in standard mode.
    /// </summary>
    private static readonly HashSet<string> BootloaderPreferredPartitions = new(StringComparer.OrdinalIgnoreCase)
    {
        "boot", "init_boot", "vendor_boot", "recovery", "dtbo",
        "vbmeta", "vbmeta_system", "vbmeta_vendor",
        "abl", "xbl", "xbl_config", "xbl_ramdump", "aop", "aop_config",
        "tz", "hyp", "devcfg", "keymaster", "keymint", "featenabler",
        "imagefv", "uefisecapp", "uefi", "shrm", "cpucp", "qupfw",
        "multiimgoem", "multiimgqti", "modem", "dsp", "bluetooth",
        "oplusstanvbk", "mdm_oem_stanvbk", "oem_cust1", "cmnlib", "cmnlib64",
        "storsec", "spunvm", "splash", "logo", "engineering_cdt", "cdt"
    };

    public static bool IsLogicalPartition(string name, IReadOnlySet<string>? deviceLogicalSet = null)
    {
        var baseName = StripSlotSuffix(name);
        if (deviceLogicalSet != null && deviceLogicalSet.Contains(baseName))
            return true;
        return DefaultLogicalPartitions.Contains(baseName);
    }

    public static bool IsUserDataPartition(string name)
        => UserDataPartitions.Contains(StripSlotSuffix(name));

    public static bool IsCowPartition(string name)
        => name.EndsWith("-cow", StringComparison.OrdinalIgnoreCase) ||
           name.EndsWith("_cow", StringComparison.OrdinalIgnoreCase);

    public static bool IsBootloaderPartition(string name, IReadOnlySet<string>? deviceLogicalSet = null)
    {
        var baseName = StripSlotSuffix(name);
        if (IsLogicalPartition(baseName, deviceLogicalSet))
            return false;
        return BootloaderPreferredPartitions.Contains(baseName) || !IsUserDataPartition(baseName);
    }

    public static string StripSlotSuffix(string partitionName)
    {
        if (partitionName.EndsWith("_a", StringComparison.OrdinalIgnoreCase) ||
            partitionName.EndsWith("_b", StringComparison.OrdinalIgnoreCase))
            return partitionName[..^2];
        return partitionName;
    }

    public static string DetectVendorTag(string partitionName)
    {
        var baseName = StripSlotSuffix(partitionName);
        if (baseName.StartsWith("my_", StringComparison.OrdinalIgnoreCase))
            return "欧加真";
        if (baseName.Equals("mi_ext", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("cust", StringComparison.OrdinalIgnoreCase))
            return "小米";
        if (IsLogicalPartition(baseName))
            return "动态";
        if (IsUserDataPartition(baseName))
            return "数据";
        return "物理";
    }
}
