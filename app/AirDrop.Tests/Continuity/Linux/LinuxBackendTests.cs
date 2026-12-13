using System.Text;
using Nitro.Continuity.Ancs;
using Nitro.Continuity.Bluetooth;
using Nitro.Continuity.Linux;
using Nitro.Continuity.Linux.BlueZ;
using Nitro.Continuity.Linux.Calls;
using Nitro.Continuity.Linux.Gatt;
using Nitro.Continuity.Linux.Native;
using Nitro.Continuity.Linux.Obex;
using Nitro.Continuity.Linux.Sdp;
using Nitro.Continuity.Runtime;
using Tmds.DBus.Protocol;

namespace AirDrop.Tests.Continuity.Linux;

// Inputs are built from the layouts in the kernel headers (sockaddr_rc / sockaddr_l2), BlueZ 5.82 doc/org.bluez.*.rst
// (property names and D-Bus types as GetManagedObjects returns them), Bluetooth Core Vol 3 Part B (SDP PDUs and data
// elements) and PipeWire 1.4.2 spa/plugins/bluez5/README-Telephony.md (Call1 states). No hardware involved.
public class LinuxSocketAddressTests
{
    const ulong Addr = 0xAABBCCDDEEFF;   // "AA:BB:CC:DD:EE:FF"

    [Fact]
    public void SockaddrRc_FamilyReversedBdaddrChannel()
    {
        var b = BluetoothSockAddr.Rfcomm(Addr, 4);
        Assert.Equal(BluetoothSockAddr.RfcommSize, b.Length);
        // rc_family = 31 (LE u16) | bdaddr_t LSB first | rc_channel | pad
        Assert.Equal(Convert.FromHexString("1F00" + "FFEEDDCCBBAA" + "04" + "00"), b);
    }

    [Fact]
    public void SockaddrL2_PsmAndCidLittleEndian()
    {
        var b = BluetoothSockAddr.L2cap(Addr, 0x1029, BluetoothSockAddr.BdAddrBrEdr);
        Assert.Equal(BluetoothSockAddr.L2capSize, b.Length);
        Assert.Equal(Convert.FromHexString("1F00" + "2910" + "FFEEDDCCBBAA" + "0000" + "00" + "00"), b);
    }

    [Fact]
    public void BdAddr_RoundTrips()
    {
        Span<byte> s = stackalloc byte[6];
        BluetoothSockAddr.WriteBdAddr(s, Addr);
        Assert.Equal(Addr, BluetoothSockAddr.ReadBdAddr(s));
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)31)]
    public void Rfcomm_InvalidChannel_Throws(byte ch) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => BluetoothSockAddr.Rfcomm(Addr, ch));

    [Theory]
    [InlineData((ushort)0x1000)]   // even
    [InlineData((ushort)0x0101)]   // upper-octet LSB set
    public void L2cap_InvalidPsm_Throws(ushort psm) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => BluetoothSockAddr.L2cap(Addr, psm));

    [Fact]
    public void Address_TextAndDevicePath()
    {
        Assert.True(BluetoothAddressText.TryParse("aa:bb:cc:dd:ee:ff", out var a));
        Assert.Equal(Addr, a);
        Assert.Equal("AA:BB:CC:DD:EE:FF", BluetoothAddressText.Format(Addr));
        Assert.Equal("/org/bluez/hci0/dev_AA_BB_CC_DD_EE_FF", BluetoothAddressText.DevicePath("/org/bluez/hci0", Addr));
        Assert.Equal("/org/bluez/hci0/dev_AA_BB_CC_DD_EE_FF",
            BluetoothAddressText.DevicePathOf("/org/bluez/hci0/dev_AA_BB_CC_DD_EE_FF/service0028/char0029"));
        Assert.Null(BluetoothAddressText.DevicePathOf("/org/bluez/hci0"));
        Assert.Null(BluetoothAddressText.DevicePathOf("/org/bluez/hci0/dev_AA_BB_CC_DD_EE_FFX"));
        Assert.False(BluetoothAddressText.TryParse("AA:BB:CC:DD:EE", out _));
        Assert.False(BluetoothAddressText.TryParse("AA:BB:CC:DD:EE:GG", out _));
    }
}

public class BlueZObjectStoreTests
{
    const string Hci = "/org/bluez/hci0";
    const string Phone = Hci + "/dev_11_22_33_44_55_66";
    const string Buds = Hci + "/dev_AA_00_00_00_00_01";
    const string Ancs = Phone + "/service0030";

