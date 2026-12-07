using OneDevice.Master.Testing;

namespace OneDevice.Master.Testing.UnitTest;

/// <summary>
///     A device under test whose answers the test decides: reads come from <see cref="Reads" /> (or
///     <see cref="OnRead" />), writes are recorded in <see cref="Writes" /> and answered by <see cref="OnWrite" />.
///     Stands in for a real master in the unit tests.
/// </summary>
public sealed class FakeTarget(string protocol = TestProtocols.IoLink, int port = 0) : ITestTarget
{
    public string Protocol { get; } = protocol;
    public int Port { get; } = port;

    /// <summary>Data a read of (index, subindex) returns.</summary>
    public Dictionary<(int Index, int Subindex), byte[]> Reads { get; } = new();

    public List<(int Index, int Subindex)> ReadCalls { get; } = [];
    public List<(int Index, int Subindex, byte[] Data)> Writes { get; } = [];

    /// <summary>Answers a read; null falls back to <see cref="Reads" />.</summary>
    public Func<int, int, AccessResult?>? OnRead { get; set; }

    /// <summary>Answers a write; null means the device accepted it.</summary>
    public Func<int, int, byte[], AccessResult?>? OnWrite { get; set; }

    public Task<AccessResult> ReadAsync(int index, int subindex, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ReadCalls.Add((index, subindex));
        if (OnRead?.Invoke(index, subindex) is { } answer) return Task.FromResult(answer);
        return Task.FromResult(Reads.TryGetValue((index, subindex), out var data)
            ? AccessResult.Ok(data)
            : NotFound(subindex));
    }

    public Task<AccessResult> WriteAsync(int index, int subindex, byte[] data, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Writes.Add((index, subindex, data));
        return Task.FromResult(OnWrite?.Invoke(index, subindex, data) ?? AccessResult.Ok([]));
    }

    private AccessResult NotFound(int subindex) => Protocol == TestProtocols.CanOpen
        ? new AccessResult(AccessOutcome.NotFound, [], 0x06020000, "Object does not exist")
        : new AccessResult(AccessOutcome.NotFound, [], (uint)(subindex > 0 ? 0x8012 : 0x8011),
            subindex > 0 ? "Subindex not available" : "Index not available");

    /// <summary>An IO-Link ISDU failure, as a master reports it.</summary>
    public static AccessResult Isdu(int error) =>
        new(IoLink.Testing.IoLinkErrors.ToOutcome(false, error), [], (uint)error,
            IoLink.Testing.IoLinkErrors.Describe(error));

    /// <summary>A CANopen SDO failure, as a master reports it.</summary>
    public static AccessResult Sdo(uint abortCode) =>
        new(CanOpen.Testing.CanOpenErrors.ToOutcome(false, abortCode), [], abortCode,
            CanOpen.Testing.CanOpenErrors.Describe(abortCode));
}

/// <summary>Reports progress on the calling thread, so a test can compare the reported checks with the result.</summary>
public sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
