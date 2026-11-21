using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using DeviceDescriptor.Abstract.Variables;
using DeviceDescriptor.IoLink;
using DeviceDescriptor.IoLink.UI;
using DeviceDescriptor.IoLink.Variables;
using Moq;
using OneDevice.Framework.Libs.Announcer;
using OneDevice.Framework.Libs.Validator;
using OneDevice.Master.IoLink;
using OneDevice.Master.IoLink.Events;
using OneDevice.Master.IoLink.Products;
using Xunit;
using static DeviceDescriptor.Abstract.Definition;
using static OneDevice.Master.IoLink.Products.Definition;

namespace OneDevice.Master.IoLink.UnitTest;

/// <summary>
/// Uses the real IODD layout and data of a Pepperl+Fuchs UB6000-F42-2EP-IO-V15 recorded on a TMG USB master.
/// </summary>
public class DeviceProcessDataAndParameterTests
{
    private static readonly byte[] Ub6000Pdin = [0x7F, 0xFC, 0xFD, 0x03];

    private sealed class AcceptAll : IValidator
    {
        public Regex ValidationRegex { get; } = new("(.*)");
        public bool Validate(string inputString) => true;
        public string GetExample() => "COM3";
    }

    private static Variable Item(string name, int index, int subindex, DataType type, int bits, int offset) =>
        new(name, index, subindex, false, AccessType.R, type, 1, bits, offset, null, null, null, null, null);

    private static (Device device, Mock<IMasterHAL> hal, Func<DataTunnel<InternalDataHAL>.DataEventHandler> handler)
        CreateDevice()
    {
        var variables = new DeviceVariables<Variable>
        {
            PdInCollection = new ObservableCollection<Variable>
            {
                Item("MDC_MV", 0, 0, DataType.INT, 16, 16),
                Item("MDC_Scale", 0, 0, DataType.INT, 8, 8),
                Item("SSC01_SwSig", 0, 0, DataType.BOOL, 1, 0),
                Item("DSC_SQI", 0, 0, DataType.UINT, 2, 2)
            },
            ParamsCollection = new ObservableCollection<Variable>
            {
                Item("TeachResult_State", 59, 1, DataType.UINT, 4, 0),
                Item("TeachResult_FlagSp1Tp2", 59, 3, DataType.BOOL, 1, 5),
                Item("SSC_SP1", 60, 1, DataType.INT, 32, 32),
                Item("Broken", 61, 0, DataType.UINT, 8, 0)
            }
        };
        var descriptor = new Descriptor(variables, new ObservableCollection<MenuInfo>(),
            new ObservableCollection<MenuVariable>());

        var hal = new Mock<IMasterHAL>();
        DataTunnel<InternalDataHAL>.DataEventHandler? captured = null;
        hal.SetupGet(h => h.NumberOfChannels).Returns(1);
        hal.Setup(h => h.AttachToProcessDataEvent(It.IsAny<DataTunnel<InternalDataHAL>.DataEventHandler>()))
            .Callback<DataTunnel<InternalDataHAL>.DataEventHandler>(h => captured = h);

        var device = new Device("master", new AcceptAll(), hal.Object, descriptor);
        return (device, hal, () => captured!);
    }

    private static InternalDataHAL Sample(byte[] pd, ushort eventCode = 0, bool pdChanged = true, bool? valid = null) =>
        new(0, pd, 1, eventCode, 0, 0, 0, 0, 0, 0) { ProcessDataChanged = pdChanged, IsProcessDataValid = valid };

    [Fact]
    public void ProcessData_IsDecodedWithIoLinkByteOrder_AndPublishedAsSnapshot()
    {
        var (device, _, handler) = CreateDevice();
        ProcessDataSnapshot? published = null;
        device.ProcessDataUpdated += (_, s) => published = s;

        handler()(this, Sample(Ub6000Pdin));

        Assert.NotNull(published);
        Assert.Same(published, device.LatestProcessData);
        Assert.Equal("7F-FC-FD-03", published!.RawHex);
        Assert.Equal("32764", published.Values["MDC_MV"]);
        Assert.Equal("-3", published.Values["MDC_Scale"]);
        Assert.Equal("1", published.Values["SSC01_SwSig"]);
        Assert.Equal("0", published.Values["DSC_SQI"]);
        Assert.Null(published.IsValid); // TMG master V2 does not report PD-valid
    }

