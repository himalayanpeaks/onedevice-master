using OneDevice.Master.IoLink.Testing;
using OneDevice.Master.Testing;
using static DeviceDescriptor.Abstract.Definition;

namespace OneDevice.Master.Testing.UnitTest;

/// <summary>SDCI_TC_0152 with RW parameters shaped like those of a Pepperl+Fuchs UB6000-F42-2EP-IO-V15 IODD.</summary>
public class ParameterWriteVerifyTestTests
{
    private static DeviceParameter Var(string name, int index, int sub, AccessType access, DataType type, int bits,
        int offset = 0, string? min = null, string? max = null, string? valid = null, bool subindexSupported = false) =>
        new(name, index, sub, access, type, bits, offset, min, max, null, valid, subindexSupported);

    // 0 DPP1 (RW, never written), 24 ApplicationSpecificTag (String 32), 58 TeachSelect (enum 1,2,3),
    // 60 SSC01 Param (record of two INT32 with range 350..6000, subindex access), 117 LocalParameterization
    // (record without subindex access, one UINT8 item), 19 ProductID (read only – not tested).
    private static readonly DeviceParameter[] Iodd =
    [
        Var("DPP1", 0, 0, AccessType.RW, DataType.Record, 128, subindexSupported: true),
        Var("DPP1.MasterCycleTime", 0, 2, AccessType.RW, DataType.UINT, 8, subindexSupported: true),
        Var("ProductID", 19, 0, AccessType.R, DataType.CHAR, 512),
        Var("ApplicationSpecificTag", 24, 0, AccessType.RW, DataType.CHAR, 256),
        Var("TeachSelect", 58, 0, AccessType.RW, DataType.UINT, 8, valid: "1,2,3"),
        Var("SSC01_Param", 60, 0, AccessType.RW, DataType.Record, 64, subindexSupported: true),
        Var("SSC01_Param.SP1", 60, 1, AccessType.RW, DataType.INT, 32, offset: 32, min: "350", max: "6000", subindexSupported: true),
        Var("SSC01_Param.SP2", 60, 2, AccessType.RW, DataType.INT, 32, offset: 0, min: "350", max: "6000", subindexSupported: true),
        Var("LocalParam", 117, 0, AccessType.RW, DataType.Record, 8),
        Var("LocalParam.Lock", 117, 1, AccessType.RW, DataType.UINT, 8)
    ];

    private static readonly byte[] Tag = "Your automation, our passion."u8.ToArray();
    private static readonly byte[] Sp = [0x00, 0x00, 0x1B, 0x6F, 0x00, 0x00, 0x03, 0x20];

    private static DeviceModel Device() =>
        new(TestProtocols.IoLink, 1, 3147528, null, Iodd);

    /// <summary>A device that holds the UB6000-like content and answers writes as the test tells it to.</summary>
    private static FakeTarget Sensor()
    {
        var target = new FakeTarget();
        foreach (var (index, data) in new (int, byte[])[] { (24, Tag), (58, [0x01]), (60, Sp), (117, [0x00]) })
            target.Reads[(index, 0)] = data;
        return target;
    }

    private static Task<TestCaseResult> Run(FakeTarget target, CancellationToken ct = default) =>
        new ParameterWriteVerifyTest().RunAsync(new TestContext(target, Device()), null, ct);

    private static AccessResult Error(int isdu) => FakeTarget.Isdu(isdu);

    private static TestCheck Row(TestCaseResult r, string label) =>
        r.Checks.Single(c => c.Check.StartsWith(label + " ", StringComparison.Ordinal));

    [Fact]
    public async Task Writes_spec_values_then_restores_everything()
    {
        var sensor = Sensor();
        sensor.OnWrite = (index, sub, _) => index == 117 && sub == 1 ? Error(0x8012) : null;

        var result = await Run(sensor);

        Assert.Equal(TestVerdict.Passed, result.Verdict);
        Assert.DoesNotContain(sensor.Writes, w => w.Index is 0 or 19);
        Assert.Equal(TestVerdict.Skipped, Row(result, "Backup · Index 0").Verdict);

        // String: 32 blanks
        Assert.Equal(Enumerable.Repeat((byte)0x20, 32), sensor.Writes.First(w => w is { Index: 24, Subindex: 0 }).Data);
        // Enum: first single value
        Assert.Equal([0x01], sensor.Writes.First(w => w is { Index: 58, Subindex: 0 }).Data);
        // INT with range 350..6000 → 5999 = 0x176F, in the record and via each subindex
        Assert.Equal([0x00, 0x00, 0x17, 0x6F, 0x00, 0x00, 0x17, 0x6F], sensor.Writes.First(w => w is { Index: 60, Subindex: 0 }).Data);
        Assert.Equal([0x00, 0x00, 0x17, 0x6F], sensor.Writes.First(w => w is { Index: 60, Subindex: 1 }).Data);
        // UINT8 without range → 255 − 1
        Assert.Equal([0xFE], sensor.Writes.First(w => w is { Index: 117, Subindex: 1 }).Data);

        // e) the stored content is written back last
        var restores = sensor.Writes.TakeLast(4).ToList();
        Assert.Equal([24, 58, 60, 117], restores.Select(w => w.Index));
        Assert.Equal(Tag, restores[0].Data);
        Assert.Equal(Sp, restores[2].Data);
        Assert.All(result.Checks.Where(c => c.Check.StartsWith("Restore", StringComparison.Ordinal)),
            c => Assert.Equal(TestVerdict.Passed, c.Verdict));
    }

