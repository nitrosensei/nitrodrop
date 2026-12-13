// NitroDrop.Linux: clipboard ⇄ NitroDrop through wl-clipboard (wl-paste / wl-copy; KWin offers the data-control
// protocol they use). Same idea as the Windows ClipboardBridge: the clipboard travels as an ordinary share
// (text → .txt, image → .png, link → URL) and a received single text / image / link goes back onto the clipboard.
// Copyright (c) 2026 Nitrobyte.

using System.Diagnostics;
using System.Text;

namespace NitroDrop.Linux.Daemon;

public sealed record ClipboardContent(IReadOnlyList<string> Files, Uri? Link, string Summary);

public sealed class WaylandClipboard(string tempDir, Action<string>? log)
{
    private const long MaxText = 1 << 20;

    public static bool Available => Which("wl-paste") && Which("wl-copy");

    private static bool Which(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin").Split(':').Any(d => File.Exists(Path.Combine(d, exe)));

    /// <summary>What the clipboard holds now, as something we can send; null when empty or unreadable.</summary>
    public async Task<ClipboardContent?> ReadAsync(CancellationToken ct)
    {
        var types = (await RunAsync("wl-paste", ["--list-types"], null, ct))?.Text?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        if (types.Length == 0) return null;
        if (types.Contains("text/uri-list"))
        {
            var uris = (await RunAsync("wl-paste", ["--no-newline", "--type", "text/uri-list"], null, ct))?.Text ?? "";
            var files = uris.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(u => u.StartsWith("file://", StringComparison.Ordinal))
                .Select(u => Uri.UnescapeDataString(new Uri(u).AbsolutePath))
                .Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
            if (files.Count > 0) return new(files, null, files.Count == 1 ? Path.GetFileName(files[0]) : $"{files.Count} öge");
        }
        if (types.FirstOrDefault(t => t == "image/png") is { } img)
        {
            var path = NewTemp("png");
            var r = await RunAsync("wl-paste", ["--no-newline", "--type", img], null, ct, saveTo: path);
            if (r?.Code == 0 && new FileInfo(path).Length > 0) return new([path], null, "Görüntü");
        }
        if (types.Any(t => t.StartsWith("text/plain", StringComparison.Ordinal) || t is "UTF8_STRING" or "TEXT" or "STRING"))
        {
            var text = (await RunAsync("wl-paste", ["--no-newline", "--type", "text/plain;charset=utf-8"], null, ct))?.Text
                       ?? (await RunAsync("wl-paste", ["--no-newline"], null, ct))?.Text;
            var trimmed = text?.Trim() ?? "";
            if (trimmed.Length == 0) return null;
            if (!trimmed.Contains(' ') && Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
                return new([], uri, uri.Host);
            var path = NewTemp("txt");
            await File.WriteAllTextAsync(path, text, new UTF8Encoding(true), ct);   // BOM: iOS then reads it as UTF-8
            var preview = trimmed.Length > 40 ? trimmed[..40] + "…" : trimmed;
            return new([path], null, $"“{preview.ReplaceLineEndings(" ")}”");
        }
        return null;
    }

    /// <summary>Puts a received single text / image / link on the clipboard. Returns what was copied (for the notification).</summary>
    public async Task<string?> WriteAsync(IReadOnlyList<string> paths, IReadOnlyList<string> links, CancellationToken ct)
    {
        if (paths.Count == 0 && links.Count > 0)
        {
            await RunAsync("wl-copy", ["--type", "text/plain;charset=utf-8"], string.Join("\n", links), ct, detach: true);
            return "Bağlantı panoya kopyalandı";
        }
        if (paths.Count != 1 || !File.Exists(paths[0])) return null;
        var p = paths[0];
        var ext = Path.GetExtension(p).ToLowerInvariant();
        if (ext == ".txt" && new FileInfo(p).Length <= MaxText)
        {
            var text = await File.ReadAllTextAsync(p, ct);
            await RunAsync("wl-copy", ["--type", "text/plain;charset=utf-8"], text, ct, detach: true);
            return "Metin panoya kopyalandı";
        }
        var mime = ext switch { ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", _ => null };
        if (mime != null)
        {
            await RunAsync("wl-copy", ["--type", mime], null, ct, detach: true, stdinFile: p);
            return "Görüntü panoya kopyalandı";
        }
        return null;
    }

    private string NewTemp(string ext)
    {
        Directory.CreateDirectory(tempDir);
        foreach (var old in new DirectoryInfo(tempDir).EnumerateFiles().Where(f => f.CreationTimeUtc < DateTime.UtcNow.AddDays(-1)))
            try { old.Delete(); } catch (IOException) { }
        return Path.Combine(tempDir, $"Pano {DateTime.Now:yyyy-MM-dd HH.mm.ss}.{ext}");
    }

    private sealed record Result(int Code, string? Text);

    private async Task<Result?> RunAsync(string exe, string[] args, string? stdin, CancellationToken ct,
        string? saveTo = null, bool detach = false, string? stdinFile = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin != null || stdinFile != null,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi)!;
            if (stdin != null) { await p.StandardInput.WriteAsync(stdin); p.StandardInput.Close(); }
            else if (stdinFile != null)
            {
                await using (var f = File.OpenRead(stdinFile)) await f.CopyToAsync(p.StandardInput.BaseStream, ct);
                p.StandardInput.Close();
            }
            if (detach)
            {
                // wl-copy forks and keeps serving the selection; its parent exits once the data is taken over.
                using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
                t.CancelAfter(5000);
                try { await p.WaitForExitAsync(t.Token); } catch (OperationCanceledException) { }
                return new Result(p.HasExited ? p.ExitCode : 0, null);
            }
            string? text = null;
            if (saveTo != null)
            {
                await using var f = File.Create(saveTo);
                await p.StandardOutput.BaseStream.CopyToAsync(f, ct);
            }
            else text = await p.StandardOutput.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            return new Result(p.ExitCode, p.ExitCode == 0 ? text : null);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            log?.Invoke($"{exe}: {e.Message}");
            return null;
        }
    }
}
