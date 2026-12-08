using System.Globalization;
using System.Text;
using OneDevice.Master.Testing;
using static DeviceDescriptor.Abstract.Definition;

namespace OneDevice.Master.IoLink.Testing;

/// <summary>
///     Building blocks of the SystemCommand tests (Device reset, Application reset, Restore factory settings,
///     Back-to-box): sending the command, following the port's events (IO-Link Events, communication lost / started),
///     Data Storage, and comparing parameters with each other or with IODD default values. Moved from the Portal; the
///     device is reached only through <see cref="ITestTarget" /> and its optional <see cref="IDeviceEventSource" /> and
///     <see cref="IMasterDataStorage" />.
/// </summary>
internal sealed class SystemCommandSupport(TestContext context, Action<TestCheck> add)
{
    public const int SystemCommandIndex = 0x0002;
    public const int DataStorageIndex = 0x0003;
    public const int DeviceStatusIndex = 0x0024;
    public const int DeviceReset = 0x80, ApplicationReset = 0x81, RestoreFactorySettings = 0x82, BackToBox = 0x83;
    public const int ParamDownloadStart = 0x03, ParamDownloadStore = 0x05;

    public TestContext Context => context;
    private ITestTarget Target => context.Target;
    private DeviceModel Device => context.Device;

    public static string CommandName(int code) => code switch
    {
        DeviceReset => "Device reset",
        ApplicationReset => "Application reset",
        RestoreFactorySettings => "Restore factory settings",
        BackToBox => "Back-to-box",
        ParamDownloadStart => "ParamDownloadStart",
        0x04 => "ParamDownloadEnd",
        ParamDownloadStore => "ParamDownloadStore",
        _ => $"0x{code:X2}"
    };

    // ---- applicability ----

    /// <summary>A skipped row and false when the Device does not support the command (test not applicable).</summary>
    public bool CheckSupported(int command)
    {
        if (Device.SupportsSystemCommand(command)) return true;
        var supported = Device.SystemCommands is { Count: > 0 } list
            ? string.Join(", ", list.Select(c => $"{c} (0x{c:X2})"))
            : "none";
        add(new TestCheck($"SystemCommand \"{CommandName(command)}\"", "–", "–",
            $"IODD V_SystemCommand contains {command} (0x{command:X2})", TestVerdict.Skipped,
            $"Not applicable: the IODD does not indicate \"{CommandName(command)}\". Supported SystemCommands: {supported}."));
        return false;
    }

    /// <summary>
    ///     A skipped row and false when the master adapter cannot report port events (or switch the master's Data
    ///     Storage): the test cannot be judged through it.
    /// </summary>
    public bool CheckTargetSupports(bool dataStorage)
    {
        var missing = new List<string>();
        if (Target is not IDeviceEventSource) missing.Add("port events (IDeviceEventSource)");
        if (dataStorage && Target is not IMasterDataStorage) missing.Add("the master's Data Storage (IMasterDataStorage)");
        if (missing.Count == 0) return true;
        add(new TestCheck("Master", "–", "–", "Port events" + (dataStorage ? " and Data Storage" : "") + " of the master",
            TestVerdict.Skipped, $"Not applicable through this master adapter: it does not report {string.Join(" or ", missing)}."));
        return false;
    }

    // ---- commands ----

    public async Task<AccessResult> CommandAsync(string step, int code, CancellationToken ct)
    {
        var result = await Target.WriteAsync(SystemCommandIndex, 0, [(byte)code], ct).ConfigureAwait(false);
        add(new TestCheck($"{step} SystemCommand \"{CommandName(code)}\"",
            TestText.WriteRequest(SystemCommandIndex, 0, $"{code:X2} ({CommandName(code)}, {code})"),
            result.Success ? "No error" : TestText.Failure(result), "No error (command accepted)",
            result.Success ? TestVerdict.Passed : TestVerdict.Failed,
            result.Success ? null : "The Device did not accept the SystemCommand."));
        return result;
    }

    // ---- events ----

    /// <summary>Last event number of the port; later events are read with <see cref="EventsSinceAsync" />.</summary>
    public async Task<long> CursorAsync(CancellationToken ct)
    {
        var r = await EventsSinceAsync(long.MaxValue, ct).ConfigureAwait(false);
        return r.Success ? r.LastSequence : 0;
    }

    public async Task<DeviceEvents> EventsSinceAsync(long cursor, CancellationToken ct) =>
        Target is IDeviceEventSource events
            ? await events.EventsAfterAsync(cursor, ct).ConfigureAwait(false)
            : DeviceEvents.Failed("The master adapter does not report port events.");

    public static string Describe(IEnumerable<DeviceEvent> events)
    {
        var list = events.Select(e => e.Describe()).ToList();
        return list.Count == 0 ? "no events" : string.Join("; ", list);
    }

