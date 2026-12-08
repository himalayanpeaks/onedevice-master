using System.Globalization;
using DeviceDescriptor.CanOpen;

namespace OneDevice.Master.Testing;

/// <summary>
///     Shared pieces of the CANopen test cases (EDS-described nodes), used by the protocol-neutral cases here and by
///     OneDevice.Master.CanOpen.Testing. Moved from the Portal's CanOpenTesting unchanged.
/// </summary>
internal static class CanOpenSupport
{
    public const string Cia301 = "CiA 301 V4.2.0";

    // SDO abort codes the tests expect (CiA 301, table 22).
    public const uint ObjectDoesNotExist = 0x06020000;
    public const uint SubindexDoesNotExist = 0x06090011;
    public const uint WriteOnly = 0x06010001;
    public const uint ReadOnly = 0x06010002;
    public const uint LengthMismatch = 0x06070010;
    public const uint LengthTooHigh = 0x06070012;
    public const uint LengthTooLow = 0x06070013;
    public const uint InvalidValue = 0x06090030;
    public const uint ValueTooHigh = 0x06090031;
    public const uint ValueTooLow = 0x06090032;

    /// <summary>The EDS entries of the snapshot, by index and subindex.</summary>
    public static IReadOnlyList<DeviceParameter> Entries(DeviceModel device) =>
        device.IsCanOpen ? device.Parameters.OrderBy(e => e.Index).ThenBy(e => e.Subindex).ToList() : [];

    public static EdsAccessType Access(DeviceParameter e) => e.CanOpenAccess ?? EdsAccessType.ReadWrite;

    public static CanOpenDataType Type(DeviceParameter e) => e.CanOpenDataType ?? CanOpenDataType.Unknown;

    public static string What(DeviceParameter e) =>
        $"0x{e.Index:X4} sub{e.Subindex} {e.Name} ({e.CanOpenAccess?.ToEdsText()}, {e.CanOpenDataType})";

    public static string Upload(int index, int sub) => $"SDO upload 0x{index:X4} sub{sub}";

    public static string Download(int index, int sub, byte[] data) =>
        $"SDO download 0x{index:X4} sub{sub}: {TestText.Short(data)}";

    public static string Answer(AccessResult r, CanOpenDataType? type = null)
    {
        if (!r.Success)
            return $"Error: {r.Error ?? "failed"}{(r.ProtocolCode is { } code ? $" (SDO abort 0x{code:X8})" : "")}";
        if (r.Data.Length == 0) return "Accepted";
        return type is { } t && CanOpenValueCodec.TryDecode(t, r.Data, out var value)
            ? $"{TestText.Hex(r.Data)} = {value}"
            : TestText.Hex(r.Data);
    }

    public static string Abort(uint code) => $"0x{code:X8}";

    /// <summary>The SDO abort code of a failed transfer, or null.</summary>
    public static uint? AbortCode(AccessResult r) => r.ProtocolCode;

    /// <summary>
    ///     Objects a test may send a write to that the node must reject (and that is put back when the node accepts it
    ///     anyway): readable and writable, outside the communication profile (0x1000–0x1FFF: COB-IDs, PDO setup,
    ///     heartbeat, ...), and not node-ID, bit rate or LSS settings. A wrongly accepted value there could take the node
    ///     off the bus before it is restored.
    /// </summary>
    public static bool IsSafeToProbeWithWrites(DeviceParameter e)
    {
        var access = Access(e);
        if (!access.CanRead() || !access.CanWrite()) return false;
        if (e.Index is >= 0x1000 and <= 0x1FFF) return false;
        var name = (e.ObjectName + " " + e.Name).ToLowerInvariant().Replace("-", " ").Replace("_", " ");
        return !(name.Contains("node id") || name.Contains("nodeid") || name.Contains("node address") ||
                 name.Contains("baud") || name.Contains("bit rate") || name.Contains("bitrate") || name.Contains("lss"));
    }

    /// <summary>Same value: numbers compared as numbers, text as text.</summary>
    public static bool SameValue(CanOpenDataType type, string actual, string expected)
    {
        if (type.IsString()) return actual == expected;
        return decimal.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) &&
               decimal.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var b) && a == b;
    }

    public static bool HasComparableValue(CanOpenDataType type) =>
        type.IsInteger() || type.IsReal() || type.IsString() || type == CanOpenDataType.Boolean;

    /// <summary>
    ///     Writes the stored values back (the write test cases call it in <c>finally</c>, also after a cancel) and adds
    ///     one Restore check per object.
    /// </summary>
    public static async Task RestoreAllAsync(ITestTarget target, IEnumerable<(DeviceParameter Entry, byte[] Content)> stored,
        CheckList checks)
    {
        foreach (var (e, content) in stored)
        {
            AccessResult result;
            try
            {
                result = await target.WriteAsync(e.Index, e.Subindex, content, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result = AccessResult.Failed(ex.Message);
            }

            checks.Add(new TestCheck($"Restore {What(e)}", Download(e.Index, e.Subindex, content), Answer(result),
                "Accepted – original value restored", result.Success ? TestVerdict.Passed : TestVerdict.Failed,
                result.Success ? null : "The original value could NOT be restored. Check the object."));
        }
    }

    /// <summary>The Backup check of an object whose value was stored before the test writes to it.</summary>
    public static TestCheck Backup(DeviceParameter e, byte[] content) =>
        new($"Backup {What(e)}", Upload(e.Index, e.Subindex), TestText.Hex(content), "Current value", TestVerdict.Passed,
            "Stored; written back at the end.");
}
