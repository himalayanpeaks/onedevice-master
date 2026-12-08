using OneDevice.Master.IoLink.Testing;
using OneDevice.Master.Testing;
using static DeviceDescriptor.Abstract.Definition;

namespace OneDevice.Master.Testing.UnitTest;

/// <summary>SDCI_TC_0156 against a fake Device that implements (or ignores) the parameter access lock.</summary>
public class AccessLockTestTests
{
    private static DeviceParameter Var(string name, int index, DataType type, int bits, AccessType access = AccessType.RW) =>
        new(name, index, 0, access, type, bits);

    private static readonly DeviceParameter[] Iodd =
    [
        Var("DPP1", 0, DataType.Record, 128),
        Var("SystemCommand", 2, DataType.UINT, 8, AccessType.W),
        Var("DeviceAccessLocks", 12, DataType.Record, 16),
        Var("ApplicationSpecificTag", 24, DataType.CHAR, 256),
        Var("TeachSelect", 58, DataType.UINT, 8)
    ];

    private sealed class Device : ITestTarget
    {
        public byte[] Locks = [0x00, 0x00];
        public bool HonoursLock = true;
        public bool UnlockFails;
        public readonly List<(int Index, byte[] Data)> Writes = [];
        private readonly Dictionary<int, byte[]> _values = new() { [24] = "Tag"u8.ToArray(), [58] = [0x01] };

        public string Protocol => TestProtocols.IoLink;
        public int Port => 0;

        public Task<AccessResult> ReadAsync(int index, int subindex, CancellationToken ct = default) =>
            Task.FromResult(AccessResult.Ok(index == 12 ? Locks : _values[index]));

        public Task<AccessResult> WriteAsync(int i, int subindex, byte[] d, CancellationToken ct = default)
        {
            Writes.Add((i, d));
            if (i == 12)
            {
                if (UnlockFails && d.All(b => b == 0)) return Task.FromResult(FakeTarget.Isdu(0x8020));
                Locks = d;
                return Task.FromResult(AccessResult.Ok([]));
            }

            if (HonoursLock && (Locks[1] & 1) != 0) return Task.FromResult(FakeTarget.Isdu(0x8023));
            _values[i] = d;
            return Task.FromResult(AccessResult.Ok([]));
        }
    }

    private static Task<TestCaseResult> Run(Device device, DeviceFeatures? features) =>
        new AccessLockTest().RunAsync(new TestContext(device,
            new DeviceModel(TestProtocols.IoLink, 1, 3147528, null, Iodd) { Features = features }));

    private static readonly DeviceFeatures WithLock = new(true, true, ParameterAccessLock: true);

    [Fact]
    public async Task Locking_device_passes_and_is_unlocked()
    {
        var device = new Device();

        var result = await Run(device, WithLock);

        Assert.Equal(TestVerdict.Passed, result.Verdict);
        Assert.Equal([12, 24, 58, 12], device.Writes.Select(w => w.Index));
        Assert.Equal([0x00, 0x01], device.Writes[0].Data);
        Assert.Equal([0x00, 0x00], device.Locks);
        Assert.DoesNotContain(device.Writes, w => w.Index is 0 or 2);
    }

    [Fact]
    public async Task Device_ignoring_the_lock_fails()
    {
        var result = await Run(new Device { HonoursLock = false }, WithLock);

        Assert.Equal(TestVerdict.Failed, result.Verdict);
        Assert.Contains(result.Checks, c => c.Check.StartsWith("c) Write while locked · Index 24", StringComparison.Ordinal) && c.Verdict == TestVerdict.Failed);
    }

    [Fact]
    public async Task Failed_unlock_fails()
    {
        var result = await Run(new Device { UnlockFails = true }, WithLock);

        Assert.Equal(TestVerdict.Failed, result.Checks.Single(c => c.Check.StartsWith("d)", StringComparison.Ordinal)).Verdict);
    }

    [Fact]
    public async Task Other_lock_bits_are_set_back()
    {
        var device = new Device { Locks = [0x00, 0x02] }; // data storage locked before the test

        var result = await Run(device, WithLock);

        Assert.Equal(TestVerdict.Passed, result.Verdict);
        Assert.Equal([0x00, 0x02], device.Locks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Not_applicable_without_the_feature(bool hasFeatures)
    {
        var device = new Device();

        var result = await Run(device, hasFeatures ? new DeviceFeatures(true, true, ParameterAccessLock: false) : null);

        Assert.Equal(TestVerdict.Skipped, result.Verdict);
        Assert.Empty(device.Writes);
    }
}
