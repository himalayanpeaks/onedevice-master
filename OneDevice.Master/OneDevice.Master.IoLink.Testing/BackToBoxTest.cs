using System.Globalization;
using OneDevice.Master.Testing;
using static DeviceDescriptor.Abstract.Definition;

namespace OneDevice.Master.IoLink.Testing;

/// <summary>
///     SDCI_TC_0318 TCD_IODD_PARV_BACKTOBOX – "Test functional behavior of SystemCommand Back-to-box (conditional)"
///     (IO-Link Test Specification 10.032 V1.1.4, 7.4.6, Table 177). Precondition: Data Storage of the master disabled.
///     <para>
///         a) parameters rw, not excludedFromDataStorage, with defaultValue, b) ParamDownloadStart (with block
///         parameterization), c) parameter set 1 (different from the defaults), d) ParamDownloadStore, e) Back-to-box
///         (0x83), f) wait 5 s, g) communication interrupted, h) power cycle (by the user), i) communication back,
///         j) startup sequence, k) DS_UPLOAD_FLAG, l) DeviceID / RevisionID, m) Events "appears", n) DeviceStatus,
///         o) read the parameters.
///     </para>
///     Passed when communication was interrupted and exactly one startup followed, IDs match the IODD, DS_UPLOAD_FLAG is
///     0, an "appears" Event or DeviceStatus 0, and every parameter has its IODD defaultValue. The Device stops
///     communicating until it is power-cycled, so the test needs the user (<see cref="UserAction" />) and is not part
///     of a normal run; the user's settings are written back afterwards. Needs <see cref="IDeviceEventSource" /> and
///     <see cref="IMasterDataStorage" />.
/// </summary>
public sealed class BackToBoxTest : IDeviceTest
{
    /// <summary>How long the test waits for the power cycle.</summary>
    public TimeSpan PowerCycleTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Wait after the SystemCommand (the spec says 5 s).</summary>
    public TimeSpan WaitAfterCommand { get; init; } = TimeSpan.FromSeconds(5);

    public string Id => "SDCI_TC_0318";
    public string Name => "TCD_IODD_PARV_BACKTOBOX";
    public string Purpose => "Test functional behavior of SystemCommand \"Back-to-box\" (conditional)";
    public string Reference => "IO-Link Test Specification 10.032 V1.1.4, 7.4.6, Table 177";
    public bool Writes => true;

    public string? UserAction =>
        "Back-to-box puts the sensor into its delivery state and it STOPS COMMUNICATING until it is power-cycled. " +
        "During the test you will be asked to unplug the sensor from the master for 5 seconds and plug it in again " +
        "(the test waits up to 5 minutes). Your settings are written back afterwards. Run it now?";

