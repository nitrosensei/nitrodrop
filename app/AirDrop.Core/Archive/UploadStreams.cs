using System.Buffers.Binary;
using System.IO.Compression;

namespace AirDrop.Core.Archive;

/// <summary>What the body of an /Upload turned out to be.</summary>
public enum UploadFormat { Unknown, GzipCpio, RawCpio, DvZip }

/// <summary>
/// Decides how to read an /Upload body from its Content-Type and first bytes. The first bytes win: a sender that labels
/// a gzip'd cpio differently is still readable, and refusing it only shows up on the phone as "AirDrop failed".
/// </summary>
public static class UploadBody
{
    public const string DvZipContentType = "application/x-dvzip";
    public const int PrefixLength = 6;

    public static UploadFormat Detect(string contentType, ReadOnlySpan<byte> prefix)
    {
        if (prefix.Length >= 2 && prefix[0] == 0x1F && prefix[1] == 0x8B) return UploadFormat.GzipCpio;
        if (prefix.StartsWith("07070"u8)) return UploadFormat.RawCpio;
        // DVZip has no magic number, so only its label identifies it.
        return contentType.StartsWith(DvZipContentType, StringComparison.OrdinalIgnoreCase) ? UploadFormat.DvZip : UploadFormat.Unknown;
    }

    public static Stream Open(UploadFormat f, Stream body) => f switch
    {
        UploadFormat.GzipCpio => new GZipStream(body, CompressionMode.Decompress),
        UploadFormat.DvZip => new DvZipStream(body),
        UploadFormat.RawCpio => body,
        _ => throw new ArgumentOutOfRangeException(nameof(f)),
    };
}

/// <summary>
/// Writes what <see cref="DvZipStream"/> reads: 64 KiB pieces, each compressed on its own, or stored when that does not
/// make it smaller (photos, videos). Disposing writes the last piece and leaves the inner stream open.
/// </summary>
public sealed class DvZipWriteStream(Stream inner) : Stream
{
    public const int Piece = 65536;

    private readonly byte[] _buf = new byte[Piece];
    private readonly byte[] _length = new byte[4];
    private int _used;
    private bool _closed;

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        while (data.Length > 0)
        {
            int n = Math.Min(data.Length, Piece - _used);
            data[..n].CopyTo(_buf.AsMemory(_used));
            _used += n;
            data = data[n..];
            if (_used == Piece) await WritePieceAsync(ct);
        }
    }

    private async Task WritePieceAsync(CancellationToken ct)
    {
        if (_used == 0) return;
        var z = new MemoryStream(Piece);
        using (var c = new ZLibStream(z, CompressionLevel.Fastest, leaveOpen: true)) c.Write(_buf, 0, _used);
        bool stored = z.Length >= _used;
        var piece = stored ? _buf.AsMemory(0, _used) : z.GetBuffer().AsMemory(0, (int)z.Length);
        BinaryPrimitives.WriteUInt32BigEndian(_length, (uint)piece.Length | (stored ? 0x8000_0000u : 0));
        await inner.WriteAsync(_length, ct);
        await inner.WriteAsync(piece, ct);
        _used = 0;
    }

    public override async ValueTask DisposeAsync()
    {
        if (_closed) return;
        _closed = true;
        await WritePieceAsync(CancellationToken.None);
        await base.DisposeAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed)
        {
            _closed = true;
            WritePieceAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        base.Dispose(disposing);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);   // a piece is only written when full or at the end
    public override void Flush() => inner.Flush();
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>
/// Apple's "dvzip" body: chunks until the end of the stream, each a 4-byte big-endian length followed by that many bytes
/// of a zlib stream; with the top bit of the length set the bytes are stored as they are. The pieces joined are the cpio.
/// Format as documented by owly (docs/SPEC.md, DVZ-1..4, MIT). Read-only, forward-only.
/// </summary>
public sealed class DvZipStream(Stream inner) : Stream
{
    /// <summary>Pieces are 64 KiB in practice; this only bounds what a hostile sender can make us buffer.</summary>
    public const int MaxChunk = 16 * 1024 * 1024;

    private readonly byte[] _header = new byte[4];
    private byte[] _chunk = [];
    private Stream? _current;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.Length == 0) return 0;
        while (true)
        {
            if (_current != null)
            {
                int n = await _current.ReadAsync(buffer, ct);
                if (n > 0) return n;
                _current.Dispose();
                _current = null;
            }
            int got = await inner.ReadAtLeastAsync(_header, 4, throwOnEndOfStream: false, ct);
            if (got == 0) return 0;
            if (got < 4) throw new InvalidDataException("dvzip: truncated chunk header");
            uint word = BinaryPrimitives.ReadUInt32BigEndian(_header);
            bool stored = (word & 0x8000_0000) != 0;
            int length = (int)(word & 0x7FFF_FFFF);
            if (length == 0 || length > MaxChunk) throw new InvalidDataException($"dvzip: bad chunk length {length}");
            if (_chunk.Length < length) _chunk = new byte[length];
            try { await inner.ReadExactlyAsync(_chunk.AsMemory(0, length), ct); }
            catch (EndOfStreamException) { throw new InvalidDataException("dvzip: truncated chunk"); }
            var piece = new MemoryStream(_chunk, 0, length, writable: false);
            _current = stored ? piece : new ZLibStream(piece, CompressionMode.Decompress);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _current?.Dispose();
        base.Dispose(disposing);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// Counts what arrived on the wire and gives up when the sender goes silent: over AWDL a phone that walked away never
/// closes its connection, and without this the upload would hang with nothing in the log.
/// </summary>
public sealed class StallGuardStream(Stream inner, TimeSpan timeout) : Stream
{
    private long _bytes;
    public long BytesRead => Interlocked.Read(ref _bytes);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            int n = await inner.ReadAsync(buffer, limit.Token);
            Interlocked.Add(ref _bytes, n);
            return n;
        }
        catch (Exception e) when ((e is OperationCanceledException or IOException) && limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new IOException($"no data from the sender for {timeout.TotalSeconds:0} s (after {BytesRead} bytes)", e);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
