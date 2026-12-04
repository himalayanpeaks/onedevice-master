using System.Text;
using DeviceDescriptor.CanOpen;
using OneDevice.Master.CanOpen.Events;
using OneDevice.Master.CanOpen.Products;
using ConnectionError = OneDevice.Module.Definition.ConnectionError;

namespace OneDevice.Master.CanOpen.UnitTest;

public class CanOpenMasterTests
{
    private static (CanOpenMaster Master, FakeCanBus Bus, FakeNode Node) Create(int nodeId = 5)
    {
        var bus = new FakeCanBus();
        var node = bus.AddNode(nodeId)
            .SetU32(0x1000, 0, 0x00080196)
            .SetU32(0x1018, 1, 0x000001AB)
            .SetU32(0x1018, 2, 0x00010203)
            .SetU32(0x1018, 3, 0x00020001)
            .SetU32(0x1018, 4, 12345678)
            .Set(0x1008, 0, Encoding.Latin1.GetBytes("Inclinometer SI-1000 rev B"))
            .Set(0x1017, 0, 0xE8, 0x03);
        node.ReadOnly.Add((0x1018, 1));
        node.ReadOnly.Add((0x1008, 0));
        var master = new CanOpenMaster(bus) { SensorPortNumber = nodeId, SdoTimeout = TimeSpan.FromMilliseconds(100) };
        Assert.Equal(ConnectionError.NoError, master.Open("HW123456@250k", new CanConnectionValidator()));
        return (master, bus, node);
    }

    // ---------------------------------------------------------------- connection

    [Fact]
    public void Open_PassesAdapterAndBitrateToTheBus()
    {
        var (_, bus, _) = Create();

        Assert.Equal("HW123456", bus.OpenedAdapter);
        Assert.Equal(250, bus.OpenedBitrate);
    }

    [Fact]
    public void Open_RejectsAnInvalidConnection_AndReportsAMissingAdapter()
    {
        var master = new CanOpenMaster(new FakeCanBus());

        Assert.Equal(ConnectionError.InvalidName, master.Open("HW1@333k", new CanConnectionValidator()));
        Assert.Equal(ConnectionError.CommunicationError, master.Open("missing@250k", new CanConnectionValidator()));
    }

