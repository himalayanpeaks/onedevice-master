using OneDevice.Master.CanOpen.Testing;
using OneDevice.Master.IoLink.Testing;
using OneDevice.Master.Testing;

namespace OneDevice.Master.Testing.UnitTest;

/// <summary>
///     The mapping of the protocol errors onto the neutral <see cref="AccessOutcome" /> the test cases judge, and the
///     two report formats of a run (JSON and JUnit XML).
/// </summary>
public class ErrorsAndReportTests
{
    /// <summary>
    ///     A check reaches the caller while the test case reports it, so every check is out before its case's result
    ///     and before the run ends (the agent streams them in this order and marks the last message "done").
    /// </summary>
    [Fact]
    public async Task Checks_are_reported_in_order_before_their_result()
    {
        var reported = new List<TestProgress>();
        var test = new ThreeChecks(reported);
        var device = new DeviceModel(TestProtocols.IoLink, 1, 2, null, []);

        var run = await TestRunner.RunAsync([test], new TestContext(new FakeTarget(), device),
            new SyncProgress<TestProgress>(reported.Add));

        Assert.True(test.EachCheckArrivedAtOnce);
        Assert.Equal(["a", "b", "c", null], reported.Select(p => p.Check?.Check));
        Assert.NotNull(reported[^1].Result);
        Assert.Equal(1, run.Passed);
    }

    private sealed class ThreeChecks(List<TestProgress> reported) : IDeviceTest
    {
        public bool EachCheckArrivedAtOnce { get; private set; } = true;
        public string Id => "T1";
        public string Name => "three checks";
        public string Purpose => "";
        public string Reference => "";