    public async Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
        CancellationToken ct = default)
    {
        var started = DateTimeOffset.UtcNow;
        var checks = new CheckList(progress);
        var target = context.Target;

        var s = new SystemCommandSupport(context, checks.Add);
        if (!s.CheckSupported(SystemCommandSupport.BackToBox) || !s.CheckTargetSupports(dataStorage: true))
            return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);

        var userParameters = s.ReadWriteParameters((_, _) => true).Select(p => p.Parameter).ToList();
        var userSettings = await s.StoreQuietlyAsync(userParameters, ct).ConfigureAwait(false);
        s.Info("Your settings", $"{userSettings.Count} Read/Write parameters stored; they are written back after the power cycle.");

        bool? dataStorageWas = null;
        var communicating = true;
        try
        {
            dataStorageWas = await s.DisableMasterDataStorageAsync(ct).ConfigureAwait(false);

            // a)
            var tested = s.ReadWriteParameters((p, items) => !SystemCommandSupport.Excluded(p, items) && SystemCommandSupport.HasDefault(p, items));
            s.Info("a) Parameters", "Read/Write, not excludedFromDataStorage, with defaultValue: " +
                                    (tested.Count == 0 ? "none" : string.Join(", ", tested.Select(p => p.Parameter.Index))));

            // b) / c) / d)
            var block = context.Device.Features?.BlockParameter == true;
            if (block) await s.CommandAsync("b)", SystemCommandSupport.ParamDownloadStart, ct).ConfigureAwait(false);
            else s.Info("b) ParamDownloadStart", "Not sent: the IODD does not indicate block parameterization.");
            foreach (var (p, items) in tested)
                await WriteParameterSet1Async(target, p, items, userSettings.GetValueOrDefault(p.Index), checks.Add, ct).ConfigureAwait(false);
            await s.CommandAsync("d)", SystemCommandSupport.ParamDownloadStore, ct).ConfigureAwait(false);

            // e) / f) / g)
            var cursor = await s.CursorAsync(ct).ConfigureAwait(false);
            var command = await s.CommandAsync("e)", SystemCommandSupport.BackToBox, ct).ConfigureAwait(false);
            if (!command.Success) return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
            s.Info("f) Wait 5 s", "Waiting 5 s after Back-to-box.");
            await Task.Delay(WaitAfterCommand, ct).ConfigureAwait(false);
            var dpp = await target.ReadAsync(DirectParameterPage1.Index, 0, ct).ConfigureAwait(false);
            var afterCommand = (await s.EventsSinceAsync(cursor, ct).ConfigureAwait(false)).Events;
            var lost = afterCommand.Any(e => e.Kind == DeviceEventKind.CommunicationLost) || !dpp.Success;
            communicating = !lost;
            checks.Add(new TestCheck("g) Communication interrupted", TestText.Request(DirectParameterPage1.Index, 0, "Direct Parameter Page 1") + " and getEvents",
                $"DPP1 read: {(dpp.Success ? "answered" : TestText.Failure(dpp))} · {SystemCommandSupport.Describe(afterCommand)}",
                "Communication interrupted (the Device stops after Back-to-box)",
                lost ? TestVerdict.Passed : TestVerdict.Failed, lost ? null : "The Device still communicates after Back-to-box."));

            // h) / i) power cycle
            var cycleCursor = await s.CursorAsync(ct).ConfigureAwait(false);
            s.Info("h) POWER-CYCLE THE SENSOR NOW",
                $"Unplug the sensor cable from the master, wait 5 s, plug it in again. Waiting up to {PowerCycleTimeout.TotalMinutes:0} minutes …");
            var (back, after) = await s.WaitForCommunicationAsync(PowerCycleTimeout, ct, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            communicating = back;
            checks.Add(new TestCheck("i) Communication re-established", TestText.Request(DirectParameterPage1.Index, 0, "Direct Parameter Page 1"),
                back ? $"Answering again after {after.TotalSeconds:0} s" : "No answer", "The Device communicates after the power cycle",
                back ? TestVerdict.Passed : TestVerdict.Failed,
                back ? null : $"No communication within {PowerCycleTimeout.TotalMinutes:0} minutes – was the sensor power-cycled?"));
            if (!back) return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);

            // j) exactly one startup after the power cycle
            var events = (await s.EventsSinceAsync(cycleCursor, ct).ConfigureAwait(false)).Events;
            var startups = events.Count(e => e.Kind == DeviceEventKind.CommunicationStarted);
            checks.Add(new TestCheck("j) Communication startup sequence", "getEvents (agent: master port state)",
                $"{startups} startup(s) · {SystemCommandSupport.Describe(events)}", "Exactly one communication startup sequence",
                startups == 1 ? TestVerdict.Passed : TestVerdict.Failed, startups == 1 ? null : $"{startups} startup sequences."));

            // k) – n)
            await s.ReadDsUploadFlagAsync("k) DS_UPLOAD_FLAG in DataStorageIndex", "DS_UPLOAD_FLAG = 0 (no DS_UPLOAD_REQ)", flag => !flag, ct)
                .ConfigureAwait(false);
            var ids = await s.ReadDpp1Async("l) Read DeviceID / RevisionID <idvalue_b>", "IODD default values", ct).ConfigureAwait(false);
            s.CheckIdsMatchIodd("l) <idvalue_b> matches the IODD", ids);
            var status = await s.ReadDeviceStatusAsync("n) Read DeviceStatus <status_b>", ct).ConfigureAwait(false);
            events = (await s.EventsSinceAsync(cycleCursor, ct).ConfigureAwait(false)).Events;
            s.CheckAppearsOrStatusOk("m) / n) Event \"appears\" or DeviceStatus = 0", events, status);

            // o) parameters = defaultValue
            var values = await s.ReadAllAsync("o) Read <parvalue_b>", tested.Select(p => p.Parameter), ct).ConfigureAwait(false);
            foreach (var (p, items) in tested.Where(t => values.ContainsKey(t.Parameter.Index)))
            {
                var (ok, expected, actual) = SystemCommandSupport.CompareWithDefaults(p, items, values[p.Index]);
                checks.Add(new TestCheck($"<parvalue_b> = defaultValue · Index {p.Index} · {TestText.Describe(p)}", "–",
                    actual, expected, ok ? TestVerdict.Passed : TestVerdict.Failed, ok ? null : "Not the IODD default value."));
            }
        }
        finally
        {
            if (communicating)
            {
                await s.RestoreAsync(userSettings, userParameters).ConfigureAwait(false);
                await s.RestoreMasterDataStorageAsync(dataStorageWas).ConfigureAwait(false);
            }
            else
            {
                s.Info("Settings NOT restored",
                    "The sensor does not communicate, so your settings could not be written back. Power-cycle it and run the test again, or set the parameters on the Parameters tab.");
            }
        }

        return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
    }

    /// <summary>c) Writes valid values that differ from the IODD defaults ("parameter set 1").</summary>
    private static async Task WriteParameterSet1Async(ITestTarget target, DeviceParameter p, List<DeviceParameter> items,
        byte[]? current, Action<TestCheck> add, CancellationToken ct)
    {
        var targets = p.DataType == DataType.Record ? items.Where(i => i.Default != null).ToList() : [p];
        var lengthBytes = Math.Max(1, (p.BitLength + 7) / 8);
        var result = AccessResult.Failed("no value");
        byte[] data = [];
        var description = "";
        for (var k = 0; k < 4; k++)
        {
            data = p.DataType == DataType.Record ? (current is { } c && c.Length == lengthBytes ? (byte[])c.Clone() : new byte[lengthBytes]) : [];
            var parts = new List<string>();
            var position = 0;
            foreach (var t in targets)
            {
                var defaultRaw = DefaultRaw(t);
                var options = IndexConsistencyTest.Candidates(t).Where(x => x != defaultRaw).ToList();
                if (options.Count == 0) continue;
                var raw = options[(k + position++) % options.Count];
                parts.Add($"{(p.DataType == DataType.Record ? $"{t.Subindex}: " : "")}{ParameterValues.Show(t, raw)} (default {t.Default})");
                data = p.DataType == DataType.Record
                    ? BitValues.SetBits(data, t.BitOffset, t.BitLength, raw)
                    : t.DataType == DataType.BOOL ? [(byte)(raw & 1)] : ParameterValues.EncodeInteger(t, unchecked((long)raw)).Data;
            }

            description = string.Join(", ", parts);
            if (data.Length == 0) break;
            result = await target.WriteAsync(p.Index, 0, data, ct).ConfigureAwait(false);
            if (result.Success || !(result.IsduError is 0x8030 or 0x8031 or 0x8032 or 0x8040 or 0x8041)) break;
        }

        add(new TestCheck($"c) Parameter set 1 · Index {p.Index} · {TestText.Describe(p)}",
            TestText.WriteRequest(p.Index, 0, $"{TestText.Short(data)} ({description})"),
            result.Success ? "No error" : TestText.Failure(result), "No error – value different from the factory default",
            result.Success ? TestVerdict.Passed : TestVerdict.Failed,
            result.Success ? null : "No value different from the default was accepted; the reset to defaults cannot be shown for this parameter."));
    }

    private static ulong? DefaultRaw(DeviceParameter v)
    {
        if (v.Default == null) return null;
        if (v.DataType == DataType.BOOL) return v.Default.Trim().ToLowerInvariant() is "true" or "1" ? 1UL : 0UL;
        if (v.DataType == DataType.Float32 && float.TryParse(v.Default, NumberStyles.Float, CultureInfo.InvariantCulture, out var f))
            return ParameterValues.EncodeFloat(f).Raw;
        return long.TryParse(v.Default, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)
            ? ParameterValues.EncodeInteger(v, l).Raw
            : null;
    }
}
