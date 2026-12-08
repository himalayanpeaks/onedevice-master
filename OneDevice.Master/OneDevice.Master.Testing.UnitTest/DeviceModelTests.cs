using DeviceDescriptor.CanOpen;
using DeviceDescriptor.IoLink.Source;
using OneDevice.Master.IoLink.Testing;
using OneDevice.Master.Testing;
using static DeviceDescriptor.Abstract.Definition;

namespace OneDevice.Master.Testing.UnitTest;

/// <summary>
///     The snapshot the Agent runs tests from, built from the real IODD of a Pepperl+Fuchs UB6000-F42-2EP-IO-V15 and
///     from the sample EDS. It must carry everything the test cases need, so that no IODD file and no IODD-Finder key
///     are needed where the tests run.
/// </summary>
public class DeviceModelTests
{
    private const string IoddName = "Pepperl-Fuchs-UB6000-F42-2EP-03147528-20250312-IODD1.1.xml";
    private static string Path(string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "TestData", name);

    private static async Task<DeviceModel> Ub6000()
    {
        var descriptor = await new LocalStorage().LoadDescriptorAsync(new DescriptorRequest { Address = Path(IoddName) });
        Assert.NotNull(descriptor);
        return DeviceModel.FromIodd(descriptor!, 1, 3147528, IoddName);
    }

    private static DeviceModel SampleNode() =>
        DeviceModel.FromEds(EdsParser.Load(Path("SampleSensor.eds")), 0x1AB, 0x10203, "SampleSensor.eds");

    [Fact]
    public async Task The_iodd_identity_is_in_the_snapshot()
    {
        var device = await Ub6000();

        Assert.Equal(TestProtocols.IoLink, device.Protocol);
        Assert.False(device.IsCanOpen);
        Assert.Equal(1, device.VendorId);
        Assert.Equal(3147528, device.DeviceId);
        var identity = device.Identity;
        Assert.NotNull(identity);
        Assert.Equal(1, identity.VendorId);
        Assert.Equal(3147528, identity.DeviceId);
        Assert.Equal("Pepperl+Fuchs", identity.VendorName);
        Assert.Equal("UB6000-F42-2EP-IO-V15", identity.DeviceName);
        Assert.Contains(identity.Variants,
            v => v is { ProductId: "70165295-100021", Name: "UB6000-F42-2EP-IO-V15" });
        Assert.Equal(IoddName, device.Source);
    }

    [Fact]
    public async Task The_snapshot_carries_what_the_write_test_needs()
    {
        var device = await Ub6000();

        // The switching point SP1 of channel 1: index 60, subindex 1, INT32 with a range and subindex access.
        var sp1 = device.Find(60, 1);
        Assert.NotNull(sp1);
        Assert.Equal(AccessType.RW, sp1.Access);
        Assert.Equal(DataType.INT, sp1.DataType);
        Assert.Equal(32, sp1.BitLength);
        Assert.Equal(4, sp1.ByteLength);
        Assert.NotNull(sp1.Maximum);
        Assert.True(sp1.SubindexSupported);

        // The record itself and its items.
        var record = device.Find(60, 0);
        Assert.NotNull(record);
        Assert.Equal(DataType.Record, record.DataType);
        Assert.Equal([1, 2], device.ItemsOf(60).Select(i => i.Subindex));

        // An enumeration keeps its texts, for the report.
        var teachSelect = device.Find(58, 0);
        Assert.NotNull(teachSelect);
        Assert.NotNull(teachSelect.ValueTexts);
        Assert.NotEmpty(teachSelect.ValueTexts!);

        // Standard variables are there as well: 24 is the Application Specific Tag (writable string).
        var tag = device.Find(24, 0);
        Assert.NotNull(tag);
        Assert.Equal(AccessType.RW, tag.Access);
        Assert.Equal(DataType.CHAR, tag.DataType);
    }

