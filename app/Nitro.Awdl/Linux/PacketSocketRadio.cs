// Nitro.Awdl: IAwdlRadio over a Linux monitor-mode interface (AF_PACKET + radiotap). Copyright (c) 2026 Nitrobyte.
// Same role as owly's monitor interface RX/TX (https://github.com/t4t5/owly, MIT): every frame on the channel comes in
// with a radiotap header, frames we inject carry one with rate / NOACK. Needs CAP_NET_RAW (the radio helper has it).

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Nitro.Awdl.Radio;
using static Nitro.Awdl.Linux.LinuxNative;

namespace Nitro.Awdl.Linux;

public sealed record PacketSocketRadioOptions
{
    /// <summary>The monitor interface (e.g. "awdlmon").</summary>
    public required string Interface { get; init; }
    /// <summary>The AWDL address: the MAC the hardware ACKs for (active monitor / IBSS interface), see AWDL-2.</summary>
    public required MacAddr Address { get; init; }
    public required Channel Channel { get; init; }
    /// <summary>Retunes the hardware (iw ... set channel); the helper supplies it. Null = channel changes are refused.</summary>
    public Func<Channel, CancellationToken, Task>? Retune { get; init; }
    /// <summary>Drop frames the radio heard below this signal (dBm) before they reach the node; null = keep all.</summary>
    public sbyte? MinSignalDbm { get; init; }
    public Action<string>? Log { get; init; }
}

/// <summary>Counters of the packet socket.</summary>
public sealed record PacketSocketStats(long RxFrames, long RxDroppedKernel, long RxMalformed, long TxSent, long TxFull, long TxFailed);

public sealed class PacketSocketRadio : IAwdlRadio
{
    private const int MaxFrame = 8192;

