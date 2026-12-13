// Nitro.Continuity.Linux: MAP (MAS client + MNS server) and PBAP over BlueZ sockets, reusing Nitro.Continuity's OBEX code.
// Copyright (c) 2026 Nitrobyte.

using System.Text;
using Nitro.Continuity.Linux.BlueZ;
using Nitro.Continuity.Linux.Native;
using Nitro.Continuity.Linux.Sdp;
using Nitro.Continuity.Map;
using Nitro.Continuity.Obex;

namespace Nitro.Continuity.Linux.Obex;

// Design (vs. obexd, org.bluez.obex on the session bus): we talk OBEX ourselves so the exact MAP/PBAP code that the
// Windows build uses (and the tests cover) runs here too, with no extra daemon and no temp-file transfers. The client side
// finds the channel with our own SDP query (SdpClient) and connects an RFCOMM socket; the MNS server side is a
// ProfileManager1 registration (bluetoothd owns the SDP record + listening socket and passes each connection's fd).
// obexd caveat: when bluez-obexd gets D-Bus activated it registers its own MNS (RFCOMM 17) and, for its MAP sessions,
// turns notifications on itself. Our MNS uses a different channel; if both records exist the iPhone picks one (UNVERIFIED
// which) — on AngoraOS do not let anything else open MAP sessions to the same phone.

public sealed class ServiceNotAdvertisedException(ushort shortId, string detail)
    : Exception($"Bluetooth service 0x{shortId:X4} not available: {detail}")
{
    public ushort ShortId { get; } = shortId;
}

/// <summary>Where a phone service listens, from its SDP record.</summary>
public sealed record ServiceEndpoint(ushort ShortId, byte? RfcommChannel, ushort? L2capPsm, SdpRecord Record)
{
    /// <summary>
    /// RFCOMM first: our L2CAP sockets run in Basic mode and GOEP 2.0 asks for ERTM (BlueZ's own ConnectProfile client has
    /// the same limitation, see report); RFCOMM is what every iPhone MAS/PSE record carries.
    /// </summary>
    public static ServiceEndpoint? Choose(ushort shortId, IReadOnlyList<SdpRecord> records)
    {
        var rec = records.FirstOrDefault(r => r.HasServiceClass(shortId) && r.RfcommChannel is not null)
                  ?? records.FirstOrDefault(r => r.HasServiceClass(shortId) && r.GoepL2capPsm is not null);
        return rec is null ? null : new ServiceEndpoint(shortId, rec.RfcommChannel, rec.RfcommChannel is null ? rec.GoepL2capPsm : null, rec);
    }
}

/// <summary>An OBEX session to one of the iPhone's services (MAS 0x1132, PSE 0x112F) over a Bluetooth socket.</summary>
public sealed class LinuxObexSession : IAsyncDisposable
{
    private UnixSocketStream? _socket;

    public ObexClient Obex { get; private set; } = null!;
    public ServiceEndpoint Endpoint { get; private set; } = null!;

    public static async Task<LinuxObexSession> OpenAsync(ulong address, ushort shortId, Guid target, CancellationToken ct = default)
    {
        IReadOnlyList<SdpRecord> records;
        try { records = await SdpClient.SearchAsync(address, shortId, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException) { throw new ServiceNotAdvertisedException(shortId, $"SDP failed: {e.Message}"); }
        var ep = ServiceEndpoint.Choose(shortId, records) ?? throw new ServiceNotAdvertisedException(shortId, "not advertised");

        var s = new LinuxObexSession { Endpoint = ep };
        try
        {
            s._socket = ep.RfcommChannel is { } ch
                ? await BluetoothSocket.ConnectRfcommAsync(address, ch, ct).ConfigureAwait(false)
                : await BluetoothSocket.ConnectL2capAsync(address, ep.L2capPsm!.Value, ct).ConfigureAwait(false);
            s.Obex = new ObexClient(s._socket, s._socket);
            await s.Obex.ConnectAsync(target, ct).ConfigureAwait(false);
            return s;
        }
        catch
        {
            await s.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Obex is not null)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await Obex.DisconnectAsync(cts.Token).ConfigureAwait(false); } catch (Exception) { }
            await Obex.DisposeAsync().ConfigureAwait(false);
        }
        _socket?.Dispose();
        _socket = null;
    }
}

