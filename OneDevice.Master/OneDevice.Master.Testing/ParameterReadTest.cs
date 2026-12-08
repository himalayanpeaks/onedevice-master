using System.Text;
using DeviceDescriptor.CanOpen;
using static DeviceDescriptor.Abstract.Definition;
using static OneDevice.Master.Testing.CanOpenSupport;

namespace OneDevice.Master.Testing;

/// <summary>
///     Read every readable parameter of the device description and check its length against the data type: one test
///     case for both protocols, on the flat parameter model. Each protocol keeps its own id and rules.
///     <para>
///         IO-Link: SDCI_TC_0151 TCD_IODD_PARV_READVERIFY – "Verify access rights, structures, and data contents of
///         Read parameters" (IO-Link Test Specification 10.032 V1.1.4, 7.3.3, Table 170). For every IODD parameter
///         with Read access: b) read it with subindex 0, c) for RecordT also read every defined subindex, regardless of
///         subindexAccessSupported. Passed when 1) subindex 0: no ErrorType, or 0x8020 / 0x8021 / 0x8022;
///         2) subindices of records with subindexAccessSupported = true: no ErrorType, or 0x8020 / 0x8021 / 0x8022;
///         3) subindices of records with subindexAccessSupported = false: ErrorType 0x8012 or 0x8023; 4) the length of
///         the data matches the IODD; 5) StringT content is valid.
///     </para>
///     <para>
///         CANopen: CANOPEN_TC_EDS_READ CANOPEN_EDS_CONSISTENCY – every readable object of the EDS can be read from the
///         node (SDO upload), with the size of its data type.
///     </para>
/// </summary>
public sealed class ParameterReadTest : IDeviceTest
{
    private static readonly int[] TemporarilyUnavailable = [0x8020, 0x8021, 0x8022];
    private static readonly int[] SubindexRejected = [0x8012, 0x8023];

    private const string IoLinkReference = "IO-Link Test Specification 10.032 V1.1.4, 7.3.3, Table 170";
    private const string CanOpenReference = $"{Cia301}, SDO upload; CiA 306 (object description)";

    private readonly bool _canOpen;

    /// <param name="protocol">One of <see cref="TestProtocols" />: which protocol's case this instance is.</param>
    public ParameterReadTest(string protocol)
    {
        if (protocol is not (TestProtocols.IoLink or TestProtocols.CanOpen))
            throw new ArgumentException($"Unknown protocol '{protocol}'", nameof(protocol));
        _canOpen = protocol == TestProtocols.CanOpen;
    }

    public string Id => _canOpen ? "CANOPEN_TC_EDS_READ" : "SDCI_TC_0151";
    public string Name => _canOpen ? "CANOPEN_EDS_CONSISTENCY" : "TCD_IODD_PARV_READVERIFY";

    public string Purpose => _canOpen
        ? "Every readable EDS object exists on the node and has the length of its data type"
        : "Verify access rights, structures, and data contents of Read parameters";

    /// <summary>The protocol's own reference, then the same case of the other protocol.</summary>
    public string Reference => _canOpen
        ? $"{CanOpenReference}; IO-Link counterpart SDCI_TC_0151 ({IoLinkReference})"
        : $"{IoLinkReference}; CANopen counterpart CANOPEN_TC_EDS_READ ({CanOpenReference})";

    public bool AppliesTo(DeviceModel device) => device.IsCanOpen == _canOpen;