    private readonly PacketSocketRadioOptions _o;
    private readonly int _fd;
    private readonly int _ifIndex;
    private readonly Channel<RxFrame> _rx = System.Threading.Channels.Channel.CreateBounded<RxFrame>(
        new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });
    private readonly Thread _reader;
    private volatile bool _stopping;
    private long _rxFrames, _rxDropped, _rxMalformed, _txSent, _txFull, _txFailed;
    private ulong _lastTsf, _lastTsfHostUs;
    private uint _droppedSinceLast;
    private int _disposed;

    public MacAddr Address => _o.Address;
    public Channel Channel { get; private set; }
    public PacketSocketStats Stats => new(Interlocked.Read(ref _rxFrames), Interlocked.Read(ref _rxDropped),
        Interlocked.Read(ref _rxMalformed), Interlocked.Read(ref _txSent), Interlocked.Read(ref _txFull), Interlocked.Read(ref _txFailed));

    private PacketSocketRadio(PacketSocketRadioOptions o, int fd, int ifIndex)
    {
        _o = o;
        _fd = fd;
        _ifIndex = ifIndex;
        Channel = o.Channel;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "nitro-awdl-rx", Priority = ThreadPriority.AboveNormal };
        _reader.Start();
    }

    /// <summary>Opens an AF_PACKET socket bound to the monitor interface. The interface must exist and be up.</summary>
    public static unsafe PacketSocketRadio Open(PacketSocketRadioOptions o)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("AF_PACKET is Linux-only");
        uint index = if_nametoindex(o.Interface);
        if (index == 0) throw new IOException($"interface {o.Interface} not found");
        int fd = socket(AF_PACKET, SOCK_RAW | SOCK_CLOEXEC, Htons(ETH_P_ALL));
        if (fd < 0)
        {
            int e = Marshal.GetLastPInvokeError();
            throw e == 1 /* EPERM */ ? new UnauthorizedAccessException("AF_PACKET needs CAP_NET_RAW: " + Error(e)) : new IOException("socket(AF_PACKET): " + Error(e));
        }
        var sa = new SockAddrLl { Family = AF_PACKET, Protocol = Htons(ETH_P_ALL), IfIndex = (int)index };
        if (bind(fd, &sa, sizeof(SockAddrLl)) != 0)
        {
            int e = Marshal.GetLastPInvokeError();
            close(fd);
            throw new IOException($"bind({o.Interface}): " + Error(e));
        }
        int buf = 4 << 20;
        setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &buf, sizeof(int));
        setsockopt(fd, SOL_SOCKET, SO_SNDBUF, &buf, sizeof(int));
        // Without this every frame we inject is handed back to us and competes with the phone's for the receive queue
        // (Linux 4.20+; owly does the same). An older kernel refuses it and nothing else changes.
        int one = 1;
        setsockopt(fd, SOL_PACKET, PACKET_IGNORE_OUTGOING, &one, sizeof(int));
        return new PacketSocketRadio(o, fd, (int)index);
    }

    /// <summary>Monotonic µs: the same clock <see cref="Interop.HostClock"/> uses off Windows (Stopwatch = CLOCK_MONOTONIC).</summary>
    public ulong NowMicros() => (ulong)(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency * 1_000_000.0);

    public async Task SetChannelAsync(Channel channel, CancellationToken ct = default)
    {
        if (channel == Channel) return;
        if (_o.Retune == null) throw new NotSupportedException("this radio cannot change channel");
        await _o.Retune(channel, ct).ConfigureAwait(false);
        Channel = channel;
    }

    public bool TryGetTsf(out ulong tsf)
    {
        ulong last = Interlocked.Read(ref _lastTsf);
        if (last == 0) { tsf = 0; return false; }
        tsf = last + (NowMicros() - Interlocked.Read(ref _lastTsfHostUs));
        return true;
    }

    public ValueTask<RxFrame> ReceiveAsync(CancellationToken ct) => _rx.Reader.ReadAsync(ct);

    public unsafe bool TrySend(TxFrame frame)
    {
        if (_stopping) return false;
        var hdr = Radiotap.TxHeader(frame.Rate, frame.NoAck);
        int total = hdr.Length + frame.Bytes.Length;
        byte* buf = stackalloc byte[Math.Min(total, MaxFrame)];
        if (total > MaxFrame) { Interlocked.Increment(ref _txFailed); return true; }
        hdr.AsSpan().CopyTo(new Span<byte>(buf, total));
        frame.Bytes.AsSpan().CopyTo(new Span<byte>(buf + hdr.Length, frame.Bytes.Length));
        nint n = send(_fd, buf, total, MSG_DONTWAIT);
        if (n == total) { Interlocked.Increment(ref _txSent); return true; }
        int e = Marshal.GetLastPInvokeError();
        if (n < 0 && (e == EAGAIN || e == ENOBUFS)) { Interlocked.Increment(ref _txFull); return false; }
        // Anything else (ENETDOWN, EINVAL from a driver that refuses the rate) is ours to log; the frame counts as sent.
        if (Interlocked.Increment(ref _txFailed) % 500 == 1) _o.Log?.Invoke($"inject on {_o.Interface} failed: {Error(e)}");
        return true;
    }

    private unsafe void ReadLoop()
    {
        var buf = new byte[MaxFrame];
        var pfd = new PollFd { Fd = _fd, Events = POLLIN };
        try
        {
            while (!_stopping)
            {
                pfd.Revents = 0;
                int r = poll(&pfd, 1, 200);
                if (r < 0)
                {
                    int e = Marshal.GetLastPInvokeError();
                    if (e == EINTR) continue;
                    throw new IOException("poll: " + Error(e));
                }
                if (r == 0) { PollStats(); continue; }
                if ((pfd.Revents & (POLLERR | POLLHUP)) != 0 && (pfd.Revents & POLLIN) == 0)
                    throw new IOException($"{_o.Interface} went away");
                nint n;
                fixed (byte* b = buf) n = recv(_fd, b, buf.Length, MSG_DONTWAIT);
                if (n < 0)
                {
                    int e = Marshal.GetLastPInvokeError();
                    if (e is EAGAIN or EINTR) continue;
                    if (e is ENETDOWN or ENXIO) throw new IOException($"{_o.Interface} is down: {Error(e)}");
                    throw new IOException("recv: " + Error(e));
                }
                ulong now = NowMicros();
                var span = buf.AsSpan(0, (int)n);
                if (!Radiotap.TryParse(span, out var info) || Radiotap.FramePayload(span, info) is not { } frame)
                {
                    Interlocked.Increment(ref _rxMalformed);
                    continue;
                }
                if (_o.MinSignalDbm is { } min && info.AntennaSignalDbm is { } s && s < min) continue;
                if (info.Tsft is { } tsf)
                {
                    Interlocked.Exchange(ref _lastTsf, tsf);
                    Interlocked.Exchange(ref _lastTsfHostUs, now);
                }
                Interlocked.Increment(ref _rxFrames);
                var ch = info.FrequencyMhz is { } f ? Channel.FromFreqMhz(f) : null;
                _rx.Writer.TryWrite(new RxFrame
                {
                    Bytes = frame,
                    Rssi = info.AntennaSignalDbm,
                    HostTimeUs = now,
                    Tsf = info.Tsft,
                    Channel = ch?.Number ?? 0,
                    DroppedBefore = Interlocked.Exchange(ref _droppedSinceLast, 0),
                });
            }
            _rx.Writer.TryComplete();
        }
        catch (Exception e)
        {
            _rx.Writer.TryComplete(_stopping ? null : e);
        }
    }

    private unsafe void PollStats()
    {
        TPacketStats st;
        int len = sizeof(TPacketStats);
        if (getsockopt(_fd, SOL_PACKET, PACKET_STATISTICS, &st, &len) == 0 && st.Drops > 0)
        {
            Interlocked.Add(ref _rxDropped, st.Drops);
            Interlocked.Add(ref _droppedSinceLast, st.Drops);
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        _stopping = true;
        if (Thread.CurrentThread != _reader) _reader.Join(TimeSpan.FromSeconds(2));
        close(_fd);
        return ValueTask.CompletedTask;
    }

    public override string ToString() => $"{_o.Interface} (#{_ifIndex}) {Address} {Channel}";
}
