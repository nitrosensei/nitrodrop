// Nitro.Continuity.Linux: objects we export for bluetoothd to call (Agent1, Profile1, LEAdvertisement1).
// Copyright (c) 2026 Nitrobyte.

using Nitro.Continuity.Linux.Native;
using Nitro.Continuity.Runtime;
using Tmds.DBus.Protocol;

namespace Nitro.Continuity.Linux.BlueZ;

/// <summary>Object path root for everything this library exports on the system bus.</summary>
public static class ExportPaths
{
    public const string Root = "/tr/com/nitrobyte/continuity";
    public const string Agent = Root + "/agent";
    public const string Advertisement = Root + "/adv0";
    public const string MnsProfile = Root + "/profile/mns";
}

/// <summary>
/// org.bluez.Agent1 (doc/org.bluez.Agent.rst) backed by <see cref="IPairingPrompt"/>. Capability "KeyboardDisplay":
/// numeric comparison → <see cref="PairingKind.ConfirmPinMatch"/>, passkey entry → ProvidePin, display → DisplayPin.
/// Method calls are answered asynchronously (MethodContext.DisposesAsynchronously) so the UI can take its time.
/// AuthorizeService is accepted only for the phone being paired/used (HFP to PipeWire, MNS to us); others are rejected.
/// </summary>
public sealed class BlueZAgent(BlueZClient bluez, string path = ExportPaths.Agent) : IPathMethodHandler
{
    public const string Capability = "KeyboardDisplay";

    public string Path { get; } = path;
    public bool HandlesChildPaths => false;

    /// <summary>The UI prompt; null = reject every request (no UI attached).</summary>
    public IPairingPrompt? Prompt { get; set; }
    /// <summary>Device paths whose service authorizations we accept (the chosen iPhone).</summary>
    public HashSet<string> TrustedDevices { get; } = new(StringComparer.Ordinal);

    /// <summary>Raised when bluetoothd cancels an outstanding request (pairing timed out on the phone).</summary>
    public event Action? Canceled;

    private CancellationTokenSource _pending = new();

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        var req = context.Request;
        if (req.InterfaceAsString == BlueZNames.Introspectable)
        {
            context.ReplyIntrospectXml([IntrospectionXml.DBusIntrospectable], Array.Empty<string>());
            return ValueTask.CompletedTask;
        }
        if (req.InterfaceAsString != BlueZNames.Agent) { context.ReplyUnknownMethodError(); return ValueTask.CompletedTask; }

