using System.Buffers.Binary;
using DeviceDescriptor.CanOpen;
using OneDevice.Master.Testing;
using static OneDevice.Master.CanOpen.Testing.CanOpenText;

namespace OneDevice.Master.CanOpen.Testing;

/// <summary>Base of the CANopen test cases: only offered for EDS-described nodes.</summary>
public abstract class CanOpenTestCase : IDeviceTest
{
    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Purpose { get; }
    public abstract string Reference { get; }
    public virtual bool Writes => false;
    public bool AppliesTo(DeviceModel device) => device.IsCanOpen;

    public async Task<TestCaseResult> RunAsync(TestContext context, IProgress<TestCheck>? progress = null,
        CancellationToken ct = default)
    {
        var started = DateTimeOffset.UtcNow;
        var checks = new CheckList(progress);
        var error = await RunChecksAsync(context, checks, ct).ConfigureAwait(false);
        return new TestCaseResult(Id, Name, started, DateTimeOffset.UtcNow, checks.Checks, error);
    }

    /// <returns>An error that stopped the test, or null.</returns>
    private protected abstract Task<string?> RunChecksAsync(TestContext context, CheckList checks, CancellationToken ct);
}

/// <summary>Identity object 0x1018 of the node matches the EDS [DeviceInfo].</summary>
public sealed class CanOpenIdentityTest : CanOpenTestCase
{
    public override string Id => "CANOPEN_TC_IDENT";
    public override string Name => "CANOPEN_EDS_IDENTITY";
    public override string Purpose => "Vendor-ID, product code and revision of the node match the EDS";
    public override string Reference => $"{Cia301}, object 0x1018 (identity); CiA 306 [DeviceInfo]";

    private protected override async Task<string?> RunChecksAsync(TestContext context, CheckList checks,
        CancellationToken ct)
    {
        var info = context.Device.CanOpenDeviceInfo;
        if (info == null) return "The EDS has no [DeviceInfo] section to compare with.";
        foreach (var (sub, name, expected) in new (int, string, uint?)[]
                 {
                     (1, "Vendor-ID", info.VendorNumber), (2, "Product code", info.ProductNumber),
                     (3, "Revision number", info.RevisionNumber)
                 })
        {
            var read = await context.Target.ReadAsync(0x1018, sub, ct).ConfigureAwait(false);
            if (expected == null)
            {
                checks.Add(new TestCheck(name, Upload(0x1018, sub), Answer(read, CanOpenDataType.Unsigned32),
                    "(not in the EDS)", TestVerdict.Skipped, "The EDS [DeviceInfo] does not give this value."));
                continue;
            }

            var value = read is { Success: true, Data.Length: 4 } ? BinaryPrimitives.ReadUInt32LittleEndian(read.Data) : (uint?)null;
            checks.Add(name, Upload(0x1018, sub), Answer(read, CanOpenDataType.Unsigned32),
                $"0x{expected:X8} (EDS {(sub switch { 1 => "VendorNumber", 2 => "ProductNumber", _ => "RevisionNumber" })})",
                value == expected,
                value == null ? "0x1018 must be readable (4 bytes)." : $"The node reports 0x{value:X8}: the EDS is for another {name.ToLowerInvariant()}.");
        }

        return null;
    }
}

/// <summary>
///     The CANopen test cases this package provides. More cases move here from the Portal one at a time;
///     <see cref="All" /> is what a runner, the Agent or a CLI offers.
/// </summary>
public static class CanOpenTests
{
    /// <summary>A fresh list of every CANopen test case, in the order a run should use.</summary>
    public static IReadOnlyList<IDeviceTest> All() => [new CanOpenIdentityTest()];

    /// <summary>What the test cases are, without running them.</summary>
    public static IReadOnlyList<TestCaseInfo> Catalog() =>
        All().Select(t => TestCaseInfo.From(t, TestProtocols.CanOpen)).ToList();
}
