namespace OneDevice.Master.IoLink.Events;

/// <summary>
///     One immutable, consistent sample of a sensor's input process data (PDin).
/// </summary>
/// <param name="ChannelNumber">Master port the sample was read from.</param>
/// <param name="RawData">PDin bytes as transmitted (IO-Link: big-endian). Do not modify.</param>
/// <param name="IsValid">PD-valid flag reported by the master; null if the master does not report it.</param>
/// <param name="Values">Decoded value of every PdIn item from the IODD, keyed by variable name.</param>
/// <param name="TimeStamp">Time the sample was read.</param>
public sealed record ProcessDataSnapshot(
    int ChannelNumber,
    byte[] RawData,
    bool? IsValid,
    IReadOnlyDictionary<string, string> Values,
    DateTime TimeStamp)
{
    /// <summary>PDin bytes as hex, e.g. "7F-FC-FD-03".</summary>
    public string RawHex => BitConverter.ToString(RawData);
}
