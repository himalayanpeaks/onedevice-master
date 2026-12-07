using System.Buffers.Binary;
using System.Globalization;
using OneDevice.Master.Testing;
using static DeviceDescriptor.Abstract.Definition;

namespace OneDevice.Master.IoLink.Testing;

/// <summary>
///     SDCI_TC_0152 TCD_IODD_PARV_WRITEVERIFY – "Test verifies index space and value ranges defined within the
///     Device's IODD" (IO-Link Test Specification 10.032 V1.1.4, 7.3.4, Table 171).
///     <para>
///         Test parameters: parameters with Read/Write access. a) store their content, b) write a value depending on
///         the data type with subindex 0, c) for RecordT also write every defined subindex (regardless of
///         subindexAccessSupported), e) write the stored content back.
///     </para>
///     Values: String – filled with blanks; INT, UINT, FLOAT – maximum of the permitted range minus one unit;
///     BOOL – true; Enum (single values) – first single value. Time and TimeSpan have rules in the spec but cannot be
///     told apart from OctetString in the IODD model, so they – like OctetString and ArrayT, which have no rule – are
///     skipped.
///     <para>
///         Passed when: 1) subindex 0 and 2) subindices with subindexAccessSupported = true: no ErrorType, or 0x8020,
///         0x8021, 0x8022, 0x8030, 0x8031, 0x8032; 3) subindices with subindexAccessSupported = false: 0x8012 or 0x8023.
///     </para>
///     Index 0 (Direct Parameter Page 1) is not written: it belongs to the master's communication setup.
/// </summary>
public sealed class ParameterWriteVerifyTest : IDeviceTest
{
    private static readonly int[] PermittedWriteErrors = [0x8020, 0x8021, 0x8022, 0x8030, 0x8031, 0x8032];
    private static readonly int[] SubindexRejected = [0x8012, 0x8023];

    /// <summary>Indices never written: 0 = Direct Parameter Page 1.</summary>
    private static readonly int[] Excluded = [0x0000];

    private const string ExpectedWrite = "No error (or 0x8020 / 0x8021 / 0x8022 / 0x8030 / 0x8031 / 0x8032)";

    public string Id => "SDCI_TC_0152";
    public string Name => "TCD_IODD_PARV_WRITEVERIFY";
    public string Purpose => "Test verifies index space and value ranges defined within the Device's IODD";
    public string Reference => "IO-Link Test Specification 10.032 V1.1.4, 7.3.4, Table 171";
    public bool Writes => true;

