using OneDevice.Master.Testing;
using static DeviceDescriptor.Abstract.Definition;

namespace OneDevice.Master.IoLink.Testing;

/// <summary>
///     SDCI_TC_0157 TCD_IODD_PARV_INDEXCONSISTENT – "Test the consistency between Indices and Subindices for IODD
///     parameters" (IO-Link Test Specification 10.032 V1.1.4, 7.3.5, Table 172).
///     <para>
///         For every non-dynamic RecordT with Read/Write access and subindexAccessSupported = true, and every item n:
///         a) find a valid value1 for subindex 0, b) write it, c) read subindex 0 → value2, d) value3 = item n of value1,
///         e) read subindex n → value4, f) find a valid value5 ≠ value3, g) write it to subindex n, h) read subindex 0 →
///         value6, i) value7 = item n of value6, j) read subindex n → value8.
///     </para>
///     Passed when value1 = value2, value3 = value4, value5 = value7 and value5 = value8.
///     <para>
///         The spec takes value1 / value5 from manufacturer "parameter sets" (6.7.1.1). Here they are taken from the
///         IODD: other single values, or range minimum / maximum / middle, always different from the current value.
///         If the Device rejects a candidate as invalid (0x8030–0x8032, 0x8040, 0x8041) the next one is tried. Every
///         record is stored first and written back at the end.
///     </para>
/// </summary>
public sealed class IndexConsistencyTest : IDeviceTest
{
    private static readonly int[] InvalidValue = [0x8030, 0x8031, 0x8032, 0x8040, 0x8041];
    private const int Attempts = 4;

    public string Id => "SDCI_TC_0157";
    public string Name => "TCD_IODD_PARV_INDEXCONSISTENT";
    public string Purpose => "Test the consistency between Indices and Subindices for IODD parameters";
    public string Reference => "IO-Link Test Specification 10.032 V1.1.4, 7.3.5, Table 172";
    public bool Writes => true;