        var r = req.GetBodyReader();
        string member = req.MemberAsString ?? "";
        switch (member)
        {
            case "Release":
            case "Cancel":
                _pending.Cancel();
                _pending = new CancellationTokenSource();
                if (member == "Cancel") Canceled?.Invoke();
                ReplyEmpty(context);
                return ValueTask.CompletedTask;
            case "RequestConfirmation":
            {
                string dev = r.ReadObjectPathAsString(); uint passkey = r.ReadUInt32();
                Answer(context, async ct => await Confirm(PairingKind.ConfirmPinMatch, dev, passkey.ToString("D6"), ct), null);
                return ValueTask.CompletedTask;
            }
            case "RequestAuthorization":
            {
                string dev = r.ReadObjectPathAsString();
                Answer(context, async ct => await Confirm(PairingKind.ConfirmOnly, dev, null, ct), null);
                return ValueTask.CompletedTask;
            }
            case "DisplayPasskey":
            case "DisplayPinCode":
            {
                // Informational: the phone asks the user to type this code. No reply value; show it, never block bluetoothd.
                string dev = r.ReadObjectPathAsString();
                string code = member == "DisplayPasskey" ? r.ReadUInt32().ToString("D6") : r.ReadString();
                ReplyEmpty(context);
                var prompt = Prompt; var ct0 = _pending.Token;
                if (prompt is not null) _ = Task.Run(() => prompt.ConfirmAsync(PairingKind.DisplayPin, NameOf(dev), code, ct0));
                return ValueTask.CompletedTask;
            }
            case "RequestPasskey":
            case "RequestPinCode":
            {
                string dev = r.ReadObjectPathAsString();
                bool numeric = member == "RequestPasskey";
                context.DisposesAsynchronously = true;
                var prompt = Prompt; var ct = _pending.Token;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        string? pin = prompt is null ? null : await prompt.ProvidePinAsync(NameOf(dev), ct);
                        if (pin is null) { context.ReplyError(BlueZNames.ErrorCanceled, "Canceled by user"); return; }
                        if (numeric)
                        {
                            if (!uint.TryParse(pin, out var pk) || pk > 999999) { context.ReplyError(BlueZNames.ErrorRejected, "Not a 6-digit passkey"); return; }
                            using var w = context.CreateReplyWriter("u"); w.WriteUInt32(pk); context.Reply(w.CreateMessage());
                        }
                        else { using var w = context.CreateReplyWriter("s"); w.WriteString(pin); context.Reply(w.CreateMessage()); }
                    }
                    catch (Exception) { if (!context.ReplySent) context.ReplyError(BlueZNames.ErrorCanceled, "Canceled"); }
                    finally { context.Dispose(); }
                });
                return ValueTask.CompletedTask;
            }
            case "AuthorizeService":
            {
                string dev = r.ReadObjectPathAsString(); r.ReadString();
                if (TrustedDevices.Contains(dev)) ReplyEmpty(context);
                else context.ReplyError(BlueZNames.ErrorRejected, "Not the phone NitroDrop uses");
                return ValueTask.CompletedTask;
            }
            default:
                context.ReplyUnknownMethodError();
                return ValueTask.CompletedTask;
        }
    }

    private string NameOf(string devicePath) => bluez.Objects.GetDevice(devicePath)?.DisplayName ?? "iPhone";

    private async Task<bool> Confirm(PairingKind kind, string devicePath, string? pin, CancellationToken ct)
    {
        if (Prompt is not { } prompt) return false;
        bool ok = await prompt.ConfirmAsync(kind, NameOf(devicePath), pin, ct).ConfigureAwait(false);
        if (ok) TrustedDevices.Add(devicePath);
        return ok;
    }

    private void Answer(MethodContext context, Func<CancellationToken, Task<bool>> decide, object? _)
    {
        context.DisposesAsynchronously = true;
        var ct = _pending.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                if (await decide(ct).ConfigureAwait(false)) ReplyEmpty(context);
                else context.ReplyError(BlueZNames.ErrorRejected, "Rejected by user");
            }
            catch (Exception) { if (!context.ReplySent) context.ReplyError(BlueZNames.ErrorCanceled, "Canceled"); }
            finally { context.Dispose(); }
        });
    }

    internal static void ReplyEmpty(MethodContext context)
    {
        if (context.NoReplyExpected) return;
        using var w = context.CreateReplyWriter(null);
        context.Reply(w.CreateMessage());
    }
}

/// <summary>
/// org.bluez.Profile1 (doc/org.bluez.Profile.rst): bluetoothd hands us an already connected socket in NewConnection
/// (o device, h fd, a{sv} fd_properties). Used for the MAP MNS server role.
/// </summary>
public sealed class BlueZProfileHandler(string path) : IPathMethodHandler
{
    public string Path { get; } = path;
    public bool HandlesChildPaths => false;

