namespace OneDevice.Master.Testing;

/// <summary>Protocol names a <see cref="ITestTarget" /> can speak.</summary>
public static class TestProtocols
{
    public const string IoLink = "ioLink";
    public const string CanOpen = "canOpen";
}

/// <summary>
///     What a device answered, independent of the protocol. The test cases branch on <see cref="Outcome" />;
///     <see cref="ProtocolCode" /> keeps the original code (IO-Link ISDU error, CANopen SDO abort) for the report.
/// </summary>
public enum AccessOutcome
{
    /// <summary>The device accepted the request.</summary>
    Ok,

    /// <summary>The value is outside the allowed range (ISDU 0x8030–0x8032, SDO 0x06090030–0x06090032).</summary>
    OutOfRange,

    /// <summary>The object exists but cannot be written (SDO 0x06010002).</summary>
    ReadOnly,

    /// <summary>Index, subindex or object does not exist (ISDU 0x8011/0x8012, SDO 0x06020000/0x06090011).</summary>
    NotFound,

    /// <summary>The device refused the access (ISDU 0x8023, SDO 0x06010001 write-only).</summary>
    AccessDenied,

    /// <summary>Anything else, including master or transport errors; see <see cref="AccessResult.Error" />.</summary>
    Other
}

/// <summary>
///     Outcome of one parameter read or write on the device under test.
/// </summary>
/// <param name="Outcome">Neutral classification of the answer.</param>
/// <param name="Data">Data read (empty for writes and for failures).</param>
/// <param name="ProtocolCode">
///     The protocol's own error code, kept for the report: the IO-Link ISDU error (e.g. 0x8030) or the CANopen SDO
///     abort code (e.g. 0x06010002). Null when the protocol reported none.
/// </param>
/// <param name="Error">Human readable error, null on success.</param>
public sealed record AccessResult(AccessOutcome Outcome, byte[] Data, uint? ProtocolCode = null, string? Error = null)
{
    public bool Success => Outcome == AccessOutcome.Ok;

    public static AccessResult Ok(byte[] data) => new(AccessOutcome.Ok, data);

    /// <summary>A failure that has no protocol error code of its own (master or transport problem).</summary>
    public static AccessResult Failed(string error) => new(AccessOutcome.Other, [], null, error);

    /// <summary>The IO-Link ISDU error, or 0 when there is none; CANopen results report 0 here.</summary>
    public int IsduError => ProtocolCode is { } code and <= 0xFFFF ? (int)code : 0;
}

/// <summary>
///     The device under test, as the test cases reach it: one port of one master. Implemented by an adapter over a
///     master (the Agent's session, a OneDevice.Master device, or a simulated device in a unit test).
/// </summary>
public interface ITestTarget
{
    /// <summary>One of <see cref="TestProtocols" />.</summary>
    string Protocol { get; }

    /// <summary>0-based port of an IO-Link master, or the node-ID of a CANopen node.</summary>
    int Port { get; }

    /// <summary>Reads a parameter: IO-Link ISDU index/subindex, or a CANopen SDO upload.</summary>
    Task<AccessResult> ReadAsync(int index, int subindex, CancellationToken ct = default);

    /// <summary>Writes a parameter: IO-Link ISDU index/subindex, or a CANopen SDO download.</summary>
    Task<AccessResult> WriteAsync(int index, int subindex, byte[] data, CancellationToken ct = default);
}
