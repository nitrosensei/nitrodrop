// NitroDrop.Linux: paired-device record for AngoraOS apps that talk to paired peers themselves (Müzik's sync over
// /nitrosync/v1, docs/muzik-senkron.md). Copyright (c) 2026 Nitrobyte.
//
// ~/.config/angora/drop/esler.json, mode 0600:
//   {"surum":1, "benimKimlik":"<our device id>", "esler":{"<peer id>":{"ad":..., "anahtar":"<b64 HMAC key>",
//    "pin":"<sha256 hex of the peer's TLS certificate DER>", "benimKimlik":"<our id>", "eslesme":"<ISO time>"}}}
// The key is the Nitro.Sync pairing key (RequestAuth HMAC); pin is what the client checks the server certificate against.

using System.Text.Json;
using System.Text.Json.Nodes;
using Nitro.Sync.Security;

namespace NitroDrop.Linux.Daemon;

public static class PairingExport
{
    public static void Write(string path, PeerStore store, Action<string>? log)
    {
        try
        {
            var esler = new JsonObject();
            foreach (var p in store.Peers)
            {
                esler[p.DeviceId] = new JsonObject
                {
                    ["ad"] = p.Name,
                    ["anahtar"] = Convert.ToBase64String(store.KeyOf(p)),
                    ["pin"] = p.CertSha256,
                    ["benimKimlik"] = store.DeviceId,
                    ["eslesme"] = p.PairedAt.ToString("O"),
                };
            }
            var root = new JsonObject { ["surum"] = 1, ["benimKimlik"] = store.DeviceId, ["esler"] = esler };
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".yeni";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                if (OperatingSystem.IsLinux()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                JsonSerializer.Serialize(fs, root, new JsonSerializerOptions { WriteIndented = true });
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"esler.json: {e.Message}");
        }
    }
}
