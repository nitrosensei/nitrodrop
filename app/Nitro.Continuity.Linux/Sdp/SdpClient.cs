// Nitro.Continuity.Linux: minimal SDP client (ServiceSearchAttribute over L2CAP PSM 1) to find MAS / PSE channels.
// Copyright (c) 2026 Nitrobyte.

using System.Buffers.Binary;
using System.Text;
using Nitro.Continuity.Bluetooth;
using Nitro.Continuity.Linux.Native;

namespace Nitro.Continuity.Linux.Sdp;

// BlueZ 5 has no D-Bus call that returns a remote SDP record (Device1 only lists UUIDs), and obexd does its own SDP in
// C. So we ask the phone's SDP server ourselves: Bluetooth Core Vol 3 Part B §4.7 (ServiceSearchAttributeRequest 0x06 /
// Response 0x07, continuation state) and §3 (data elements). This mirrors what Windows' GetRfcommServicesForIdAsync does.

public enum SdpElementType : byte { Nil = 0, UInt = 1, Int = 2, Uuid = 3, Text = 4, Bool = 5, Sequence = 6, Alternative = 7, Url = 8 }

/// <summary>A decoded SDP data element. Integers up to 64 bits land in <see cref="Number"/>; 128-bit ints keep <see cref="Raw"/>.</summary>
public sealed record SdpElement(SdpElementType Type, ulong Number = 0, Guid Uuid = default, string? Text = null,
    IReadOnlyList<SdpElement>? Items = null, byte[]? Raw = null)
{
    public bool IsSequence => Type is SdpElementType.Sequence or SdpElementType.Alternative;
    public IReadOnlyList<SdpElement> Children => Items ?? [];
    public override string ToString() => Type switch
    {
        SdpElementType.UInt or SdpElementType.Int or SdpElementType.Bool => $"{Type}:{Number}",
        SdpElementType.Uuid => BluetoothUuids.Describe(Uuid),
        SdpElementType.Text or SdpElementType.Url => $"\"{Text}\"",
        SdpElementType.Sequence or SdpElementType.Alternative => $"[{string.Join(", ", Children)}]",
        _ => "nil",
    };
}

/// <summary>One service record: attribute id → value.</summary>
public sealed class SdpRecord(IReadOnlyDictionary<ushort, SdpElement> attributes)
{
    public const ushort AttrServiceClassIdList = 0x0001;
    public const ushort AttrProtocolDescriptorList = 0x0004;
    public const ushort AttrProfileDescriptorList = 0x0009;
    public const ushort AttrServiceName = 0x0100;
    public const ushort AttrGoepL2capPsm = 0x0200;
    public const ushort AttrMasInstanceId = 0x0315;
    public const ushort AttrSupportedMessageTypes = 0x0316;
    public const ushort AttrSupportedFeatures = 0x0317;   // MapSupportedFeatures / PbapSupportedFeatures

    private const uint UuidL2cap = 0x0100, UuidRfcomm = 0x0003;

    public IReadOnlyDictionary<ushort, SdpElement> Attributes { get; } = attributes;

    public SdpElement? this[ushort id] => Attributes.GetValueOrDefault(id);

    public IEnumerable<Guid> ServiceClasses =>
        this[AttrServiceClassIdList]?.Children.Where(e => e.Type == SdpElementType.Uuid).Select(e => e.Uuid) ?? [];

    public bool HasServiceClass(ushort shortUuid) => ServiceClasses.Any(g => BluetoothUuids.ToShort(g) == shortUuid);

    /// <summary>RFCOMM server channel from ProtocolDescriptorList: (L2CAP) (RFCOMM, channel) [(OBEX)].</summary>
    public byte? RfcommChannel => ProtocolParameter(UuidRfcomm) is { } c and > 0 and <= 30 ? (byte)c : null;

    /// <summary>GOEP 2.0 L2CAP PSM (attribute 0x0200), when the service also offers OBEX over L2CAP.</summary>
    public ushort? GoepL2capPsm => this[AttrGoepL2capPsm] is { Type: SdpElementType.UInt } e ? (ushort)e.Number : null;

    public string? ServiceName => this[AttrServiceName]?.Text;
    public byte? MasInstanceId => this[AttrMasInstanceId] is { Type: SdpElementType.UInt } e ? (byte)e.Number : null;
    public uint? SupportedFeatures => this[AttrSupportedFeatures] is { Type: SdpElementType.UInt } e ? (uint)e.Number : null;
    public byte? SupportedMessageTypes => this[AttrSupportedMessageTypes] is { Type: SdpElementType.UInt } e ? (byte)e.Number : null;

    /// <summary>Profile version (0x0102 = 1.2) for <paramref name="profileUuid"/> from BluetoothProfileDescriptorList.</summary>
    public ushort? ProfileVersion(ushort profileUuid) =>
        this[AttrProfileDescriptorList]?.Children
            .FirstOrDefault(p => p.Children.Count >= 2 && p.Children[0].Type == SdpElementType.Uuid && BluetoothUuids.ToShort(p.Children[0].Uuid) == profileUuid)
            ?.Children[1].Number is { } v ? (ushort)v : null;