    /// <summary>Waits until the Device answers ISDU requests again (communication re-established).</summary>
    public async Task<(bool Ok, TimeSpan After)> WaitForCommunicationAsync(TimeSpan timeout, CancellationToken ct,
        TimeSpan? interval = null)
    {
        var started = DateTimeOffset.UtcNow;
        while (DateTimeOffset.UtcNow - started < timeout)
        {
            var r = await Target.ReadAsync(DirectParameterPage1.Index, 0, ct).ConfigureAwait(false);
            if (r.Success) return (true, DateTimeOffset.UtcNow - started);
            await Task.Delay(interval ?? TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }

        return (false, DateTimeOffset.UtcNow - started);
    }

    // ---- identification ----

    public async Task<DirectParameterPage1?> ReadDpp1Async(string step, string expected, CancellationToken ct)
    {
        var r = await Target.ReadAsync(DirectParameterPage1.Index, 0, ct).ConfigureAwait(false);
        var (page, problem) = DirectParameterPage1.From(r);
        add(page == null
            ? new TestCheck(step, TestText.Request(DirectParameterPage1.Index, 0, "Direct Parameter Page 1"), problem!, expected,
                TestVerdict.Failed, "DeviceID / RevisionID could not be read.")
            : new TestCheck(step, TestText.Request(DirectParameterPage1.Index, 0, "Direct Parameter Page 1"),
                $"No error · DeviceID {page.DeviceId} (0x{page.DeviceId:X6}), RevisionID 0x{page.RevisionIdRaw:X2} (V{page.RevisionMajor}.{page.RevisionMinor})",
                expected, TestVerdict.Passed, "Stored."));
        return page;
    }

    /// <summary>DeviceID and RevisionID compared with the IODD (DeviceIdentity/@deviceId, CommNetworkProfile/@iolinkRevision).</summary>
    public void CheckIdsMatchIodd(string step, DirectParameterPage1? page)
    {
        var identity = Device.Identity;
        var revision = CommunicationParameterTest.ParseRevision(Device.Communication?.IoLinkRevision);
        var expected = $"IODD: DeviceID {identity?.DeviceId}, iolinkRevision {Device.Communication?.IoLinkRevision}";
        if (page == null)
        {
            add(new TestCheck(step, "–", "DPP1 not read", expected, TestVerdict.Failed, "DeviceID / RevisionID could not be read."));
            return;
        }

        var didOk = identity != null && (page.DeviceId == identity.DeviceId || identity.AdditionalDeviceIds.Contains(page.DeviceId));
        var ridOk = revision != null && revision.Value.Major == page.RevisionMajor && revision.Value.Minor == page.RevisionMinor;
        add(new TestCheck(step, TestText.Request(DirectParameterPage1.Index, 0, "Direct Parameter Page 1"),
            $"DeviceID {page.DeviceId}, RevisionID V{page.RevisionMajor}.{page.RevisionMinor}", expected,
            didOk && ridOk ? TestVerdict.Passed : TestVerdict.Failed,
            didOk && ridOk ? null : $"{(didOk ? "" : "DeviceID differs from the IODD. ")}{(ridOk ? "" : "RevisionID differs from the IODD.")}"));
    }

    // ---- Data Storage ----

    /// <summary>DS_UPLOAD_FLAG (bit 7 of State_Property, DataStorageIndex subindex 2), null if it cannot be read.</summary>
    public async Task<bool?> ReadDsUploadFlagAsync(string step, string expected, Func<bool, bool> isOk, CancellationToken ct)
    {
        var r = await Target.ReadAsync(DataStorageIndex, 2, ct).ConfigureAwait(false);
        byte? state = r.Success && r.Data.Length >= 1 ? r.Data[0] : null;
        var sent = TestText.Request(DataStorageIndex, 2, "DataStorageIndex.State_Property");
        if (state == null)
        {
            // Devices without subindex access: State_Property is the second octet of the record.
            var whole = await Target.ReadAsync(DataStorageIndex, 0, ct).ConfigureAwait(false);
            if (whole.Success && whole.Data.Length >= 2)
            {
                state = whole.Data[1];
                sent = TestText.Request(DataStorageIndex, 0, "DataStorageIndex (State_Property = octet 2)");
                r = whole;
            }
        }

        if (state == null)
        {
            add(new TestCheck(step, sent, TestText.Failure(r), expected, TestVerdict.Failed, "DataStorageIndex could not be read."));
            return null;
        }

        var flag = (state.Value & 0x80) != 0;
        var ok = isOk(flag);
        add(new TestCheck(step, sent,
            $"No error · {TestText.Short(r.Data)} → State_Property 0x{state:X2}, DS_UPLOAD_FLAG = {(flag ? 1 : 0)}", expected,
            ok ? TestVerdict.Passed : TestVerdict.Failed, ok ? null : "DS_UPLOAD_FLAG has the wrong value."));
        return flag;
    }

    /// <summary>Switches the master's Data Storage off for the test (precondition) and returns its previous state.</summary>
    public async Task<bool?> DisableMasterDataStorageAsync(CancellationToken ct)
    {
        if (Target is not IMasterDataStorage storage) return null;
        var wasEnabled = await storage.IsDataStorageEnabledAsync(ct).ConfigureAwait(false);
        var result = await storage.SetDataStorageAsync(false, ct).ConfigureAwait(false);
        add(new TestCheck("Precondition: master Data Storage disabled", "setDataStorage {enabled: false} (agent)",
            result.Success ? "OK" : result.Error ?? "failed", "Data Storage of the master disabled for this port",
            result.Success ? TestVerdict.Passed : TestVerdict.Failed,
            result.Success ? $"Was {(wasEnabled ? "enabled" : "disabled")}; set back at the end."
                : "The master's Data Storage could not be disabled."));
        if (result.Success) await WaitForCommunicationAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return result.Success ? wasEnabled : null;
    }

    public async Task RestoreMasterDataStorageAsync(bool? wasEnabled)
    {
        if (wasEnabled != true || Target is not IMasterDataStorage storage) return;
        AccessResult result;
        try
        {
            result = await storage.SetDataStorageAsync(true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = AccessResult.Failed(ex.Message);
        }

        add(new TestCheck("Master Data Storage enabled again", "setDataStorage {enabled: true} (agent)",
            result.Success ? "OK" : result.Error ?? "failed", "Data Storage of the master as before the test",
            result.Success ? TestVerdict.Passed : TestVerdict.Failed,
            result.Success ? null : "The master's Data Storage could NOT be enabled again."));
    }

    // ---- DeviceStatus ----

    public bool HasDeviceStatus => Device.Parameters.Any(v => v.Index == DeviceStatusIndex && v.Subindex == 0);

    public async Task<int?> ReadDeviceStatusAsync(string step, CancellationToken ct)
    {
        if (!HasDeviceStatus) return null;
        var r = await Target.ReadAsync(DeviceStatusIndex, 0, ct).ConfigureAwait(false);
        int? value = r.Success && r.Data.Length > 0 ? r.Data[0] : null;
        add(new TestCheck(step, TestText.Request(DeviceStatusIndex, 0, "DeviceStatus"),
            value != null ? $"No error · DeviceStatus = {value} ({StatusText(value.Value)})" : TestText.Failure(r),
            "DeviceStatus readable", value != null ? TestVerdict.Passed : TestVerdict.Failed,
            value != null ? null : "DeviceStatus could not be read."));
        return value;
    }

    public static string StatusText(int status) => status switch
    {
        0 => "Device is operating properly",
        1 => "Maintenance required",
        2 => "Out of specification",
        3 => "Functional check",
        4 => "Failure",
        _ => "reserved"
    };

    /// <summary>"At least one Event of mode appears, or DeviceStatus = 0" (skipped without DeviceStatus in the IODD).</summary>
    public void CheckAppearsOrStatusOk(string step, IReadOnlyList<DeviceEvent> events, int? status)
    {
        var appears = events.Where(e => e.Kind == DeviceEventKind.Event && e.Mode == DeviceEvent.ModeAppears).ToList();
        if (!HasDeviceStatus && appears.Count == 0)
        {
            add(new TestCheck(step, "–", Describe(events), "Event \"appears\" or DeviceStatus = 0", TestVerdict.Skipped,
                "DeviceStatus is not implemented in the IODD and no \"appears\" Event was received."));
            return;
        }

        var ok = appears.Count > 0 || status == 0;
        add(new TestCheck(step, "getEvents (agent) and DeviceStatus",
            $"{appears.Count} \"appears\" Event(s): {Describe(appears)}; DeviceStatus = {(status?.ToString() ?? "–")}",
            "At least one Event of mode \"appears\" or DeviceStatus = 0",
            ok ? TestVerdict.Passed : TestVerdict.Failed, ok ? null : "Neither an \"appears\" Event nor DeviceStatus 0."));
    }

    // ---- parameters ----

    /// <summary>Read/Write parameters (subindex 0) with their record items; index 0 never.</summary>
    public List<(DeviceParameter Parameter, List<DeviceParameter> Items)> ReadWriteParameters(
        Func<DeviceParameter, List<DeviceParameter>, bool> filter) =>
        ParameterValues.WritableParameters(Device)
            .Where(p => p.Parameter.Index != 0 && filter(p.Parameter, p.Items))
            .ToList();

    public static bool HasDefault(DeviceParameter parameter, List<DeviceParameter> items) =>
        parameter.Default != null || items.Any(i => i.Default != null);

    public static bool Excluded(DeviceParameter parameter, List<DeviceParameter> items) =>
        parameter.ExcludedFromDataStorage;

    public async Task<Dictionary<int, byte[]>> ReadAllAsync(string step, IEnumerable<DeviceParameter> parameters,
        CancellationToken ct)
    {
        var values = new Dictionary<int, byte[]>();
        foreach (var p in parameters)
        {
            ct.ThrowIfCancellationRequested();
            var r = await Target.ReadAsync(p.Index, 0, ct).ConfigureAwait(false);
            add(new TestCheck($"{step} · Index {p.Index} · {TestText.Describe(p)}", TestText.Request(p.Index, 0, p.Name),
                r.Success ? "No error · " + TestText.Short(r.Data) : TestText.Failure(r), "Positive response",
                r.Success ? TestVerdict.Passed : TestVerdict.Failed, r.Success ? null : "The parameter could not be read."));
            if (r.Success) values[p.Index] = r.Data;
        }

        return values;
    }

    /// <summary>Stores the user's settings without adding a row per parameter.</summary>
    public async Task<Dictionary<int, byte[]>> StoreQuietlyAsync(IEnumerable<DeviceParameter> parameters, CancellationToken ct)
    {
        var quiet = new SystemCommandSupport(context, _ => { });
        return await quiet.ReadAllAsync("store", parameters, ct).ConfigureAwait(false);
    }

    /// <summary>Writes stored values back (the user's settings after a reset test).</summary>
    public async Task RestoreAsync(IReadOnlyDictionary<int, byte[]> stored, IEnumerable<DeviceParameter> parameters)
    {
        foreach (var p in parameters)
        {
            if (!stored.TryGetValue(p.Index, out var content)) continue;
            AccessResult r;
            try
            {
                r = await Target.WriteAsync(p.Index, 0, content, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                r = AccessResult.Failed(ex.Message);
            }

            add(new TestCheck($"Restore · Index {p.Index} · {TestText.Describe(p)}",
                TestText.WriteRequest(p.Index, 0, $"{TestText.Short(content)} (value before the test)"),
                r.Success ? "No error" : TestText.Failure(r), "No error – your setting restored",
                r.Success ? TestVerdict.Passed : TestVerdict.Failed,
                r.Success ? null : "Your original setting could NOT be restored. Check this parameter on the sensor."));
        }
    }

    /// <summary>Compares a parameter read after the reset with its IODD defaultValue (records: every item with one).</summary>
    public static (bool Ok, string Expected, string Actual) CompareWithDefaults(DeviceParameter parameter,
        List<DeviceParameter> items, byte[] data)
    {
        if (parameter.DataType != DataType.Record)
        {
            var actual = Decode(parameter, data, standalone: true);
            return (Same(parameter, parameter.Default, actual), $"defaultValue {parameter.Default}", actual);
        }

        var parts = items.Where(i => i.Default != null).ToList();
        var actualParts = parts.Select(i => (Item: i, Value: Decode(i, data, standalone: false))).ToList();
        var ok = actualParts.All(p => Same(p.Item, p.Item.Default, p.Value));
        return (ok,
            string.Join(", ", parts.Select(i => $"{i.Subindex}: {i.Default}")),
            string.Join(", ", actualParts.Select(p => $"{p.Item.Subindex}: {p.Value}")));
    }

    private static string Decode(DeviceParameter v, byte[] data, bool standalone)
    {
        try
        {
            if (v.DataType == DataType.CHAR)
            {
                var bytes = standalone ? data : ParameterValues.ExtractBytes(data, v.BitOffset, v.BitLength);
                return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
            }

            var raw = standalone
                ? ParameterValues.RawFromBytes(data, Math.Max(v.BitLength, 1))
                : ParameterValues.ExtractBits(data, v.BitOffset, v.BitLength);
            if (v.DataType == DataType.BOOL && standalone) raw = data.Length > 0 && data[^1] != 0 ? 1UL : 0UL;
            return ParameterValues.Show(v, raw);
        }
        catch (ArgumentException)
        {
            return $"0x{Convert.ToHexString(data)}";
        }
    }

    private static bool Same(DeviceParameter v, string? expected, string actual)
    {
        if (expected == null) return true;
        if (v.DataType == DataType.BOOL)
            return (expected.Trim().ToLowerInvariant() is "true" or "1") == (actual == "true");
        if (v.DataType == DataType.Float32 &&
            float.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var e) &&
            float.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out var a))
            return Math.Abs(e - a) <= Math.Abs(e) * 1e-6f;
        return string.Equals(expected.Trim(), actual.Trim(), StringComparison.Ordinal);
    }

    public void Info(string check, string text) =>
        add(new TestCheck(check, "–", "–", "–", TestVerdict.Info, text));
}
