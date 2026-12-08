using System.Globalization;
using DeviceDescriptor.CanOpen;
using static DeviceDescriptor.Abstract.Definition;
using static OneDevice.Master.Testing.CanOpenSupport;

namespace OneDevice.Master.Testing;

/// <summary>
///     Write values outside the limits of the device description and expect the device to refuse them with "value out
///     of range": one test case for both protocols, on the flat parameter model. Each protocol keeps its own id and
///     error codes. Every parameter written is stored first and written back in a <c>finally</c> block, also when the
///     run is cancelled; index 0 (IO-Link Direct Parameter Page 1) is never written.
///     <para>
///         IO-Link: OD_TC_NEG_LIMITS – negative write test of OneDevice (not a test case of the IO-Link Test
///         Specification). Writes values the IODD does not permit to every Read/Write parameter and expects the ISDU
///         ErrorTypes of the IO-Link Interface Specification (Annex C): above the IODD maximum → 0x8031 or 0x8030;
///         below the minimum → 0x8032 or 0x8030; a value that is none of the IODD's single values → 0x8030; a string
///         longer than its fixedLength → 0x8033, as in SDCI_TC_0123 / SDCI_TC_0142. Every tested parameter is read back
///         afterwards to show it is unchanged.
///     </para>
///     <para>
///         CANopen: CANOPEN_TC_RANGE – writes below LowLimit / above HighLimit are refused with SDO abort 0x06090032 /
///         0x06090031 (or 0x06090030). Only integer objects outside the communication profile, and not node-ID, bit
///         rate or LSS settings.
///     </para>
/// </summary>
public sealed class OutOfRangeWriteTest : IDeviceTest
{
    private const int OutOfRange = 0x8030, AboveLimit = 0x8031, BelowLimit = 0x8032, LengthOverrun = 0x8033;
    private static readonly int[] Excluded = [0x0000];

    private const string IoLinkReference =
        "OneDevice negative test – ErrorTypes per IO-Link Interface Spec Annex C (0x8030–0x8033); not part of Test Spec 10.032";

    private const string CanOpenReference =
        $"{Cia301}, SDO abort codes 0x06090031 / 0x06090032; CiA 306 LowLimit / HighLimit";

    private readonly bool _canOpen;

    /// <param name="protocol">One of <see cref="TestProtocols" />: which protocol's case this instance is.</param>
    public OutOfRangeWriteTest(string protocol)
    {
        if (protocol is not (TestProtocols.IoLink or TestProtocols.CanOpen))
            throw new ArgumentException($"Unknown protocol '{protocol}'", nameof(protocol));
        _canOpen = protocol == TestProtocols.CanOpen;
    }

    public string Id => _canOpen ? "CANOPEN_TC_RANGE" : "OD_TC_NEG_LIMITS";
    public string Name => _canOpen ? "CANOPEN_WRITE_OUT_OF_RANGE" : "Write out-of-limit values and over-long strings";

    public string Purpose => _canOpen
        ? "Values below LowLimit or above HighLimit are refused (value too low / too high)"
        : "Device rejects values outside the IODD limits with the matching ErrorType (negative test)";

    /// <summary>The protocol's own reference, then the same case of the other protocol.</summary>
    public string Reference => _canOpen
        ? $"{CanOpenReference}; IO-Link counterpart OD_TC_NEG_LIMITS ({IoLinkReference})"
        : $"{IoLinkReference}; CANopen counterpart CANOPEN_TC_RANGE ({CanOpenReference})";

    public bool Writes => true;
    public bool AppliesTo(DeviceModel device) => device.IsCanOpen == _canOpen;

