// NitroDrop.Linux: how long the Wi-Fi card stays with an iPhone that opened its AirDrop sheet.
// Copyright (c) 2026 Nitrobyte.

namespace NitroDrop.Linux.Daemon;

/// <summary>
/// Opens on the first advert and lives as long as adverts keep coming. After a file arrived it closes soon even though
/// the sheet (and its adverts) may stay on the phone's screen, and opens again only for a new sheet: after a pause.
/// </summary>
public sealed class SenderWindow
{
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(30), AfterFile = TimeSpan.FromSeconds(15), NewSheet = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    private DateTime _until, _last;
    private bool _done;

    public DateTime Until { get { lock (_gate) return _until; } }

    /// <summary>An advert was heard. True = the window just opened.</summary>
    public bool Heard(DateTime now)
    {
        lock (_gate)
        {
            bool sameSheet = now - _last < NewSheet;
            _last = now;
            if (_done && sameSheet) return false;
            _done = false;
            bool opened = _until <= now;
            _until = now + Hold;
            return opened;
        }
    }

    /// <summary>A file arrived: give the card back after a short wait for the next one.</summary>
    public void Done(DateTime now)
    {
        lock (_gate)
        {
            if (_until <= now) return;
            _done = true;
            _until = now + AfterFile;
        }
    }
}
