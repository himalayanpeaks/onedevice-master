using OneDevice.Master.Testing;

namespace OneDevice.Master.IoLink.Testing;

/// <summary>
///     The IO-Link test cases this package provides (IO-Link Test Specification 10.032 V1.1.4). More cases move here
///     from the Portal one at a time; <see cref="All" /> is what a runner, the Agent or a CLI offers.
/// </summary>
public static class IoLinkTests
{
    /// <summary>A fresh list of every IO-Link test case, in the order a run should use.</summary>
    public static IReadOnlyList<IDeviceTest> All() =>
    [
        new IoddIdentificationTest(),
        new ParameterWriteVerifyTest()
    ];

    /// <summary>What the test cases are, without running them.</summary>
    public static IReadOnlyList<TestCaseInfo> Catalog() =>
        All().Select(t => TestCaseInfo.From(t, TestProtocols.IoLink)).ToList();
}
