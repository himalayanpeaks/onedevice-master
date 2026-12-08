using System.Text;
using OneDevice.Master.Testing;
using static DeviceDescriptor.Abstract.Definition;

namespace OneDevice.Master.Testing.UnitTest;

/// <summary>
///     The protocol-neutral read-verify case: SDCI_TC_0151 with parameters shaped like those of a Pepperl+Fuchs
///     UB6000-F42-2EP-IO-V15 IODD, and CANOPEN_TC_EDS_READ against the simulated node with the sample EDS. Ported from
///     the Portal's ParameterReadVerifyTestTests and CanOpenSafeTestsTests.
/// </summary>
public class ParameterReadTestTests
{
    private static DeviceParameter Var(string name, int index, int sub, AccessType access, DataType type, int bits,
        bool subindexSupported = false, string? encoding = null, int arrayCount = 1) =>
        new(name, index, sub, access, type, bits, SubindexSupported: subindexSupported)
        {
            Encoding = encoding,
            ArrayCount = arrayCount
        };

    // 19 ProductID (StringT 64), 60 SSC01 Param (record 64 bits, subindex access), 59 TeachResult (record, no subindex
    // access), 2 SystemCommand (write only – not tested), 37 DetailedDeviceStatus (array 64 × 24 bits).
    private static readonly DeviceParameter[] Iodd =
    [
        Var("ProductID", 19, 0, AccessType.R, DataType.CHAR, 512, encoding: "UTF-8"),
        Var("SSC01_Param", 60, 0, AccessType.RW, DataType.Record, 64, subindexSupported: true),
        Var("SSC01_Param.SP1", 60, 1, AccessType.RW, DataType.INT, 32, subindexSupported: true),
        Var("SSC01_Param.SP2", 60, 2, AccessType.RW, DataType.INT, 32, subindexSupported: true),
        Var("TeachResult", 59, 0, AccessType.R, DataType.Record, 8),
        Var("TeachResult.State", 59, 1, AccessType.R, DataType.UINT, 4),
        Var("SystemCommand", 2, 0, AccessType.W, DataType.UINT, 8),
        Var("DetailedDeviceStatus", 37, 0, AccessType.R, DataType.Array, 1536, arrayCount: 64)
    ];

    private static AccessResult Ok(int length) => AccessResult.Ok(new byte[length]);
    private static AccessResult Ok(byte[] data) => AccessResult.Ok(data);
    private static AccessResult Error(int isdu) => FakeTarget.Isdu(isdu);

    private static Dictionary<(int, int), AccessResult> GoodSensor() => new()
    {
        [(19, 0)] = Ok(Encoding.UTF8.GetBytes("70165295-100021")),
        [(37, 0)] = Ok(192),
        [(59, 0)] = Ok(1),
        [(59, 1)] = Error(0x8012),
        [(60, 0)] = Ok(8),
        [(60, 1)] = Ok(4),
        [(60, 2)] = Ok(4)
    };

    private static Task<TestCaseResult> Run(Dictionary<(int, int), AccessResult> answers)
    {
        var target = new FakeTarget { OnRead = (index, sub) => answers[(index, sub)] };
        return new ParameterReadTest(TestProtocols.IoLink)
            .RunAsync(new TestContext(target, new DeviceModel(TestProtocols.IoLink, 1, 3147528, null, Iodd)));
    }

    private static TestCheck Row(TestCaseResult result, string prefix) =>
        result.Checks.Single(c => c.Check.StartsWith(prefix + " ", StringComparison.Ordinal));

    [Fact]
    public async Task Good_sensor_passes_and_write_only_parameters_are_skipped()
    {
        var result = await Run(GoodSensor());

        Assert.Equal(TestVerdict.Passed, result.Verdict);
        Assert.Equal("SDCI_TC_0151", result.Id);
        Assert.Equal(["Index 19", "Index 37", "Index 59", "Index 59.1", "Index 60", "Index 60.1", "Index 60.2"],
            result.Checks.Select(c => c.Check.Split(' ')[0] + " " + c.Check.Split(' ')[1]));
        Assert.DoesNotContain(result.Checks, c => c.Check.StartsWith("Index 2 ", StringComparison.Ordinal));
        Assert.Contains("\"70165295-100021\"", Row(result, "Index 19").ReceivedFromSensor);
    }

    [Fact]
    public async Task Temporarily_unavailable_is_a_permitted_error()
    {
        var answers = GoodSensor();
        answers[(60, 0)] = Error(0x8021);

        var result = await Run(answers);

        Assert.Equal(TestVerdict.Passed, Row(result, "Index 60").Verdict);
        Assert.Contains("Permitted", Row(result, "Index 60").Detail);
    }

