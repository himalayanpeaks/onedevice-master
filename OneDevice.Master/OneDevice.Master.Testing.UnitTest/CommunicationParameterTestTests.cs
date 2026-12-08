using OneDevice.Master.IoLink.Testing;
using OneDevice.Master.Testing;

namespace OneDevice.Master.Testing.UnitTest;

/// <summary>
///     SDCI_TC_0150 with the values of a Pepperl+Fuchs UB6000-F42-2EP-IO-V15: IODD V1.1, minCycleTime 3300 µs,
///     sioSupported; DPP1 as read from the real sensor.
/// </summary>
public class CommunicationParameterTestTests
{
    private static readonly DeviceCommunication Ub6000Iodd = new("V1.1", 3300, true, "COM2", 27);

    /// <summary>DPP1 of the real sensor: MinCycleTime 0x21 (3.3 ms), RevisionID 0x11, ProcessDataIn 0xC3 (SIO).</summary>
    private static byte[] Dpp1(byte minCycle = 0x21, byte revision = 0x11, byte pdIn = 0xC3) =>
        [0x00, 0x22, minCycle, 0x1B, revision, pdIn, 0x00, 0x00, 0x01, 0x30, 0x07, 0x08, 0x00, 0x00, 0x00, 0x00];

    private static Task<TestCaseResult> Run(AccessResult dpp1, DeviceCommunication? iodd)
    {
        var target = new FakeTarget { OnRead = (index, sub) => index == 0 && sub == 0 ? dpp1 : null };
        return new CommunicationParameterTest().RunAsync(new TestContext(target,
            new DeviceModel(TestProtocols.IoLink, 1, 3147528, null, []) { Communication = iodd }));
    }

    private static Task<TestCaseResult> Run(byte[] dpp1, bool noIodd = false) =>
        Run(AccessResult.Ok(dpp1), noIodd ? null : Ub6000Iodd);

    [Fact]
    public async Task Real_ub6000_values_pass()
    {
        var result = await Run(Dpp1());

        Assert.Equal(TestVerdict.Passed, result.Verdict);
        Assert.Equal("SDCI_TC_0150", result.Id);
        Assert.Equal(["MinCycleTime", "RevisionID", "SIO supported"], result.Checks.Select(c => c.Check));
        Assert.Contains("3300 µs (3.3 ms)", result.Checks[0].ReceivedFromSensor);
        Assert.Contains("0x11 = V1.1", result.Checks[1].ReceivedFromSensor);
        Assert.Contains("bit 6 = 1 → yes", result.Checks[2].ReceivedFromSensor);
    }

    [Fact]
    public async Task Different_min_cycle_time_fails()
    {
        var result = await Run(Dpp1(minCycle: 0x22)); // 3.4 ms

        Assert.Equal(TestVerdict.Failed, result.Checks[0].Verdict);
        Assert.Equal(TestVerdict.Passed, result.Checks[1].Verdict);
        Assert.Equal(TestVerdict.Failed, result.Verdict);
    }

    [Fact]
    public async Task Reserved_time_base_fails()
    {
        var result = await Run(Dpp1(minCycle: 0xC5));

        Assert.Equal(TestVerdict.Failed, result.Checks[0].Verdict);
        Assert.Contains("reserved", result.Checks[0].Detail);
    }

    [Fact]
    public async Task Revision_mismatch_fails()
    {
        var result = await Run(Dpp1(revision: 0x10));

        Assert.Equal(TestVerdict.Failed, result.Checks[1].Verdict);
        Assert.Contains("V1.0", result.Checks[1].Detail);
    }

    [Fact]
    public async Task Sio_mismatch_fails()
    {
        var result = await Run(Dpp1(pdIn: 0x83)); // BYTE set, SIO bit cleared

        Assert.Equal(TestVerdict.Failed, result.Checks[2].Verdict);
    }

    [Fact]
    public async Task Iodd_without_comm_profile_fails_every_check()
    {
        var result = await Run(Dpp1(), noIodd: true);

        Assert.All(result.Checks, c => Assert.Equal(TestVerdict.Failed, c.Verdict));
    }

    [Fact]
    public async Task Read_error_fails_every_check_and_shows_the_error()
    {
        var result = await Run(FakeTarget.Isdu(0x8011), Ub6000Iodd);

        Assert.Equal(3, result.Checks.Count);
        Assert.All(result.Checks, c =>
        {
            Assert.Equal(TestVerdict.Failed, c.Verdict);
            Assert.Contains("0x8011", c.ReceivedFromSensor);
        });
    }

    [Theory]
    [InlineData(0x21, 3300)] // time base 0: 33 × 0.1 ms
    [InlineData(0x40, 6400)] // time base 1: 6.4 ms + 0 × 0.4 ms
    [InlineData(0x4A, 10400)] // 6.4 ms + 10 × 0.4 ms
    [InlineData(0x80, 32000)] // time base 2: 32 ms + 0 × 1.6 ms
    [InlineData(0xBF, 132800)] // 32 ms + 63 × 1.6 ms = 132.8 ms
    public void Cycle_time_coding(byte value, int microseconds) =>
        Assert.Equal(microseconds, DirectParameterPage1.DecodeCycleTime(value));

    [Theory]
    [InlineData("V1.1", 1, 1)]
    [InlineData("1.0", 1, 0)]
    public void Revision_parsing(string text, int major, int minor) =>
        Assert.Equal((major, minor), CommunicationParameterTest.ParseRevision(text));
}