    static Dictionary<string, VariantValue> P(params (string K, VariantValue V)[] kv) => kv.ToDictionary(x => x.K, x => x.V);

    /// <summary>A GetManagedObjects snapshot shaped like bluetoothd 5.82 reports a bonded iPhone with ANCS + a pair of earbuds.</summary>
    static Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>> Tree()
    {
        var apple = new Dict<ushort, VariantValue> { [0x004C] = VariantValue.Array(new byte[] { 0x10, 0x05, 0x01 }) };
        return new()
        {
            [Hci] = new() { [BlueZNames.Adapter] = P(("Address", "00:1A:7D:DA:71:13"), ("Name", "angora"), ("Alias", "Angora PC"), ("Powered", true), ("Discovering", false)) },
            [Phone] = new()
            {
                [BlueZNames.Device] = P(
                    ("Address", "11:22:33:44:55:66"), ("AddressType", "public"), ("Name", "Emre's iPhone"), ("Alias", "Emre's iPhone"),
                    ("Class", VariantValue.UInt32(0x7A020C)), ("Icon", "phone"), ("Modalias", "bluetooth:v004Cp7016d2400"),
                    ("Paired", true), ("Bonded", true), ("Trusted", true), ("Blocked", false), ("Connected", true), ("ServicesResolved", true),
                    ("Adapter", new ObjectPath(Hci)),
                    ("UUIDs", VariantValue.Array(new[] { "0000111f-0000-1000-8000-00805f9b34fb", "00001132-0000-1000-8000-00805f9b34fb", "7905f431-b5ce-4e99-a40f-4b1e122d00d0" })),
                    ("ManufacturerData", apple.AsVariantValue())),
            },
            [Buds] = new()
            {
                [BlueZNames.Device] = P(("Address", "AA:00:00:00:00:01"), ("Name", "Buds"), ("Class", VariantValue.UInt32(0x240404)), ("Icon", "audio-headset"),
                    ("Paired", true), ("Connected", false), ("UUIDs", VariantValue.Array(new[] { "0000110b-0000-1000-8000-00805f9b34fb" }))),
            },
            [Ancs] = new() { [BlueZNames.GattService] = P(("UUID", "7905f431-b5ce-4e99-a40f-4b1e122d00d0"), ("Primary", true), ("Device", new ObjectPath(Phone))) },
            [Ancs + "/char0031"] = new() { [BlueZNames.GattCharacteristic] = P(("UUID", "9fbf120d-6301-42d9-8c58-25e699a21dbd"), ("Service", new ObjectPath(Ancs)), ("Flags", VariantValue.Array(new[] { "notify" })), ("Notifying", false)) },
            [Ancs + "/char0034"] = new() { [BlueZNames.GattCharacteristic] = P(("UUID", "69d1d8f3-45e1-49a8-9821-9bbdfdaad9d9"), ("Service", new ObjectPath(Ancs)), ("Flags", VariantValue.Array(new[] { "write" }))) },
            [Ancs + "/char0036"] = new() { [BlueZNames.GattCharacteristic] = P(("UUID", "22eac6e9-24d6-4bb5-be44-b36ace7c7bfb"), ("Service", new ObjectPath(Ancs)), ("Flags", VariantValue.Array(new[] { "notify" }))) },
        };
    }

    static BlueZObjectStore Store() { var s = new BlueZObjectStore(); s.Reset(Tree()); return s; }

    [Fact]
    public void Device_PropertiesMapped()
    {
        var d = Store().GetDevice(Phone)!;
        Assert.Equal(0x112233445566UL, d.Address);
        Assert.Equal(Hci, d.AdapterPath);
        Assert.Equal("Emre's iPhone", d.DisplayName);
        Assert.True(d.Paired && d.Connected && d.ServicesResolved);
        Assert.True(d.IsPhoneClass);           // 0x7A020C: major class 0x02
        Assert.True(d.IsApple);
        Assert.True(d.HasUuid(BluetoothUuids.MapMas));
        Assert.True(d.HasUuid(AncsUuids.Service));
        Assert.Equal(new byte[] { 0x10, 0x05, 0x01 }, d.ManufacturerData[0x004C]);
        Assert.True(d.LooksLikeIphone);
        var pd = d.ToPhoneDevice();
        Assert.Equal(Phone, pd.Id);
        Assert.Equal("11:22:33:44:55:66", pd.AddressText);
    }

