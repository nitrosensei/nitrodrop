// Nitro.Awdl: radiotap header codec for the Linux monitor-mode radio. Copyright (c) 2026 Nitrobyte.
//
// Format: https://www.radiotap.org (header: version 0, pad, length u16 LE, present u32 LE words chained by bit 31;
// fields in bit order, each aligned to its natural alignment from the start of the header). Linux mac80211 hands
// monitor interfaces every frame with such a header and accepts one on injection (Documentation/networking/
// mac80211-injection.rst: Flags, Rate, TX flags incl. NOACK, MCS are honoured).

using System.Buffers.Binary;

namespace Nitro.Awdl.Linux;

/// <summary>What we read from a received frame's radiotap header.</summary>
public readonly record struct RadiotapInfo(
    int HeaderLength, ulong? Tsft, byte Flags, ushort? FrequencyMhz, sbyte? AntennaSignalDbm, byte? LegacyRate, byte? McsIndex)
{
    /// <summary>The 802.11 frame ends with its 4-byte FCS (Flags bit 0x10).</summary>
    public bool HasFcs => (Flags & Radiotap.FlagFcs) != 0;
    /// <summary>The hardware says the FCS check failed (Flags bit 0x40).</summary>
    public bool BadFcs => (Flags & Radiotap.FlagBadFcs) != 0;
}

public static class Radiotap
{
    public const byte FlagFcs = 0x10;
    public const byte FlagBadFcs = 0x40;
    public const ushort TxFlagNoAck = 0x0008;

    private const int BitTsft = 0, BitFlags = 1, BitRate = 2, BitChannel = 3, BitAntSignal = 5, BitTxFlags = 15, BitMcs = 19;
    private const int BitRadiotapNs = 29, BitVendorNs = 30, BitExt = 31;

    /// <summary>(alignment, size) of the radiotap-namespace fields 0..27; beyond that we stop parsing (we have what we need).</summary>
    private static readonly (int Align, int Size)[] Fields =
    [
        (8, 8),  // 0 TSFT
        (1, 1),  // 1 Flags
        (1, 1),  // 2 Rate
        (2, 4),  // 3 Channel
        (1, 2),  // 4 FHSS
        (1, 1),  // 5 dBm antenna signal
        (1, 1),  // 6 dBm antenna noise
        (2, 2),  // 7 lock quality
        (2, 2),  // 8 TX attenuation
        (2, 2),  // 9 dB TX attenuation
        (1, 1),  // 10 dBm TX power
        (1, 1),  // 11 antenna
        (1, 1),  // 12 dB antenna signal
        (1, 1),  // 13 dB antenna noise
        (2, 2),  // 14 RX flags
        (2, 2),  // 15 TX flags
        (1, 1),  // 16 RTS retries
        (1, 1),  // 17 data retries
        (4, 8),  // 18 XChannel
        (1, 3),  // 19 MCS
        (4, 8),  // 20 A-MPDU status
        (2, 12), // 21 VHT
        (8, 12), // 22 timestamp
        (2, 12), // 23 HE
        (2, 12), // 24 HE-MU
        (2, 6),  // 25 HE-MU-other-user
        (1, 1),  // 26 0-length PSDU
        (2, 4),  // 27 L-SIG
    ];

