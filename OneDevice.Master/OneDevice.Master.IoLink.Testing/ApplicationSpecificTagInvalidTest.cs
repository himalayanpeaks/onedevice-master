using System.Text;
using OneDevice.Master.Testing;
using static DeviceDescriptor.Abstract.Definition;

namespace OneDevice.Master.IoLink.Testing;

/// <summary>
///     SDCI_TC_0123 TCD_DLIC_DEFP_TAGINVALID – "Behavior of parameter ApplicationSpecificTag – invalid string length"
///     (IO-Link Test Specification 10.032 V1.1.4, 6.10.20, Table 142).
///     <para>
///         a) Read ApplicationSpecificTag (index 0x0018); b) write a random string with length fixedLength + 1;
///         c) read it again.
///     </para>
///     Passed when both reads succeed, the write is rejected with VAL_LENOVRRUN (0x8033) and the contents of a) and c)
///     match. Should the Device accept the write, the content of a) is written back (in a <c>finally</c> block, so also
///     when the run is cancelled).
/// </summary>
public sealed class ApplicationSpecificTagInvalidTest : IDeviceTest
{
    public const int Index = 0x0018;
    private const int LengthOverrun = 0x8033;

    public string Id => "SDCI_TC_0123";
    public string Name => "TCD_DLIC_DEFP_TAGINVALID";
    public string Purpose => "Behavior of parameter ApplicationSpecificTag – invalid string length";
    public string Reference => "IO-Link Test Specification 10.032 V1.1.4, 6.10.20, Table 142";
    public bool Writes => true;

    public async Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
        CancellationToken ct = default)
    {
        var started = DateTimeOffset.UtcNow;
        var checks = new CheckList(progress);
        var target = context.Target;

        var tag = context.Device.Find(Index, 0);
        if (tag is not { DataType: DataType.CHAR, Access: AccessType.RW } || tag.BitLength <= 0)
        {
            checks.Add(new TestCheck("ApplicationSpecificTag", "–", "–", "–", TestVerdict.Skipped,
                "Not applicable: the IODD does not reference a writable ApplicationSpecificTag (index 0x0018)."));
            return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
        }

        var fixedLength = tag.BitLength / 8;

        // a) read
        var before = await target.ReadAsync(Index, 0, ct).ConfigureAwait(false);
        checks.Add(ReadCheck("a) Read ApplicationSpecificTag", before, "No error"));
        if (!before.Success)
            return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);

        var attempted = false;
        AccessResult? write = null;
        AccessResult? after = null;
        try
        {
            // b) write fixedLength + 1 random characters
            var value = ParameterValues.RandomText(fixedLength + 1);
            var sent = TestText.WriteRequest(Index, 0,
                $"{TestText.Short(value)} → \"{Encoding.ASCII.GetString(value)}\" ({value.Length} octets, fixedLength {fixedLength})");
            attempted = true;
            write = await target.WriteAsync(Index, 0, value, ct).ConfigureAwait(false);
            const string expectedWrite = "Negative response VAL_LENOVRRUN (0x8033) – Parameter length overrun";
            checks.Add(write.Success
                ? new TestCheck("b) Write string with fixedLength + 1", sent, "No error", expectedWrite, TestVerdict.Failed,
                    "The Device accepted a string longer than its fixedLength.")
                : write.IsduError == LengthOverrun
                    ? new TestCheck("b) Write string with fixedLength + 1", sent, TestText.Failure(write), expectedWrite, TestVerdict.Passed)
                    : new TestCheck("b) Write string with fixedLength + 1", sent, TestText.Failure(write), expectedWrite, TestVerdict.Failed,
                        write.IsduError != 0 ? $"ErrorType 0x{write.IsduError:X4} instead of 0x8033." : "No ISDU error from the Device."));

            // c) read again and compare with a)
            after = await target.ReadAsync(Index, 0, ct).ConfigureAwait(false);
            var expectedContent = $"Same as a): {TestText.Short(before.Data)} → \"{Text(before.Data)}\"";
            checks.Add(!after.Success
                ? ReadCheck("c) Read ApplicationSpecificTag – contents match a)", after, expectedContent)
                : after.Data.AsSpan().SequenceEqual(before.Data)
                    ? new TestCheck("c) Read ApplicationSpecificTag – contents match a)", TestText.Request(Index, 0, "ApplicationSpecificTag"),
                        $"No error · {TestText.Short(after.Data)} → \"{Text(after.Data)}\"", expectedContent, TestVerdict.Passed)
                    : new TestCheck("c) Read ApplicationSpecificTag – contents match a)", TestText.Request(Index, 0, "ApplicationSpecificTag"),
                        $"No error · {TestText.Short(after.Data)} → \"{Text(after.Data)}\"", expectedContent, TestVerdict.Failed,
                        "The content changed although the write should have been rejected."));
        }
        finally
        {
            // Written back when the Device took the value or the content changed, and when the run stopped after
            // the write was sent but before c) could show that nothing changed.
            var changed = after == null || (after.Success && !after.Data.AsSpan().SequenceEqual(before.Data));
            if (attempted && (write?.Success != false || changed))
            {
                AccessResult restore;
                try
                {
                    restore = await target.WriteAsync(Index, 0, before.Data, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    restore = AccessResult.Failed(ex.Message);
                }

                checks.Add(new TestCheck("Restore ApplicationSpecificTag",
                    TestText.WriteRequest(Index, 0, $"{TestText.Short(before.Data)} (content of a))"),
                    restore.Success ? "No error" : TestText.Failure(restore), "No error – original content restored",
                    restore.Success ? TestVerdict.Passed : TestVerdict.Failed,
                    restore.Success ? null : "The original content could NOT be restored."));
            }
        }

        return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
    }

    private static TestCheck ReadCheck(string check, AccessResult r, string expected) =>
        r.Success
            ? new TestCheck(check, TestText.Request(Index, 0, "ApplicationSpecificTag"),
                $"No error · {TestText.Short(r.Data)} → \"{Text(r.Data)}\"", expected, TestVerdict.Passed)
            : new TestCheck(check, TestText.Request(Index, 0, "ApplicationSpecificTag"), TestText.Failure(r), expected,
                TestVerdict.Failed, "Negative Read response.");

    private static string Text(byte[] data) => Encoding.UTF8.GetString(data).TrimEnd('\0');
}