    private ulong? ProtocolParameter(uint protocolUuid)
    {
        var list = this[AttrProtocolDescriptorList];
        if (list is null) return null;
        foreach (var proto in list.Children)
        {
            if (proto.Children.Count < 2 || proto.Children[0].Type != SdpElementType.Uuid) continue;
            if (BluetoothUuids.ToShort(proto.Children[0].Uuid) == protocolUuid && proto.Children[1].Type == SdpElementType.UInt)
                return proto.Children[1].Number;
        }
        return null;
    }

    /// <summary>L2CAP PSM inside the ProtocolDescriptorList (rare; most records omit it for RFCOMM services).</summary>
    public ushort? ProtocolL2capPsm => ProtocolParameter(UuidL2cap) is { } p ? (ushort)p : null;
}

public sealed class SdpException(string message, ushort? errorCode = null) : Exception(message)
{
    /// <summary>SDP ErrorResponse code (0x0001 bad version, 0x0002 bad handle, 0x0003 bad syntax, 0x0004 bad PDU size, 0x0005 bad continuation, 0x0006 no resources).</summary>
    public ushort? ErrorCode { get; } = errorCode;
}

public static class SdpCodec
{
    public const byte PduErrorResponse = 0x01;
    public const byte PduServiceSearchAttributeRequest = 0x06;
    public const byte PduServiceSearchAttributeResponse = 0x07;

    /// <summary>Decodes one data element at <paramref name="pos"/> and advances it.</summary>
    public static SdpElement ReadElement(ReadOnlySpan<byte> d, ref int pos)
    {
        if (pos >= d.Length) throw new FormatException("SDP data element truncated (no descriptor).");
        byte desc = d[pos++];
        var type = (SdpElementType)(desc >> 3);
        int sizeIndex = desc & 7;
        int len;
        if (type == SdpElementType.Nil) len = 0;
        else if (sizeIndex <= 4) len = 1 << sizeIndex;
        else
        {
            int lenBytes = 1 << (sizeIndex - 5);
            Need(d, pos, lenBytes);
            len = lenBytes switch
            {
                1 => d[pos],
                2 => BinaryPrimitives.ReadUInt16BigEndian(d[pos..]),
                _ => checked((int)BinaryPrimitives.ReadUInt32BigEndian(d[pos..])),
            };
            pos += lenBytes;
        }
        Need(d, pos, len);
        var body = d.Slice(pos, len);
        pos += len;
        switch (type)
        {
            case SdpElementType.Nil: return new(type);
            case SdpElementType.UInt:
            case SdpElementType.Int:
            case SdpElementType.Bool:
                if (len > 8) return new(type, Raw: body.ToArray());
                ulong v = 0;
                foreach (var b in body) v = (v << 8) | b;
                if (type == SdpElementType.Int && len < 8 && len > 0 && (body[0] & 0x80) != 0) v |= ulong.MaxValue << (8 * len); // sign-extend
                return new(type, v);
            case SdpElementType.Uuid:
                return new(type, Uuid: len switch
                {
                    2 => BluetoothUuids.FromShort(BinaryPrimitives.ReadUInt16BigEndian(body)),
                    4 => BluetoothUuids.FromShort(BinaryPrimitives.ReadUInt32BigEndian(body)),
                    16 => new Guid(body, bigEndian: true),
                    _ => throw new FormatException($"SDP UUID of {len} bytes."),
                });
            case SdpElementType.Text:
            case SdpElementType.Url:
                return new(type, Text: Encoding.UTF8.GetString(body).TrimEnd('\0'));
            case SdpElementType.Sequence:
            case SdpElementType.Alternative:
            {
                var items = new List<SdpElement>();
                int p = 0;
                while (p < body.Length) items.Add(ReadElement(body, ref p));
                return new(type, Items: items);
            }
            default:
                return new(type, Raw: body.ToArray());
        }
    }

    /// <summary>AttributeLists = DES { DES { attrId(uint16), value }* }* — one inner sequence per matching record.</summary>
    public static IReadOnlyList<SdpRecord> ParseAttributeLists(ReadOnlySpan<byte> data)
    {
        int pos = 0;
        var outer = ReadElement(data, ref pos);
        if (!outer.IsSequence) throw new FormatException("SDP AttributeLists is not a sequence.");
        var records = new List<SdpRecord>();
        foreach (var rec in outer.Children)
        {
            var attrs = new Dictionary<ushort, SdpElement>();
            var items = rec.Children;
            for (int i = 0; i + 1 < items.Count; i += 2)
                if (items[i].Type == SdpElementType.UInt) attrs[(ushort)items[i].Number] = items[i + 1];
            records.Add(new SdpRecord(attrs));
        }
        return records;
    }

