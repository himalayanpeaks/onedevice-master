using OneDevice.Master.Testing;

namespace OneDevice.Master.IoLink.Testing;

/// <summary>
///     SDCI_TC_0155 TCD_IODD_PARV_FACTORYSETTINGS – "Test functional behavior of SystemCommand Restore factory settings
///     (conditional)" (IO-Link Test Specification 10.032 V1.1.4, 7.4.5, Table 176). Precondition: Data Storage of the
///     master disabled.
///     <para>
///         a) parameters rw, not excludedFromDataStorage, with defaultValue, b) DeviceStatus, c) ParamDownloadStore (0x05),
///         d) Restore factory settings (0x82), e) Events "disappears", f) wait 5 s, g) communication startup,
///         h) DS_UPLOAD_FLAG, i) DeviceID / RevisionID, j) Events "appears", k) DeviceStatus, l) read the parameters.
///     </para>
///     Passed when there was no or exactly one communication startup, a "disappears" Event if DeviceStatus was not 0
///     (skipped after a startup), DeviceID / RevisionID match the IODD, DS_UPLOAD_FLAG is 0, an "appears" Event or
///     DeviceStatus 0, and every parameter reads positive with its IODD defaultValue. The user's settings are stored
///     first and written back in a <c>finally</c> block. Needs <see cref="IDeviceEventSource" /> and
///     <see cref="IMasterDataStorage" />.
/// </summary>
public sealed class RestoreFactorySettingsTest : IDeviceTest
{
    /// <summary>Wait after the SystemCommand (the spec says 5 s).</summary>
    public TimeSpan WaitAfterCommand { get; init; } = TimeSpan.FromSeconds(5);

    public string Id => "SDCI_TC_0155";
    public string Name => "TCD_IODD_PARV_FACTORYSETTINGS";
    public string Purpose => "Test functional behavior of SystemCommand \"Restore factory settings\" (conditional)";
    public string Reference => "IO-Link Test Specification 10.032 V1.1.4, 7.4.5, Table 176";
    public bool Writes => true;

    public async Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
        CancellationToken ct = default)
    {
        var started = DateTimeOffset.UtcNow;
        var checks = new CheckList(progress);

        var s = new SystemCommandSupport(context, checks.Add);
        if (!s.CheckSupported(SystemCommandSupport.RestoreFactorySettings) || !s.CheckTargetSupports(dataStorage: true))
            return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);

        var userParameters = s.ReadWriteParameters((_, _) => true).Select(p => p.Parameter).ToList();
        var userSettings = await s.StoreQuietlyAsync(userParameters, ct).ConfigureAwait(false);
        s.Info("Your settings", $"{userSettings.Count} Read/Write parameters stored; they are written back at the end.");

        bool? dataStorageWas = null;
        try
        {
            dataStorageWas = await s.DisableMasterDataStorageAsync(ct).ConfigureAwait(false);

            // a) / b) / c)
            var tested = s.ReadWriteParameters((p, items) => !SystemCommandSupport.Excluded(p, items) && SystemCommandSupport.HasDefault(p, items));
            s.Info("a) Parameters", "Read/Write, not excludedFromDataStorage, with defaultValue: " +
                                    (tested.Count == 0 ? "none" : string.Join(", ", tested.Select(p => p.Parameter.Index))));
            var statusBefore = await s.ReadDeviceStatusAsync("b) Read DeviceStatus <status_a>", ct).ConfigureAwait(false);
            await s.CommandAsync("c)", SystemCommandSupport.ParamDownloadStore, ct).ConfigureAwait(false);

            // d) – f)
            var cursor = await s.CursorAsync(ct).ConfigureAwait(false);
            var command = await s.CommandAsync("d)", SystemCommandSupport.RestoreFactorySettings, ct).ConfigureAwait(false);
            if (!command.Success) return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
            s.Info("f) Wait 5 s", "Waiting 5 s after Restore factory settings.");
            await Task.Delay(WaitAfterCommand, ct).ConfigureAwait(false);
            var (back, _) = await s.WaitForCommunicationAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            var events = (await s.EventsSinceAsync(cursor, ct).ConfigureAwait(false)).Events;

            // g) no or exactly one startup
            var startups = events.Count(e => e.Kind == DeviceEventKind.CommunicationStarted);
            checks.Add(new TestCheck("g) Communication startup sequence", "getEvents (agent: master port state)",
                $"{startups} startup(s) · {SystemCommandSupport.Describe(events)}", "No or exactly one communication startup sequence",
                startups <= 1 && back ? TestVerdict.Passed : TestVerdict.Failed,
                !back ? "The Device does not communicate after Restore factory settings." : startups <= 1 ? null : $"{startups} startup sequences."));

            // e) "disappears" if DeviceStatus was not 0 (skipped after a startup)
            var disappears = events.Where(e => e.Kind == DeviceEventKind.Event && e.Mode == DeviceEvent.ModeDisappears).ToList();
            if (statusBefore is null or 0 || startups > 0)
                checks.Add(new TestCheck("e) Event \"disappears\"", "getEvents (agent: IO-Link Events)", SystemCommandSupport.Describe(disappears),
                    "At least one \"disappears\" Event if <status_a> ≠ 0", TestVerdict.Skipped,
                    startups > 0 ? "Skipped: a communication startup occurred." : "Skipped: <status_a> was 0, nothing had to disappear."));
            else
                checks.Add(new TestCheck("e) Event \"disappears\"", "getEvents (agent: IO-Link Events)", SystemCommandSupport.Describe(disappears),
                    "At least one \"disappears\" Event (<status_a> ≠ 0)", disappears.Count > 0 ? TestVerdict.Passed : TestVerdict.Failed,
                    disappears.Count > 0 ? null : "Diagnosis was not cleared."));
            if (!back) return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);

            // h) / i) / j) / k)
            await s.ReadDsUploadFlagAsync("h) DS_UPLOAD_FLAG in DataStorageIndex", "DS_UPLOAD_FLAG = 0 (no DS_UPLOAD_REQ)", flag => !flag, ct)
                .ConfigureAwait(false);
            var idAfter = await s.ReadDpp1Async("i) Read DeviceID / RevisionID <idvalue_b>", "IODD default values", ct).ConfigureAwait(false);
            s.CheckIdsMatchIodd("i) <idvalue_b> matches the IODD", idAfter);
            var statusAfter = await s.ReadDeviceStatusAsync("k) Read DeviceStatus <status_b>", ct).ConfigureAwait(false);
            events = (await s.EventsSinceAsync(cursor, ct).ConfigureAwait(false)).Events;
            s.CheckAppearsOrStatusOk("j) / k) Event \"appears\" or DeviceStatus = 0", events, statusAfter);

            // l) parameters = defaultValue
            var values = await s.ReadAllAsync("l) Read <parvalue_b>", tested.Select(p => p.Parameter), ct).ConfigureAwait(false);
            foreach (var (p, items) in tested.Where(t => values.ContainsKey(t.Parameter.Index)))
            {
                var (ok, expected, actual) = SystemCommandSupport.CompareWithDefaults(p, items, values[p.Index]);
                checks.Add(new TestCheck($"<parvalue_b> = defaultValue · Index {p.Index} · {TestText.Describe(p)}", "–",
                    actual, expected, ok ? TestVerdict.Passed : TestVerdict.Failed, ok ? null : "Not the IODD default value."));
            }
        }
        finally
        {
            await s.RestoreAsync(userSettings, userParameters).ConfigureAwait(false);
            await s.RestoreMasterDataStorageAsync(dataStorageWas).ConfigureAwait(false);
        }

        return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
    }
}
