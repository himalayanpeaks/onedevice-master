using System.Globalization;
using System.Text.RegularExpressions;
using OneDevice.Master.Testing;

namespace OneDevice.Master.IoLink.Testing;

/// <summary>
///     SDCI_TC_0150 TCD_IODD_PARV_COMPROFILE – "Device's communication parameters match corresponding values in IODD"
///     (IO-Link Test Specification 10.032 V1.1.4, 7.3.2, Table 169).
///     <para>
///         a) Read MinCycleTime, RevisionID and ProcessDataIn (address 0x05, bit 6 – SIO supported) from DPP1.
///         b) Read CommNetworkProfile/@iolinkRevision, PhysicalLayer/@minCycleTime and @sioSupported from the IODD.
///     </para>
///     Evaluation: the DPP1 values match the IODD.
/// </summary>
public sealed partial class CommunicationParameterTest : IDeviceTest
{
    public string Id => "SDCI_TC_0150";
    public string Name => "TCD_IODD_PARV_COMPROFILE";
    public string Purpose => "Device's communication parameters match corresponding values in IODD";
    public string Reference => "IO-Link Test Specification 10.032 V1.1.4, 7.3.2, Table 169";

    public async Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
        CancellationToken ct = default)
    {
        var started = DateTimeOffset.UtcNow;
        var checks = new CheckList(progress);

        var iodd = context.Device.Communication;
        var sent = TestText.Request(DirectParameterPage1.Index, 0, "Direct Parameter Page 1");
        var read = await context.Target.ReadAsync(DirectParameterPage1.Index, 0, ct).ConfigureAwait(false);
        var (page, problem) = DirectParameterPage1.From(read);

        // MinCycleTime (DPP1 0x02) vs PhysicalLayer/@minCycleTime
        var expectedCycle = iodd == null
            ? NoProfile
            : $"IODD PhysicalLayer/@minCycleTime = {iodd.MinCycleTimeMicroseconds} µs ({DirectParameterPage1.Milliseconds(iodd.MinCycleTimeMicroseconds)}), time base < 3";
        if (page == null)
            checks.Add(Fail("MinCycleTime", sent, problem!, expectedCycle, "The sensor's MinCycleTime could not be read."));
        else
        {
            var device = page.MinCycleTimeMicroseconds;
            var received = $"{TestText.Hex(page.Raw)} → byte 0x02 = 0x{page.MinCycleTimeRaw:X2}: time base {page.TimeBase}, multiplier {page.Multiplier} = " +
                           (device == null ? "invalid (time base 3 is reserved)" : $"{device} µs ({DirectParameterPage1.Milliseconds(device.Value)})");
            checks.Add(device == null
                ? Fail("MinCycleTime", sent, received, expectedCycle, "Time base 3 is reserved: the MinCycleTime coding is invalid.")
                : iodd == null
                    ? Fail("MinCycleTime", sent, received, expectedCycle, NoProfileDetail)
                    : device == iodd.MinCycleTimeMicroseconds
                        ? new TestCheck("MinCycleTime", sent, received, expectedCycle, TestVerdict.Passed)
                        : Fail("MinCycleTime", sent, received, expectedCycle,
                            $"The sensor's MinCycleTime ({DirectParameterPage1.Milliseconds(device.Value)}) does not match the IODD ({DirectParameterPage1.Milliseconds(iodd.MinCycleTimeMicroseconds)})."));
        }

        // RevisionID (DPP1 0x04) vs CommNetworkProfile/@iolinkRevision
        var ioddRevision = ParseRevision(iodd?.IoLinkRevision);
        var expectedRevision = iodd == null
            ? NoProfile
            : ioddRevision == null
                ? $"IODD CommNetworkProfile/@iolinkRevision = \"{iodd.IoLinkRevision}\" (not a valid revision)"
                : $"IODD CommNetworkProfile/@iolinkRevision = \"{iodd.IoLinkRevision}\" → 0x{ioddRevision.Value.Major << 4 | ioddRevision.Value.Minor:X2}";
        if (page == null)
            checks.Add(Fail("RevisionID", sent, problem!, expectedRevision, "The sensor's RevisionID could not be read."));
        else
        {
            var received = $"{TestText.Hex(page.Raw)} → byte 0x04 = 0x{page.RevisionIdRaw:X2} = V{page.RevisionMajor}.{page.RevisionMinor}";
            checks.Add(iodd == null
                ? Fail("RevisionID", sent, received, expectedRevision, NoProfileDetail)
                : ioddRevision == null
                    ? Fail("RevisionID", sent, received, expectedRevision, "The IODD's iolinkRevision cannot be read as a revision.")
                    : ioddRevision.Value.Major == page.RevisionMajor && ioddRevision.Value.Minor == page.RevisionMinor
                        ? new TestCheck("RevisionID", sent, received, expectedRevision, TestVerdict.Passed)
                        : Fail("RevisionID", sent, received, expectedRevision,
                            $"The sensor reports V{page.RevisionMajor}.{page.RevisionMinor}, the IODD {iodd.IoLinkRevision}."));
        }

        // SIO supported (DPP1 0x05 bit 6) vs PhysicalLayer/@sioSupported
        var expectedSio = iodd == null
            ? NoProfile
            : $"IODD PhysicalLayer/@sioSupported = {(iodd.SioSupported ? "true → yes" : "false → no")}";
        if (page == null)
            checks.Add(Fail("SIO supported", sent, problem!, expectedSio, "The sensor's ProcessDataIn could not be read."));
        else
        {
            var received = $"{TestText.Hex(page.Raw)} → byte 0x05 ProcessDataIn = 0x{page.ProcessDataInRaw:X2}, bit 6 = {(page.SioSupported ? "1 → yes" : "0 → no")}";
            checks.Add(iodd == null
                ? Fail("SIO supported", sent, received, expectedSio, NoProfileDetail)
                : page.SioSupported == iodd.SioSupported
                    ? new TestCheck("SIO supported", sent, received, expectedSio, TestVerdict.Passed)
                    : Fail("SIO supported", sent, received, expectedSio,
                        $"The sensor says SIO is {(page.SioSupported ? "" : "not ")}supported, the IODD says it is {(iodd.SioSupported ? "" : "not ")}supported."));
        }

        return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
    }

    private const string NoProfile = "IODD has no IO-Link CommNetworkProfile";
    private const string NoProfileDetail = "The IODD has no IO-Link CommNetworkProfile to compare with.";

    private static TestCheck Fail(string check, string sent, string received, string expected, string detail) =>
        new(check, sent, received, expected, TestVerdict.Failed, detail);

    /// <summary>"V1.1" / "1.1" → (1, 1).</summary>
    internal static (int Major, int Minor)? ParseRevision(string? revision)
    {
        if (string.IsNullOrWhiteSpace(revision)) return null;
        var m = RevisionPattern().Match(revision.Trim());
        if (!m.Success) return null;
        var major = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var minor = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        return major <= 15 && minor <= 15 ? (major, minor) : null;
    }

    [GeneratedRegex(@"^[Vv]?(\d+)\.(\d+)$")]
    private static partial Regex RevisionPattern();
}
