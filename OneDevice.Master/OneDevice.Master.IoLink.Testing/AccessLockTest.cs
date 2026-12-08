using OneDevice.Master.Testing;

namespace OneDevice.Master.IoLink.Testing;

/// <summary>
///     SDCI_TC_0156 TCD_IODD_PARV_ACCESSLOCK – "Test functional behavior of parameter access locking (conditional)"
///     (IO-Link Test Specification 10.032 V1.1.4, 7.4.2, Table 173).
///     <para>
///         Only for Devices whose IODD indicates the "Parameter (write) access" lock
///         (Features/SupportedAccessLocks/@parameter = true).
///         a) write 0x0001 to DeviceAccessLocks (index 0x000C) – parameter access locked; b) / c) write to parameters
///         with Write access; d) write 0x0000 to DeviceAccessLocks.
///     </para>
///     Passed when every write in c) is rejected with ErrorType 0x8023 (Access denied) and d) is accepted.
///     <para>
///         The &lt;value&gt; is "defined by the manufacturer"; here every Read/Write parameter is written with its own
///         current content, so nothing changes even if the Device does not lock. Write-only parameters (commands such
///         as SystemCommand) and index 0 are not written. DeviceAccessLocks is always unlocked at the end and set back
///         to its original value.
///     </para>
/// </summary>
public sealed class AccessLockTest : IDeviceTest
{
    public const int DeviceAccessLocksIndex = 0x000C;
    private const int AccessDenied = 0x8023;
    private static readonly int[] Excluded = [0x0000, DeviceAccessLocksIndex];

    public string Id => "SDCI_TC_0156";
    public string Name => "TCD_IODD_PARV_ACCESSLOCK";
    public string Purpose => "Test functional behavior of parameter access locking (conditional)";
    public string Reference => "IO-Link Test Specification 10.032 V1.1.4, 7.4.2, Table 173";
    public bool Writes => true;

