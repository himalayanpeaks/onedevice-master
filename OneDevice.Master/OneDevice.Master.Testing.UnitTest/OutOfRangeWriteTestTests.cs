using OneDevice.Master.IoLink.Testing;
using OneDevice.Master.Testing;
using static DeviceDescriptor.Abstract.Definition;

namespace OneDevice.Master.Testing.UnitTest;

/// <summary>
///     OD_TC_NEG_LIMITS and SDCI_TC_0123 against a stateful fake of a UB6000-like sensor, and CANOPEN_TC_RANGE against
///     the simulated node. Ported from the Portal's NegativeWriteTestsTests and CanOpenSafeTestsTests.
/// </summary>
public class OutOfRangeWriteTestTests
{
    private static DeviceParameter Var(string name, int index, int sub, DataType type, int bits, int offset = 0,
        string? min = null, string? max = null, string? valid = null, bool subindexSupported = false,
        AccessType access = AccessType.RW) =>
        new(name, index, sub, access, type, bits, offset, min, max, null, valid, subindexSupported);

    private static readonly DeviceParameter[] Iodd =
    [
        Var("DPP1", 0, 0, DataType.Record, 128, subindexSupported: true),
        Var("ApplicationSpecificTag", 24, 0, DataType.CHAR, 256),
        Var("TeachSelect", 58, 0, DataType.UINT, 8, valid: "1,2,3"),
        Var("SSC01_Param", 60, 0, DataType.Record, 64, subindexSupported: true),
        Var("SSC01_Param.SP1", 60, 1, DataType.INT, 32, offset: 32, min: "350", max: "9000", subindexSupported: true),
        Var("SSC01_Param.SP2", 60, 2, DataType.INT, 32, offset: 0, min: "350", max: "9000", subindexSupported: true),
        Var("LocalParam", 117, 0, DataType.Record, 8),
        Var("LocalParam.Lock", 117, 1, DataType.UINT, 8, min: "0", max: "1"),
        Var("Counter", 200, 0, DataType.UINT, 8, min: "0", max: "255")
    ];

    /// <summary>
    ///     Keeps the current value of every index. Writes are validated like a correct Device would, unless
    ///     <see cref="Accept" /> lets an invalid value through.
    /// </summary>
    private sealed class Sensor : ITestTarget
    {
        public readonly Dictionary<int, byte[]> Values = new()
        {
            [24] = "Your automation, our passion."u8.ToArray(),
            [58] = [0x01],
            [60] = [0x00, 0x00, 0x1B, 0x6F, 0x00, 0x00, 0x03, 0x20],
            [117] = [0x00],
            [200] = [0x07]
        };

        public readonly List<(int Index, int Sub, byte[] Data)> Writes = [];
        public Func<int, int, byte[], int?> Accept = (_, _, _) => null;
        public int? AboveLimitError = 0x8031;

        /// <summary>Cancels the run after this many writes (0 = never).</summary>
        public int CancelAfterWrites;
        public CancellationTokenSource? Cancel;

        public string Protocol => TestProtocols.IoLink;
        public int Port => 0;

        public Task<AccessResult> ReadAsync(int index, int subindex, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(AccessResult.Ok(Values[index]));
        }

        public Task<AccessResult> WriteAsync(int i, int sub, byte[] d, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Writes.Add((i, sub, d));
            if (CancelAfterWrites > 0 && Writes.Count == CancelAfterWrites) Cancel?.Cancel();
            var error = Accept(i, sub, d) is { } forced ? (forced == 0 ? (int?)null : forced) : Validate(i, sub, d);
            if (error != null) return Task.FromResult(FakeTarget.Isdu(error.Value));
            if (sub == 0) Values[i] = d;
            return Task.FromResult(AccessResult.Ok([]));
        }

        private int? Validate(int index, int sub, byte[] d)
        {
            switch (index)
            {
                case 24: return d.Length > 32 ? 0x8033 : null;
                case 58: return d[0] is >= 1 and <= 3 ? null : 0x8030;
                case 60:
                    var values = sub == 0
                        ? new[] { ToInt(d.AsSpan(0, 4)), ToInt(d.AsSpan(4, 4)) }
                        : [ToInt(d)];
                    if (values.Any(v => v > 9000)) return AboveLimitError;
                    if (values.Any(v => v < 350)) return 0x8032;
                    return null;
                case 117: return sub != 0 ? 0x8012 : d[0] > 1 ? 0x8031 : null;
                default: return null;
            }
        }