    /// <summary>(device path, connected socket, fd properties: "Version", "Features", "PSM"…). The handler owns the stream.</summary>
    public event Action<string, UnixSocketStream, IReadOnlyDictionary<string, VariantValue>>? NewConnection;
    public event Action<string>? DisconnectionRequested;
    public event Action? Released;

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        var req = context.Request;
        if (req.InterfaceAsString == BlueZNames.Introspectable)
        {
            context.ReplyIntrospectXml([IntrospectionXml.DBusIntrospectable], Array.Empty<string>());
            return ValueTask.CompletedTask;
        }
        if (req.InterfaceAsString != BlueZNames.Profile) { context.ReplyUnknownMethodError(); return ValueTask.CompletedTask; }
        var r = req.GetBodyReader();
        switch (req.MemberAsString)
        {
            case "NewConnection":
            {
                string dev = r.ReadObjectPathAsString();
                var fd = r.ReadHandle<FdHandle>();
                var props = r.ReadDictionaryOfStringToVariantValue();
                if (fd is null || fd.IsInvalid) { context.ReplyError(BlueZNames.ErrorRejected, "No file descriptor"); return ValueTask.CompletedTask; }
                UnixSocketStream stream;
                try { stream = new UnixSocketStream(fd); }
                catch (Exception e) { fd.Dispose(); context.ReplyError(BlueZNames.ErrorRejected, e.Message); return ValueTask.CompletedTask; }
                BlueZAgent.ReplyEmpty(context);
                if (NewConnection is { } h) h(dev, stream, props);
                else stream.Dispose();
                return ValueTask.CompletedTask;
            }
            case "RequestDisconnection":
                DisconnectionRequested?.Invoke(r.ReadObjectPathAsString());
                BlueZAgent.ReplyEmpty(context);
                return ValueTask.CompletedTask;
            case "Release":
                Released?.Invoke();
                BlueZAgent.ReplyEmpty(context);
                return ValueTask.CompletedTask;
            default:
                context.ReplyUnknownMethodError();
                return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// RegisterProfile options for our MNS server. BlueZ 5.82 src/profile.c has defaults for 0x1133 (record template with
    /// GoepL2capPsm, RFCOMM channel 17, auto PSM, ERTM). obexd (bluez-obexd) registers the same UUID with the same default
    /// channel once it is D-Bus activated, so we pick our own channel; bluetoothd fills it into the default record.
    /// </summary>
    public static Dictionary<string, VariantValue> MnsOptions(ushort channel) => new()
    {
        ["Name"] = "MAP MNS-NitroDrop",
        ["Role"] = "server",
        ["Channel"] = VariantValue.UInt16(channel),
        ["RequireAuthentication"] = true,
        ["RequireAuthorization"] = false,
        ["AutoConnect"] = false,
    };
}

/// <summary>
/// org.bluez.LEAdvertisement1 (doc/org.bluez.LEAdvertisement.rst): a connectable advert that solicits ANCS (AD type
/// 0x15, 128-bit Service Solicitation) so iOS lists this PC under Settings → Bluetooth; tapping it makes the iPhone
/// connect as LE central and bond, after which BlueZ (ReverseServiceDiscovery=true by default) discovers the iPhone's
/// GATT database and ANCS/AMS show up under the device object. ancs4linux reached the same state with a plain
/// connectable advert (no solicitation). UNVERIFIED on hardware: that iOS 18 lists a soliciting BlueZ peripheral.
/// bluetoothd reads the properties with Properties.GetAll, and calls Release when it drops the advert.
/// </summary>
public sealed class SolicitAdvertisement(string localName, string path = ExportPaths.Advertisement) : IPathMethodHandler
{
    public string Path { get; } = path;
    public bool HandlesChildPaths => false;
    public string LocalName { get; } = localName;
    public event Action? Released;

    public Dictionary<string, VariantValue> Properties() => new()
    {
        ["Type"] = "peripheral",
        ["SolicitUUIDs"] = VariantValue.Array(new[] { Ancs.AncsUuids.Service.ToString(), Ancs.AmsUuids.Service.ToString() }),
        ["LocalName"] = LocalName,
        ["Discoverable"] = true,
        ["Includes"] = VariantValue.Array(new[] { "tx-power" }),
    };

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        var req = context.Request;
        var r = req.GetBodyReader();
        switch (req.InterfaceAsString, req.MemberAsString)
        {
            case (BlueZNames.LEAdvertisement, "Release"):
                Released?.Invoke();
                BlueZAgent.ReplyEmpty(context);
                break;
            case (BlueZNames.Properties, "GetAll"):
            {
                string iface = r.ReadString();
                using var w = context.CreateReplyWriter("a{sv}");
                w.WriteDictionary(iface == BlueZNames.LEAdvertisement ? Properties() : new Dictionary<string, VariantValue>());
                context.Reply(w.CreateMessage());
                break;
            }
            case (BlueZNames.Properties, "Get"):
            {
                string iface = r.ReadString(), name = r.ReadString();
                if (iface == BlueZNames.LEAdvertisement && Properties().TryGetValue(name, out var v))
                {
                    using var w = context.CreateReplyWriter("v");
                    w.WriteVariant(v);
                    context.Reply(w.CreateMessage());
                }
                else context.ReplyError("org.freedesktop.DBus.Error.UnknownProperty", name);
                break;
            }
            case (BlueZNames.Introspectable, "Introspect"):
                context.ReplyIntrospectXml([IntrospectionXml.DBusProperties, IntrospectionXml.DBusIntrospectable], Array.Empty<string>());
                break;
            default:
                context.ReplyUnknownMethodError();
                break;
        }
        return ValueTask.CompletedTask;
    }
}
