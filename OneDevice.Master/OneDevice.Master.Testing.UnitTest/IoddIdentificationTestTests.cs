using System.Text;
using OneDevice.Master.IoLink.Testing;
using OneDevice.Master.Testing;

namespace OneDevice.Master.Testing.UnitTest;

/// <summary>SDCI_TC_0149 with the identity of a Pepperl+Fuchs UB6000-F42-2EP-IO-V15 (vendor 1, device 3147528).</summary>
public class IoddIdentificationTestTests
{
    private const string ProductId = "70165295-100021";

    private static readonly DeviceIdentity Ub6000Iodd = new(1, 3147528, [],
        [new DeviceVariant(ProductId, "UB6000-F42-2EP-IO-V15", "Ultrasonic sensor")], "Pepperl+Fuchs");

    /// <summary>Direct Parameter Page 1 with VendorID at 7–8 and DeviceID at 9–11.</summary>
    private static byte[] Dpp1(int vendorId, int deviceId) =>
    [
        0x00, 0x28, 0x00, 0x11, 0x11, 0x90, 0x00,
        (byte)(vendorId >> 8), (byte)vendorId,
        (byte)(deviceId >> 16), (byte)(deviceId >> 8), (byte)deviceId,
        0x00, 0x00, 0x00, 0x00
    ];

    private static FakeTarget Sensor(AccessResult dpp1, AccessResult productId)
    {
        var target = new FakeTarget();
        target.OnRead = (index, sub) => (index, sub) switch
        {
            (0x0000, 0) => dpp1,
            (0x0013, 0) => productId,
            _ => null
        };
        return target;
    }

    private static AccessResult Ok(byte[] data) => AccessResult.Ok(data);
    private static AccessResult Text(string s) => Ok(Encoding.ASCII.GetBytes(s));

    private static TestContext Context(FakeTarget target, DeviceIdentity? identity) =>
        new(target, new DeviceModel(TestProtocols.IoLink, 1, 3147528, identity, []));

    [Fact]
    public async Task Matching_sensor_passes_all_four_checks()
    {
        var target = Sensor(Ok(Dpp1(1, 3147528)), Text(ProductId + "\0\0"));
        var reported = new List<TestCheck>();

        var result = await new IoddIdentificationTest()
            .RunAsync(Context(target, Ub6000Iodd), new SyncProgress<TestCheck>(reported.Add));

        Assert.Equal(TestVerdict.Passed, result.Verdict);
        Assert.Equal("SDCI_TC_0149", result.Id);
        Assert.Equal(["VendorID", "DeviceID", "ProductID", "ProductID listed in DeviceVariantCollection"],
            result.Checks.Select(c => c.Check));
        Assert.All(result.Checks, c => Assert.Equal(TestVerdict.Passed, c.Verdict));
        Assert.Equal(result.Checks, reported);
        Assert.Contains("1 (0x0001)", result.Checks[0].ReceivedFromSensor);
        Assert.Contains("3147528 (0x300708)", result.Checks[1].ReceivedFromSensor);
        Assert.Contains("\"70165295-100021\"", result.Checks[2].ReceivedFromSensor);
        Assert.Contains("index 0 (0x0000)", result.Checks[0].SentToSensor);
        Assert.Contains("index 19 (0x0013)", result.Checks[2].SentToSensor);
    }

    [Fact]
    public async Task Wrong_device_id_fails_only_that_check()
    {
        var target = Sensor(Ok(Dpp1(1, 3147529)), Text(ProductId));

        var result = await new IoddIdentificationTest().RunAsync(Context(target, Ub6000Iodd));

        Assert.Equal(TestVerdict.Failed, result.Verdict);
        Assert.Equal(TestVerdict.Passed, result.Checks[0].Verdict);
        Assert.Equal(TestVerdict.Failed, result.Checks[1].Verdict);
        Assert.Equal(TestVerdict.Passed, result.Checks[2].Verdict);
    }

    [Fact]
    public async Task Additional_device_id_of_the_iodd_is_accepted()
    {
        var target = Sensor(Ok(Dpp1(1, 3147600)), Text(ProductId));
        var iodd = Ub6000Iodd with { AdditionalDeviceIds = [3147600] };

        var result = await new IoddIdentificationTest().RunAsync(Context(target, iodd));

        Assert.Equal(TestVerdict.Passed, result.Verdict);
    }

    [Fact]
    public async Task Product_id_not_in_variant_collection_fails_both_product_checks()
    {
        var target = Sensor(Ok(Dpp1(1, 3147528)), Text("70165295-999999"));

        var result = await new IoddIdentificationTest().RunAsync(Context(target, Ub6000Iodd));

        Assert.Equal(TestVerdict.Failed, result.Verdict);
        Assert.Equal(TestVerdict.Failed, result.Checks[2].Verdict);
        Assert.Equal(TestVerdict.Failed, result.Checks[3].Verdict);
        Assert.StartsWith("no", result.Checks[3].ReceivedFromSensor);
    }

    [Fact]
    public async Task Read_error_is_shown_as_received_and_fails()
    {
        var target = Sensor(FakeTarget.Isdu(0x8011), Text(ProductId));

        var result = await new IoddIdentificationTest().RunAsync(Context(target, Ub6000Iodd));

        Assert.Equal(TestVerdict.Failed, result.Checks[0].Verdict);
        Assert.Equal(TestVerdict.Failed, result.Checks[1].Verdict);
        Assert.Contains("Index not available", result.Checks[0].ReceivedFromSensor);
        Assert.Contains("0x8011", result.Checks[0].ReceivedFromSensor);
    }

    [Fact]
    public async Task Iodd_without_device_identity_fails()
    {
        var target = Sensor(Ok(Dpp1(1, 3147528)), Text(ProductId));

        var result = await new IoddIdentificationTest().RunAsync(Context(target, null));

        Assert.Equal(TestVerdict.Failed, result.Verdict);
        Assert.All(result.Checks, c => Assert.Equal(TestVerdict.Failed, c.Verdict));
    }

    /// <summary>The test is a read-only one: it must never write to the device.</summary>
    [Fact]
    public async Task Nothing_is_written()
    {
        var target = Sensor(Ok(Dpp1(1, 3147528)), Text(ProductId));

        await new IoddIdentificationTest().RunAsync(Context(target, Ub6000Iodd));

        Assert.Empty(target.Writes);
        Assert.False(((IDeviceTest)new IoddIdentificationTest()).Writes);
    }
}