    public Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
        CancellationToken ct = default) =>
        _canOpen ? RunCanOpenAsync(context, progress, ct) : RunIoLinkAsync(context, progress, ct);

    // ---------------------------------------------------------------- CANopen (CANOPEN_TC_EDS_READ)

    private async Task<TestCaseResult> RunCanOpenAsync(TestContext context, IProgress<TestCheck>? progress,
        CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var checks = new CheckList(progress);
        var readable = Entries(context.Device).Where(e => Access(e).CanRead()).ToList();
        if (readable.Count == 0)
            return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks,
                "The EDS defines no readable objects.");
        foreach (var e in readable)
        {
            ct.ThrowIfCancellationRequested();
            var read = await context.Target.ReadAsync(e.Index, e.Subindex, ct).ConfigureAwait(false);
            var length = Type(e).ByteLength();
            var ok = read.Success && (length == 0 || read.Data.Length == length);
            checks.Add($"Read {What(e)}", Upload(e.Index, e.Subindex), Answer(read, Type(e)),
                length == 0 ? "Readable" : $"{length} byte(s)", ok,
                !read.Success ? "An object the EDS lists as readable must be readable." : $"The data type takes {length} byte(s), the node sent {read.Data.Length}.");
        }

        return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
    }

    // ---------------------------------------------------------------- IO-Link (SDCI_TC_0151)

    private async Task<TestCaseResult> RunIoLinkAsync(TestContext context, IProgress<TestCheck>? progress,
        CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var checks = new CheckList(progress);
        var parameters = ReadableParameters(context.Device);
        if (parameters.Count == 0)
            return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks,
                "The IODD defines no parameters with Read access.");

        foreach (var (parameter, items) in parameters)
        {
            ct.ThrowIfCancellationRequested();

            // b) subindex 0
            var whole = await context.Target.ReadAsync(parameter.Index, 0, ct).ConfigureAwait(false);
            checks.Add(EvaluateSupported(parameter, 0, whole, $"Index {parameter.Index} · {TestText.Describe(parameter)}"));

            // c) every defined subindex of a record
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                var part = await context.Target.ReadAsync(parameter.Index, item.Subindex, ct).ConfigureAwait(false);
                var check = $"Index {parameter.Index}.{item.Subindex} · {TestText.Describe(item)}";
                checks.Add(parameter.SubindexSupported
                    ? EvaluateSupported(item, item.Subindex, part, check)
                    : EvaluateUnsupported(parameter, item.Subindex, part, check));
            }
        }

        return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
    }

    /// <summary>Parameters with Read access (subindex 0), each with the items of a RecordT.</summary>
    internal static List<(DeviceParameter Parameter, List<DeviceParameter> Items)> ReadableParameters(DeviceModel device) =>
        device.Parameters
            .Where(v => v.Subindex == 0 && v.Access is AccessType.R or AccessType.RW)
            .GroupBy(v => v.Index)
            .Select(g => g.First())
            .OrderBy(v => v.Index)
            .Select(p => (p, p.DataType == DataType.Record
                ? device.Parameters.Where(v => v.Index == p.Index && v.Subindex > 0)
                    .GroupBy(v => v.Subindex).Select(g => g.First())
                    .OrderBy(v => v.Subindex).ToList()
                : new List<DeviceParameter>()))
            .ToList();

    /// <summary>Subindex 0, or a subindex of a record with subindexAccessSupported = true.</summary>
    private static TestCheck EvaluateSupported(DeviceParameter v, int subindex, AccessResult r, string check)
    {
        var sent = TestText.Request(v.Index, subindex, v.Name);
        var length = ExpectedLength(v);
        var expected = "No error (or 0x8020 / 0x8021 / 0x8022)" +
                       (length.Text != null ? $" · {length.Text}" : "") +
                       (v.DataType == DataType.CHAR ? $" · valid {v.Encoding ?? "UTF-8"}" : "");

        if (!r.Success)
        {
            var received = TestText.Failure(r);
            return TemporarilyUnavailable.Contains(r.IsduError)
                ? new TestCheck(check, sent, received, expected, TestVerdict.Passed,
                    $"Permitted error 0x{r.IsduError:X4}: the parameter is temporarily not available.")
                : new TestCheck(check, sent, received, expected, TestVerdict.Failed,
                    r.IsduError != 0
                        ? $"ErrorType 0x{r.IsduError:X4} is not permitted for a parameter with Read access."
                        : "The read failed without an ISDU error from the Device.");
        }

        var data = r.Data;
        var receivedText = "No error · " + TestText.Short(data) + Decoded(v, data);
        var problems = new List<string>();
        if (length.Check != null && length.Check(data.Length) is { } lengthProblem) problems.Add(lengthProblem);
        if (v.DataType == DataType.CHAR && StringProblem(data, v.Encoding) is { } stringProblem) problems.Add(stringProblem);

        return problems.Count == 0
            ? new TestCheck(check, sent, receivedText, expected, TestVerdict.Passed,
                length.Check == null ? "Length not checked: the IODD defines no fixed length for this parameter." : null)
            : new TestCheck(check, sent, receivedText, expected, TestVerdict.Failed, string.Join(" ", problems));
    }

    /// <summary>A subindex of a record with subindexAccessSupported = false: the Device must reject it.</summary>
    private static TestCheck EvaluateUnsupported(DeviceParameter record, int subindex, AccessResult r, string check)
    {
        var sent = TestText.Request(record.Index, subindex, "record item, subindexAccessSupported = false");
        const string expected = "ErrorType 0x8012 (Subindex not available) or 0x8023 (Access denied)";
        if (r.Success)
            return new TestCheck(check, sent, "No error · " + TestText.Short(r.Data), expected, TestVerdict.Failed,
                "The Device answered a subindex access although the IODD says subindexAccessSupported = false.");
        var received = TestText.Failure(r);
        return SubindexRejected.Contains(r.IsduError)
            ? new TestCheck(check, sent, received, expected, TestVerdict.Passed)
            : new TestCheck(check, sent, received, expected, TestVerdict.Failed,
                r.IsduError != 0
                    ? $"ErrorType 0x{r.IsduError:X4} instead of 0x8012 or 0x8023."
                    : "The read failed without an ISDU error from the Device.");
    }

    /// <summary>Length of the ISDU data in octets, derived from the IODD data type.</summary>
    internal static (string? Text, Func<int, string?>? Check) ExpectedLength(DeviceParameter v)
    {
        if (v.BitLength <= 0) return (null, null);
        var octets = (v.BitLength + 7) / 8;
        switch (v.DataType)
        {
            case DataType.CHAR:
                // StringT: the Device may transmit fewer octets than fixedLength.
                return ($"length ≤ {octets} octets (StringT fixedLength)",
                    n => n <= octets ? null : $"Length {n} octets exceeds the IODD's fixedLength of {octets}.");
            case DataType.BOOL:
                return ("length 1 octet (BooleanT)", n => n == 1 ? null : $"Length {n} octets, BooleanT has 1 octet.");
            default:
                var type = v.DataType switch
                {
                    DataType.Record => $"RecordT bitLength {v.BitLength}",
                    DataType.Array => $"ArrayT {v.ArrayCount} × {v.BitLength / Math.Max(v.ArrayCount, 1)} bits",
                    DataType.Byte => "OctetStringT / fixed length",
                    DataType.Float32 => "Float32T",
                    _ => $"{v.DataType} bitLength {v.BitLength}"
                };
                return ($"length {octets} octet{(octets == 1 ? "" : "s")} ({type})",
                    n => n == octets ? null : $"Length {n} octets, the IODD defines {octets}.");
        }
    }

    /// <summary>StringT content: valid in its encoding; trailing NUL padding is allowed.</summary>
    internal static string? StringProblem(byte[] data, string? encoding)
    {
        var content = data.AsSpan(0, TrimmedLength(data));
        if (string.Equals(encoding, "US-ASCII", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var b in content)
                if (b > 0x7F)
                    return $"Byte 0x{b:X2} is not US-ASCII.";
            return null;
        }

        try
        {
            new UTF8Encoding(false, true).GetString(content);
            return null;
        }
        catch (DecoderFallbackException)
        {
            return "The string is not valid UTF-8.";
        }
    }

    private static int TrimmedLength(byte[] data)
    {
        var n = data.Length;
        while (n > 0 && data[n - 1] == 0) n--;
        return n;
    }

    private static string Decoded(DeviceParameter v, byte[] data) =>
        v.DataType == DataType.CHAR
            ? $" → \"{Encoding.UTF8.GetString(data, 0, TrimmedLength(data))}\""
            : "";
}