        public Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
            CancellationToken ct = default)
        {
            var checks = new List<TestCheck>();
            foreach (var name in new[] { "a", "b", "c" })
            {
                var check = new TestCheck(name, "-", "-", "-", TestVerdict.Passed);
                checks.Add(check);
                progress?.Report(check);
                EachCheckArrivedAtOnce &= reported.Count == checks.Count;
            }

            return Task.FromResult(new TestCaseResult(Id, Name, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, checks));
        }
    }

    [Theory]
    [InlineData(0x8011, AccessOutcome.NotFound)] // Index not available
    [InlineData(0x8012, AccessOutcome.NotFound)] // Subindex not available
    [InlineData(0x8023, AccessOutcome.AccessDenied)] // Access denied
    [InlineData(0x8030, AccessOutcome.OutOfRange)] // Parameter value out of range
    [InlineData(0x8031, AccessOutcome.OutOfRange)] // Parameter value above limit
    [InlineData(0x8032, AccessOutcome.OutOfRange)] // Parameter value below limit
    [InlineData(0x8022, AccessOutcome.Other)] // Parameter length overrun
    [InlineData(0x8035, AccessOutcome.Other)] // Function not available
    public void Isdu_errors_become_outcomes(int isdu, AccessOutcome expected)
    {
        Assert.Equal(expected, IoLinkErrors.ToOutcome(false, isdu));
        Assert.Equal(AccessOutcome.Ok, IoLinkErrors.ToOutcome(true, 0));
    }

    /// <summary>The original code stays in the result, so the report can name it as the specification does.</summary>
    [Fact]
    public void An_isdu_error_keeps_its_code_and_text()
    {
        var result = FakeTarget.Isdu(0x8030);

        Assert.False(result.Success);
        Assert.Equal(AccessOutcome.OutOfRange, result.Outcome);
        Assert.Equal((uint)0x8030, result.ProtocolCode);
        Assert.Equal(0x8030, result.IsduError);
        Assert.Contains("range", result.Error);
        Assert.Contains("0x8030", TestText.Failure(result));
    }

    [Theory]
    [InlineData(CanOpenErrors.ObjectDoesNotExist, AccessOutcome.NotFound)]
    [InlineData(CanOpenErrors.SubindexDoesNotExist, AccessOutcome.NotFound)]
    [InlineData(CanOpenErrors.ReadOnly, AccessOutcome.ReadOnly)]
    [InlineData(CanOpenErrors.WriteOnly, AccessOutcome.AccessDenied)]
    [InlineData(CanOpenErrors.InvalidValue, AccessOutcome.OutOfRange)]
    [InlineData(CanOpenErrors.ValueTooHigh, AccessOutcome.OutOfRange)]
    [InlineData(CanOpenErrors.ValueTooLow, AccessOutcome.OutOfRange)]
    [InlineData(CanOpenErrors.LengthTooHigh, AccessOutcome.Other)]
    public void Sdo_abort_codes_become_outcomes(uint abort, AccessOutcome expected)
    {
        Assert.Equal(expected, CanOpenErrors.ToOutcome(false, abort));
        Assert.Equal(AccessOutcome.Ok, CanOpenErrors.ToOutcome(true, null));
    }

    /// <summary>An SDO abort is 32 bits, so it must not be shown as a 16-bit ISDU error.</summary>
    [Fact]
    public void An_sdo_abort_keeps_its_full_code()
    {
        var result = FakeTarget.Sdo(CanOpenErrors.ValueTooHigh);

        Assert.Equal(AccessOutcome.OutOfRange, result.Outcome);
        Assert.Equal(CanOpenErrors.ValueTooHigh, result.ProtocolCode);
        Assert.Equal(0, result.IsduError); // not an ISDU error
        Assert.Contains("0x06090031", TestText.Failure(result));
    }

    [Fact]
    public void A_failure_without_a_protocol_code_is_still_readable()
    {
        var result = AccessResult.Failed("The master did not answer.");

        Assert.Equal(AccessOutcome.Other, result.Outcome);
        Assert.Null(result.ProtocolCode);
        Assert.Equal(0, result.IsduError);
        Assert.Contains("did not answer", TestText.Failure(result));
    }

    private static TestRunResult Run(bool cancelled = false) => new(
        new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 12, 7, 10, 0, 3, TimeSpan.Zero),
        TestProtocols.IoLink, 0, 1, 3147528,
        [
            new TestCaseResult("SDCI_TC_0149", "TCD_IODD_PARV_IDENT",
                new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 12, 7, 10, 0, 1, TimeSpan.Zero),
                [new TestCheck("VendorID", "read index 0", "1", "1", TestVerdict.Passed)]),
            new TestCaseResult("SDCI_TC_0152", "TCD_IODD_PARV_WRITEVERIFY",
                new DateTimeOffset(2026, 12, 7, 10, 0, 1, TimeSpan.Zero),
                new DateTimeOffset(2026, 12, 7, 10, 0, 3, TimeSpan.Zero),
                [
                    new TestCheck("Write · Index 24", "write index 24", "Error: 0x8023", "No error",
                        TestVerdict.Failed, "Access denied is not permitted here."),
                    new TestCheck("Backup · Index 0", "–", "–", "–", TestVerdict.Skipped, "Not written.")
                ]),
            new TestCaseResult("CANOPEN_TC_IDENT", "CANOPEN_EDS_IDENTITY",
                new DateTimeOffset(2026, 12, 7, 10, 0, 3, TimeSpan.Zero),
                new DateTimeOffset(2026, 12, 7, 10, 0, 3, TimeSpan.Zero),
                [new TestCheck("Vendor-ID", "–", "–", "–", TestVerdict.Skipped, "Not an EDS device.")])
        ], cancelled);

    [Fact]
    public void A_run_counts_its_verdicts()
    {
        var run = Run();

        Assert.Equal(1, run.Passed);
        Assert.Equal(1, run.Failed);
        Assert.Equal(1, run.Skipped);
    }

    [Fact]
    public void A_run_is_json_with_names_not_numbers()
    {
        var json = Run().ToJson();

        Assert.Contains("\"protocol\":\"ioLink\"", json);
        Assert.Contains("\"verdict\":\"passed\"", json);
        Assert.Contains("\"verdict\":\"failed\"", json);
        Assert.Contains("\"id\":\"SDCI_TC_0152\"", json);
        Assert.DoesNotContain("\"detail\":null", json); // nulls are left out
    }

    [Fact]
    public void A_run_is_junit_xml_a_ci_runner_understands()
    {
        var xml = Run().ToJUnitXml();

        Assert.Contains("<testsuites>", xml);
        Assert.Contains("tests=\"3\"", xml);
        Assert.Contains("failures=\"1\"", xml);
        Assert.Contains("skipped=\"1\"", xml);
        Assert.Contains("name=\"SDCI_TC_0152 TCD_IODD_PARV_WRITEVERIFY\"", xml);
        Assert.Contains("Access denied is not permitted here.", xml);
        Assert.Contains("<skipped message=\"Not an EDS device.\"", xml);
        Assert.Contains("ioLink port 1", xml); // ports are counted from 1 for the user
        Assert.DoesNotContain("cancelled", xml);

        var cancelled = Run(true).ToJUnitXml();
        Assert.Contains("name=\"cancelled\" value=\"true\"", cancelled);
    }

    [Fact]
    public void A_test_that_could_not_run_is_an_error_in_the_report()
    {
        var run = new TestRunResult(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, TestProtocols.IoLink, 0, 1, 2,
            [new TestCaseResult("X", "X", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, [], "The sensor went offline.")]);

        Assert.Equal(TestVerdict.Failed, run.Tests[0].Verdict);
        Assert.Contains("type=\"error\"", run.ToJUnitXml());
        Assert.Contains("The sensor went offline.", run.ToJUnitXml());
    }
}