    public async Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
        CancellationToken ct = default)
    {
        var started = DateTimeOffset.UtcNow;
        var checks = new CheckList(progress);
        var target = context.Target;

        var records = ParameterValues.WritableParameters(context.Device)
            .Where(p => p.Parameter.DataType == DataType.Record && p.Parameter.SubindexSupported && !p.Parameter.Dynamic
                        && p.Parameter.Index != 0)
            .ToList();
        if (records.Count == 0)
        {
            checks.Add(new TestCheck("Records with subindex access", "–", "–", "–", TestVerdict.Skipped,
                "Not applicable: the IODD has no non-dynamic Read/Write record with subindexAccessSupported = true."));
            return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
        }

        var backups = new List<(DeviceParameter Record, byte[] Content)>();
        try
        {
            foreach (var (record, items) in records)
            {
                ct.ThrowIfCancellationRequested();
                var where = $"Index {record.Index} · {TestText.Describe(record)}";
                var stored = await target.ReadAsync(record.Index, 0, ct).ConfigureAwait(false);
                if (!stored.Success)
                {
                    checks.Add(new TestCheck($"Backup · {where}", TestText.Request(record.Index, 0, record.Name), TestText.Failure(stored),
                        "Current content", TestVerdict.Failed, "The record could not be read, so it is not tested."));
                    continue;
                }

                backups.Add((record, stored.Data));
                checks.Add(new TestCheck($"Backup · {where}", TestText.Request(record.Index, 0, $"store content of {record.Name}"),
                    "No error · " + TestText.Short(stored.Data), "Current content", TestVerdict.Passed, "Stored; written back at the end."));

                foreach (var item in items.Where(IsTestable))
                    await TestItem(target, record, items, item, stored.Data, checks.Add, ct).ConfigureAwait(false);
                foreach (var item in items.Where(i => !IsTestable(i)))
                    checks.Add(new TestCheck($"Index {record.Index}.{item.Subindex} · {TestText.Describe(item)}", "–", "–", "–",
                        TestVerdict.Skipped, $"No valid value can be chosen for {item.DataType} items."));
            }
        }
        finally
        {
            foreach (var (record, content) in backups)
            {
                AccessResult result;
                try
                {
                    result = await target.WriteAsync(record.Index, 0, content, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    result = AccessResult.Failed(ex.Message);
                }

                checks.Add(new TestCheck($"Restore · Index {record.Index} · {TestText.Describe(record)}",
                    TestText.WriteRequest(record.Index, 0, $"{TestText.Short(content)} (stored content)"),
                    result.Success ? "No error" : TestText.Failure(result), "No error – original content restored",
                    result.Success ? TestVerdict.Passed : TestVerdict.Failed,
                    result.Success ? null : "The original content could NOT be restored. Check this parameter on the sensor."));
            }
        }

        return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
    }

    /// <summary>Steps a) – j) for item n of a record.</summary>
    private static async Task TestItem(ITestTarget target, DeviceParameter record, List<DeviceParameter> items,
        DeviceParameter item, byte[] current, Action<TestCheck> add, CancellationToken ct)
    {
        var n = item.Subindex;
        var label = $"Index {record.Index}.{n} · {TestText.Describe(item)}";

        // a) / b) a valid value1 for subindex 0, different from the current content in every item
        byte[]? value1 = null;
        byte[] candidate = [];
        var write = AccessResult.Failed("not written");
        var description = "";
        for (var k = 0; k < Attempts && value1 == null; k++)
        {
            candidate = (byte[])current.Clone();
            var parts = new List<string>();
            var position = 0;
            foreach (var other in items.Where(IsTestable))
            {
                var currentRaw = Raw(other, current);
                var options = Candidates(other).Where(c => c != currentRaw).ToList();
                if (options.Count == 0) continue;
                // shifted per item, so each attempt is a different combination (e.g. SP1 > SP2 rules)
                var raw = options[(k + position++) % options.Count];
                candidate = Place(candidate, other, raw);
                parts.Add($"{other.Subindex}: {ParameterValues.Show(other, raw)}");
            }

            description = string.Join(", ", parts);
            write = await target.WriteAsync(record.Index, 0, candidate, ct).ConfigureAwait(false);
            if (write.Success) value1 = candidate;
            else if (!InvalidValue.Contains(write.IsduError)) break;
        }

        add(new TestCheck($"b) Write value1 · {label}",
            TestText.WriteRequest(record.Index, 0, $"{TestText.Short(value1 ?? candidate)} (value1 – {description})"),
            write.Success ? "No error" : TestText.Failure(write), "No error – value1 accepted",
            value1 != null ? TestVerdict.Passed : TestVerdict.Failed,
            value1 != null ? null : "No valid value1 was accepted by the Device; steps c) – j) not possible."));
        if (value1 == null) return;

        // c) value2 = subindex 0 must equal value1
        var read0 = await target.ReadAsync(record.Index, 0, ct).ConfigureAwait(false);
        add(Compare($"c) value2 = value1 · {label}", TestText.Request(record.Index, 0, "value2"), read0,
            $"value1: {TestText.Short(value1)}", read0.Success && read0.Data.AsSpan().SequenceEqual(value1)));

        // d) / e) value3 = item n of value1, value4 = subindex n
        var value3 = Raw(item, value1);
        var readN = await target.ReadAsync(record.Index, n, ct).ConfigureAwait(false);
        add(CompareItem($"e) value4 = value3 · {label}", TestText.Request(record.Index, n, $"value4 ({item.Name})"), readN, item,
            value3, "value3 (item of value1)"));

        // f) / g) valid value5 ≠ value3, written to subindex n
        ulong? value5 = null;
        var writeN = AccessResult.Failed("not written");
        byte[] sent = [];
        foreach (var raw in Candidates(item).Where(c => c != value3).Take(Attempts))
        {
            sent = Encode(item, raw);
            writeN = await target.WriteAsync(record.Index, n, sent, ct).ConfigureAwait(false);
            if (writeN.Success)
            {
                value5 = raw;
                break;
            }

            if (!InvalidValue.Contains(writeN.IsduError)) break;
        }

        add(new TestCheck($"g) Write value5 · {label}",
            TestText.WriteRequest(record.Index, n,
                $"{TestText.Short(sent)} (value5 = {(value5 != null ? ParameterValues.Show(item, value5.Value) : "–")}, value3 = {ParameterValues.Show(item, value3)})"),
            writeN.Success ? "No error" : TestText.Failure(writeN), "No error – value5 accepted",
            value5 != null ? TestVerdict.Passed : TestVerdict.Failed,
            value5 != null ? null : "No valid value5 different from value3 was accepted; steps h) – j) not possible."));
        if (value5 == null) return;

        // h) / i) value7 = item n of subindex 0 must equal value5
        var read6 = await target.ReadAsync(record.Index, 0, ct).ConfigureAwait(false);
        var expected5 = $"value5 = {ParameterValues.Show(item, value5.Value)}";
        if (!read6.Success)
            add(new TestCheck($"i) value7 = value5 · {label}", TestText.Request(record.Index, 0, "value6"), TestText.Failure(read6),
                expected5, TestVerdict.Failed, "Subindex 0 could not be read."));
        else
        {
            var value7 = Raw(item, read6.Data);
            add(new TestCheck($"i) value7 = value5 · {label}", TestText.Request(record.Index, 0, "value6"),
                $"No error · {TestText.Short(read6.Data)} → item {n} = {ParameterValues.Show(item, value7)}", expected5,
                value7 == value5 ? TestVerdict.Passed : TestVerdict.Failed,
                value7 == value5 ? null : "Writing subindex n is not reflected in subindex 0."));
        }

        // j) value8 = subindex n must equal value5
        var read8 = await target.ReadAsync(record.Index, n, ct).ConfigureAwait(false);
        add(CompareItem($"j) value8 = value5 · {label}", TestText.Request(record.Index, n, $"value8 ({item.Name})"), read8, item,
            value5.Value, "value5"));
    }

    private static TestCheck Compare(string label, string sent, AccessResult r, string expected, bool equal) =>
        !r.Success
            ? new TestCheck(label, sent, TestText.Failure(r), expected, TestVerdict.Failed, "The read failed.")
            : new TestCheck(label, sent, "No error · " + TestText.Short(r.Data), expected,
                equal ? TestVerdict.Passed : TestVerdict.Failed, equal ? null : "The values differ.");

    private static TestCheck CompareItem(string label, string sent, AccessResult r, DeviceParameter item, ulong expected,
        string what)
    {
        var expectedText = $"{what} = {ParameterValues.Show(item, expected)}";
        if (!r.Success) return new TestCheck(label, sent, TestText.Failure(r), expectedText, TestVerdict.Failed, "The read failed.");
        var actual = ParameterValues.RawFromBytes(r.Data, item.BitLength);
        var equal = actual == expected;
        return new TestCheck(label, sent, $"No error · {TestText.Short(r.Data)} → {ParameterValues.Show(item, actual)}", expectedText,
            equal ? TestVerdict.Passed : TestVerdict.Failed, equal ? null : "The values differ.");
    }

    // ---- item values ----

    private static bool IsTestable(DeviceParameter v) =>
        v.DataType is DataType.UINT or DataType.INT or DataType.BOOL or DataType.Float32 && v.BitLength is > 0 and <= 64;

    /// <summary>Valid values of an item from the IODD (raw bits), in the order they are tried.</summary>
    internal static List<ulong> Candidates(DeviceParameter v)
    {
        var values = new List<ulong>();
        switch (v.DataType)
        {
            case DataType.BOOL:
                values.AddRange([0, 1]);
                break;
            case DataType.Float32:
            {
                var (min, max) = ParameterValues.FloatRange(v);
                float lo = min ?? 0f, hi = max ?? 1f;
                foreach (var f in new[] { lo, hi, (lo + hi) / 2 }.Distinct())
                    values.Add(ParameterValues.EncodeFloat(f).Raw);
                break;
            }
            default:
            {
                var (min, max) = ParameterValues.IntegerRange(v);
                var singles = ParameterValues.SingleValues(v);
                var (typeMin, typeMax) = ParameterValues.TypeLimits(v);
                var list = new List<long>();
                if (min != null || max != null)
                {
                    long lo = min ?? typeMin, hi = max ?? typeMax;
                    list.AddRange([lo, hi, lo + (hi - lo) / 2]);
                }

                list.AddRange(singles);
                if (list.Count == 0) list.AddRange([0, 1, Math.Min(typeMax, 100)]);
                values.AddRange(list.Distinct().Select(x => ParameterValues.EncodeInteger(v, x).Raw));
                break;
            }
        }

        return values.Distinct().ToList();
    }

    private static ulong Raw(DeviceParameter item, byte[] record) =>
        ParameterValues.ExtractBits(record, item.BitOffset, item.BitLength);

    private static byte[] Place(byte[] record, DeviceParameter item, ulong raw) =>
        BitValues.SetBits(record, item.BitOffset, item.BitLength, raw);

    /// <summary>The item written on its own via its subindex (octets, big endian).</summary>
    private static byte[] Encode(DeviceParameter item, ulong raw)
    {
        if (item.DataType == DataType.BOOL) return [(byte)(raw & 1)];
        var bytes = Math.Max(1, (item.BitLength + 7) / 8);
        var data = new byte[bytes];
        for (var i = 0; i < bytes; i++) data[bytes - 1 - i] = (byte)(raw >> (8 * i));
        return data;
    }
}
