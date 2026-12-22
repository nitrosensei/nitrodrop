// NitroDrop.Linux: "at most one" holder for the node that lives on the Apple link. Copyright (c) 2026 Nitrobyte.

namespace NitroDrop.Linux.Daemon;

/// <summary>
/// Keeps one <typeparamref name="T"/> alive for the current link (its key), or none. The radio reports every status and
/// peer change, often milliseconds apart, while creating the node takes over a second: changes are therefore handled
/// one at a time and the wanted key is read again inside the lock, before and after creating. Without that, two nodes
/// with the same service id came up on awdl0 and the loser was never stopped.
/// </summary>
/// <param name="wanted">Key of the link the node should be on now; null = no node.</param>
public sealed class LinkSlot<T>(Func<string?> wanted, Func<string, Task<T>> create, Func<T, ValueTask> dispose) where T : class
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile T? _current;
    private string? _key;

    public T? Current => _current;

    /// <summary>Brings the holder in line with <c>wanted</c>. True when something was created or removed.</summary>
    public async Task<bool> SyncAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool changed = false;
            for (int i = 0; i < 5; i++)
            {
                var key = wanted();
                if (key == (_current == null ? null : _key)) return changed;
                changed = true;
                if (_current is { } old)
                {
                    _current = null;
                    _key = null;
                    await dispose(old).ConfigureAwait(false);
                }
                if (key == null) continue;
                var made = await create(key).ConfigureAwait(false);
                _key = key;
                _current = made;   // checked against wanted() again at the top of the loop
            }
            return changed;
        }
        finally { _gate.Release(); }
    }
}
