using OneDevice.Master.IoLink.Testing;
using OneDevice.Master.Testing;
using static DeviceDescriptor.Abstract.Definition;

namespace OneDevice.Master.Testing.UnitTest;

/// <summary>SDCI_TC_0157 against a fake Device that stores records and serves subindex access like the UB6000.</summary>
public class IndexConsistencyTestTests
{
    private static DeviceParameter Var(string name, int index, int sub, DataType type, int bits, int offset = 0,
        string? min = null, string? max = null, string? valid = null, bool subindexSupported = true,
        AccessType access = AccessType.RW) =>
        new(name, index, sub, access, type, bits, offset, min, max, null, valid, subindexSupported);

    // 60: two INT32 switching points 350..9000; 61: Logic {0,1}, Mode {0,1,2,3,128}, Hysteresis INT32 {0,1,2};
    // 59: read-only record (not tested); 117: record without subindex access (not tested).
    private static readonly DeviceParameter[] Iodd =
    [
        Var("SSC01_Param", 60, 0, DataType.Record, 64),
        Var("SSC01_Param.SP1", 60, 1, DataType.INT, 32, offset: 32, min: "350", max: "9000"),
        Var("SSC01_Param.SP2", 60, 2, DataType.INT, 32, offset: 0, min: "350", max: "9000"),
        Var("SSC01_Config", 61, 0, DataType.Record, 48),
        Var("SSC01_Config.Logic", 61, 1, DataType.UINT, 8, offset: 40, valid: "0,1"),
        Var("SSC01_Config.Mode", 61, 2, DataType.UINT, 8, offset: 32, valid: "0,1,2,3,128"),
        Var("SSC01_Config.Hysteresis", 61, 3, DataType.INT, 32, offset: 0, valid: "0,1,2"),
        Var("TeachResult", 59, 0, DataType.Record, 8, access: AccessType.R),
        Var("TeachResult.State", 59, 1, DataType.UINT, 8, access: AccessType.R),
        Var("LocalParam", 117, 0, DataType.Record, 8, subindexSupported: false),
        Var("LocalParam.Lock", 117, 1, DataType.UINT, 8, subindexSupported: false, valid: "0,1")
    ];

    private sealed class Device : ITestTarget
    {
        private static readonly Dictionary<(int, int), (int Offset, int Bits)> Items = new()
        {
            [(60, 1)] = (32, 32), [(60, 2)] = (0, 32),
            [(61, 1)] = (40, 8), [(61, 2)] = (32, 8), [(61, 3)] = (0, 32)
        };

        public readonly Dictionary<int, byte[]> Records = new()
        {
            [60] = [0x00, 0x00, 0x1B, 0x6F, 0x00, 0x00, 0x03, 0x20],
            [61] = [0x01, 0x01, 0x00, 0x00, 0x00, 0x00]
        };

        /// <summary>Bug to simulate: a subindex write is acknowledged but not stored.</summary>
        public bool IgnoreSubindexWrites;

        /// <summary>Rejects records whose SP1 is not above SP2 (like a window mode check).</summary>
        public bool RequireSp1AboveSp2;

        public string Protocol => TestProtocols.IoLink;
        public int Port => 0;

        public Task<AccessResult> ReadAsync(int i, int sub, CancellationToken ct = default)
        {
            var record = Records[i];
            if (sub == 0) return Task.FromResult(AccessResult.Ok((byte[])record.Clone()));
            var (offset, bits) = Items[(i, sub)];
            var raw = ParameterValues.ExtractBits(record, offset, bits);
            var bytes = (bits + 7) / 8;
            var data = new byte[bytes];
            for (var b = 0; b < bytes; b++) data[bytes - 1 - b] = (byte)(raw >> (8 * b));
            return Task.FromResult(AccessResult.Ok(data));
        }