    [Fact]
    public async Task Every_address_appears_once_and_in_order()
    {
        var device = await Ub6000();

        Assert.Equal(device.Parameters.Select(p => (p.Index, p.Subindex)).Distinct().Count(), device.Parameters.Count);
        Assert.Equal(device.Parameters.OrderBy(p => p.Index).ThenBy(p => p.Subindex), device.Parameters);
    }

    /// <summary>The whole point of the snapshot: it travels to the Agent as JSON and arrives unchanged.</summary>
    [Fact]
    public async Task The_snapshot_survives_json()
    {
        var device = await Ub6000();

        var json = System.Text.Json.JsonSerializer.Serialize(device, TestRunner.Json);
        var back = System.Text.Json.JsonSerializer.Deserialize<DeviceModel>(json, TestRunner.Json);

        Assert.NotNull(back);
        Assert.Equal(device.Parameters.Count, back.Parameters.Count);
        Assert.Equal(device.Identity!.VendorId, back.Identity!.VendorId);
        Assert.Equal(device.Identity.DeviceId, back.Identity.DeviceId);
        Assert.Equal(device.Identity.VendorName, back.Identity.VendorName);
        Assert.Equal(device.Identity.Variants, back.Identity.Variants);
        Assert.Equal(device.Identity.AdditionalDeviceIds, back.Identity.AdditionalDeviceIds);
        var sp1 = back.Find(60, 1);
        Assert.NotNull(sp1);
        Assert.Equal(ParameterWriteVerifyTest.TestValue(device.Find(60, 1)!)!.Value.Data,
            ParameterWriteVerifyTest.TestValue(sp1)!.Value.Data);
    }

    [Fact]
    public void The_eds_snapshot_keeps_the_canopen_types_and_device_info()
    {
        var device = SampleNode();

        Assert.True(device.IsCanOpen);
        Assert.Equal(0x1AB, device.VendorId);
        Assert.Equal(0x10203, device.DeviceId);
        var info = device.CanOpenDeviceInfo;
        Assert.NotNull(info);
        Assert.Equal((uint)0x1AB, info.VendorNumber);
        var entry = device.Find(0x1018, 1);
        Assert.NotNull(entry);
        Assert.Equal(CanOpenDataType.Unsigned32, entry.CanOpenDataType);
        Assert.NotNull(entry.CanOpenAccess);
    }

    /// <summary>An IO-Link snapshot has no EDS section, so the CANopen cases are not offered for it.</summary>
    [Fact]
    public async Task Protocol_decides_which_tests_apply()
    {
        var sensor = await Ub6000();
        var node = SampleNode();

        Assert.All(IoLinkTests.All(), t => Assert.True(t.AppliesTo(sensor)));
        Assert.All(IoLinkTests.All(), t => Assert.False(t.AppliesTo(node)));
        Assert.All(CanOpen.Testing.CanOpenTests.All(), t => Assert.True(t.AppliesTo(node)));
        Assert.All(CanOpen.Testing.CanOpenTests.All(), t => Assert.False(t.AppliesTo(sensor)));
    }

    [Fact]
    public void The_catalogue_describes_every_test_case()
    {
        var catalogue = IoLinkTests.Catalog().Concat(CanOpen.Testing.CanOpenTests.Catalog()).ToList();

        Assert.Contains(catalogue, t => t is { Id: "SDCI_TC_0149", Protocol: TestProtocols.IoLink, Writes: false });
        Assert.Contains(catalogue, t => t is { Id: "SDCI_TC_0152", Protocol: TestProtocols.IoLink, Writes: true });
        Assert.Contains(catalogue, t => t is { Id: "CANOPEN_TC_IDENT", Protocol: TestProtocols.CanOpen });
        Assert.All(catalogue, t =>
        {
            Assert.False(string.IsNullOrWhiteSpace(t.Name));
            Assert.False(string.IsNullOrWhiteSpace(t.Purpose));
            Assert.False(string.IsNullOrWhiteSpace(t.Reference));
        });
        // only Back-to-box needs the user (a power cycle)
        Assert.Equal(["SDCI_TC_0318"], catalogue.Where(t => t.UserAction != null).Select(t => t.Id));
    }
}
