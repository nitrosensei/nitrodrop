// NitroDrop.Linux: this machine as NitroDrop peers should see it (name, hardware, folders). Copyright (c) 2026 Nitrobyte.

using AirDrop.Core.Devices;

namespace NitroDrop.Linux.Daemon;

public static class LinuxHost
{
    /// <summary>The platform marker sent to NitroDrop peers (HostDevice.Platform); peers pick the AngoraOS icon from it.</summary>
    public const string Platform = "angoraos";

    /// <summary>SMBIOS strings from /sys/class/dmi/id (readable without root) → manufacturer, model, chassis.</summary>
    public static HostDevice Detect()
    {
        string? R(string f)
        {
            try { var s = File.ReadAllText("/sys/class/dmi/id/" + f).Trim(); return s.Length == 0 ? null : s; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
        var strings = new SmbiosStrings(R("sys_vendor"), R("product_name"), R("product_family"), R("product_version"),
            R("board_vendor"), R("board_name"));
        var (mf, model) = PcModelNames.Clean(strings);
        var chassis = int.TryParse(R("chassis_type"), out var t) ? HostChassis.FromSmbios(t) : HostChassis.Unknown;
        if (chassis == HostChassis.Unknown && Directory.Exists("/sys/class/power_supply") &&
            Directory.EnumerateDirectories("/sys/class/power_supply", "BAT*").Any())
            chassis = HostChassis.Laptop;
        return new HostDevice { Manufacturer = mf, Model = model, Chassis = chassis, Platform = Platform }.Sanitized();
    }

    /// <summary>PRETTY_HOSTNAME from /etc/machine-info (hostnamectl --pretty), else the host name.</summary>
    public static string DeviceName()
    {
        try
        {
            foreach (var line in File.ReadAllLines("/etc/machine-info"))
                if (line.StartsWith("PRETTY_HOSTNAME=", StringComparison.Ordinal))
                {
                    var v = line["PRETTY_HOSTNAME=".Length..].Trim().Trim('"');
                    if (v.Length > 0) return v;
                }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return Environment.MachineName;
    }

    /// <summary>XDG_DOWNLOAD_DIR from ~/.config/user-dirs.dirs (AngoraOS: ~/İndirilenler), else ~/İndirilenler.</summary>
    public static string DownloadFolder()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var cfg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(home, ".config");
        try
        {
            foreach (var line in File.ReadAllLines(Path.Combine(cfg, "user-dirs.dirs")))
            {
                var l = line.Trim();
                if (!l.StartsWith("XDG_DOWNLOAD_DIR=", StringComparison.Ordinal)) continue;
                var v = l["XDG_DOWNLOAD_DIR=".Length..].Trim().Trim('"').Replace("$HOME", home);
                if (v.Length > 0 && v != home) return v;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return Path.Combine(home, "İndirilenler");
    }

    /// <summary>~/.local/share/angora-drop: TLS identity, paired devices, logs.</summary>
    public static string StateFolder()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x ? x : Path.Combine(home, ".local", "share");
        return Path.Combine(data, "angora-drop");
    }

    public static string AngoraConfigFolder()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var cfg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(home, ".config");
        return Path.Combine(cfg, "angora");
    }
}