    public async Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
        CancellationToken ct = default)
    {
        var started = DateTimeOffset.UtcNow;
        var checks = new List<TestCheck>();
        var parameters = WritableParameters(context.Device);
        if (parameters.Count == 0)
            return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks,
                "The IODD defines no parameters with Read/Write access.");

        void Add(TestCheck check)
        {
            checks.Add(check);
            progress?.Report(check);
        }

        // a) store the content of every parameter to be tested
        var backups = new List<(DeviceParameter Parameter, byte[] Content)>();
        var tested = new List<(DeviceParameter Parameter, List<DeviceParameter> Items, byte[] Content)>();
        try
        {
            foreach (var (parameter, items) in parameters)
            {
                ct.ThrowIfCancellationRequested();
                var label = $"Backup · Index {parameter.Index} · {TestText.Describe(parameter)}";
                var sent = TestText.Request(parameter.Index, 0, $"store content of {parameter.Name}");
                if (Excluded.Contains(parameter.Index))
                {
                    Add(new TestCheck(label, "– (not accessed)", "–", "–", TestVerdict.Skipped,
                        "Direct Parameter Page 1 is not written: it holds the master's communication settings."));
                    continue;
                }

                var read = await context.Target.ReadAsync(parameter.Index, 0, ct).ConfigureAwait(false);
                if (!read.Success)
                {
                    Add(new TestCheck(label, sent, TestText.Failure(read), "Current content", TestVerdict.Skipped,
                        "The content could not be stored, so the parameter is not written (it could not be restored)."));
                    continue;
                }

                backups.Add((parameter, read.Data));
                tested.Add((parameter, items, read.Data));
                Add(new TestCheck(label, sent, "No error · " + TestText.Short(read.Data), "Current content",
                    TestVerdict.Passed, "Stored; written back at the end."));
            }

            // b) / c) / d) write test values
            foreach (var (parameter, items, content) in tested)
            {
                ct.ThrowIfCancellationRequested();
                var label = $"Write · Index {parameter.Index} · {TestText.Describe(parameter)}";
                var whole = parameter.DataType == DataType.Record
                    ? RecordTestValue(parameter, items, content)
                    : TestValue(parameter) is { } single ? (single.Data, single.Description) : null;
                if (whole == null)
                {
                    Add(new TestCheck(label, "– (not written)", "–", "–", TestVerdict.Skipped,
                        $"The test specification defines no write value for {Kind(parameter)}."));
                }
                else
                {
                    var result = await context.Target.WriteAsync(parameter.Index, 0, whole.Value.Data, ct)
                        .ConfigureAwait(false);
                    Add(EvaluateWrite(label, TestText.WriteRequest(parameter.Index, 0,
                        $"{TestText.Short(whole.Value.Data)} ({whole.Value.Description})"), result));
                }

                foreach (var item in items)
                {
                    ct.ThrowIfCancellationRequested();
                    var itemLabel = $"Write · Index {parameter.Index}.{item.Subindex} · {TestText.Describe(item)}";
                    var value = TestValue(item);
                    if (value == null)
                    {
                        Add(new TestCheck(itemLabel, "– (not written)", "–", "–", TestVerdict.Skipped,
                            $"The test specification defines no write value for {Kind(item)}."));
                        continue;
                    }

                    var sent = TestText.WriteRequest(parameter.Index, item.Subindex,
                        $"{TestText.Short(value.Value.Data)} ({value.Value.Description})");
                    var result = await context.Target.WriteAsync(parameter.Index, item.Subindex, value.Value.Data, ct)
                        .ConfigureAwait(false);
                    Add(parameter.SubindexSupported
                        ? EvaluateWrite(itemLabel, sent, result)
                        : EvaluateRejected(itemLabel, sent, result));
                }
            }
        }
        finally
        {
            // e) write the stored content back – also when the test was cancelled or failed.
            foreach (var (parameter, content) in backups)
            {
                var label = $"Restore · Index {parameter.Index} · {TestText.Describe(parameter)}";
                var sent = TestText.WriteRequest(parameter.Index, 0, $"{TestText.Short(content)} (stored content)");
                AccessResult result;
                try
                {
                    result = await context.Target.WriteAsync(parameter.Index, 0, content, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    result = AccessResult.Failed(ex.Message);
                }

                Add(result.Success
                    ? new TestCheck(label, sent, "No error", "No error – original content restored", TestVerdict.Passed)
                    : new TestCheck(label, sent, TestText.Failure(result), "No error – original content restored",
                        TestVerdict.Failed, "The original content could NOT be restored. Check this parameter on the sensor."));
            }
        }

        return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks);
    }

    /// <summary>Parameters with Read/Write access (subindex 0), each with the items of a RecordT.</summary>
    public static List<(DeviceParameter Parameter, List<DeviceParameter> Items)> WritableParameters(DeviceModel device) =>
        device.Parameters
            .Where(v => v.Subindex == 0 && v.Access == AccessType.RW)
            .GroupBy(v => v.Index)
            .Select(g => g.First())
            .OrderBy(v => v.Index)
            .Select(p => (p, p.DataType == DataType.Record ? device.ItemsOf(p.Index).ToList() : []))
            .ToList();

    private static TestCheck EvaluateWrite(string label, string sent, AccessResult r)
    {
        if (r.Success) return new TestCheck(label, sent, "No error", ExpectedWrite, TestVerdict.Passed);
        var received = TestText.Failure(r);
        return PermittedWriteErrors.Contains(r.IsduError)
            ? new TestCheck(label, sent, received, ExpectedWrite, TestVerdict.Passed, $"Permitted error 0x{r.IsduError:X4}.")
            : new TestCheck(label, sent, received, ExpectedWrite, TestVerdict.Failed,
                r.IsduError != 0
                    ? $"ErrorType 0x{r.IsduError:X4} is not permitted when writing a Read/Write parameter."
                    : "The write failed without an ISDU error from the Device.");
    }

    private static TestCheck EvaluateRejected(string label, string sent, AccessResult r)
    {
        const string expected = "ErrorType 0x8012 (Subindex not available) or 0x8023 (Access denied) – subindexAccessSupported = false";
        if (r.Success)
            return new TestCheck(label, sent, "No error", expected, TestVerdict.Failed,
                "The Device accepted a subindex write although the IODD says subindexAccessSupported = false.");
        var received = TestText.Failure(r);
        return SubindexRejected.Contains(r.IsduError)
            ? new TestCheck(label, sent, received, expected, TestVerdict.Passed)
            : new TestCheck(label, sent, received, expected, TestVerdict.Failed,
                r.IsduError != 0 ? $"ErrorType 0x{r.IsduError:X4} instead of 0x8012 or 0x8023." : "The write failed without an ISDU error from the Device.");
    }

    /// <summary>Value written to a whole record: the stored content with every item replaced by its test value.</summary>
    internal static (byte[] Data, string Description)? RecordTestValue(DeviceParameter record,
        List<DeviceParameter> items, byte[] content)
    {
        var length = (record.BitLength + 7) / 8;
        var data = content.Length == length ? (byte[])content.Clone() : new byte[length];
        var parts = new List<string>();
        foreach (var item in items)
        {
            var value = TestValue(item);
            if (value == null) continue;
            try
            {
                data = item.DataType == DataType.CHAR
                    ? BitValues.SetBytes(data, item.BitOffset, item.BitLength, value.Value.Data)
                    : BitValues.SetBits(data, item.BitOffset, item.BitLength, value.Value.RawBits);
                parts.Add($"{item.Subindex}: {value.Value.Description}");
            }
            catch (ArgumentException)
            {
                // item does not fit into the record as described – leave the stored bits
            }
        }

        return parts.Count == 0 ? null : (data, string.Join(", ", parts));
    }

    /// <summary>The test specification's write value for a simple data type, or null if it defines none.</summary>
    internal static (byte[] Data, ulong RawBits, string Description)? TestValue(DeviceParameter v)
    {
        var bytes = Math.Max(1, (v.BitLength + 7) / 8);
        switch (v.DataType)
        {
            case DataType.CHAR:
                var blanks = Enumerable.Repeat((byte)0x20, v.BitLength / 8).ToArray();
                return (blanks, 0, $"{blanks.Length} blanks");

            case DataType.BOOL:
                return ([0x01], 1, "true");

            case DataType.UINT or DataType.INT:
            {
                var signed = v.DataType == DataType.INT;
                long value;
                string description;
                var singleValues = SingleValues(v);
                if (v.Maximum == null && singleValues.Count > 0)
                {
                    value = singleValues[0];
                    var text = v.ValueTexts?.GetValueOrDefault(value.ToString(CultureInfo.InvariantCulture));
                    description = $"first single value {value}{(text != null ? $" \"{text}\"" : "")}";
                }
                else
                {
                    var bits = Math.Clamp(v.BitLength, 1, 64);
                    var typeMax = signed ? (bits >= 64 ? long.MaxValue : (1L << (bits - 1)) - 1)
                        : bits >= 63 ? long.MaxValue : (1L << bits) - 1;
                    var max = long.TryParse(v.Maximum, NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : typeMax;
                    value = max - 1;
                    if (long.TryParse(v.Minimum, NumberStyles.Integer, CultureInfo.InvariantCulture, out var min) && value < min)
                        value = min;
                    description = $"{(v.Maximum != null ? "range" : "type")} maximum {max} − 1 = {value}";
                }

                var raw = v.BitLength >= 64 ? (ulong)value : (ulong)value & ((1UL << v.BitLength) - 1);
                var data = new byte[bytes];
                for (var i = 0; i < bytes; i++) data[bytes - 1 - i] = (byte)(raw >> (8 * i));
                return (data, raw, description);
            }

            case DataType.Float32:
            {
                var max = float.TryParse(v.Maximum, NumberStyles.Float, CultureInfo.InvariantCulture, out var m) ? m : float.MaxValue;
                var value = max - 1f;
                if (float.TryParse(v.Minimum, NumberStyles.Float, CultureInfo.InvariantCulture, out var min) && value < min)
                    value = min;
                var bits = BitConverter.SingleToUInt32Bits(value);
                var data = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(data, bits);
                return (data, bits, $"maximum {max.ToString(CultureInfo.InvariantCulture)} − 1 = {value.ToString(CultureInfo.InvariantCulture)}");
            }

            default:
                return null;
        }
    }

    private static List<long> SingleValues(DeviceParameter v) =>
        (v.Valid ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(s => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) ? x : (long?)null)
        .OfType<long>()
        .ToList();

    private static string Kind(DeviceParameter v) => v.DataType switch
    {
        DataType.Byte => "OctetString / Time / TimeSpan",
        DataType.Array => "ArrayT",
        DataType.Record => "a record without items",
        var t => t.ToString()
    };
}