        public Task<AccessResult> WriteAsync(int i, int sub, byte[] d, CancellationToken ct = default)
        {
            var updated = sub == 0
                ? d
                : BitValues.SetBits(Records[i], Items[(i, sub)].Offset, Items[(i, sub)].Bits,
                    d.Aggregate(0UL, (a, b) => a << 8 | b));
            if (RequireSp1AboveSp2 && i == 60 && ToInt(updated, 0) <= ToInt(updated, 4))
                return Task.FromResult(FakeTarget.Isdu(0x8041));
            if (!(IgnoreSubindexWrites && sub != 0)) Records[i] = updated;
            return Task.FromResult(AccessResult.Ok([]));
        }

        private static int ToInt(byte[] d, int at) => d[at] << 24 | d[at + 1] << 16 | d[at + 2] << 8 | d[at + 3];
    }

    private static Task<TestCaseResult> Run(Device device, IReadOnlyList<DeviceParameter>? parameters = null) =>
        new IndexConsistencyTest().RunAsync(new TestContext(device,
            new DeviceModel(TestProtocols.IoLink, 1, 3147528, null, parameters ?? Iodd)));

    [Fact]
    public async Task Consistent_device_passes_every_step_and_is_restored()
    {
        var device = new Device();
        var original = device.Records.ToDictionary(p => p.Key, p => p.Value);

        var result = await Run(device);

        Assert.Equal(TestVerdict.Passed, result.Verdict);
        // 2 + 3 items, 6 checks each (b, c, e, g, i, j)
        Assert.Equal(5 * 6, result.Checks.Count(c => c.Check.Contains(" · Index ", StringComparison.Ordinal) && !c.Check.StartsWith("Backup", StringComparison.Ordinal) && !c.Check.StartsWith("Restore", StringComparison.Ordinal)));
        Assert.DoesNotContain(result.Checks, c => c.Check.Contains("Index 59", StringComparison.Ordinal) || c.Check.Contains("Index 117", StringComparison.Ordinal));
        Assert.All(original, p => Assert.Equal(p.Value, device.Records[p.Key]));
    }

    [Fact]
    public async Task Subindex_write_not_reflected_in_subindex_0_fails()
    {
        var result = await Run(new Device { IgnoreSubindexWrites = true });

        Assert.Equal(TestVerdict.Failed, result.Verdict);
        Assert.Contains(result.Checks, c => c.Check.StartsWith("i) value7 = value5", StringComparison.Ordinal) && c.Verdict == TestVerdict.Failed);
        Assert.Contains(result.Checks, c => c.Check.StartsWith("j) value8 = value5", StringComparison.Ordinal) && c.Verdict == TestVerdict.Failed);
    }

    [Fact]
    public async Task Rejected_candidate_is_replaced_by_the_next_valid_value()
    {
        var result = await Run(new Device { RequireSp1AboveSp2 = true });

        Assert.All(result.Checks.Where(c => c.Check.Contains("Index 60.", StringComparison.Ordinal) && c.Check.StartsWith("b)", StringComparison.Ordinal)),
            c => Assert.Equal(TestVerdict.Passed, c.Verdict));
    }

    [Fact]
    public async Task Not_applicable_without_records_with_subindex_access()
    {
        var result = await Run(new Device(), [Iodd[7], Iodd[8], Iodd[9], Iodd[10]]);

        Assert.Equal(TestVerdict.Skipped, result.Verdict);
    }

    [Fact]
    public async Task Dynamic_records_are_not_tested()
    {
        var parameters = Iodd.Select(p => p.Index is 60 or 61 ? p with { Dynamic = true } : p).ToList();

        var result = await Run(new Device(), parameters);

        Assert.Equal(TestVerdict.Skipped, result.Verdict);
    }

    [Fact]
    public void Candidates_come_from_the_iodd()
    {
        Assert.Equal([350UL, 9000UL, 4675UL], IndexConsistencyTest.Candidates(Iodd[1]));
        Assert.Equal([0UL, 1UL, 2UL, 3UL, 128UL], IndexConsistencyTest.Candidates(Iodd[5]));
    }
}
