// Nitro.Continuity.Linux: Stream over a connected socket fd (RFCOMM stream or L2CAP seqpacket).
// Copyright (c) 2026 Nitrobyte.

using System.Runtime.InteropServices;

namespace Nitro.Continuity.Linux.Native;

/// <summary>Owns a file descriptor (from socket() or from a D-Bus UnixFd, e.g. Profile1.NewConnection).</summary>
public sealed class FdHandle : SafeHandle
{
    public FdHandle() : base(-1, ownsHandle: true) { }
    public FdHandle(int fd, bool ownsHandle = true) : base(-1, ownsHandle) => SetHandle(fd);

    public int Fd => (int)handle;
    public override bool IsInvalid => handle < 0;

    protected override bool ReleaseHandle() => !OperatingSystem.IsLinux() || LibC.Close((int)handle) == 0;
}

/// <summary>
/// Bidirectional stream over a socket fd. Reads poll in short slices so cancellation and Dispose work without signals;
/// writes block until everything is sent (MSG_NOSIGNAL, no SIGPIPE). For SOCK_SEQPACKET (L2CAP / GOEP 2.0) every write is
/// one SDU and reads drain one received SDU at a time, so callers that read a 3-byte OBEX prefix first do not truncate
/// packets. One reader and one writer may run concurrently.
/// </summary>
public sealed unsafe class UnixSocketStream : Stream
{
    private const int PollSliceMs = 250;
    private readonly FdHandle _fd;
    private byte[]? _packet;
    private int _packetPos, _packetLen;
    private volatile bool _closed;

    public UnixSocketStream(FdHandle fd)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Bluetooth sockets need Linux.");
        _fd = fd;
        int type = 0, len = sizeof(int);
        if (LibC.GetSockOpt(fd.Fd, LibC.SOL_SOCKET, LibC.SO_TYPE, &type, &len) == 0) SocketType = type;
    }

    /// <summary>SO_TYPE: 1 = SOCK_STREAM (RFCOMM), 5 = SOCK_SEQPACKET (L2CAP ERTM).</summary>
    public int SocketType { get; }
    public bool IsSeqPacket => SocketType == LibC.SOCK_SEQPACKET;

    public override bool CanRead => !_closed;
    public override bool CanWrite => !_closed;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer) => ReadCore(buffer, CancellationToken.None);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        new(Task.Run(() => ReadCore(buffer.Span, ct), ct));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    private int ReadCore(Span<byte> dest, CancellationToken ct)
    {
        if (dest.Length == 0) return 0;
        if (!IsSeqPacket) return RecvOnce(dest, ct);
        if (_packetPos >= _packetLen)
        {
            _packet ??= new byte[65536];
            _packetLen = RecvOnce(_packet, ct);
            _packetPos = 0;
            if (_packetLen == 0) return 0;
        }
        int n = Math.Min(dest.Length, _packetLen - _packetPos);
        _packet.AsSpan(_packetPos, n).CopyTo(dest);
        _packetPos += n;
        return n;
    }

    private int RecvOnce(Span<byte> dest, CancellationToken ct)
    {
        // AddRef: a concurrent Dispose defers close() until we leave, so the fd number cannot be reused under us.
        bool added = false;
        _fd.DangerousAddRef(ref added);
        try { return RecvLoop(dest, ct); }
        finally { if (added) _fd.DangerousRelease(); }
    }

    private int RecvLoop(Span<byte> dest, CancellationToken ct)
    {
        while (true)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            ct.ThrowIfCancellationRequested();
            var pfd = new LibC.PollFd { Fd = _fd.Fd, Events = LibC.POLLIN };
            int pr = LibC.Poll(&pfd, 1, PollSliceMs);
            if (pr < 0)
            {
                int e = Marshal.GetLastPInvokeError();
                if (e == LibC.EINTR) continue;
                throw new IOException($"poll: {LibC.ErrorText(e)}");
            }
            if (pr == 0) continue;
            fixed (byte* p = dest)
            {
                nint n = LibC.Recv(_fd.Fd, p, dest.Length, 0);
                if (n >= 0) return (int)n;            // 0 = orderly shutdown (EOF)
                int e = Marshal.GetLastPInvokeError();
                if (e is LibC.EINTR or LibC.EAGAIN) continue;
                throw new IOException($"recv: {LibC.ErrorText(e)}");   // ECONNRESET / EHOSTDOWN when the phone left
            }
        }
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        bool added = false;
        _fd.DangerousAddRef(ref added);
        try { SendAll(buffer); }
        finally { if (added) _fd.DangerousRelease(); }
    }

    private void SendAll(ReadOnlySpan<byte> buffer)
    {
        fixed (byte* p = buffer)
        {
            int done = 0;
            while (done < buffer.Length)
            {
                nint n = LibC.Send(_fd.Fd, p + done, buffer.Length - done, LibC.MSG_NOSIGNAL);
                if (n < 0)
                {
                    int e = Marshal.GetLastPInvokeError();
                    if (e is LibC.EINTR or LibC.EAGAIN) continue;
                    throw new IOException($"send: {LibC.ErrorText(e)}");
                }
                if (IsSeqPacket && n != buffer.Length)
                    throw new IOException($"L2CAP SDU of {buffer.Length} bytes was cut to {n} (larger than the channel MTU).");
                done += (int)n;
            }
        }
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
        new(Task.Run(() => Write(buffer.Span), ct));

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (!_closed)
        {
            _closed = true;
            if (!_fd.IsInvalid) LibC.Shutdown(_fd.Fd, LibC.SHUT_RDWR);   // wakes a poll()ing reader
            _fd.Dispose();
        }
        base.Dispose(disposing);
    }
}
