using OneDevice.Master.Testing;

namespace OneDevice.Master.IoLink.Testing;

/// <summary>
///     SDCI_TC_0316 TCD_IODD_PARV_DEVICERESET – "Test functional behavior of SystemCommand Device reset (conditional)"
///     (IO-Link Test Specification 10.032 V1.1.4, 7.4.3, Table 174).
///     <para>
///         b) parameters with accessRights rw and not excludedFromDataStorage, c) read them, d) read DeviceID,
///         e) SystemCommand Device reset (0x80), f) wait &lt;time&gt;, g) communication startup, h) RevisionID,
///         i) DeviceID, j) Events "appears", k) DeviceStatus, l) read the parameters again.
///     </para>
///     Passed when there was exactly one communication startup, RevisionID matches the IODD, DeviceID is unchanged,
///     an "appears" Event was received or DeviceStatus is 0, and every parameter reads with the same value.
///     Needs a target that reports port events (<see cref="IDeviceEventSource" />).
/// </summary>
public sealed class DeviceResetTest : IDeviceTest
{
    /// <summary>&lt;time&gt;: maximum time after Device reset until the Device communicates again.</summary>
    public TimeSpan RestartTime { get; init; } = TimeSpan.FromSeconds(10);

    public string Id => "SDCI_TC_0316";
    public string Name => "TCD_IODD_PARV_DEVICERESET";
    public string Purpose => "Test functional behavior of SystemCommand \"Device reset\" (conditional)";
    public string Reference => "IO-Link Test Specification 10.032 V1.1.4, 7.4.3, Table 174";

    /// <summary>Sends the SystemCommand Device reset (index 2); no parameter value is changed.</summary>
    public bool Writes => true;

    public async Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
        CancellationToken ct = default)
    {
        var started = DateTimeOffset.UtcNow;
        var checks = new CheckList(progress);

        var s = new SystemCommandSupport(context, checks.Add);
        if (!s.CheckSupported(SystemCommandSupport.DeviceReset) || !s.CheckTargetSupports(dataStorage: false))
            return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);

        // b) / c) / d)
        var parameters = s.ReadWriteParameters((p, items) => !SystemCommandSupport.Excluded(p, items)).Select(p => p.Parameter).ToList();
        var before = await s.ReadAllAsync("c) Read <parvalue_a>", parameters, ct).ConfigureAwait(false);
        var idBefore = await s.ReadDpp1Async("d) Read DeviceID <didvalue_a>", "DeviceID", ct).ConfigureAwait(false);

        // e) / f)
        var cursor = await s.CursorAsync(ct).ConfigureAwait(false);
        var command = await s.CommandAsync("e)", SystemCommandSupport.DeviceReset, ct).ConfigureAwait(false);
        if (!command.Success) return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
        s.Info("f) Wait", $"Waiting up to {RestartTime.TotalSeconds:0} s (<time>) for the Device to communicate again.");
        await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        var (back, after) = await s.WaitForCommunicationAsync(RestartTime, ct, TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false); // let the master's monitor see the startup

        // g) exactly one communication startup
        var events = (await s.EventsSinceAsync(cursor, ct).ConfigureAwait(false)).Events;
        var startups = events.Count(e => e.Kind == DeviceEventKind.CommunicationStarted);
        checks.Add(new TestCheck("g) Communication startup sequence", "getEvents (agent: master port state)",
            $"{startups} startup(s), {events.Count(e => e.Kind == DeviceEventKind.CommunicationLost)} loss(es) · {(back ? $"answering again after {after.TotalSeconds:0.0} s" : "not answering")} · {SystemCommandSupport.Describe(events)}",
            "Exactly one communication startup sequence",
            startups == 1 && back ? TestVerdict.Passed : TestVerdict.Failed,
            startups == 1 && back ? null : back ? $"{startups} startup sequences instead of exactly one." : $"No communication within {RestartTime.TotalSeconds:0} s."));
        if (!back) return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);

        // h) / i)
        var idAfter = await s.ReadDpp1Async("h) / i) Read RevisionID and DeviceID <didvalue_b>", "RevisionID = IODD, DeviceID = <didvalue_a>", ct)
            .ConfigureAwait(false);
        s.CheckIdsMatchIodd("h) RevisionID matches the IODD", idAfter);
        checks.Add(new TestCheck("i) <didvalue_a> = <didvalue_b>", "–",
            $"before {idBefore?.DeviceId}, after {idAfter?.DeviceId}", "DeviceID unchanged",
            idBefore != null && idAfter != null && idBefore.DeviceId == idAfter.DeviceId ? TestVerdict.Passed : TestVerdict.Failed));

        // j) / k)
        var status = await s.ReadDeviceStatusAsync("k) Read DeviceStatus <status_b>", ct).ConfigureAwait(false);
        events = (await s.EventsSinceAsync(cursor, ct).ConfigureAwait(false)).Events;
        s.CheckAppearsOrStatusOk("j) / k) Event \"appears\" or DeviceStatus = 0", events, status);

        // l) parameters unchanged
        var afterValues = await s.ReadAllAsync("l) Read <parvalue_b>", parameters, ct).ConfigureAwait(false);
        foreach (var p in parameters.Where(p => before.ContainsKey(p.Index) && afterValues.ContainsKey(p.Index)))
        {
            var same = before[p.Index].AsSpan().SequenceEqual(afterValues[p.Index]);
            checks.Add(new TestCheck($"<parvalue_a> = <parvalue_b> · Index {p.Index} · {TestText.Describe(p)}", "–",
                TestText.Short(afterValues[p.Index]), "Before reset: " + TestText.Short(before[p.Index]),
                same ? TestVerdict.Passed : TestVerdict.Failed, same ? null : "The value changed after Device reset."));
        }

        return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
    }
}
