using OneDevice.Master.Testing;

namespace OneDevice.Master.IoLink.Testing;

/// <summary>
///     SDCI_TC_0317 TCD_IODD_PARV_APPLRESET – "Test functional behavior of SystemCommand Application reset (conditional)"
///     (IO-Link Test Specification 10.032 V1.1.4, 7.4.4, Table 175). Precondition: Data Storage of the master disabled.
///     <para>
///         a) parameters rw without defaultValue (not the tags), b) tags, c) DeviceID / RevisionID, d) Application reset
///         (0x81), e) wait 5 s, f) communication startup, g) Event DS_UPLOAD_REQ, h) DS_UPLOAD_FLAG, i) DeviceID /
///         RevisionID, j) tags, k) read parameters from a), l) write 0x04 (DS_DownloadEnd) to index 3 subindex 1.
///     </para>
///     Passed when there was no communication startup, IDs and tags are unchanged, DS_UPLOAD_REQ was raised, the
///     DS_UPLOAD_FLAG is 1 (0 if the Device does not support Data Storage) and every parameter reads positive.
///     <para>
///         Application reset sets the technology parameters to their defaults; the user's settings are stored first and
///         written back in a <c>finally</c> block. Needs a target that reports port events and switches the master's
///         Data Storage (<see cref="IDeviceEventSource" />, <see cref="IMasterDataStorage" />).
///     </para>
/// </summary>
public sealed class ApplicationResetTest : IDeviceTest
{
    private static readonly int[] Tags = [0x0018, 0x0019, 0x001A];

    /// <summary>Wait after the SystemCommand (the spec says 5 s).</summary>
    public TimeSpan WaitAfterCommand { get; init; } = TimeSpan.FromSeconds(5);

    public string Id => "SDCI_TC_0317";
    public string Name => "TCD_IODD_PARV_APPLRESET";
    public string Purpose => "Test functional behavior of SystemCommand \"Application reset\" (conditional)";
    public string Reference => "IO-Link Test Specification 10.032 V1.1.4, 7.4.4, Table 175";
    public bool Writes => true;

