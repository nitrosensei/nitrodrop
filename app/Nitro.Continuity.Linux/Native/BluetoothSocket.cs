// Nitro.Continuity.Linux: AF_BLUETOOTH socket addresses (sockaddr_rc / sockaddr_l2) and client connects.
// Copyright (c) 2026 Nitrobyte.

using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Nitro.Continuity.Linux.Native;

/// <summary>
/// Kernel socket-address layouts from linux/include/net/bluetooth/{bluetooth,rfcomm,l2cap}.h (mirrored by BlueZ's
/// lib/*.h). <c>bdaddr_t</c> is 6 bytes, least-significant byte first: "AA:BB:CC:DD:EE:FF" is stored FF EE DD CC BB AA.
/// </summary>
public static class BluetoothSockAddr
{
    /// <summary>sizeof(struct sockaddr_rc): sa_family_t(2) + bdaddr_t(6) + uint8 channel(1) + 1 byte tail padding (u16 alignment).</summary>
    public const int RfcommSize = 10;
    /// <summary>sizeof(struct sockaddr_l2): family(2) psm(2, LE) bdaddr(6) cid(2, LE) bdaddr_type(1) + 1 padding.</summary>
    public const int L2capSize = 14;

    public const byte BdAddrBrEdr = 0x00;
    public const byte BdAddrLePublic = 0x01;
    public const byte BdAddrLeRandom = 0x02;

    /// <summary>Writes a 48-bit address (as <see cref="Runtime.PhoneDevice.Address"/> holds it, MSB = first text octet) as bdaddr_t.</summary>
    public static void WriteBdAddr(Span<byte> dest, ulong address)
    {
        if (address > 0xFFFF_FFFF_FFFFUL) throw new ArgumentOutOfRangeException(nameof(address), "Bluetooth addresses are 48-bit.");
        for (int i = 0; i < 6; i++) dest[i] = (byte)(address >> (8 * i));
    }

    public static ulong ReadBdAddr(ReadOnlySpan<byte> src)
    {
        ulong a = 0;
        for (int i = 5; i >= 0; i--) a = (a << 8) | src[i];
        return a;
    }

    /// <summary>struct sockaddr_rc { rc_family = AF_BLUETOOTH; rc_bdaddr; rc_channel (1..30) }.</summary>
    public static byte[] Rfcomm(ulong address, byte channel)
    {
        if (channel is 0 or > 30) throw new ArgumentOutOfRangeException(nameof(channel), "RFCOMM server channels are 1..30.");
        var b = new byte[RfcommSize];
        BinaryPrimitives.WriteUInt16LittleEndian(b, LibC.AF_BLUETOOTH);   // sa_family_t is host order; Linux targets are LE
        WriteBdAddr(b.AsSpan(2, 6), address);
        b[8] = channel;
        return b;
    }

    /// <summary>struct sockaddr_l2 { l2_family; l2_psm (htobs = LE); l2_bdaddr; l2_cid; l2_bdaddr_type }.</summary>
    public static byte[] L2cap(ulong address, ushort psm, byte addressType = BdAddrBrEdr, ushort cid = 0)
    {
        // Valid PSMs are odd with the least significant bit of the upper octet clear (Core Vol 3 Part A §4.2).
        if ((psm & 0x0001) == 0 || (psm & 0x0100) != 0) throw new ArgumentOutOfRangeException(nameof(psm), $"Invalid L2CAP PSM 0x{psm:X4}.");
        var b = new byte[L2capSize];
        BinaryPrimitives.WriteUInt16LittleEndian(b, LibC.AF_BLUETOOTH);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), psm);
        WriteBdAddr(b.AsSpan(4, 6), address);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(10), cid);
        b[12] = addressType;
        return b;
    }
}

/// <summary>
/// Outgoing BR/EDR sockets (RFCOMM stream, L2CAP SEQPACKET) to a bonded phone. Unprivileged processes may open these
/// (only raw HCI sockets need CAP_NET_RAW). The blocking connect runs on a worker thread; cancelling shuts the socket down.
/// </summary>
public static unsafe class BluetoothSocket
{
    /// <summary>Connects RFCOMM to <paramref name="channel"/> with BT_SECURITY_MEDIUM (encrypted, bonded link).</summary>
    public static Task<UnixSocketStream> ConnectRfcommAsync(ulong address, byte channel, CancellationToken ct = default) =>
        ConnectAsync(LibC.SOCK_STREAM, LibC.BTPROTO_RFCOMM, BluetoothSockAddr.Rfcomm(address, channel), lowSecurity: false, ct);

    /// <summary>Connects L2CAP SOCK_SEQPACKET (one OBEX packet per SDU for GOEP 2.0; SDP on PSM 1 uses low security).</summary>
    public static Task<UnixSocketStream> ConnectL2capAsync(ulong address, ushort psm, CancellationToken ct = default) =>
        ConnectAsync(LibC.SOCK_SEQPACKET, LibC.BTPROTO_L2CAP, BluetoothSockAddr.L2cap(address, psm), lowSecurity: psm == 1, ct);

    private static Task<UnixSocketStream> ConnectAsync(int type, int proto, byte[] addr, bool lowSecurity, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("AF_BLUETOOTH sockets need Linux.");
        return Task.Run(() =>
        {
            int fd = LibC.Socket(LibC.AF_BLUETOOTH, type | LibC.SOCK_CLOEXEC, proto);
            if (fd < 0) throw Error("socket(AF_BLUETOOTH)");
            var handle = new FdHandle(fd);
            try
            {
                byte* sec = stackalloc byte[2];
                sec[0] = lowSecurity ? LibC.BT_SECURITY_LOW : LibC.BT_SECURITY_MEDIUM;
                sec[1] = 0;
                LibC.SetSockOpt(fd, LibC.SOL_BLUETOOTH, LibC.BT_SECURITY, sec, 2);   // best effort
                using var reg = ct.Register(() => LibC.Shutdown(fd, LibC.SHUT_RDWR));
                fixed (byte* p = addr)
                {
                    while (LibC.Connect(fd, p, addr.Length) != 0)
                    {
                        int e = Marshal.GetLastPInvokeError();
                        if (e == LibC.EINTR) continue;
                        ct.ThrowIfCancellationRequested();
                        throw Error("connect", e);
                    }
                }
                return new UnixSocketStream(handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }, ct);
    }

    internal static SocketException Error(string what, int? errno = null)
    {
        int e = errno ?? Marshal.GetLastPInvokeError();
        return new SocketException(e, $"{what}: {LibC.ErrorText(e)}");
    }
}