    [Fact]
    public async Task Index_not_available_fails()
    {
        var answers = GoodSensor();
        answers[(19, 0)] = Error(0x8011);

        var result = await Run(answers);

        Assert.Equal(TestVerdict.Failed, Row(result, "Index 19").Verdict);
        Assert.Equal(TestVerdict.Failed, result.Verdict);
    }

    [Fact]
    public async Task Wrong_record_length_fails()
    {
        var answers = GoodSensor();
        answers[(60, 0)] = Ok(6);

        var result = await Run(answers);

        Assert.Equal(TestVerdict.Failed, Row(result, "Index 60").Verdict);
        Assert.Contains("defines 8", Row(result, "Index 60").Detail);
    }

    [Fact]
    public async Task Shorter_string_is_allowed_but_longer_fails()
    {
        var answers = GoodSensor();
        answers[(19, 0)] = Ok(new byte[65]);

        var result = await Run(answers);

        Assert.Equal(TestVerdict.Failed, Row(result, "Index 19").Verdict);
        Assert.Contains("exceeds", Row(result, "Index 19").Detail);
    }

    [Fact]
    public async Task Invalid_utf8_string_fails()
    {
        var answers = GoodSensor();
        answers[(19, 0)] = Ok([0x41, 0xC3, 0x28]);

        var result = await Run(answers);

        Assert.Equal(TestVerdict.Failed, Row(result, "Index 19").Verdict);
        Assert.Contains("UTF-8", Row(result, "Index 19").Detail);
    }

    [Fact]
    public async Task Subindex_of_record_without_subindex_access_must_be_rejected()
    {
        var answers = GoodSensor();
        answers[(59, 1)] = Ok(1);

        var result = await Run(answers);

        Assert.Equal(TestVerdict.Failed, Row(result, "Index 59.1").Verdict);
    }

    [Fact]
    public async Task Access_denied_is_accepted_for_record_without_subindex_access()
    {
        var answers = GoodSensor();
        answers[(59, 1)] = Error(0x8023);

        var result = await Run(answers);

        Assert.Equal(TestVerdict.Passed, Row(result, "Index 59.1").Verdict);
    }

    [Theory]
    [InlineData("US-ASCII", new byte[] { 0x41, 0x42, 0x00, 0x00 }, true)]
    [InlineData("US-ASCII", new byte[] { 0x41, 0xC4 }, false)]
    [InlineData("UTF-8", new byte[] { 0xC3, 0xA4 }, true)] // "ä"
    public void String_content(string encoding, byte[] data, bool valid) =>
        Assert.Equal(valid, ParameterReadTest.StringProblem(data, encoding) == null);

    // ---------------------------------------------------------------- CANopen (CANOPEN_TC_EDS_READ)

    [Fact]
    public async Task EdsRead_ReadsEveryReadableObject_WithItsLength()
    {
        var node = new CanOpenSimNode();
        var test = new ParameterReadTest(TestProtocols.CanOpen);
        var result = await test.RunAsync(new TestContext(node, CanOpenSimNode.Model()));
        Assert.Equal(TestVerdict.Passed, result.Verdict);
        Assert.Equal("CANOPEN_TC_EDS_READ", result.Id);
        Assert.DoesNotContain(result.Checks, c => c.Check.Contains("0x2200 sub2")); // write-only: not read

        node.Objects[(0x2000, 0)] = [0x0A];
        Assert.Contains((await test.RunAsync(new TestContext(node, CanOpenSimNode.Model()))).Checks,
            c => c.Check.Contains("0x2000") && c.Verdict == TestVerdict.Failed);
        Assert.Empty(node.Writes);
    }

    [Fact]
    public void Each_protocol_keeps_its_own_id_and_names_the_other()
    {
        IDeviceTest ioLink = new ParameterReadTest(TestProtocols.IoLink), canOpen = new ParameterReadTest(TestProtocols.CanOpen);

        Assert.Equal(("SDCI_TC_0151", "TCD_IODD_PARV_READVERIFY"), (ioLink.Id, ioLink.Name));
        Assert.Equal(("CANOPEN_TC_EDS_READ", "CANOPEN_EDS_CONSISTENCY"), (canOpen.Id, canOpen.Name));
        Assert.Contains("CANOPEN_TC_EDS_READ", ioLink.Reference);
        Assert.Contains("SDCI_TC_0151", canOpen.Reference);
        Assert.False(ioLink.Writes);
        Assert.True(ioLink.AppliesTo(new DeviceModel(TestProtocols.IoLink, 1, 2, null, [])));
        Assert.False(ioLink.AppliesTo(CanOpenSimNode.Model()));
        Assert.True(canOpen.AppliesTo(CanOpenSimNode.Model()));
        Assert.Throws<ArgumentException>(() => new ParameterReadTest("profinet"));
    }
}