    [Fact]
    public void Headset_IsNotAnIphone()
    {
        var b = Store().GetDevice(Buds)!;
        Assert.False(b.IsPhoneClass);
        Assert.False(b.LooksLikeIphone);
    }

    [Fact]
    public void Phone_ByLeAppearance_WithoutClass()
    {
        var p = BlueZObjectStore.ToDevice(Phone, P(("Address", "11:22:33:44:55:66"), ("Appearance", VariantValue.UInt16(0x0040)), ("Modalias", "bluetooth:v004Cp7016d2400")))!;
        Assert.True(p.IsPhoneAppearance);
        Assert.True(p.LooksLikeIphone);
        Assert.Equal(Hci, p.AdapterPath);      // derived from the path when "Adapter" is absent
    }

    [Fact]
    public void Device_WithoutAddress_IsSkipped() =>
        Assert.Null(BlueZObjectStore.ToDevice(Phone, P(("Name", "x"))));

    [Fact]
    public void Gatt_FindServiceAndCharacteristicsUnderDevice()
    {
        var s = Store();
        var svc = s.FindGattService(Phone, AncsUuids.Service)!;
        Assert.Equal(Ancs, svc.Path);
        Assert.Equal(Phone, svc.DevicePath);
        Assert.Null(s.FindGattService(Buds, AncsUuids.Service));
        var ns = s.FindCharacteristic(svc.Path, AncsUuids.NotificationSource)!;
        Assert.True(ns.CanNotify);
        Assert.True(s.FindCharacteristic(svc.Path, AncsUuids.ControlPoint)!.CanWriteWithResponse);
        Assert.Null(s.FindCharacteristic(svc.Path, AmsUuids.RemoteCommand));
    }

    [Fact]
    public void PropertiesChanged_UpdatesAndInvalidates()
    {
        var s = Store();
        Assert.True(s.PropertiesChanged(Phone, BlueZNames.Device, P(("Connected", false)), ["Alias"]));
        var d = s.GetDevice(Phone)!;
        Assert.False(d.Connected);
        Assert.Equal("Emre's iPhone", d.DisplayName);   // falls back to Name
        Assert.False(s.PropertiesChanged("/org/bluez/hci0/dev_00_00_00_00_00_00", BlueZNames.Device, P(("Connected", true)), []));
    }

    [Fact]
    public void InterfacesRemoved_DropsGattObjects()
    {
        var s = Store();
        s.InterfacesRemoved(Ancs, [BlueZNames.GattService]);
        Assert.Null(s.FindGattService(Phone, AncsUuids.Service));
        s.InterfacesAdded(Ancs, new Dictionary<string, Dictionary<string, VariantValue>>
            { [BlueZNames.GattService] = P(("UUID", "7905f431-b5ce-4e99-a40f-4b1e122d00d0"), ("Device", new ObjectPath(Phone))) });
        Assert.NotNull(s.FindGattService(Phone, AncsUuids.Service));
    }

    [Fact]
    public void CharacteristicValue_FromPropertiesChanged()
    {
        var changed = P(("Value", VariantValue.Array(new byte[] { 0x00, 0x18, 0x01, 0x01, 0x2A, 0, 0, 0 })));
        Assert.Equal(new byte[] { 0x00, 0x18, 0x01, 0x01, 0x2A, 0, 0, 0 }, BlueZObjectStore.Value(changed));
        Assert.Null(BlueZObjectStore.Value(P(("Notifying", true))));
    }

    [Fact]
    public void DefaultAdapter_PrefersPowered()
    {
        var s = new BlueZObjectStore();
        s.Reset(new Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>>()
        {
            ["/org/bluez/hci0"] = new() { [BlueZNames.Adapter] = P(("Address", "00:00:00:00:00:01"), ("Powered", false)) },
            ["/org/bluez/hci1"] = new() { [BlueZNames.Adapter] = P(("Address", "00:00:00:00:00:02"), ("Powered", true)) },
        });
        Assert.Equal("/org/bluez/hci1", s.DefaultAdapter!.Path);
    }