    [Fact]
    public async Task Out_of_range_is_a_permitted_error()
    {
        var sensor = Sensor();
        sensor.OnWrite = (index, sub, data) =>
            index == 58 && data[0] != 0x01 ? null
            : index == 58 ? Error(0x8030)
            : index == 117 && sub == 1 ? Error(0x8023)
            : null;

        var result = await Run(sensor);

        Assert.Equal(TestVerdict.Passed, Row(result, "Write · Index 58").Verdict);
        Assert.Contains("0x8030", Row(result, "Write · Index 58").Detail);
    }

    [Fact]
    public async Task Access_denied_on_subindex_0_fails()
    {
        var sensor = Sensor();
        sensor.OnWrite = (index, sub, data) =>
            index == 24 && data[0] == 0x20 ? Error(0x8023)
            : index == 117 && sub == 1 ? Error(0x8012)
            : null;

        var result = await Run(sensor);

        Assert.Equal(TestVerdict.Failed, Row(result, "Write · Index 24").Verdict);
        Assert.Equal(TestVerdict.Failed, result.Verdict);
        Assert.Equal(TestVerdict.Passed, Row(result, "Restore · Index 24").Verdict);
    }

    [Fact]
    public async Task Accepted_subindex_write_without_subindex_access_fails()
    {
        var result = await Run(Sensor());

        Assert.Equal(TestVerdict.Failed, Row(result, "Write · Index 117.1").Verdict);
    }

    [Fact]
    public async Task Failed_restore_is_reported()
    {
        var sensor = Sensor();
        sensor.OnWrite = (index, sub, data) =>
            index == 117 && sub == 1 ? Error(0x8012)
            : index == 60 && sub == 0 && data.SequenceEqual(Sp) ? Error(0x8022) // writing the stored content back fails
            : null;

        var result = await Run(sensor);

        Assert.Equal(TestVerdict.Passed, Row(result, "Restore · Index 24").Verdict);
        Assert.Equal(TestVerdict.Failed, Row(result, "Restore · Index 60").Verdict);
        Assert.Contains("NOT be restored", Row(result, "Restore · Index 60").Detail);
        Assert.Equal(TestVerdict.Failed, result.Verdict);
    }

    [Fact]
    public async Task Cancelling_still_restores_stored_content()
    {
        var sensor = Sensor();
        using var cts = new CancellationTokenSource();
        sensor.OnWrite = (index, _, data) =>
        {
            if (index == 24 && data[0] == 0x20) cts.Cancel();
            return null;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(sensor, cts.Token));

        var last4 = sensor.Writes.TakeLast(4).ToList();
        Assert.Equal([24, 58, 60, 117], last4.Select(w => w.Index));
        Assert.Equal(Tag, last4[0].Data);
    }

    /// <summary>The runner turns the cancellation into a result, and the device is still restored.</summary>
    [Fact]
    public async Task Runner_reports_a_cancelled_run()
    {
        var sensor = Sensor();
        using var cts = new CancellationTokenSource();
        sensor.OnWrite = (index, _, data) =>
        {
            if (index == 24 && data[0] == 0x20) cts.Cancel();
            return null;
        };

        var run = await TestRunner.RunAsync([new ParameterWriteVerifyTest()], new TestContext(sensor, Device()), null,
            cts.Token);

        Assert.True(run.Cancelled);
        Assert.Equal(1, run.Failed);
        Assert.Contains("restored", run.Tests[0].Error);
        Assert.Equal([24, 58, 60, 117], sensor.Writes.TakeLast(4).Select(w => w.Index));
    }

    [Theory]
    [InlineData(DataType.UINT, 16, null, null, new byte[] { 0xFF, 0xFE })]
    [InlineData(DataType.INT, 16, null, null, new byte[] { 0x7F, 0xFE })]
    [InlineData(DataType.INT, 8, "-10", "-5", new byte[] { 0xFA })] // −6
    [InlineData(DataType.BOOL, 1, null, null, new byte[] { 0x01 })]
    public void Test_values(DataType type, int bits, string? min, string? max, byte[] expected) =>
        Assert.Equal(expected, ParameterWriteVerifyTest.TestValue(Var("x", 1, 0, AccessType.RW, type, bits, min: min, max: max))!.Value.Data);
}