    [Fact]
    public void Snapshot_IsACopy_OfTheHalBuffer()
    {
        var (device, _, handler) = CreateDevice();
        var buffer = (byte[])Ub6000Pdin.Clone();
        handler()(this, Sample(buffer));
        buffer[0] = 0x00;
        Assert.Equal(0x7F, device.LatestProcessData!.RawData[0]);
    }

    [Fact]
    public void IoLinkEvent_IsOnlyRaised_ForRealEvents()
    {
        var (device, _, handler) = CreateDevice();
        var events = new List<ushort>();
        var pdUpdates = 0;
        device.IoLinkEventReceived += (_, e) => events.Add(e.EventCode);
        device.ProcessDataUpdated += (_, _) => pdUpdates++;

        handler()(this, Sample(Ub6000Pdin)); // PD change, no event
        handler()(this, Sample(Ub6000Pdin, eventCode: 0x8CA0, pdChanged: false)); // event only

        Assert.Equal(new ushort[] { 0x8CA0 }, events);
        Assert.Equal(1, pdUpdates); // the event-only sample does not republish process data
    }

    [Fact]
    public void SubindexNotAvailable_FallsBackToWholeRecord()
    {
        var (device, hal, _) = CreateDevice();
        byte[] none = [];
        byte len0 = 0, ec = 0x80, ac = 0x12; // ISDU error 0x8012: subindex not available
        hal.Setup(h => h.ReadRecord(59, 1, out none, out len0, out ec, out ac))
            .Returns(t_eInternal_Return_Codes.Subindex_not_available);
        hal.Setup(h => h.ReadRecord(59, 3, out none, out len0, out ec, out ac))
            .Returns(t_eInternal_Return_Codes.Subindex_not_available);
        byte[] record = [0b0010_0101]; // State = 5 (bits 0..3), FlagSp1Tp2 = 1 (bit 5)
        byte len1 = 1, ok = 0;
        hal.Setup(h => h.ReadRecord(59, 0, out record, out len1, out ok, out ok))
            .Returns(t_eInternal_Return_Codes.RETURN_OK);

        Assert.Equal(0, device.ReadParameterFromSensor("TeachResult_State", out string? state));
        Assert.Equal("5", state);
        Assert.Equal(0, device.ReadParameterFromSensor("TeachResult_FlagSp1Tp2", out string? flag));
        Assert.Equal("1", flag);
    }

    [Fact]
    public void SignedInt32_IsReadBigEndian()
    {
        var (device, hal, _) = CreateDevice();
        byte[] sp1 = [0x00, 0x00, 0x1B, 0x6F];
        byte len = 4, ok = 0;
        hal.Setup(h => h.ReadRecord(60, 1, out sp1, out len, out ok, out ok)).Returns(t_eInternal_Return_Codes.RETURN_OK);

        Assert.Equal(0, device.ReadParameterFromSensor("SSC_SP1", out string? value));
        Assert.Equal("7023", value); // was 1864040448
    }

    [Fact]
    public void FailedRead_ReturnsAnErrorCode_NotZero()
    {
        var (device, hal, _) = CreateDevice();
        byte[] none = [];
        byte len = 0, ec = 0x80, ac = 0x11; // index not available
        hal.Setup(h => h.ReadRecord(61, 0, out none, out len, out ec, out ac))
            .Returns(t_eInternal_Return_Codes.RETURN_OK);

        var rc = device.ReadParameterFromSensor("Broken", out string? value);

        Assert.NotEqual(0, rc);
        Assert.Null(value);
    }
}