    [Fact]
    public void GattErrors_ClassifyBlueZReplies()
    {
        Assert.Equal((byte)0x05, GattErrors.AttError("Operation failed with ATT error: 0x05"));
        Assert.Equal((byte)0xA3, GattErrors.AttError("Operation failed with ATT error: 0xa3"));
        Assert.Null(GattErrors.AttError("Not connected"));
        Assert.Equal(GattStartResult.NeedsPairing, GattErrors.Classify(new DBusErrorReplyException(BlueZNames.ErrorFailed, "Operation failed with ATT error: 0x0f")));
        Assert.Equal(GattStartResult.NeedsPairing, GattErrors.Classify(new DBusErrorReplyException(BlueZNames.ErrorNotPermitted, "Not paired")));
        Assert.Equal(GattStartResult.Unreachable, GattErrors.Classify(new DBusErrorReplyException(BlueZNames.ErrorNotConnected, "Not connected")));
        Assert.Equal(GattStartResult.Failed, GattErrors.Classify(new DBusErrorReplyException(BlueZNames.ErrorFailed, "Operation failed with ATT error: 0x0e")));
        Assert.Equal(GattStartResult.Failed, GattErrors.Classify(new IOException()));
    }

    [Fact]
    public void GattWriteOptions_RequestVsCommand()
    {
        Assert.Equal("request", BlueZClient.GattWriteOptions(true)["type"].GetString());
        Assert.Equal("command", BlueZClient.GattWriteOptions(false)["type"].GetString());
    }

    [Fact]
    public void Exports_AdvertisementAndMnsOptions()
    {
        var adv = new SolicitAdvertisement("Angora PC").Properties();
        Assert.Equal("peripheral", adv["Type"].GetString());
        Assert.Contains(AncsUuids.Service.ToString(), adv["SolicitUUIDs"].GetArray<string>());
        Assert.Equal("Angora PC", adv["LocalName"].GetString());
        var mns = BlueZProfileHandler.MnsOptions(26);
        Assert.Equal("server", mns["Role"].GetString());
        Assert.Equal((ushort)26, mns["Channel"].GetUInt16());
        Assert.False(mns["AutoConnect"].GetBool());
        Assert.DoesNotContain((ushort)17, LinuxMnsServer.CandidateChannels);   // obexd's default MNS channel
    }
}