    public async Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
        CancellationToken ct = default)
    {
        var started = DateTimeOffset.UtcNow;
        var checks = new CheckList(progress);
        var target = context.Target;

        var s = new SystemCommandSupport(context, checks.Add);
        if (!s.CheckSupported(SystemCommandSupport.ApplicationReset) || !s.CheckTargetSupports(dataStorage: true))
            return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);

        // the user's settings, written back at the end
        var userParameters = s.ReadWriteParameters((_, _) => true).Select(p => p.Parameter).ToList();
        var userSettings = await s.StoreQuietlyAsync(userParameters, ct).ConfigureAwait(false);
        s.Info("Your settings", $"{userSettings.Count} Read/Write parameters stored; Application reset sets them to their defaults, they are written back at the end.");

        bool? dataStorageWas = null;
        try
        {
            dataStorageWas = await s.DisableMasterDataStorageAsync(ct).ConfigureAwait(false);

            // a) / b) / c)
            var tested = s.ReadWriteParameters((p, items) => !Tags.Contains(p.Index) && !SystemCommandSupport.HasDefault(p, items))
                .Select(p => p.Parameter).ToList();
            if (tested.Count == 0)
                s.Info("a) Parameters", "The IODD has no Read/Write parameter without defaultValue (apart from the tags).");
            else
                s.Info("a) Parameters", "Read/Write without defaultValue: " + string.Join(", ", tested.Select(p => p.Index)));
            var tagParameters = context.Device.Parameters.Where(v => Tags.Contains(v.Index) && v.Subindex == 0).ToList();
            var tagsBefore = await s.ReadAllAsync("b) Read tags <tagvalue_a>", tagParameters, ct).ConfigureAwait(false);
            var idBefore = await s.ReadDpp1Async("c) Read DeviceID / RevisionID <idvalue_a>", "DeviceID, RevisionID", ct)
                .ConfigureAwait(false);

            // d) / e)
            var cursor = await s.CursorAsync(ct).ConfigureAwait(false);
            var command = await s.CommandAsync("d)", SystemCommandSupport.ApplicationReset, ct).ConfigureAwait(false);
            if (!command.Success) return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
            s.Info("e) Wait 5 s", "Waiting 5 s after Application reset.");
            await Task.Delay(WaitAfterCommand, ct).ConfigureAwait(false);
            await s.WaitForCommunicationAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

            // f) no communication startup, g) DS_UPLOAD_REQ
            var events = (await s.EventsSinceAsync(cursor, ct).ConfigureAwait(false)).Events;
            var startups = events.Count(e => e.Kind == DeviceEventKind.CommunicationStarted);
            var losses = events.Count(e => e.Kind == DeviceEventKind.CommunicationLost);
            checks.Add(new TestCheck("f) No communication startup sequence", "getEvents (agent: master port state)",
                $"{startups} startup(s), {losses} loss(es)", "No communication startup sequence",
                startups == 0 && losses == 0 ? TestVerdict.Passed : TestVerdict.Failed,
                startups == 0 && losses == 0 ? null : "Application reset restarted the communication."));
            var uploadRequest = events.Where(e => e.Kind == DeviceEventKind.Event && e.Code == DeviceEvent.DsUploadRequest).ToList();
            var dataStorage = context.Device.Features?.DataStorage == true;

            // h) DS_UPLOAD_FLAG (read before g) is evaluated: it shows whether the Device requested the upload)
            var flag = await s.ReadDsUploadFlagAsync("h) DS_UPLOAD_FLAG in DataStorageIndex",
                dataStorage ? "DS_UPLOAD_FLAG = 1 (DS_UPLOAD_REQ pending)" : "DS_UPLOAD_FLAG = 0 (no Data Storage)",
                f => f == dataStorage, ct).ConfigureAwait(false);

            // g) DS_UPLOAD_REQ Event
            const string g = "g) Event DS_UPLOAD_REQ (0xFF91)";
            const string gSent = "getEvents (agent: IO-Link Events)";
            if (!dataStorage)
                checks.Add(new TestCheck(g, gSent, SystemCommandSupport.Describe(events), "– (Device without Data Storage)",
                    TestVerdict.Passed, "The IODD does not indicate Data Storage."));
            else if (uploadRequest.Count > 0)
                checks.Add(new TestCheck(g, gSent, SystemCommandSupport.Describe(events), "Event 0xFF91 DS_UPLOAD_REQ raised", TestVerdict.Passed));
            else if (flag == true)
                checks.Add(new TestCheck(g, gSent, SystemCommandSupport.Describe(events), "Event 0xFF91 DS_UPLOAD_REQ raised", TestVerdict.Skipped,
                    "Not observable through this master: the DS_UPLOAD_REQ Event was not passed on to the agent (the master's Data Storage handles it). " +
                    "The Device did request the upload – step h) shows DS_UPLOAD_FLAG = 1."));
            else
                checks.Add(new TestCheck(g, gSent, SystemCommandSupport.Describe(events), "Event 0xFF91 DS_UPLOAD_REQ raised", TestVerdict.Failed,
                    "No DS_UPLOAD_REQ Event and DS_UPLOAD_FLAG not set after Application reset."));

            // i) / j) / k)
            var idAfter = await s.ReadDpp1Async("i) Read DeviceID / RevisionID <idvalue_b>", "Same as <idvalue_a>", ct)
                .ConfigureAwait(false);
            var idsSame = idBefore != null && idAfter != null && idBefore.DeviceId == idAfter.DeviceId &&
                          idBefore.RevisionIdRaw == idAfter.RevisionIdRaw;
            checks.Add(new TestCheck("<idvalue_a> = <idvalue_b>", "–",
                $"DeviceID {idAfter?.DeviceId}, RevisionID 0x{idAfter?.RevisionIdRaw:X2}",
                $"DeviceID {idBefore?.DeviceId}, RevisionID 0x{idBefore?.RevisionIdRaw:X2}",
                idsSame ? TestVerdict.Passed : TestVerdict.Failed, idsSame ? null : "DeviceID or RevisionID changed."));
            var tagsAfter = await s.ReadAllAsync("j) Read tags <tagvalue_b>", tagParameters, ct).ConfigureAwait(false);
            foreach (var tag in tagParameters.Where(t => tagsBefore.ContainsKey(t.Index)))
            {
                var same = tagsAfter.TryGetValue(tag.Index, out var a) && a.AsSpan().SequenceEqual(tagsBefore[tag.Index]);
                checks.Add(new TestCheck($"<tagvalue_a> = <tagvalue_b> · Index {tag.Index} · {TestText.Describe(tag)}", "–",
                    a != null ? TestText.Short(a) : "not read", "Before: " + TestText.Short(tagsBefore[tag.Index]),
                    same ? TestVerdict.Passed : TestVerdict.Failed, same ? null : "Application reset changed the tag."));
            }

            await s.ReadAllAsync("k) Read <parvalue_b>", tested, ct).ConfigureAwait(false);

            // l) DS_DownloadEnd
            var end = await target.WriteAsync(SystemCommandSupport.DataStorageIndex, 1, [0x04], ct).ConfigureAwait(false);
            checks.Add(new TestCheck("l) Write DS_DownloadEnd", TestText.WriteRequest(SystemCommandSupport.DataStorageIndex, 1, "04 (DS_DownloadEnd)"),
                end.Success ? "No error" : TestText.Failure(end), "– (ends the Data Storage sequence)", TestVerdict.Info));
        }
        finally
        {
            await s.RestoreAsync(userSettings, userParameters).ConfigureAwait(false);
            await s.RestoreMasterDataStorageAsync(dataStorageWas).ConfigureAwait(false);
        }

        return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
    }
}