    [Theory]
    [InlineData("HW123456@250k", "HW123456", 250)]
    [InlineData("HW123456", "HW123456", 250)]
    [InlineData("0@500", "0", 500)]
    [InlineData("HW1@1M", "HW1", 1000)]
    [InlineData("HW1@125kbit", "HW1", 125)]
    public void CanConnection_Parses(string text, string adapter, int bitrate)
    {
        Assert.True(CanConnection.TryParse(text, out var connection));
        Assert.Equal(adapter, connection.Adapter);
        Assert.Equal(bitrate, connection.BitrateKbit);
        Assert.True(new CanConnectionValidator().Validate(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("COM3:")]
    [InlineData("HW1@300k")]
    [InlineData("HW 1@250k")]
    public void CanConnection_RejectsInvalidText(string text)
    {
        Assert.False(CanConnection.TryParse(text, out _));
        Assert.False(new CanConnectionValidator().Validate(text));
    }

    // ---------------------------------------------------------------- SDO

    [Fact]
    public void ExpeditedUpload_ReadsTheValue_FromTheSelectedNode()
    {
        var (master, bus, _) = Create(nodeId: 5);

        var result = master.SdoUpload(0x1018, 1);

        Assert.True(result.Success);
        Assert.Equal("AB010000", Convert.ToHexString(result.Data));
        var request = Assert.Single(bus.SentTo(0x605));
        Assert.Equal("4018100100000000", Convert.ToHexString(request.Data));
    }

    [Fact]
    public void ExpeditedUpload_ReturnsOnlyTheIndicatedBytes()
    {
        var (master, _, _) = Create();

        Assert.Equal("E803", Convert.ToHexString(master.SdoUpload(0x1017, 0).Data));
    }

    [Fact]
    public void SegmentedUpload_ReadsLongValues()
    {
        var (master, _, _) = Create();

        var result = master.SdoUpload(0x1008, 0);

        Assert.True(result.Success);
        Assert.Equal("Inclinometer SI-1000 rev B", Encoding.Latin1.GetString(result.Data));
    }

    [Fact]
    public void Upload_OfAMissingObject_ReturnsTheNodesAbortCode()
    {
        var (master, _, _) = Create();

        var result = master.SdoUpload(0x2000, 0);

        Assert.False(result.Success);
        Assert.Equal(SdoAbortCodes.ObjectDoesNotExist, result.AbortCode);
        Assert.Equal("Object does not exist in the object dictionary", result.Describe());
    }

    [Fact]
    public void Upload_WithoutAnswer_TimesOut_AndAbortsTheTransfer()
    {
        var (master, bus, node) = Create();
        node.Silent = true;

        var result = master.SdoUpload(0x1018, 1);

        Assert.Equal(SdoAbortCodes.Timeout, result.AbortCode);
        var abort = bus.SentTo(0x605).Last();
        Assert.Equal(0x80, abort.Data[0]);
        Assert.Equal("80181001", Convert.ToHexString(abort.Data[..4]));
    }

    [Fact]
    public void Upload_WhenTheBusIsClosed_IsNotSent()
    {
        var (master, bus, _) = Create();
        bus.Close();

        Assert.Equal(SdoAbortCodes.NotSent, master.SdoUpload(0x1018, 1).AbortCode);
    }

    [Fact]
    public void ExpeditedDownload_WritesTheValue()
    {
        var (master, bus, node) = Create();

        var result = master.SdoDownload(0x1017, 0, [0xF4, 0x01]);

        Assert.True(result.Success);
        Assert.Equal("F401", Convert.ToHexString(node.Objects[(0x1017, 0)]));
        Assert.Equal("2B171000F4010000", Convert.ToHexString(bus.SentTo(0x605).Single().Data));
    }

    [Fact]
    public void SegmentedDownload_WritesLongValues()
    {
        var (master, _, node) = Create();
        node.Set(0x2100, 0, new byte[3]);
        var value = Encoding.Latin1.GetBytes("Line 3 - filling");

        Assert.True(master.SdoDownload(0x2100, 0, value).Success);
        Assert.Equal(value, node.Objects[(0x2100, 0)]);
    }

    [Fact]
    public void Download_ToAReadOnlyObject_IsRejectedByTheNode()
    {
        var (master, _, node) = Create();

        var result = master.SdoDownload(0x1018, 1, [0xAB, 0x01, 0, 0]);

        Assert.Equal(SdoAbortCodes.ReadOnly, result.AbortCode);
        Assert.Equal("AB010000", Convert.ToHexString(node.Objects[(0x1018, 1)]));
    }

    [Fact]
    public void SelectingAnotherNode_SendsToItsSdoChannel()
    {
        var (master, bus, _) = Create(nodeId: 5);
        bus.AddNode(7).SetU32(0x1018, 1, 7);

        master.SensorPortNumber = 7;
        var result = master.SdoUpload(0x1018, 1);

        Assert.True(result.Success);
        Assert.Equal(7u, BitConverter.ToUInt32(result.Data));
        Assert.Single(bus.SentTo(0x607));
    }

    // ---------------------------------------------------------------- identity, NMT, scan

    [Fact]
    public void ReadIdentity_ReadsIdentityObjectAndNames()
    {
        var (master, _, _) = Create();

        var identity = master.ReadIdentity(out _)!;

        Assert.Equal(0x1ABu, identity.VendorId);
        Assert.Equal(0x10203u, identity.ProductCode);
        Assert.Equal(0x20001u, identity.RevisionNumber);
        Assert.Equal(12345678u, identity.SerialNumber);
        Assert.Equal(0x80196u, identity.DeviceType);
        Assert.Equal("Inclinometer SI-1000 rev B", identity.DeviceName);
        Assert.Null(identity.HardwareVersion);
    }

    [Fact]
    public void ReadIdentity_IsNull_WhenTheNodeDoesNotAnswer()
    {
        var (master, _, node) = Create();
        node.Silent = true;

        Assert.Null(master.ReadIdentity(out var error));
        Assert.Equal(SdoAbortCodes.Timeout, error.AbortCode);
    }

    [Fact]
    public void SendNmt_SendsTheCommandFrame()
    {
        var (master, bus, node) = Create();

        Assert.True(master.SendNmt(NmtCommand.Start, 5));

        Assert.Equal("0105", Convert.ToHexString(bus.SentTo(0x000).Single().Data));
        Assert.Equal(NmtState.Operational, node.State);
    }

    [Fact]
    public void ScanNodes_FindsNodesThatAnswer_AndNodesHeardFrom()
    {
        var (master, bus, _) = Create(nodeId: 5);
        bus.AddNode(9); // has no 0x1018: answers with an abort, still a node
        bus.Inject(0x700 + 42, 0x7F); // heartbeat of node 42 (no SDO server in the fake)

        var nodes = master.ScanNodes(TimeSpan.FromMilliseconds(1));

        Assert.Equal([5, 9, 42], nodes);
        Assert.Equal(5, master.SensorPortNumber);
    }

    [Fact]
    public void Heartbeat_SetsTheNmtState()
    {
        var (master, bus, _) = Create();

        bus.Inject(0x705, 0x05);

        Assert.Equal(NmtState.Operational, master.GetNmtState(5));
        Assert.NotNull(master.LastHeartbeat(5));
        Assert.Equal(NmtState.Unknown, master.GetNmtState(6));
    }

    // ---------------------------------------------------------------- announcer: events and process data

    private static async Task<List<CanOpenDataHAL>> CollectAsync(CanOpenMaster master, Func<CanOpenDataHAL, bool> until,
        Action act)
    {
        var samples = new List<CanOpenDataHAL>();
        var done = new TaskCompletionSource();
        master.AttachToProcessDataEvent((_, e) =>
        {
            lock (samples) samples.Add(e);
            if (until(e)) done.TrySetResult();
        });
        master.StartProcessDataAnnouncer();
        act();
        await Task.WhenAny(done.Task, Task.Delay(3000));
        master.StopProcessDataAnnouncer();
        Assert.True(done.Task.IsCompleted, "expected sample not published");
        lock (samples) return samples.ToList();
    }

    [Fact]
    public async Task BootUpAndStateChanges_ArePublished()
    {
        var (master, bus, _) = Create();

        var samples = await CollectAsync(master, s => s.NmtState == NmtState.Operational, () =>
        {
            bus.Inject(0x705, 0x00); // boot-up
            bus.Inject(0x705, 0x7F);
            bus.Inject(0x705, 0x7F); // unchanged: no sample
            bus.Inject(0x705, 0x05);
        });

        var states = samples.Where(s => s.Kind == CanOpenSampleKind.NmtStateChanged).ToList();
        Assert.Equal([NmtState.Initializing, NmtState.PreOperational, NmtState.Operational], states.Select(s => s.NmtState));
        Assert.True(states[0].BootUp);
        Assert.All(states, s => Assert.Equal(5, s.ChannelNumber));
    }

    [Fact]
    public async Task LostHeartbeat_IsPublished()
    {
        var (master, bus, _) = Create();
        master.MinHeartbeatTimeout = TimeSpan.FromMilliseconds(100);
        master.HeartbeatLossFactor = 1;

        var samples = await CollectAsync(master, s => s.HeartbeatLost, () =>
        {
            bus.Inject(0x705, 0x05);
            Thread.Sleep(20);
            bus.Inject(0x705, 0x05); // interval known now: ~20 ms
        });

        var lost = samples.Single(s => s.HeartbeatLost);
        Assert.Equal(NmtState.Unknown, lost.NmtState);
        Assert.Equal(NmtState.Operational, lost.PreviousNmtState);
        Assert.Equal(NmtState.Unknown, master.GetNmtState(5));
    }

    [Fact]
    public async Task Emergency_OfAnyNode_IsPublished()
    {
        var (master, bus, _) = Create(nodeId: 5);

        var samples = await CollectAsync(master, s => s.Kind == CanOpenSampleKind.Emergency,
            () => bus.Inject(0x080 + 12, 0x10, 0x42, 0x09, 0xAA, 0xBB, 0, 0, 0));

        var emcy = samples.Single(s => s.Kind == CanOpenSampleKind.Emergency);
        Assert.Equal(12, emcy.ChannelNumber);
        Assert.Equal(0x4210, emcy.EmergencyCode);
        Assert.Equal(0x09, emcy.ErrorRegister);
        Assert.Equal("AABB000000", Convert.ToHexString(emcy.ManufacturerData));
        Assert.Equal("Temperature", EmergencyCodes.Describe(emcy.EmergencyCode));
    }

    private static void MapTpdos(FakeNode node)
    {
        // TPDO1: COB-ID 0x185, INTEGER16 0x6010 + UNSIGNED8 0x1001; TPDO2: disabled; TPDO3: COB-ID 0x385, UNSIGNED32 0x6020.
        node.SetU32(0x1800, 1, 0x185).Set(0x1800, 2, 0xFE).Set(0x1A00, 0, 2)
            .SetU32(0x1A00, 1, 0x60100010).SetU32(0x1A00, 2, 0x10010008)
            .SetU32(0x1801, 1, 0x80000285).Set(0x1801, 2, 0xFE).Set(0x1A01, 0, 0)
            .SetU32(0x1802, 1, 0x385).Set(0x1802, 2, 0x01).Set(0x1A02, 0, 1)
            .SetU32(0x1A02, 1, 0x60200020);
    }

    [Fact]
    public void ReadTpdoMapping_ReadsTheNodesMapping_WithoutWriting()
    {
        var (master, bus, node) = Create();
        MapTpdos(node);

        var mapping = master.ReadTpdoMapping();

        Assert.Equal([1, 3], mapping.Valid.Select(t => t.Number));
        Assert.False(mapping.Tpdos.Single(t => t.Number == 2).Valid);
        Assert.Equal(7, mapping.ByteLength);
        Assert.Equal([(0x6010, 0, 16, 0), (0x1001, 0, 8, 16), (0x6020, 0, 32, 24)],
            mapping.Entries.Select(e => (e.Index, e.Subindex, e.BitLength, e.BitOffset)));
        Assert.Equal(0x385u, mapping.Tpdos.Single(t => t.Number == 3).CobId);
        Assert.Same(mapping, master.CurrentTpdoMapping);
        // Only reads (SDO upload initiate 0x40) were sent.
        Assert.All(bus.SentTo(0x605), f => Assert.Equal(0x40, f.Data[0]));
    }

    [Fact]
    public async Task Tpdos_OfTheSelectedNode_ArePublishedAsProcessData()
    {
        var (master, bus, node) = Create();
        MapTpdos(node);
        master.ReadTpdoMapping();

        var samples = await CollectAsync(master,
            s => s.Kind == CanOpenSampleKind.ProcessData && s.ProcessData[3] == 0x2A, () =>
            {
                bus.Inject(0x185, 0xFE, 0xFF, 0x00); // TPDO1
                Thread.Sleep(60);
                bus.Inject(0x385, 0x2A, 0x00, 0x00, 0x00); // TPDO3
            });

        var last = samples.Last(s => s.Kind == CanOpenSampleKind.ProcessData);
        Assert.Equal("FEFF002A000000", Convert.ToHexString(last.ProcessData));
        Assert.Equal(5, last.ChannelNumber);
    }

    [Fact]
    public async Task Tpdos_OfAnotherNode_AreNotPublishedForTheSelectedNode()
    {
        var (master, bus, node) = Create(nodeId: 5);
        MapTpdos(node);
        master.ReadTpdoMapping();
        master.SensorPortNumber = 6;

        var samples = await CollectAsync(master, s => s.Kind == CanOpenSampleKind.Emergency, () =>
        {
            bus.Inject(0x185, 0x01, 0x00, 0x00);
            Thread.Sleep(60);
            bus.Inject(0x086, 0x00, 0x10, 0x01, 0, 0, 0, 0, 0);
        });

        Assert.DoesNotContain(samples, s => s.Kind == CanOpenSampleKind.ProcessData);
    }

    // ---------------------------------------------------------------- Device (IMaster)

    private const string Eds = """
        [DeviceInfo]
        VendorNumber=0x1AB
        ProductNumber=0x10203
        [1017]
        ParameterName=Producer heartbeat time
        ObjectType=0x7
        DataType=0x0006
        AccessType=rw
        [1001]
        ParameterName=Error register
        ObjectType=0x7
        DataType=0x0005
        AccessType=ro
        PDOMapping=1
        [6010]
        ParameterName=Slope
        ObjectType=0x7
        DataType=0x0003
        AccessType=ro
        PDOMapping=1
        """;

    private static Device CreateDevice(out FakeCanBus bus, out FakeNode node)
    {
        var created = Create();
        bus = created.Bus;
        node = created.Node;
        created.Master.Close();
        var device = new Device("can", new CanConnectionValidator(), created.Master, EdsParser.Parse(Eds));
        Assert.Equal(0, device.Connect("HW123456@250k"));
        Assert.Equal(0, (int)device.SelectSensorAtPort(5));
        return device;
    }

    [Fact]
    public void Device_ReadsAndWritesParametersByEdsName()
    {
        var device = CreateDevice(out _, out var node);

        Assert.Equal(0, device.ReadParameterFromSensor("Producer heartbeat time", out var value));
        Assert.Equal("1000", value);
        Assert.Equal(0, device.WriteParameterToSensor("Producer heartbeat time", "250"));
        Assert.Equal("FA00", Convert.ToHexString(node.Objects[(0x1017, 0)]));
    }

    [Fact]
    public void Device_SelectSensorAtPort_SelectsTheNode()
    {
        var device = CreateDevice(out var bus, out _);
        bus.AddNode(20).SetU32(0x1018, 1, 20).SetU32(0x1018, 2, 2);

        device.SelectSensorAtPort(20);

        Assert.Equal(20, device.NodeId);
        Assert.Equal(0, device.ConnectSensor());
        Assert.Equal(20u, device.Identity!.VendorId);
    }

    [Fact]
    public async Task Device_DecodesProcessDataWithTheMappingAndTheEds()
    {
        var device = CreateDevice(out var bus, out var node);
        MapTpdos(node);
        Assert.Equal(0, device.ConnectSensor());
        var received = new TaskCompletionSource<ProcessDataSnapshot>();
        device.ProcessDataUpdated += (_, s) => received.TrySetResult(s);

        bus.Inject(0x185, 0xFE, 0xFF, 0x03);
        var snapshot = await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
        device.DisconnectSensor();

        Assert.Equal("-2", snapshot.Values["Slope"]);
        Assert.Equal("3", snapshot.Values["Error register"]);
        Assert.Equal("00000000", snapshot.Values["0x6020.0"]); // not in the EDS: hex
    }

    [Fact]
    public void Device_ConnectSensor_Fails_WhenTheNodeDoesNotAnswer()
    {
        var device = CreateDevice(out _, out var node);
        node.Silent = true;

        Assert.NotEqual(0, device.ConnectSensor());
        Assert.Null(device.Identity);
    }
}