    /// <summary>
    /// Parses a radiotap header. Returns false when <paramref name="packet"/> doesn't start with a valid one.
    /// Unknown fields after the ones we know end the field walk (their size is unknowable), not the parse.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> packet, out RadiotapInfo info)
    {
        info = default;
        if (packet.Length < 8 || packet[0] != 0) return false;
        int len = BinaryPrimitives.ReadUInt16LittleEndian(packet[2..]);
        if (len < 8 || len > packet.Length) return false;
        var h = packet[..len];

        // The chain of present words.
        var words = new List<uint>(4);
        int p = 4;
        while (true)
        {
            if (p + 4 > len) return false;
            uint w = BinaryPrimitives.ReadUInt32LittleEndian(h[p..]);
            words.Add(w);
            p += 4;
            if ((w & (1u << BitExt)) == 0) break;
            if (words.Count > 16) return false;
        }

        ulong? tsft = null;
        byte flags = 0;
        ushort? freq = null;
        sbyte? signal = null;
        byte? rate = null, mcs = null;
        bool radiotapNs = true;   // the first word is in the radiotap namespace
        bool firstNs = true;      // only the first radiotap namespace carries the frame-wide values we want
        int offset = p;
        foreach (var w in words)
        {
            // A vendor-namespace word's bits are opaque; its data was skipped as a whole below (skip_length).
            if (radiotapNs)
            {
                for (int bit = 0; bit < 29; bit++)
                {
                    if ((w & (1u << bit)) == 0) continue;
                    if (bit >= Fields.Length) goto done;   // unknown size: stop walking fields
                    var (align, size) = Fields[bit];
                    offset = (offset + align - 1) / align * align;
                    if (offset + size > len) goto done;
                    var f = h.Slice(offset, size);
                    if (firstNs)
                    {
                        switch (bit)
                        {
                            case BitTsft: tsft = BinaryPrimitives.ReadUInt64LittleEndian(f); break;
                            case BitFlags: flags = f[0]; break;
                            case BitRate: rate = f[0]; break;
                            case BitChannel: freq = BinaryPrimitives.ReadUInt16LittleEndian(f); break;
                            case BitAntSignal: signal = (sbyte)f[0]; break;
                            case BitMcs: if ((f[0] & 0x02) != 0) mcs = f[2]; break;
                        }
                    }
                    offset += size;
                }
            }
            bool nextRadiotap = (w & (1u << BitRadiotapNs)) != 0;
            bool nextVendor = (w & (1u << BitVendorNs)) != 0;
            if (nextVendor)
            {
                // Vendor namespace header + skip_length bytes of vendor data; we cannot read further fields after it.
                offset = (offset + 1) / 2 * 2;
                if (offset + 6 > len) goto done;
                int skip = BinaryPrimitives.ReadUInt16LittleEndian(h[(offset + 4)..]);
                offset += 6 + skip;
                radiotapNs = false;
            }
            else if (nextRadiotap)
            {
                radiotapNs = true;
                firstNs = false;
            }
            else firstNs = false;
        }
    done:
        info = new RadiotapInfo(len, tsft, flags, freq, signal, rate, mcs);
        return true;
    }

    /// <summary>
    /// The 802.11 frame of a received packet: after the radiotap header, without the FCS. Null for frames the hardware
    /// flagged as corrupt or too short to carry a MAC header.
    /// </summary>
    public static byte[]? FramePayload(ReadOnlySpan<byte> packet, in RadiotapInfo info)
    {
        if (info.BadFcs) return null;
        var body = packet[info.HeaderLength..];
        if (info.HasFcs)
        {
            if (body.Length < 4) return null;
            body = body[..^4];
        }
        return body.Length < 10 ? null : body.ToArray();
    }

    /// <summary>
    /// The injection header for <paramref name="rate"/>: Flags (no FCS appended), Rate or MCS, TX flags (NOACK when
    /// asked). Legacy: 12 bytes (present = Flags|Rate|TXflags). HT: 15 bytes (present = Flags|TXflags|MCS).
    /// </summary>
    public static byte[] TxHeader(TxRate rate, bool noAck)
    {
        ushort txFlags = noAck ? TxFlagNoAck : (ushort)0;
        if (!rate.IsHt)
        {
            var b = new byte[12];
            b[0] = 0; b[1] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), 12);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), (1u << BitFlags) | (1u << BitRate) | (1u << BitTxFlags));
            b[8] = 0;                 // Flags: the kernel adds the FCS
            b[9] = rate.Value;        // 500 kb/s units
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(10), txFlags);
            return b;
        }
        var h = new byte[15];
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(2), 15);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), (1u << BitFlags) | (1u << BitTxFlags) | (1u << BitMcs));
        h[8] = 0;                     // Flags
        // h[9]: padding to the 2-byte TX flags
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(10), txFlags);
        h[12] = 0x01 | 0x02 | 0x04;   // known: bandwidth, MCS index, guard interval
        h[13] = (byte)(rate.ShortGi ? 0x04 : 0x00); // 20 MHz, short GI flag
        h[14] = rate.Value;
        return h;
    }
}