public class SdpTests
{
    static byte[] U8(byte v) => [0x08, v];
    static byte[] U16(ushort v) => [0x09, (byte)(v >> 8), (byte)v];
    static byte[] U32(uint v) => [0x0A, (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];
    static byte[] Uuid16(ushort v) => [0x19, (byte)(v >> 8), (byte)v];
    static byte[] Text(string s) { var t = Encoding.UTF8.GetBytes(s); return [0x25, (byte)t.Length, .. t]; }
    static byte[] Seq(params byte[][] items) { var b = items.SelectMany(x => x).ToArray(); return [0x35, (byte)b.Length, .. b]; }

    /// <summary>A MAP MAS record laid out per MAP 1.4 §7.1.1: RFCOMM channel 2, GOEP L2CAP PSM 0x1029, instance 0.</summary>
    static byte[] MasRecord(byte channel = 2) => Seq(
        U16(0x0000), U32(0x00010005),
        U16(0x0001), Seq(Uuid16(0x1132)),
        U16(0x0004), Seq(Seq(Uuid16(0x0100)), Seq(Uuid16(0x0003), U8(channel)), Seq(Uuid16(0x0008))),
        U16(0x0009), Seq(Seq(Uuid16(0x1134), U16(0x0104))),
        U16(0x0100), Text("MAP MAS-iOS"),
        U16(0x0200), U16(0x1029),
        U16(0x0315), U8(0),
        U16(0x0316), U8(0x0E),
        U16(0x0317), U32(0x0000007F));

    static byte[] Response(ushort tid, byte[] fragment, byte[] continuation)
    {
        var par = new List<byte> { (byte)(fragment.Length >> 8), (byte)fragment.Length };
        par.AddRange(fragment);
        par.Add((byte)continuation.Length);
        par.AddRange(continuation);
        return [0x07, (byte)(tid >> 8), (byte)tid, (byte)(par.Count >> 8), (byte)par.Count, .. par];
    }

    [Fact]
    public void Request_Encoding()
    {
        var pdu = SdpCodec.ServiceSearchAttributeRequest(1, 0x1132, []);
        Assert.Equal(Convert.FromHexString("06 0001 000F 35031911 32 FFFF 35050A0000FFFF 00".Replace(" ", "")), pdu);
        var cont = SdpCodec.ServiceSearchAttributeRequest(2, 0x1132, [0xAB, 0xCD]);
        Assert.Equal(0x11, cont[4]);                   // ParameterLength grows by the 2 continuation bytes
        Assert.Equal(new byte[] { 0x02, 0xAB, 0xCD }, cont[^3..]);
    }

    [Fact]
    public void MasRecord_Parsed()
    {
        var recs = SdpCodec.ParseAttributeLists(Seq(MasRecord()));
        var r = Assert.Single(recs);
        Assert.True(r.HasServiceClass(BluetoothUuids.MapMas));
        Assert.Equal((byte)2, r.RfcommChannel);
        Assert.Equal((ushort)0x1029, r.GoepL2capPsm);
        Assert.Equal((byte)0, r.MasInstanceId);
        Assert.Equal(0x7Fu, r.SupportedFeatures);
        Assert.Equal((ushort)0x0104, r.ProfileVersion(0x1134));
        Assert.Equal("MAP MAS-iOS", r.ServiceName);
        var ep = ServiceEndpoint.Choose(BluetoothUuids.MapMas, recs)!;
        Assert.Equal((byte)2, ep.RfcommChannel);
        Assert.Null(ep.L2capPsm);                      // RFCOMM preferred
    }

    [Fact]
    public void Choose_FallsBackToL2capWhenNoRfcomm()
    {
        var rec = Seq(U16(0x0001), Seq(Uuid16(0x112F)), U16(0x0004), Seq(Seq(Uuid16(0x0100)), Seq(Uuid16(0x0008))), U16(0x0200), U16(0x1003));
        var ep = ServiceEndpoint.Choose(BluetoothUuids.PbapPse, SdpCodec.ParseAttributeLists(Seq(rec)))!;
        Assert.Null(ep.RfcommChannel);
        Assert.Equal((ushort)0x1003, ep.L2capPsm);
        Assert.Null(ServiceEndpoint.Choose(BluetoothUuids.MapMas, SdpCodec.ParseAttributeLists(Seq(rec))));
    }

    [Fact]
    public void Elements_Uuid128_Text16_SignedInt()
    {
        byte[] uuid = [0x1C, .. new Guid("7905F431-B5CE-4E99-A40F-4B1E122D00D0").ToByteArray(bigEndian: true)];
        int pos = 0;
        Assert.Equal(AncsUuids.Service, SdpCodec.ReadElement(uuid, ref pos).Uuid);
        byte[] text = [0x26, 0x00, 0x03, (byte)'a', (byte)'b', (byte)'c'];   // text with 16-bit length
        pos = 0;
        Assert.Equal("abc", SdpCodec.ReadElement(text, ref pos).Text);
        byte[] neg = [0x11, 0xFF, 0xFE];                                     // int16 -2
        pos = 0;
        Assert.Equal(unchecked((ulong)-2L), SdpCodec.ReadElement(neg, ref pos).Number);
    }

    [Fact]
    public void Truncated_Throws()
    {
        int pos = 0;
        Assert.Throws<FormatException>(() => SdpCodec.ReadElement([0x35, 0x05, 0x09, 0x00], ref pos));
    }

    [Fact]
    public void ErrorResponse_Throws()
    {
        var ex = Assert.Throws<SdpException>(() => SdpCodec.ParseServiceSearchAttributeResponse([0x01, 0x00, 0x01, 0x00, 0x02, 0x00, 0x03], 1));
        Assert.Equal((ushort)3, ex.ErrorCode);
        Assert.Throws<FormatException>(() => SdpCodec.ParseServiceSearchAttributeResponse(Response(9, [0x35, 0x00], []), 1));
    }

    /// <summary>Datagram-style fake: each Write is a request PDU, each Read returns the next scripted response PDU.</summary>
    sealed class ScriptedSdu(params byte[][] responses) : Stream
    {
        private readonly Queue<byte[]> _r = new(responses);
        public List<byte[]> Requests { get; } = [];
        public override bool CanRead => true; public override bool CanWrite => true; public override bool CanSeek => false;
        public override long Length => 0; public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => 0; public override void SetLength(long v) { }
        public override int Read(byte[] b, int o, int c) { var r = _r.Dequeue(); r.CopyTo(b, o); return r.Length; }
        public override void Write(byte[] b, int o, int c) => Requests.Add(b.AsSpan(o, c).ToArray());
    }

    [Fact]
    public async Task Search_FollowsContinuationState()
    {
        var lists = Seq(MasRecord(5));
        int half = lists.Length / 2;
        var sdu = new ScriptedSdu(Response(1, lists[..half], [0x01, 0x02]), Response(2, lists[half..], []));
        var recs = await SdpClient.SearchAsync(sdu, BluetoothUuids.MapMas);
        Assert.Equal((byte)5, Assert.Single(recs).RfcommChannel);
        Assert.Equal(2, sdu.Requests.Count);
        Assert.Equal(new byte[] { 0x02, 0x01, 0x02 }, sdu.Requests[1][^3..]);   // continuation echoed back
    }

    [Fact]
    public async Task Search_NoRecords()
    {
        var recs = await SdpClient.SearchAsync(new ScriptedSdu(Response(1, [0x35, 0x00], [])), BluetoothUuids.MapMas);
        Assert.Empty(recs);
    }
}

public class LinuxCallTests
{
    static Dictionary<string, VariantValue> Call(string state, string? number = "+905551234567", string? name = null)
    {
        var d = new Dictionary<string, VariantValue> { ["State"] = state };
        if (number is not null) d["LineIdentification"] = number;
        if (name is not null) d["Name"] = name;
        return d;
    }

