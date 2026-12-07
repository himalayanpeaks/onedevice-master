namespace OneDevice.Master.Testing;

/// <summary>The device under test: how to reach it and what its description says about it.</summary>
public sealed record TestContext(ITestTarget Target, DeviceModel Device)
{
    public int Port => Target.Port;
}

/// <summary>
///     A test case that runs against a live device: IO-Link Test Specification (10.032) cases for IO-Link devices, and
///     CANopen (CiA 301) cases for nodes (<see cref="AppliesTo" />).
/// </summary>
public interface IDeviceTest
{
    /// <summary>Test case identification, e.g. "SDCI_TC_0149".</summary>
    string Id { get; }

    /// <summary>Test case name, e.g. "TCD_IODD_PARV_IDENT".</summary>
    string Name { get; }

    /// <summary>Purpose (short) from the test specification.</summary>
    string Purpose { get; }

    /// <summary>Where the test case is defined, e.g. "IO-Link Test Specification V1.1.4, 7.3.1, Table 168".</summary>
    string Reference { get; }

    /// <summary>
    ///     What the user has to do for this test, or null when it runs unattended. Such a test (e.g. Back-to-box, which
    ///     needs a power cycle) runs only after the user accepted this text.
    /// </summary>
    string? UserAction => null;

    /// <summary>The test writes parameters to the device (and restores them), rather than only reading.</summary>
    bool Writes => false;

    /// <summary>
    ///     Whether the test fits the device: IO-Link test cases need an IODD-described device, CANopen test cases an
    ///     EDS-described node. Tests that do not apply are not offered.
    /// </summary>
    bool AppliesTo(DeviceModel device) => !device.IsCanOpen;

    /// <summary>Runs the test. Each finished check is reported through <paramref name="progress" /> as it completes.</summary>
    Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
        CancellationToken ct = default);
}

/// <summary>What a test case is, without running it: for a catalogue the user or an AI assistant chooses from.</summary>
public sealed record TestCaseInfo(
    string Id,
    string Name,
    string Purpose,
    string Reference,
    string Protocol,
    bool Writes,
    string? UserAction = null)
{
    public static TestCaseInfo From(IDeviceTest test, string protocol) =>
        new(test.Id, test.Name, test.Purpose, test.Reference, protocol, test.Writes, test.UserAction);
}

/// <summary>Collects the checks of a run and reports each one as it completes.</summary>
public sealed class CheckList(IProgress<TestCheck>? progress)
{
    public List<TestCheck> Checks { get; } = [];

    public void Add(TestCheck check)
    {
        Checks.Add(check);
        progress?.Report(check);
    }

    public void Add(string check, string sent, string received, string expected, bool passed, string? failure = null) =>
        Add(new TestCheck(check, sent, received, expected, passed ? TestVerdict.Passed : TestVerdict.Failed,
            passed ? null : failure));
}
