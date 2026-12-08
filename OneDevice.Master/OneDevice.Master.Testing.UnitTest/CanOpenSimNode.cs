using System.Text;
using DeviceDescriptor.CanOpen;
using OneDevice.Master.CanOpen.Testing;
using OneDevice.Master.Testing;

namespace OneDevice.Master.Testing.UnitTest;

/// <summary>
///     A node that behaves like the sample EDS says: access rights, data type lengths and limits are enforced with the
///     CiA 301 abort codes, unless told to misbehave. Ported from the Portal's CanOpenSafeTestsTests; also reports its
///     NMT state, TPDO mapping and process data like the Agent's session does.
/// </summary>
public sealed class CanOpenSimNode : ITestTarget, ICanOpenNodeState, IProcessDataSource
{
    public const int NodeId = 5;
    public static readonly string EdsPath = Path.Combine(AppContext.BaseDirectory, "TestData", "SampleSensor.eds");

    public static DeviceModel Model() =>
        DeviceModel.FromEds(EdsParser.Load(EdsPath, NodeId), 0x1AB, 0x10203, "SampleSensor.eds");

    public readonly Dictionary<(int, int), byte[]> Objects = new()
    {
        [(0x1000, 0)] = [0x96, 0x01, 0x08, 0x00], [(0x1001, 0)] = [0x00], [(0x1008, 0)] = Encoding.Latin1.GetBytes("SI-1000"),
        [(0x1017, 0)] = [0xE8, 0x03], [(0x1018, 0)] = [0x04], [(0x1018, 1)] = [0xAB, 0x01, 0, 0],
        [(0x1018, 2)] = [0x03, 0x02, 0x01, 0], [(0x1018, 3)] = [0x01, 0, 0x02, 0], [(0x1018, 4)] = [0x4E, 0x61, 0xBC, 0],
        [(0x1800, 0)] = [0x02], [(0x1800, 1)] = [0x85, 0x01, 0, 0], [(0x1800, 2)] = [0xFE],
        [(0x1A00, 0)] = [0x02], [(0x1A00, 1)] = [0x10, 0, 0x10, 0x60], [(0x1A00, 2)] = [0x20, 0, 0x20, 0x60],
        [(0x2000, 0)] = [0x0A, 0x00], [(0x2001, 0)] = [0xFF, 0xFF], [(0x2100, 0)] = new byte[8],
        [(0x2200, 0)] = [0x02], [(0x2200, 1)] = BitConverter.GetBytes(1.5f), [(0x2200, 2)] = [0, 0, 0, 0],
        [(0x6010, 0)] = [0xFE, 0xFF], [(0x6020, 0)] = new byte[8]
    };

    public readonly List<(int Index, int Sub, byte[] Data)> Writes = [];
    public bool IgnoresLimits, IgnoresLength;

    /// <summary>Writes answered with this abort code instead of the EDS rules (null: follow the EDS).</summary>
    public uint? WriteAbort;

    /// <summary>Accept every write, whatever the EDS says.</summary>
    public bool AcceptWrites;

    /// <summary>NMT state and TPDO mapping the master reports; null: it reports none.</summary>
    public CanOpenNodeState? State;

    /// <summary>Process data the node sends during the test; null: it sends none.</summary>
    public byte[]? ProcessData;

    private readonly Descriptor _eds = EdsParser.Load(EdsPath, NodeId);
    private readonly ITestTarget _target;

    public CanOpenSimNode()
    {
        _target = new CanOpenTestTarget(NodeId,
            (index, sub, _) => Task.FromResult(Read(index, sub)),
            (index, sub, data, _) => Task.FromResult(Write(index, sub, data)));
    }

    public string Protocol => _target.Protocol;
    public int Port => _target.Port;

    public Task<AccessResult> ReadAsync(int index, int subindex, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return _target.ReadAsync(index, subindex, ct);
    }

    public Task<AccessResult> WriteAsync(int index, int subindex, byte[] data, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return _target.WriteAsync(index, subindex, data, ct);
    }

    public Task<CanOpenNodeState?> GetNodeStateAsync(CancellationToken ct = default) => Task.FromResult(State);

    public Task<ProcessDataResult> WaitForProcessDataAsync(TimeSpan timeout, CancellationToken ct = default) =>
        Task.FromResult(new ProcessDataResult(ProcessData));

    private static SdoAnswer Abort(uint code) => new(false, [], code, $"SDO abort 0x{code:X8}");

    private SdoAnswer Read(int index, int sub)
    {
        var entry = _eds.Find(index, sub);
        if (entry?.EdsAccess == EdsAccessType.WriteOnly) return Abort(CanOpenErrors.WriteOnly);
        if (Objects.TryGetValue((index, sub), out var data)) return new SdoAnswer(true, data);
        return Abort(_eds.Objects.Any(o => o.Index == index) ? CanOpenErrors.SubindexDoesNotExist : CanOpenErrors.ObjectDoesNotExist);
    }

    private SdoAnswer Write(int index, int sub, byte[] data)
    {
        Writes.Add((index, sub, data));
        if (AcceptWrites) return new SdoAnswer(true, []);
        if (WriteAbort is { } forced) return Abort(forced);
        var entry = _eds.Find(index, sub);
        if (entry == null) return Abort(CanOpenErrors.ObjectDoesNotExist);
        if (!entry.EdsAccess.CanWrite()) return Abort(CanOpenErrors.ReadOnly);
        var length = entry.CanOpenDataType.ByteLength();
        if (!IgnoresLength && length > 0 && data.Length != length)
            return Abort(data.Length > length ? CanOpenErrors.LengthTooHigh : CanOpenErrors.LengthTooLow);
        if (!IgnoresLimits && entry.CanOpenDataType.IsInteger() &&
            CanOpenValueCodec.TryDecode(entry.CanOpenDataType, data, out var text) && decimal.TryParse(text, out var value))
        {
            if (decimal.TryParse(entry.Minimum, out var min) && value < min) return Abort(CanOpenErrors.ValueTooLow);
            if (decimal.TryParse(entry.Maximum, out var max) && value > max) return Abort(CanOpenErrors.ValueTooHigh);
        }

        Objects[(index, sub)] = data;
        return new SdoAnswer(true, []);
    }
}