    [Theory]
    [InlineData("incoming", CallState.Ringing)]
    [InlineData("waiting", CallState.Ringing)]
    [InlineData("dialing", CallState.Dialing)]
    [InlineData("alerting", CallState.Dialing)]
    [InlineData("active", CallState.Active)]
    [InlineData("held", CallState.Held)]
    [InlineData("disconnected", CallState.Ended)]
    public void PipeWireStates(string s, CallState expected) => Assert.Equal(expected, PipeWireCallMapper.MapState(s));

    [Fact]
    public void PipeWireCall_IncomingThenActive()
    {
        var t0 = new DateTimeOffset(2026, 11, 9, 10, 0, 0, TimeSpan.Zero);
        const string path = "/org/pipewire/Telephony/ag0/call0";
        var ringing = PipeWireCallMapper.ToCallInfo(path, Call("incoming", name: "Ali"), null, false, t0);
        Assert.Equal(CallState.Ringing, ringing.State);
        Assert.Equal(CallDirection.Incoming, ringing.Direction);
        Assert.Equal(CallSource.PhoneLine, ringing.Source);
        Assert.True(ringing.CanEnd);
        Assert.Null(ringing.ConnectedAt);
        var active = PipeWireCallMapper.ToCallInfo(path, new Dictionary<string, VariantValue> { ["State"] = "active" }, ringing, PipeWireCallMapper.AudioOnPc("active"), t0.AddSeconds(5));
        Assert.Equal(CallState.Active, active.State);
        Assert.Equal("+905551234567", active.Number);   // kept from the earlier update
        Assert.Equal("Ali", active.Name);
        Assert.Equal(t0.AddSeconds(5), active.ConnectedAt);
        Assert.True(active.AudioOnPc);
        Assert.Equal(t0, active.StartedAt);
    }

    [Fact]
    public void PipeWireCall_DialingIsOutgoing() =>
        Assert.Equal(CallDirection.Outgoing, PipeWireCallMapper.ToCallInfo("/c", Call("dialing"), null, false, DateTimeOffset.Now).Direction);

    [Fact]
    public void Policy_Levels()
    {
        Assert.Equal(CallCapability.None, LinuxCallPolicy.Decide(false, true, true).Capability);
        Assert.Equal(CallCapability.FullAudio, LinuxCallPolicy.Decide(true, true, true).Capability);
        var ctl = LinuxCallPolicy.Decide(true, false, true);
        Assert.Equal(CallCapability.ControlOnly, ctl.Capability);
        Assert.Equal(CallBlocker.NoHandsFreeTransport, ctl.Blocker);
        Assert.Equal(CallCapability.None, LinuxCallPolicy.Decide(true, false, false, "ServiceUnknown").Capability);
    }

    static PhoneNotification Incoming(uint uid, string title) => new()
    {
        Uid = uid, Category = AncsCategoryId.IncomingCall, Title = title,
        Flags = AncsEventFlags.PositiveAction | AncsEventFlags.NegativeAction, AttributesLoaded = true,
    };