    public async Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
        CancellationToken ct = default)
    {
        var started = DateTimeOffset.UtcNow;
        var checks = new CheckList(progress);
        var target = context.Target;

        var features = context.Device.Features;
        if (features is not { ParameterAccessLock: true })
        {
            checks.Add(new TestCheck("Parameter (write) access lock", "–", "–", "IODD Features/SupportedAccessLocks/@parameter = true",
                TestVerdict.Skipped, features == null
                    ? "Not applicable: the IODD has no Features element."
                    : "Not applicable: the IODD indicates SupportedAccessLocks/@parameter = false."));
            return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
        }

        // store DeviceAccessLocks and the content of every parameter to be written
        var original = await target.ReadAsync(DeviceAccessLocksIndex, 0, ct).ConfigureAwait(false);
        checks.Add(original.Success
            ? new TestCheck("Read DeviceAccessLocks", TestText.Request(DeviceAccessLocksIndex, 0, "DeviceAccessLocks"),
                "No error · " + TestText.Short(original.Data), "Current locks", TestVerdict.Passed, "Stored; set back at the end.")
            : new TestCheck("Read DeviceAccessLocks", TestText.Request(DeviceAccessLocksIndex, 0, "DeviceAccessLocks"),
                TestText.Failure(original), "No error", TestVerdict.Failed,
                "DeviceAccessLocks could not be read although the IODD indicates the parameter access lock."));
        if (!original.Success) return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);

        var targets = new List<(DeviceParameter Parameter, byte[] Content)>();
        foreach (var parameter in ParameterValues.WritableParameters(context.Device)
                     .Select(p => p.Parameter).Where(p => !Excluded.Contains(p.Index)))
        {
            ct.ThrowIfCancellationRequested();
            var read = await target.ReadAsync(parameter.Index, 0, ct).ConfigureAwait(false);
            if (read.Success) targets.Add((parameter, read.Data));
            else
                checks.Add(new TestCheck($"Read · Index {parameter.Index} · {TestText.Describe(parameter)}",
                    TestText.Request(parameter.Index, 0, parameter.Name), TestText.Failure(read), "Current content",
                    TestVerdict.Skipped, "Could not be read, so it is not used as <value>."));
        }

        var locked = false;
        try
        {
            // a) lock
            var lockData = new byte[] { 0x00, 0x01 };
            var lockResult = await target.WriteAsync(DeviceAccessLocksIndex, 0, lockData, ct).ConfigureAwait(false);
            locked = lockResult.Success;
            checks.Add(new TestCheck("a) Lock parameter access", TestText.WriteRequest(DeviceAccessLocksIndex, 0, "00 01 (parameter access locked)"),
                lockResult.Success ? "No error" : TestText.Failure(lockResult), "No error",
                lockResult.Success ? TestVerdict.Passed : TestVerdict.Failed,
                lockResult.Success ? null : "DeviceAccessLocks could not be set; the lock cannot be tested."));

            if (locked)
            {
                if (targets.Count == 0)
                    checks.Add(new TestCheck("c) Write while locked", "–", "–", "ErrorType 0x8023", TestVerdict.Skipped,
                        "The IODD has no other Read/Write parameter to write."));

                // b) / c) every parameter with Write access must be refused
                foreach (var (parameter, content) in targets)
                {
                    ct.ThrowIfCancellationRequested();
                    var label = $"c) Write while locked · Index {parameter.Index} · {TestText.Describe(parameter)}";
                    var sent = TestText.WriteRequest(parameter.Index, 0, $"{TestText.Short(content)} (its current content)");
                    var result = await target.WriteAsync(parameter.Index, 0, content, ct).ConfigureAwait(false);
                    const string expected = "ErrorType 0x8023 (Access denied)";
                    checks.Add(result.Success
                        ? new TestCheck(label, sent, "No error", expected, TestVerdict.Failed,
                            "The Device accepted a write although parameter access is locked.")
                        : result.IsduError == AccessDenied
                            ? new TestCheck(label, sent, TestText.Failure(result), expected, TestVerdict.Passed)
                            : new TestCheck(label, sent, TestText.Failure(result), expected, TestVerdict.Failed,
                                result.IsduError != 0 ? $"ErrorType 0x{result.IsduError:X4} instead of 0x8023." : "No ISDU error from the Device."));
                }
            }
        }
        finally
        {
            if (locked)
            {
                // d) unlock
                var unlock = await WriteLocks(target, [0x00, 0x00]).ConfigureAwait(false);
                checks.Add(new TestCheck("d) Unlock parameter access", TestText.WriteRequest(DeviceAccessLocksIndex, 0, "00 00"),
                    unlock.Success ? "No error" : TestText.Failure(unlock), "No error (positive response)",
                    unlock.Success ? TestVerdict.Passed : TestVerdict.Failed,
                    unlock.Success ? null : "Unlocking failed – the sensor may still be locked."));
            }

            // set back what was there before the test (other lock bits)
            if (original.Success && original.Data.Any(b => b != 0))
            {
                var restore = await WriteLocks(target, original.Data).ConfigureAwait(false);
                checks.Add(new TestCheck("Restore DeviceAccessLocks", TestText.WriteRequest(DeviceAccessLocksIndex, 0,
                        $"{TestText.Short(original.Data)} (value before the test)"),
                    restore.Success ? "No error" : TestText.Failure(restore), "No error – original locks restored",
                    restore.Success ? TestVerdict.Passed : TestVerdict.Failed,
                    restore.Success ? null : "The original DeviceAccessLocks could NOT be restored."));
            }
        }

        return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks);
    }

    private static async Task<AccessResult> WriteLocks(ITestTarget target, byte[] data)
    {
        try
        {
            return await target.WriteAsync(DeviceAccessLocksIndex, 0, data, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return AccessResult.Failed(ex.Message);
        }
    }
}
