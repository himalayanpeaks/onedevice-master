using OneDevice.Master.Testing;

namespace OneDevice.Master.IoLink.Testing;

/// <summary>
///     The IO-Link test cases this package provides (IO-Link Test Specification 10.032 V1.1.4, plus OneDevice's own
///     negative write test); <see cref="All" /> is what a runner, the Agent or a CLI offers. Read-verify and the
///     out-of-range write are the protocol-neutral cases of OneDevice.Master.Testing, in their IO-Link form.
/// </summary>
public static class IoLinkTests
{
    /// <summary>
    ///     A fresh list of every IO-Link test case, in the order a run should use (the order the Portal used).
    ///     SDCI_TC_0318 Back-to-box needs the user (<see cref="IDeviceTest.UserAction" />) and is left out of a run
    ///     that does not ask for it by id.
    /// </summary>
    public static IReadOnlyList<IDeviceTest> All() =>
    [
        new IoddIdentificationTest(),
        new ParameterWriteVerifyTest(),
        new ApplicationSpecificTagInvalidTest(),
        new CommunicationParameterTest(),
        new ParameterReadTest(TestProtocols.IoLink),
        new RestoreFactorySettingsTest(),
        new AccessLockTest(),
        new IndexConsistencyTest(),
        new DeviceResetTest(),
        new ApplicationResetTest(),
        new BackToBoxTest(),
        new OutOfRangeWriteTest(TestProtocols.IoLink)
    ];

    /// <summary>What the test cases are, without running them.</summary>
    public static IReadOnlyList<TestCaseInfo> Catalog() =>
        All().Select(t => TestCaseInfo.From(t, TestProtocols.IoLink)).ToList();
}