    [Fact]
    public async Task AncsCall_RingAnswer()
    {
        var actions = new List<(uint, bool)>();
        var svc = new LinuxCallService((uid, pos) => { actions.Add((uid, pos)); return Task.FromResult(true); });
        svc.SetLink(true, true);
        Assert.Equal(CallCapability.ControlOnly, svc.Capability.Capability);
        var updates = new List<PhoneCallInfo>();
        svc.CallUpdated += updates.Add;
        svc.OnAncsNotification(Incoming(7, "+90 555 123 45 67"));
        var ring = Assert.Single(updates);
        Assert.Equal(CallState.Ringing, ring.State);
        Assert.Equal("+90 555 123 45 67", ring.Number);
        Assert.False(ring.CanEnd);
        Assert.True(await svc.AnswerAsync(LinuxCallService.AncsCallId(7)));
        Assert.Equal((7u, true), Assert.Single(actions));
        Assert.Equal(CallState.Active, updates[^1].State);
        Assert.False(await svc.SetMuteAsync(LinuxCallService.AncsCallId(7), true));
        Assert.False(await svc.SetAudioOnPcAsync(LinuxCallService.AncsCallId(7), true));
    }

    [Fact]
    public async Task AncsCall_DeclineLogs()
    {
        var svc = new LinuxCallService((_, _) => Task.FromResult(true));
        svc.SetLink(true, true);
        var log = new List<RecentCall>();
        svc.CallLogged += log.Add;
        svc.OnAncsNotification(Incoming(9, "Ayşe"));
        Assert.True(await svc.DeclineAsync(LinuxCallService.AncsCallId(9)));
        var r = Assert.Single(log);
        Assert.Equal(CallOutcome.Declined, r.Outcome);
        Assert.Equal("Ayşe", r.Name);
    }

    [Fact]
    public void AncsCall_RemovedWhileRinging_Ends()
    {
        var svc = new LinuxCallService((_, _) => Task.FromResult(true));
        svc.SetLink(true, true);
        var updates = new List<PhoneCallInfo>();
        svc.CallUpdated += updates.Add;
        var n = Incoming(3, "Ali");
        svc.OnAncsNotification(n);
        svc.OnAncsRemoved(n);
        Assert.Equal(CallState.Ended, updates[^1].State);
    }
}

public class LinuxStatusTests
{
    static LinuxLinkFacts F(bool on = true, bool dev = true, bool conn = true, bool att = true, GattStartResult ancs = GattStartResult.Ok,
        PhoneLinkIssue map = PhoneLinkIssue.None, bool conflict = false) =>
        new(on, dev, "iPhone", conn, att, ancs, map, conflict, PhoneFeatures.Notifications);

    [Fact]
    public void Status_Cases()
    {
        Assert.Equal(PhoneLinkState.NoBluetooth, LinuxStatusPolicy.Decide(F(on: false)).State);
        Assert.Equal(PhoneLinkState.NotPaired, LinuxStatusPolicy.Decide(F(dev: false)).State);
        Assert.Equal(PhoneLinkState.Blocked, LinuxStatusPolicy.Decide(F(conflict: true)).State);
        Assert.Equal(PhoneLinkState.Reconnecting, LinuxStatusPolicy.Decide(F(conn: false)).State);
        Assert.Equal(PhoneLinkState.Connecting, LinuxStatusPolicy.Decide(F(att: false)).State);
        var hidden = LinuxStatusPolicy.Decide(F(ancs: GattStartResult.ServiceMissing));
        Assert.Equal((PhoneLinkState.Connected, PhoneLinkIssue.NotificationsNotShared), (hidden.State, hidden.Issue));
        Assert.Equal(PhoneLinkIssue.NoLeLink, LinuxStatusPolicy.Decide(F(ancs: GattStartResult.Unreachable)).Issue);
        Assert.Equal(PhoneLinkIssue.MessagesNotShared, LinuxStatusPolicy.Decide(F(map: PhoneLinkIssue.MessagesNotShared)).Issue);
        var ok = LinuxStatusPolicy.Decide(F());
        Assert.True(ok.IsConnected);
        Assert.Equal(PhoneLinkIssue.None, ok.Issue);
    }

    [Fact]
    public void DeviceInfo_Clean()
    {
        Assert.Equal("iPhone15,2", LinuxDeviceInfoReader.Clean("iPhone15,2\0"));
        Assert.Null(LinuxDeviceInfoReader.Clean(" \0 "));
    }
}
