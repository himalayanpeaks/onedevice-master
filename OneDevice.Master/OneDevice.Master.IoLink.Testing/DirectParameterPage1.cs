using System.Globalization;
using OneDevice.Master.Testing;

namespace OneDevice.Master.IoLink.Testing;

/// <summary>
///     Direct Parameter Page 1 (ISDU index 0x0000, 16 bytes), IO-Link Interface Spec B.1:
///     0x02 MinCycleTime, 0x03 M-sequence capability, 0x04 RevisionID, 0x05 ProcessDataIn,
///     0x07–0x08 VendorID, 0x09–0x0B DeviceID.
/// </summary>
public sealed record DirectParameterPage1(byte[] Raw)
{
    public const int Index = 0x0000;

    public byte MinCycleTimeRaw => Raw[2];
    public byte MSequenceCapability => Raw[3];
    public byte RevisionIdRaw => Raw[4];
    public byte ProcessDataInRaw => Raw[5];
    public int VendorId => Raw[7] << 8 | Raw[8];
    public int DeviceId => Raw[9] << 16 | Raw[10] << 8 | Raw[11];

    /// <summary>MinCycleTime bits 7–6: 0 = 0.1 ms, 1 = 0.4 ms (+6.4 ms), 2 = 1.6 ms (+32 ms), 3 = reserved.</summary>
    public int TimeBase => MinCycleTimeRaw >> 6;

    /// <summary>MinCycleTime bits 5–0.</summary>
    public int Multiplier => MinCycleTimeRaw & 0x3F;

    /// <summary>MinCycleTime in µs, or null for the reserved time base 3.</summary>
    public int? MinCycleTimeMicroseconds => DecodeCycleTime(MinCycleTimeRaw);

    public int RevisionMajor => RevisionIdRaw >> 4;
    public int RevisionMinor => RevisionIdRaw & 0x0F;

    /// <summary>ProcessDataIn bit 6: Device supports SIO mode.</summary>
    public bool SioSupported => (ProcessDataInRaw & 0x40) != 0;

    /// <summary>Parses a read result; null with a reason when the page could not be read or is too short.</summary>
    public static (DirectParameterPage1? Page, string? Problem) From(AccessResult result)
    {
        if (!result.Success) return (null, TestText.Failure(result));
        if (result.Data.Length < 12)
            return (null, $"{TestText.Hex(result.Data)} – too short, Direct Parameter Page 1 has 16 bytes");
        return (new DirectParameterPage1(result.Data), null);
    }

    /// <summary>IO-Link cycle time coding (Interface Spec B.1.3, Table B.3).</summary>
    public static int? DecodeCycleTime(byte value)
    {
        var multiplier = value & 0x3F;
        return (value >> 6) switch
        {
            0 => multiplier * 100,
            1 => 6400 + multiplier * 400,
            2 => 32000 + multiplier * 1600,
            _ => null
        };
    }

    public static string Milliseconds(int microseconds) =>
        (microseconds / 1000m).ToString("0.0##", CultureInfo.InvariantCulture) + " ms";
}
