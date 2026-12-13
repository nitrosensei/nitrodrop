// NitroDrop.Linux: the AngoraOS settings NitroDrop follows (~/.config/angora/ayarlar.json, written by Sistem Ayarları
// → NitroDrop). Copyright (c) 2026 Nitrobyte.
//
// The file is the single source of truth: the settings pane writes it, the daemon watches it, and the daemon writes
// back only its own keys (visibility through D-Bus, "Everyone for 10 minutes" running out) with an atomic replace.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace NitroDrop.Linux.Daemon;

/// <summary>Who may see and send to this computer.</summary>
public enum Visibility
{
    /// <summary>Not advertised, /Discover empty, every request declined.</summary>
    Off,
    /// <summary>Only devices paired with NitroDrop (6-digit code).</summary>
    PairedOnly,
    /// <summary>Everyone nearby, falls back to <see cref="PairedOnly"/> after 10 minutes (like iOS).</summary>
    Everyone10Min,
    /// <summary>Everyone nearby.</summary>
    Everyone,
}

public sealed record DropSettings(
    bool Enabled, Visibility Visibility, bool AppleRadio, bool SharedClipboard, string? DeviceName, string? ReceiveFolder)
{
    public Visibility Effective => Enabled ? Visibility : Visibility.Off;

    /// <summary>D-Bus / settings word for a visibility.</summary>
    public static string Word(Visibility v) => v switch
    {
        Visibility.Off => "kapali",
        Visibility.PairedOnly => "kisiler",
        Visibility.Everyone10Min => "herkes10",
        _ => "herkes",
    };

    public static Visibility? Parse(string? word) => word?.Trim().ToLowerInvariant() switch
    {
        "kapali" or "off" => Visibility.Off,
        "kisiler" or "eslesmis" or "paired" => Visibility.PairedOnly,
        "herkes10" or "herkes-10" => Visibility.Everyone10Min,
        "herkes" or "everyone" => Visibility.Everyone,
        _ => null,
    };
}

public sealed class AngoraSettings : IDisposable
{
    // Keys shared with desktop/uygulamalar/ayarlar/bolmeler/NitroDrop.qml.
    public const string KeyEnabled = "nitrodrop", KeyWho = "nitrodrop_kim", KeyApple = "nitrodrop_apple",
        KeyClipboard = "ortak_pano", KeyName = "nitrodrop_ad", KeyFolder = "nitrodrop_klasor";

    private readonly string _path;
    private readonly FileSystemWatcher? _watcher;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private DropSettings _current;
    private Timer? _debounce;

    public event Action<DropSettings>? Changed;

    public AngoraSettings(string path, Action<string>? log)
    {
        _path = path;
        _log = log;
        _current = Read();
        var dir = Path.GetDirectoryName(path)!;
        try
        {
            Directory.CreateDirectory(dir);
            _watcher = new FileSystemWatcher(dir, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            _watcher.Changed += (_, _) => Poke();
            _watcher.Created += (_, _) => Poke();
            _watcher.Renamed += (_, _) => Poke();   // ayar_yaz: write ".yeni" then os.replace
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log?.Invoke($"settings watch failed: {e.Message}");
        }
    }

    public string FilePath => _path;
    public DropSettings Current { get { lock (_gate) return _current; } }

    private void Poke()
    {
        lock (_gate)
        {
            _debounce?.Dispose();
            _debounce = new Timer(_ => Reload(), null, 150, Timeout.Infinite);
        }
    }

    private void Reload()
    {
        var next = Read();
        bool changed;
        lock (_gate)
        {
            changed = next != _current;
            _current = next;
        }
        if (changed) Changed?.Invoke(next);
    }

    private JsonObject ReadJson()
    {
        try
        {
            if (File.Exists(_path) && JsonNode.Parse(File.ReadAllText(_path)) is JsonObject o) return o;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            _log?.Invoke($"settings: {e.Message}");
        }
        return new JsonObject();
    }

    private DropSettings Read()
    {
        var o = ReadJson();
        bool B(string k, bool def) => o[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : def;
        string? S(string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
        int who = o[KeyWho] is JsonValue w && w.TryGetValue<int>(out var i) ? i : 2;
        var vis = who switch { 0 => Visibility.PairedOnly, 1 => Visibility.Everyone10Min, _ => Visibility.Everyone };
        return new DropSettings(B(KeyEnabled, true), vis, B(KeyApple, false), B(KeyClipboard, false), S(KeyName), S(KeyFolder));
    }

    /// <summary>Writes NitroDrop's own keys back (read-modify-write, atomic rename like araclar.ayar_yaz).</summary>
    public void Write(Visibility v) => Edit(o =>
    {
        if (v == Visibility.Off) o[KeyEnabled] = false;
        else
        {
            o[KeyEnabled] = true;
            o[KeyWho] = v switch { Visibility.PairedOnly => 0, Visibility.Everyone10Min => 1, _ => 2 };
        }
    });

    public void WriteApple(bool on) => Edit(o => o[KeyApple] = on);

    private void Edit(Action<JsonObject> change)
    {
        lock (_gate)
        {
            var o = ReadJson();
            change(o);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".nitrodrop";
            File.WriteAllText(tmp, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            File.Move(tmp, _path, overwrite: true);
        }
        Reload();
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        lock (_gate) _debounce?.Dispose();
    }
}
