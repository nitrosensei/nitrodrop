// Nitro.Awdl: the Linux "awdl0" — a TUN interface (L3, IFF_NO_PI) as the host's end of the AWDL link.
// Copyright (c) 2026 Nitrobyte. Role of owly's native.rs TAP device (MIT); L3 like our Windows Wintun sink, so
// link-layer addresses follow from the IPv6 ones (EUI-64) and no neighbour entries are needed.

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Nitro.Awdl.Ip;
using static Nitro.Awdl.Linux.LinuxNative;

namespace Nitro.Awdl.Linux;

public sealed class TunPacketSink : IPacketSink
{
    private const int Mtu = 1450;
    private readonly int _fd;
    private readonly ConcurrentQueue<byte[]> _out = new();
    private readonly ManualResetEvent _ready = new(false);
    private readonly Thread _reader;
    private readonly Action<string>? _log;
    private volatile bool _stopping;
    private long _delivered, _deliverFailed, _read;

    public string Name { get; }
    public WaitHandle ReadWaitHandle => _ready;
    public long Delivered => Interlocked.Read(ref _delivered);
    public long ReadPackets => Interlocked.Read(ref _read);

    private TunPacketSink(int fd, string name, Action<string>? log)
    {
        _fd = fd;
        Name = name;
        _log = log;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "nitro-awdl-tun" };
        _reader.Start();
    }

    /// <summary>Creates (or attaches to) TUN interface <paramref name="name"/>. Needs CAP_NET_ADMIN.</summary>
    public static unsafe TunPacketSink Create(string name, Action<string>? log = null)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("TUN is Linux-only");
        if (name.Length is 0 or > 15) throw new ArgumentException("interface name must be 1..15 characters", nameof(name));
        int fd = open("/dev/net/tun", O_RDWR | O_CLOEXEC);
        if (fd < 0)
        {
            int e = Marshal.GetLastPInvokeError();
            throw new IOException("/dev/net/tun: " + Error(e));
        }
        byte* ifr = stackalloc byte[40];
        new Span<byte>(ifr, 40).Clear();
        var bytes = System.Text.Encoding.ASCII.GetBytes(name);
        bytes.AsSpan().CopyTo(new Span<byte>(ifr, 16));
        *(short*)(ifr + 16) = (short)(IFF_TUN | IFF_NO_PI);
        if (ioctl(fd, TUNSETIFF, ifr) != 0)
        {
            int e = Marshal.GetLastPInvokeError();
            close(fd);
            throw e == 1 ? new UnauthorizedAccessException("TUNSETIFF needs CAP_NET_ADMIN") : new IOException("TUNSETIFF: " + Error(e));
        }
        return new TunPacketSink(fd, name, log);
    }

    public bool TryRead(out byte[] packet)
    {
        if (_out.TryDequeue(out packet!)) return true;
        _ready.Reset();
        if (_out.TryDequeue(out packet!)) { _ready.Set(); return true; }   // raced with the reader
        packet = [];
        return false;
    }

    public unsafe void Deliver(ReadOnlySpan<byte> packet)
    {
        if (_stopping || packet.Length == 0) return;
        nint n;
        fixed (byte* p = packet) n = write(_fd, p, packet.Length);
        if (n == packet.Length) Interlocked.Increment(ref _delivered);
        else if (Interlocked.Increment(ref _deliverFailed) % 200 == 1)
            _log?.Invoke($"{Name}: write failed: {Error(Marshal.GetLastPInvokeError())}");
    }

    public void PeerUp(PeerInfo peer) => _log?.Invoke($"{Name}: peer {peer.Mac} ({peer.Name}) at {peer.Mac.LinkLocal()}");

    public void PeerDown(MacAddr mac) => _log?.Invoke($"{Name}: peer {mac} gone");

    private unsafe void ReadLoop()
    {
        var buf = new byte[Mtu + 256];
        var pfd = new PollFd { Fd = _fd, Events = POLLIN };
        while (!_stopping)
        {
            pfd.Revents = 0;
            int r = poll(&pfd, 1, 200);
            if (r <= 0) continue;
            nint n;
            fixed (byte* b = buf) n = read(_fd, b, buf.Length);
            if (n <= 0)
            {
                int e = Marshal.GetLastPInvokeError();
                if (n < 0 && e is EAGAIN or EINTR) continue;
                _log?.Invoke($"{Name}: read stopped: {Error(e)}");
                return;
            }
            // IPv6 only (version nibble 6): the link carries nothing else (NET-1).
            if ((buf[0] >> 4) != 6) continue;
            _out.Enqueue(buf.AsSpan(0, (int)n).ToArray());
            Interlocked.Increment(ref _read);
            if (_out.Count > 512 && _out.TryDequeue(out _)) { }   // the AWDL side stalls: drop oldest, TCP retransmits
            _ready.Set();
        }
    }

    public void Dispose()
    {
        if (_stopping) return;
        _stopping = true;
        _reader.Join(TimeSpan.FromSeconds(2));
        close(_fd);   // closing the last fd of a non-persistent TUN removes the interface
        _ready.Dispose();
    }
}
