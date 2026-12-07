namespace OneDevice.Master.Testing;

public enum TestVerdict
{
    Passed,
    Failed,

    /// <summary>Not tested, with the reason in <see cref="TestCheck.Detail" />. Does not count as passed or failed.</summary>
    Skipped,

    /// <summary>Information or an instruction to the user (e.g. "power-cycle the sensor now"). Not evaluated.</summary>
    Info
}

/// <summary>
///     One check of a test case: what was sent to the device, what came back, what the description expects and the
///     verdict.
/// </summary>
/// <param name="Check">What is checked, e.g. "VendorID".</param>
/// <param name="SentToSensor">Request sent to the device, or a note when the check only uses the description.</param>
/// <param name="ReceivedFromSensor">Answer of the device (raw bytes and decoded value) or the error.</param>
/// <param name="Expected">Expected value and where it comes from in the IODD or EDS.</param>
/// <param name="Verdict">Passed / failed.</param>
/// <param name="Detail">Why it failed, or extra information.</param>
public sealed record TestCheck(
    string Check,
    string SentToSensor,
    string ReceivedFromSensor,
    string Expected,
    TestVerdict Verdict,
    string? Detail = null);

/// <summary>Result of one test case run against one device.</summary>
public sealed record TestCaseResult(
    string Id,
    string Name,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    IReadOnlyList<TestCheck> Checks,
    string? Error = null)
{
    /// <summary>
    ///     Passed if the test ran to the end, no check failed and at least one check passed; Skipped if every check was
    ///     skipped (test not applicable to this device); otherwise Failed.
    /// </summary>
    public TestVerdict Verdict =>
        Error != null || Checks.Any(c => c.Verdict == TestVerdict.Failed) ? TestVerdict.Failed
        : Checks.Any(c => c.Verdict == TestVerdict.Passed) ? TestVerdict.Passed
        : Checks.Count > 0 ? TestVerdict.Skipped
        : TestVerdict.Failed;
}

/// <summary>Result of a run of several test cases against one device.</summary>
public sealed record TestRunResult(
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    string Protocol,
    int Port,
    int VendorId,
    int DeviceId,
    IReadOnlyList<TestCaseResult> Tests,
    bool Cancelled = false)
{
    public int Passed => Tests.Count(t => t.Verdict == TestVerdict.Passed);
    public int Failed => Tests.Count(t => t.Verdict == TestVerdict.Failed);
    public int Skipped => Tests.Count(t => t.Verdict == TestVerdict.Skipped);
}