    /// <summary>
    /// ServiceSearchAttributeRequest for one UUID16, every attribute (range 0x0000-0xFFFF). PDU header: id(1) tid(2) len(2).
    /// </summary>
    public static byte[] ServiceSearchAttributeRequest(ushort transactionId, ushort uuid16, ReadOnlySpan<byte> continuation,
        ushort maxAttributeBytes = 0xFFFF)
    {
        if (continuation.Length > 16) throw new ArgumentException("SDP continuation state is at most 16 bytes.");
        var p = new List<byte>
        {
            0x35, 0x03, 0x19, (byte)(uuid16 >> 8), (byte)uuid16,      // ServiceSearchPattern: DES { UUID16 }
            (byte)(maxAttributeBytes >> 8), (byte)maxAttributeBytes,  // MaximumAttributeByteCount
            0x35, 0x05, 0x0A, 0x00, 0x00, 0xFF, 0xFF,                  // AttributeIDList: DES { uint32 range 0000-FFFF }
            (byte)continuation.Length,
        };
        p.AddRange(continuation.ToArray());
        var pdu = new byte[5 + p.Count];
        pdu[0] = PduServiceSearchAttributeRequest;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(1), transactionId);
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(3), (ushort)p.Count);
        p.CopyTo(pdu, 5);
        return pdu;
    }

    /// <summary>Splits a ServiceSearchAttributeResponse into its attribute-list fragment and continuation state.</summary>
    public static (byte[] Fragment, byte[] Continuation) ParseServiceSearchAttributeResponse(ReadOnlySpan<byte> pdu, ushort expectedTransactionId)
    {
        if (pdu.Length < 5) throw new FormatException("SDP PDU shorter than its header.");
        ushort tid = BinaryPrimitives.ReadUInt16BigEndian(pdu[1..]);
        int plen = BinaryPrimitives.ReadUInt16BigEndian(pdu[3..]);
        if (pdu.Length < 5 + plen) throw new FormatException("SDP PDU parameter length exceeds the packet.");
        var par = pdu.Slice(5, plen);
        if (pdu[0] == PduErrorResponse)
        {
            ushort code = par.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(par) : (ushort)0;
            throw new SdpException($"SDP error response 0x{code:X4}.", code);
        }
        if (pdu[0] != PduServiceSearchAttributeResponse) throw new FormatException($"Unexpected SDP PDU 0x{pdu[0]:X2}.");
        if (tid != expectedTransactionId) throw new FormatException($"SDP transaction id {tid} != {expectedTransactionId}.");
        if (par.Length < 3) throw new FormatException("SDP response too short.");
        int count = BinaryPrimitives.ReadUInt16BigEndian(par);
        if (par.Length < 2 + count + 1) throw new FormatException("SDP AttributeListsByteCount exceeds the PDU.");
        var fragment = par.Slice(2, count).ToArray();
        int contLen = par[2 + count];
        if (contLen > 16 || par.Length < 3 + count + contLen) throw new FormatException("Bad SDP continuation state.");
        return (fragment, par.Slice(3 + count, contLen).ToArray());
    }

    private static void Need(ReadOnlySpan<byte> d, int pos, int n)
    {
        if (n < 0 || pos + n > d.Length) throw new FormatException("SDP data element truncated.");
    }
}

/// <summary>Queries the phone's SDP server over L2CAP PSM 1 (the ACL is up already for a bonded, connected phone).</summary>
public static class SdpClient
{
    public const ushort SdpPsm = 0x0001;

    public static async Task<IReadOnlyList<SdpRecord>> SearchAsync(ulong address, ushort uuid16, CancellationToken ct = default)
    {
        await using var s = await BluetoothSocket.ConnectL2capAsync(address, SdpPsm, ct).ConfigureAwait(false);
        return await SearchAsync(s, uuid16, ct).ConfigureAwait(false);
    }

    /// <summary>Runs the request/continuation loop on an already connected SDP channel (one PDU per read/write).</summary>
    public static async Task<IReadOnlyList<SdpRecord>> SearchAsync(Stream sdu, ushort uuid16, CancellationToken ct = default)
    {
        var all = new MemoryStream();
        byte[] cont = [];
        var buf = new byte[4096];
        for (ushort tid = 1; tid < 64; tid++)
        {
            await sdu.WriteAsync(SdpCodec.ServiceSearchAttributeRequest(tid, uuid16, cont), ct).ConfigureAwait(false);
            int n = await sdu.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("SDP server closed the channel.");
            var (fragment, next) = SdpCodec.ParseServiceSearchAttributeResponse(buf.AsSpan(0, n), tid);
            all.Write(fragment);
            if (next.Length == 0) return all.Length == 0 ? [] : SdpCodec.ParseAttributeLists(all.ToArray());
            cont = next;
        }
        throw new SdpException("SDP continuation did not finish.");
    }
}