        private static int ToInt(ReadOnlySpan<byte> b) => b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3];
    }

    private static TestContext Context(Sensor sensor, IReadOnlyList<DeviceParameter>? parameters = null) =>
        new(sensor, new DeviceModel(TestProtocols.IoLink, 1, 3147528, null, parameters ?? Iodd));

    private static TestCheck Row(TestCaseResult r, string label) =>
        r.Checks.Single(c => c.Check.StartsWith(label + " ", StringComparison.Ordinal));

    private static OutOfRangeWriteTest NegLimits() => new(TestProtocols.IoLink);

    [Fact]
    public async Task Correct_device_rejects_every_invalid_value_and_is_restored()
    {
        var sensor = new Sensor();
        var original = sensor.Values.ToDictionary(p => p.Key, p => p.Value);

        var result = await NegLimits().RunAsync(Context(sensor));

        Assert.Equal(TestVerdict.Passed, result.Verdict);
        Assert.Equal("OD_TC_NEG_LIMITS", result.Id);
        Assert.DoesNotContain(sensor.Writes, w => w.Index == 0);
        // string: fixedLength + 1
        Assert.Equal(33, sensor.Writes.First(w => w.Index == 24).Data.Length);
        // enum: a value that is not a single value
        Assert.Equal([0x04], sensor.Writes.First(w => w.Index == 58).Data);
        // range 350..9000 via subindex: 9001 and 349
        Assert.Equal([0x00, 0x00, 0x23, 0x29], sensor.Writes.First(w => w is { Index: 60, Sub: 1 }).Data);
        Assert.Equal([0x00, 0x00, 0x01, 0x5D], sensor.Writes.Where(w => w is { Index: 60, Sub: 1 }).ElementAt(1).Data);
        // record without subindex access: whole record with the item = 2
        Assert.Equal([0x02], sensor.Writes.First(w => w.Index == 117).Data);
        // UINT8 with range 0..255: nothing outside can be encoded
        Assert.Equal(TestVerdict.Skipped, Row(result, "Above max · Index 200").Verdict);
        Assert.Equal(TestVerdict.Skipped, Row(result, "Below min · Index 200").Verdict);
        Assert.All(result.Checks.Where(c => c.Check.StartsWith("Unchanged", StringComparison.Ordinal)),
            c => Assert.Equal(TestVerdict.Passed, c.Verdict));
        Assert.All(original, p => Assert.Equal(p.Value, sensor.Values[p.Key]));
    }

    [Fact]
    public async Task Out_of_range_is_accepted_for_above_limit()
    {
        var sensor = new Sensor { AboveLimitError = 0x8030 };

        var result = await NegLimits().RunAsync(Context(sensor));

        Assert.Equal(TestVerdict.Passed, Row(result, "Above max · Index 60.1").Verdict);
    }

    [Fact]
    public async Task Wrong_error_type_fails()
    {
        var sensor = new Sensor { AboveLimitError = 0x8023 };

        var result = await NegLimits().RunAsync(Context(sensor));

        Assert.Equal(TestVerdict.Failed, Row(result, "Above max · Index 60.1").Verdict);
        Assert.Contains("0x8023", Row(result, "Above max · Index 60.1").Detail);
    }

    [Fact]
    public async Task Accepted_invalid_value_fails_is_detected_as_changed_and_restored()
    {
        var sensor = new Sensor { Accept = (i, _, d) => i == 24 && d.Length == 33 ? 0 : null };
        var original = sensor.Values[24];

        var result = await NegLimits().RunAsync(Context(sensor));

        Assert.Equal(TestVerdict.Failed, Row(result, "Too long · Index 24").Verdict);
        Assert.Equal(TestVerdict.Failed, Row(result, "Unchanged · Index 24").Verdict);
        Assert.Equal(TestVerdict.Passed, Row(result, "Restore · Index 24").Verdict);
        Assert.Equal(original, sensor.Values[24]);
    }

    [Fact]
    public async Task Cancelled_run_still_restores_every_stored_parameter()
    {
        using var cts = new CancellationTokenSource();
        var sensor = new Sensor { Accept = (_, _, _) => 0, CancelAfterWrites = 2, Cancel = cts }; // accepts everything
        var original = sensor.Values.ToDictionary(p => p.Key, p => p.Value);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NegLimits().RunAsync(Context(sensor), null, cts.Token));

        Assert.All(original, p => Assert.Equal(p.Value, sensor.Values[p.Key]));
        Assert.DoesNotContain(sensor.Writes, w => w.Index == 0);
    }

    // ---------------------------------------------------------------- SDCI_TC_0123

    [Fact]
    public async Task Tag_invalid_passes_with_length_overrun()
    {
        var sensor = new Sensor();

        var result = await new ApplicationSpecificTagInvalidTest().RunAsync(Context(sensor));

        Assert.Equal(TestVerdict.Passed, result.Verdict);
        Assert.Equal(3, result.Checks.Count);
        Assert.Equal(33, sensor.Writes.Single().Data.Length);
    }

    [Fact]
    public async Task Tag_invalid_fails_and_restores_when_accepted()
    {
        var sensor = new Sensor { Accept = (_, _, d) => d.Length == 33 ? 0 : null };
        var original = sensor.Values[24];

        var result = await new ApplicationSpecificTagInvalidTest().RunAsync(Context(sensor));

        Assert.Equal(TestVerdict.Failed, result.Verdict);
        Assert.Equal(TestVerdict.Failed, Row(result, "c)").Verdict);
        Assert.Equal(original, sensor.Values[24]);
    }

    [Fact]
    public async Task Tag_invalid_is_not_applicable_without_the_tag()
    {
        var result = await new ApplicationSpecificTagInvalidTest().RunAsync(Context(new Sensor(), [Iodd[2]]));

        Assert.Equal(TestVerdict.Skipped, result.Verdict);
    }

    // ---------------------------------------------------------------- CANOPEN_TC_RANGE

    private static Task<TestCaseResult> RunRange(CanOpenSimNode node) =>
        new OutOfRangeWriteTest(TestProtocols.CanOpen).RunAsync(new TestContext(node, CanOpenSimNode.Model()));

    [Fact]
    public async Task OutOfRange_WritesAreRefused_AndNeverTouchTheCommunicationProfile()
    {
        var node = new CanOpenSimNode();
        var result = await RunRange(node);

        Assert.Equal(TestVerdict.Passed, result.Verdict);
        Assert.Equal("CANOPEN_TC_RANGE", result.Id);
        Assert.Equal(["0", "1001", "-1001", "1001"],
            result.Checks.Where(c => c.Check.StartsWith("Write ", StringComparison.Ordinal)).Select(c => c.Check.Split(' ')[1]));
        Assert.DoesNotContain(node.Writes, w => w.Index < 0x2000);
        Assert.Equal([0x0A, 0x00], node.Objects[(0x2000, 0)]);
    }

    [Fact]
    public async Task OutOfRange_StoresEveryObjectFirst_AndRestoresItAtTheEnd()
    {
        var node = new CanOpenSimNode();
        var result = await RunRange(node);

        var kinds = result.Checks.Select(c => c.Check.Split(' ')[0]).ToList();
        Assert.Equal(["Backup", "Backup", "Write", "Write", "Write", "Write", "Restore", "Restore"], kinds);
        Assert.All(result.Checks.Where(c => c.Check.StartsWith("Restore", StringComparison.Ordinal)),
            c => Assert.Equal(TestVerdict.Passed, c.Verdict));
        // the last two writes put the stored values back
        Assert.Equal([(0x2000, 0, new byte[] { 0x0A, 0x00 }), (0x2001, 0, [0xFF, 0xFF])],
            node.Writes.TakeLast(2).Select(w => (w.Index, w.Sub, w.Data)));
    }

    [Fact]
    public async Task OutOfRange_AcceptedValue_IsFailedAndRestored()
    {
        var node = new CanOpenSimNode { IgnoresLimits = true };
        var result = await RunRange(node);

        Assert.Equal(TestVerdict.Failed, result.Verdict);
        Assert.Contains("written back", result.Checks.First(c => c.Verdict == TestVerdict.Failed).Detail);
        Assert.Equal([0x0A, 0x00], node.Objects[(0x2000, 0)]);
        Assert.Equal([0xFF, 0xFF], node.Objects[(0x2001, 0)]);
    }

    [Fact]
    public void Each_protocol_keeps_its_own_id_and_names_the_other()
    {
        IDeviceTest ioLink = NegLimits(), canOpen = new OutOfRangeWriteTest(TestProtocols.CanOpen);

        Assert.Equal("OD_TC_NEG_LIMITS", ioLink.Id);
        Assert.Equal(("CANOPEN_TC_RANGE", "CANOPEN_WRITE_OUT_OF_RANGE"), (canOpen.Id, canOpen.Name));
        Assert.Contains("CANOPEN_TC_RANGE", ioLink.Reference);
        Assert.Contains("OD_TC_NEG_LIMITS", canOpen.Reference);
        Assert.True(ioLink.Writes && canOpen.Writes);
    }
}