/// <summary>MAP client (MCE) to the iPhone's MAS: folders, listings, GetMessage, PushMessage, notification registration.</summary>
public sealed class LinuxMapClient : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LinuxObexSession? _session;

    public bool IsConnected => _session is not null;
    public ServiceEndpoint? Endpoint => _session?.Endpoint;

    /// <summary>Throws <see cref="ObexException"/> (ServiceUnavailable = busy with another MCE) or
    /// <see cref="ServiceNotAdvertisedException"/> ("Bildirimleri Göster" off / not paired).</summary>
    public async Task ConnectAsync(ulong address, CancellationToken ct = default)
    {
        await DisconnectAsync().ConfigureAwait(false);
        _session = await LinuxObexSession.OpenAsync(address, Bluetooth.BluetoothUuids.MapMas, MapUuids.MasTarget, ct).ConfigureAwait(false);
    }

    private ObexClient Obex => _session?.Obex ?? throw new InvalidOperationException("MAP not connected.");
    private uint Conn => Obex.ConnectionId ?? 0;

    private async Task<T> Locked<T>(Func<Task<T>> f)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { return await f().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    public Task<IReadOnlyList<string>> ListFoldersAsync(string path = "telecom/msg", CancellationToken ct = default) => Locked(async () =>
    {
        await Obex.SetFolderAsync(path, ct).ConfigureAwait(false);
        var (_, body) = await Obex.GetAsync(MapFolders.GetFolderListing(Conn), ct).ConfigureAwait(false);
        return MapFolders.ParseFolderListing(Encoding.UTF8.GetString(body));
    });

    public Task<IReadOnlyList<MapMessageListItem>> GetMessagesListingAsync(string folder = "inbox", ushort max = 50, CancellationToken ct = default) => Locked(async () =>
    {
        await Obex.SetFolderAsync("telecom/msg", ct).ConfigureAwait(false);
        var (_, body) = await Obex.GetAsync(MapRequests.GetMessagesListing(Conn, folder, max), ct).ConfigureAwait(false);
        return MapXml.ParseMessageListing(Encoding.UTF8.GetString(body));
    });

    public Task<BMessage> GetMessageAsync(string handle, CancellationToken ct = default) => Locked(async () =>
    {
        var (_, body) = await Obex.GetAsync(MapRequests.GetMessage(Conn, handle), ct).ConfigureAwait(false);
        return BMessage.Parse(Encoding.UTF8.GetString(body));
    });

    /// <summary>Sends via "outbox". Returns the MAP handle from the response Name header (may be null).</summary>
    public Task<string?> PushMessageAsync(string tel, string text, string? name = null, CancellationToken ct = default) => Locked(async () =>
    {
        await Obex.SetFolderAsync("telecom/msg", ct).ConfigureAwait(false);
        var resp = await Obex.PutAsync(MapRequests.PushMessage(Conn, BMessage.Outgoing(tel, text, name).ToBytes()), ct).ConfigureAwait(false);
        if (resp.Response is not (ObexResponseCode.Success or ObexResponseCode.Created or ObexResponseCode.Accepted))
            throw new ObexException($"PushMessage failed: {resp.Response}", resp.Response);
        return resp.Find(ObexHeaderId.Name)?.Text;
    });

    public Task<bool> SetNotificationRegistrationAsync(bool on, CancellationToken ct = default) => Locked(async () =>
    {
        var r = await Obex.PutAsync(MapRequests.SetNotificationRegistration(Conn, on), ct).ConfigureAwait(false);
        return r.Response == ObexResponseCode.Success;
    });

    public async Task DisconnectAsync()
    {
        if (_session is null) return;
        await _session.DisposeAsync().ConfigureAwait(false);
        _session = null;
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}

/// <summary>
/// MAP Message Notification Server: ProfileManager1.RegisterProfile(0x1133, role server). bluetoothd builds the SDP
/// record from its MNS template (src/profile.c, MAP 1.4, GoepL2capPsm), listens on our RFCOMM channel (and an auto L2CAP
/// PSM, ERTM) and passes every incoming connection to Profile1.NewConnection; each is served by <see cref="MnsSession"/>.
/// </summary>
public sealed class LinuxMnsServer : IAsyncDisposable
{
    /// <summary>
    /// Away from BlueZ's MNS default (17, which obexd takes), PBAP 15, MAS 16, FTP 10, OPP 9, HFP 7/13, HSP 6/12.
    /// UNVERIFIED that no other AngoraOS component uses these.
    /// </summary>
    public static readonly ushort[] CandidateChannels = [26, 27, 28];

    private readonly BlueZClient _bluez;
    private readonly BlueZProfileHandler _handler = new(ExportPaths.MnsProfile);
    private uint _nextConnId;
    private bool _registered;

    public LinuxMnsServer(BlueZClient bluez)
    {
        _bluez = bluez;
        _handler.NewConnection += OnConnection;
        _handler.Released += () => _registered = false;
    }

    public event Action<byte?, IReadOnlyList<MapEvent>>? EventReport;
    public bool IsRunning => _registered;
    public ushort? Channel { get; private set; }
    public string? LastError { get; private set; }

    public async Task<bool> StartAsync()
    {
        if (_registered) return true;
        _bluez.Connection.AddMethodHandler(_handler);
        foreach (var ch in CandidateChannels)
        {
            try
            {
                await _bluez.RegisterProfileAsync(_handler.Path, MapUuids.MnsServiceClass, BlueZProfileHandler.MnsOptions(ch)).ConfigureAwait(false);
                _registered = true;
                Channel = ch;
                return true;
            }
            catch (Exception e) when (DBus.DBusMarshal.ErrorName(e) == BlueZNames.ErrorAlreadyExists)
            {
                // Our own earlier registration (e.g. after a daemon restart without Unregister) — try to clear it once.
                try { await _bluez.UnregisterProfileAsync(_handler.Path).ConfigureAwait(false); } catch (Exception) { }
                LastError = e.Message;
            }
            catch (Exception e) { LastError = e.Message; }
        }
        _bluez.Connection.RemoveMethodHandler(_handler.Path);
        return false;
    }

    private void OnConnection(string devicePath, UnixSocketStream stream, IReadOnlyDictionary<string, Tmds.DBus.Protocol.VariantValue> props)
    {
        var session = new MnsSession(Interlocked.Increment(ref _nextConnId));
        session.EventReport += (mas, events) => EventReport?.Invoke(mas, events);
        session.ParseError += e => LastError = e.Message;
        _ = Task.Run(async () =>
        {
            using (stream)
            {
                try { await session.ServeAsync(stream, stream).ConfigureAwait(false); }
                catch (Exception e) { LastError = e.Message; }
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_registered)
        {
            try { await _bluez.UnregisterProfileAsync(_handler.Path).ConfigureAwait(false); } catch (Exception) { }
            _registered = false;
        }
        _bluez.Connection.RemoveMethodHandler(_handler.Path);
    }
}

/// <summary>PBAP client (read-only pull of telecom/pb.vcf). Requires "Kişileri Eşitle" on the iPhone.</summary>
public static class LinuxPbapClient
{
    public static async Task<string> PullPhoneBookAsync(ulong address, string name = "telecom/pb.vcf", CancellationToken ct = default)
    {
        await using var s = await LinuxObexSession.OpenAsync(address, Bluetooth.BluetoothUuids.PbapPse, PbapUuids.PseTarget, ct).ConfigureAwait(false);
        var (_, body) = await s.Obex.GetAsync(PbapRequests.PullPhoneBook(s.Obex.ConnectionId ?? 0, name), ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(body);
    }
}