    public Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
        CancellationToken ct = default) =>
        _canOpen ? RunCanOpenAsync(context, progress, ct) : RunIoLinkAsync(context, progress, ct);

    // ---------------------------------------------------------------- CANopen (CANOPEN_TC_RANGE)

    private async Task<TestCaseResult> RunCanOpenAsync(TestContext context, IProgress<TestCheck>? progress,
        CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var checks = new CheckList(progress);
        var limited = Entries(context.Device)
            .Where(e => IsSafeToProbeWithWrites(e) && Type(e).IsInteger() && (e.Minimum != null || e.Maximum != null))
            .ToList();
        if (limited.Count == 0)
        {
            checks.Add(new TestCheck("Objects with limits", "(EDS only)", "–", "rw integer objects with LowLimit / HighLimit",
                TestVerdict.Skipped, "The EDS gives no limits for writable objects outside the communication profile."));
            return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
        }

        var stored = new List<(DeviceParameter Entry, byte[] Content)>();
        try
        {
            // store every object that is going to be written
            var probes = new List<(DeviceParameter Entry, string? Low, string? High)>();
            foreach (var e in limited)
            {
                ct.ThrowIfCancellationRequested();
                var original = await context.Target.ReadAsync(e.Index, e.Subindex, ct).ConfigureAwait(false);
                if (!original.Success)
                {
                    checks.Add(new TestCheck($"Range {What(e)}", Upload(e.Index, e.Subindex), Answer(original), "Readable",
                        TestVerdict.Skipped, "Not readable, so a wrong write could not be undone: not tested."));
                    continue;
                }

                var low = Beyond(e, e.Minimum, -1);
                var high = Beyond(e, e.Maximum, +1);
                if (low == null && high == null) continue; // nothing outside the limits can be encoded: not written
                stored.Add((e, original.Data));
                checks.Add(Backup(e, original.Data));
                probes.Add((e, low, high));
            }

            // write values beyond the limits
            foreach (var (e, low, high) in probes)
            {
                ct.ThrowIfCancellationRequested();
                if (low != null)
                    await ProbeAsync(context, checks, e, low, "below LowLimit", [ValueTooLow, InvalidValue], ct).ConfigureAwait(false);
                if (high != null)
                    await ProbeAsync(context, checks, e, high, "above HighLimit", [ValueTooHigh, InvalidValue], ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await RestoreAllAsync(context.Target, stored, checks).ConfigureAwait(false);
        }

        return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
    }

    // The limit moved by one, when that is still a value of the data type.
    private static string? Beyond(DeviceParameter e, string? limit, int step)
    {
        if (limit == null || !decimal.TryParse(limit, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return null;
        var candidate = (value + step).ToString(CultureInfo.InvariantCulture);
        return CanOpenValueCodec.TryEncode(Type(e), candidate, out var data, out _) &&
               CanOpenValueCodec.TryDecode(Type(e), data, out var back) && back == candidate
            ? candidate
            : null;
    }

    private static async Task ProbeAsync(TestContext context, CheckList checks, DeviceParameter e, string value,
        string where, uint[] expected, CancellationToken ct)
    {
        CanOpenValueCodec.TryEncode(Type(e), value, out var data, out _);
        var write = await context.Target.WriteAsync(e.Index, e.Subindex, data, ct).ConfigureAwait(false);
        var refused = !write.Success && AbortCode(write) is { } code && expected.Contains(code);
        var detail = write.Success
            ? "The node accepted it. The stored value is written back at the end."
            : $"Refused, but with abort {Abort(AbortCode(write) ?? 0)} instead of {string.Join(" / ", expected.Select(Abort))}.";
        checks.Add($"Write {value} ({where}) to {What(e)}", Download(e.Index, e.Subindex, data), Answer(write),
            $"Abort {string.Join(" or ", expected.Select(Abort))}", refused, detail);
    }

    // ---------------------------------------------------------------- IO-Link (OD_TC_NEG_LIMITS)

    /// <summary>One invalid value for a parameter (or record item).</summary>
    private sealed record Case(string Label, byte[] Data, ulong Raw, string Description, int[] Expected, string ExpectedText);

    private async Task<TestCaseResult> RunIoLinkAsync(TestContext context, IProgress<TestCheck>? progress,
        CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var checks = new CheckList(progress);
        var parameters = ParameterValues.WritableParameters(context.Device);
        if (parameters.Count == 0)
            return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks,
                "The IODD defines no parameters with Read/Write access.");

        var target = context.Target;
        var backups = new List<(DeviceParameter Parameter, byte[] Content)>();
        try
        {
            // store every parameter to be tested
            foreach (var (parameter, _) in parameters)
            {
                ct.ThrowIfCancellationRequested();
                var label = $"Backup · Index {parameter.Index} · {TestText.Describe(parameter)}";
                if (Excluded.Contains(parameter.Index))
                {
                    checks.Add(new TestCheck(label, "– (not accessed)", "–", "–", TestVerdict.Skipped,
                        "Direct Parameter Page 1 is not written: it holds the master's communication settings."));
                    continue;
                }

                var read = await target.ReadAsync(parameter.Index, 0, ct).ConfigureAwait(false);
                if (!read.Success)
                {
                    checks.Add(new TestCheck(label, TestText.Request(parameter.Index, 0, parameter.Name), TestText.Failure(read),
                        "Current content", TestVerdict.Skipped, "Could not be stored, so it is not written."));
                    continue;
                }

                backups.Add((parameter, read.Data));
                checks.Add(new TestCheck(label, TestText.Request(parameter.Index, 0, $"store content of {parameter.Name}"),
                    "No error · " + TestText.Short(read.Data), "Current content", TestVerdict.Passed,
                    "Stored; written back at the end."));
            }

            // write invalid values
            var written = new List<(DeviceParameter Parameter, byte[] Content)>();
            foreach (var (parameter, content) in backups)
            {
                var items = parameters.First(p => p.Parameter.Index == parameter.Index).Items;
                var targets = parameter.DataType == DataType.Record ? items : [parameter];
                var any = false;
                foreach (var item in targets)
                {
                    var where = parameter.DataType == DataType.Record ? $"{parameter.Index}.{item.Subindex}" : $"{parameter.Index}";
                    var (cases, skip) = Cases(item);
                    if (skip != null)
                    {
                        checks.Add(new TestCheck($"Index {where} · {TestText.Describe(item)}", "– (not written)", "–", "–",
                            TestVerdict.Skipped, skip));
                        continue;
                    }

                    foreach (var c in cases)
                    {
                        ct.ThrowIfCancellationRequested();
                        var label = $"{c.Label} · Index {where} · {TestText.Describe(item)}";
                        if (c.Data.Length == 0)
                        {
                            checks.Add(new TestCheck(label, "– (not written)", "–", "–", TestVerdict.Skipped, c.Description));
                            continue;
                        }

                        int subindex;
                        byte[] data;
                        string how;
                        if (parameter.DataType != DataType.Record || parameter.SubindexSupported)
                        {
                            subindex = item.Subindex;
                            data = c.Data;
                            how = c.Description;
                        }
                        else if (item.DataType == DataType.CHAR)
                        {
                            checks.Add(new TestCheck(label, "– (not written)", "–", c.ExpectedText, TestVerdict.Skipped,
                                "Record without subindex access: an over-long item cannot be written on its own."));
                            continue;
                        }
                        else
                        {
                            // no subindex access: the whole record with only this item invalid
                            subindex = 0;
                            data = BitValues.SetBits(content, item.BitOffset, item.BitLength, c.Raw);
                            how = $"whole record, item {item.Subindex} = {c.Description}";
                        }

                        var result = await target.WriteAsync(parameter.Index, subindex, data, ct).ConfigureAwait(false);
                        any = true;
                        checks.Add(Evaluate(label, TestText.WriteRequest(parameter.Index, subindex, $"{TestText.Short(data)} ({how})"),
                            result, c));
                    }
                }

                if (any) written.Add((parameter, content));
            }

            // the rejected writes must not have changed anything
            foreach (var (parameter, content) in written)
            {
                ct.ThrowIfCancellationRequested();
                var label = $"Unchanged · Index {parameter.Index} · {TestText.Describe(parameter)}";
                var sent = TestText.Request(parameter.Index, 0, parameter.Name);
                var expected = $"Stored content: {TestText.Short(content)}";
                var read = await target.ReadAsync(parameter.Index, 0, ct).ConfigureAwait(false);
                checks.Add(!read.Success
                    ? new TestCheck(label, sent, TestText.Failure(read), expected, TestVerdict.Failed, "Could not be read back.")
                    : read.Data.AsSpan().SequenceEqual(content)
                        ? new TestCheck(label, sent, "No error · " + TestText.Short(read.Data), expected, TestVerdict.Passed)
                        : new TestCheck(label, sent, "No error · " + TestText.Short(read.Data), expected, TestVerdict.Failed,
                            "The value changed: the Device accepted at least one invalid value."));
            }
        }
        finally
        {
            foreach (var (parameter, content) in backups)
            {
                var label = $"Restore · Index {parameter.Index} · {TestText.Describe(parameter)}";
                var sent = TestText.WriteRequest(parameter.Index, 0, $"{TestText.Short(content)} (stored content)");
                AccessResult result;
                try
                {
                    result = await target.WriteAsync(parameter.Index, 0, content, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    result = AccessResult.Failed(ex.Message);
                }

                checks.Add(result.Success
                    ? new TestCheck(label, sent, "No error", "No error – original content restored", TestVerdict.Passed)
                    : new TestCheck(label, sent, TestText.Failure(result), "No error – original content restored",
                        TestVerdict.Failed, "The original content could NOT be restored. Check this parameter on the sensor."));
            }
        }

        return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
    }

    private static TestCheck Evaluate(string label, string sent, AccessResult r, Case c)
    {
        if (r.Success)
            return new TestCheck(label, sent, "No error", c.ExpectedText, TestVerdict.Failed,
                "The Device accepted a value outside the IODD limits.");
        var received = TestText.Failure(r);
        return c.Expected.Contains(r.IsduError)
            ? new TestCheck(label, sent, received, c.ExpectedText, TestVerdict.Passed)
            : new TestCheck(label, sent, received, c.ExpectedText, TestVerdict.Failed,
                r.IsduError != 0
                    ? $"ErrorType 0x{r.IsduError:X4} does not describe this violation."
                    : "The write failed without an ISDU error from the Device.");
    }

    /// <summary>Invalid values for a parameter (a case without data is skipped, its reason in Description).</summary>
    private static (List<Case> Cases, string? Skip) Cases(DeviceParameter v)
    {
        var cases = new List<Case>();
        switch (v.DataType)
        {
            case DataType.CHAR:
            {
                var fixedLength = v.BitLength / 8;
                if (fixedLength <= 0) return (cases, "The IODD defines no fixedLength.");
                var text = ParameterValues.RandomText(fixedLength + 1);
                cases.Add(new Case("Too long", text, 0, $"{text.Length} characters, fixedLength {fixedLength}",
                    [LengthOverrun], "ErrorType 0x8033 (Parameter length overrun)"));
                return (cases, null);
            }

            case DataType.UINT or DataType.INT:
            {
                var (typeMin, typeMax) = ParameterValues.TypeLimits(v);
                var (min, max) = ParameterValues.IntegerRange(v);
                var singles = ParameterValues.SingleValues(v);
                if (max != null)
                {
                    if (max.Value < typeMax)
                    {
                        var (data, raw) = ParameterValues.EncodeInteger(v, max.Value + 1);
                        cases.Add(new Case("Above max", data, raw, $"maximum {max} + 1 = {max + 1}", [AboveLimit, OutOfRange],
                            "ErrorType 0x8031 (above limit) or 0x8030 (out of range)"));
                    }
                    else cases.Add(SkipCase("Above max", $"The IODD maximum {max} is the largest value of the data type."));
                }

                if (min != null)
                {
                    if (min.Value > typeMin)
                    {
                        var (data, raw) = ParameterValues.EncodeInteger(v, min.Value - 1);
                        cases.Add(new Case("Below min", data, raw, $"minimum {min} − 1 = {min - 1}", [BelowLimit, OutOfRange],
                            "ErrorType 0x8032 (below limit) or 0x8030 (out of range)"));
                    }
                    else cases.Add(SkipCase("Below min", $"The IODD minimum {min} is the smallest value of the data type."));
                }

                if (min == null && max == null)
                {
                    if (singles.Count == 0) return (cases, "The IODD defines no range and no single values for this parameter.");
                    long? invalid = null;
                    for (var candidate = singles.Max() + 1; candidate <= typeMax && invalid == null; candidate++)
                        if (!singles.Contains(candidate)) invalid = candidate;
                    for (var candidate = Math.Max(typeMin, 0); invalid == null && candidate <= typeMax && candidate < singles.Max(); candidate++)
                        if (!singles.Contains(candidate)) invalid = candidate;
                    if (invalid == null) return (cases, "Every value of the data type is a single value of the IODD.");
                    var (data, raw) = ParameterValues.EncodeInteger(v, invalid.Value);
                    cases.Add(new Case("Not a single value", data, raw,
                        $"{invalid} – IODD single values: {string.Join(", ", singles)}", [OutOfRange], "ErrorType 0x8030 (out of range)"));
                }

                return (cases, null);
            }

            case DataType.Float32:
            {
                var (min, max) = ParameterValues.FloatRange(v);
                if (max == null && min == null) return (cases, "The IODD defines no range for this parameter.");
                if (max is { } mx && mx < float.MaxValue)
                {
                    var above = mx + 1f > mx ? mx + 1f : MathF.BitIncrement(mx);
                    var (data, raw) = ParameterValues.EncodeFloat(above);
                    cases.Add(new Case("Above max", data, raw, $"maximum {ParameterValues.Text(mx)} → {ParameterValues.Text(above)}",
                        [AboveLimit, OutOfRange], "ErrorType 0x8031 (above limit) or 0x8030 (out of range)"));
                }

                if (min is { } mn && mn > float.MinValue)
                {
                    var below = mn - 1f < mn ? mn - 1f : MathF.BitDecrement(mn);
                    var (data, raw) = ParameterValues.EncodeFloat(below);
                    cases.Add(new Case("Below min", data, raw, $"minimum {ParameterValues.Text(mn)} → {ParameterValues.Text(below)}",
                        [BelowLimit, OutOfRange], "ErrorType 0x8032 (below limit) or 0x8030 (out of range)"));
                }

                return cases.Count == 0 ? (cases, "No value outside the IODD range can be encoded.") : (cases, null);
            }

            case DataType.BOOL:
                return (cases, "BooleanT has no value outside its range.");

            default:
                return (cases, $"No invalid value is defined for {v.DataType}.");
        }
    }

    private static Case SkipCase(string label, string reason) => new(label, [], 0, reason, [], "");
}
