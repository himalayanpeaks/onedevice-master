using System.Buffers.Binary;
using System.Globalization;
using static DeviceDescriptor.Abstract.Definition;

namespace OneDevice.Master.Testing;

/// <summary>
///     IODD value limits of a parameter and the ISDU encoding of test values (big endian, IO-Link Annex F). Moved here
///     from the Portal with the write test cases that use it.
/// </summary>
public static class ParameterValues
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>Parameters with Read/Write access (subindex 0), each with the items of a RecordT, by index.</summary>
    public static List<(DeviceParameter Parameter, List<DeviceParameter> Items)> WritableParameters(DeviceModel device) =>
        device.Parameters
            .Where(v => v.Subindex == 0 && v.Access == AccessType.RW)
            .GroupBy(v => v.Index)
            .Select(g => g.First())
            .OrderBy(v => v.Index)
            .Select(p => (p, p.DataType == DataType.Record
                ? device.Parameters.Where(v => v.Index == p.Index && v.Subindex > 0)
                    .GroupBy(v => v.Subindex).Select(g => g.First())
                    .OrderBy(v => v.Subindex).ToList()
                : new List<DeviceParameter>()))
            .ToList();

    /// <summary>Smallest and largest value the data type can carry in its bit length.</summary>
    public static (long Min, long Max) TypeLimits(DeviceParameter v)
    {
        var bits = Math.Clamp(v.BitLength, 1, 64);
        return v.DataType == DataType.INT
            ? (bits >= 64 ? long.MinValue : -(1L << (bits - 1)), bits >= 64 ? long.MaxValue : (1L << (bits - 1)) - 1)
            : (0, bits >= 63 ? long.MaxValue : (1L << bits) - 1);
    }

    /// <summary>IODD ValueRange of an integer parameter, null where it is not defined.</summary>
    public static (long? Min, long? Max) IntegerRange(DeviceParameter v) =>
        (long.TryParse(v.Minimum, NumberStyles.Integer, Invariant, out var min) ? min : null,
            long.TryParse(v.Maximum, NumberStyles.Integer, Invariant, out var max) ? max : null);

    /// <summary>IODD ValueRange of a Float32 parameter, null where it is not defined.</summary>
    public static (float? Min, float? Max) FloatRange(DeviceParameter v) =>
        (float.TryParse(v.Minimum, NumberStyles.Float, Invariant, out var min) ? min : null,
            float.TryParse(v.Maximum, NumberStyles.Float, Invariant, out var max) ? max : null);

    /// <summary>IODD SingleValues of an integer parameter, in IODD order.</summary>
    public static List<long> SingleValues(DeviceParameter v) =>
        (v.Valid ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(s => long.TryParse(s, NumberStyles.Integer, Invariant, out var x) ? x : (long?)null)
        .OfType<long>()
        .ToList();

    /// <summary>Integer as ISDU bytes (two's complement in its bit length) and as raw bits for record placement.</summary>
    public static (byte[] Data, ulong Raw) EncodeInteger(DeviceParameter v, long value)
    {
        var bytes = Math.Max(1, (v.BitLength + 7) / 8);
        var raw = v.BitLength >= 64 ? (ulong)value : (ulong)value & ((1UL << v.BitLength) - 1);
        var data = new byte[bytes];
        for (var i = 0; i < bytes; i++) data[bytes - 1 - i] = (byte)(raw >> (8 * i));
        return (data, raw);
    }

    public static (byte[] Data, ulong Raw) EncodeFloat(float value)
    {
        var bits = BitConverter.SingleToUInt32Bits(value);
        var data = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(data, bits);
        return (data, bits);
    }

    public static string Text(float value) => value.ToString("R", Invariant);

    /// <summary>
    ///     Bits of a record item (IODD bitOffset, counted from the least significant bit of the last byte) – the inverse
    ///     of <see cref="BitValues.SetBits" />.
    /// </summary>
    public static ulong ExtractBits(byte[] record, int bitOffset, int lengthInBits)
    {
        if (lengthInBits is < 1 or > 64 || bitOffset < 0 || bitOffset + lengthInBits > record.Length * 8)
            throw new ArgumentOutOfRangeException(nameof(bitOffset), "Item does not fit into the record");
        ulong value = 0;
        for (var bit = 0; bit < lengthInBits; bit++)
        {
            var absolute = bitOffset + bit;
            if ((record[record.Length - 1 - absolute / 8] >> (absolute % 8) & 1) != 0) value |= 1UL << bit;
        }

        return value;
    }

    /// <summary>Octets of a byte-aligned record item (strings) – the inverse of <see cref="BitValues.SetBytes" />.</summary>
    public static byte[] ExtractBytes(byte[] record, int bitOffset, int lengthInBits)
    {
        var length = lengthInBits / 8;
        var start = record.Length - bitOffset / 8 - length;
        if (bitOffset % 8 != 0 || lengthInBits % 8 != 0 || start < 0)
            throw new ArgumentOutOfRangeException(nameof(bitOffset), "Item is not a byte-aligned part of the record");
        return record.AsSpan(start, length).ToArray();
    }

    /// <summary>Raw bits of a value read on its own (via subindex): big endian, masked to the item's bit length.</summary>
    public static ulong RawFromBytes(byte[] data, int lengthInBits)
    {
        ulong value = 0;
        foreach (var b in data) value = value << 8 | b;
        return lengthInBits >= 64 ? value : value & ((1UL << lengthInBits) - 1);
    }

    /// <summary>Raw bits shown as the IODD value (signed for IntegerT).</summary>
    public static string Show(DeviceParameter v, ulong raw)
    {
        if (v.DataType == DataType.INT && v.BitLength is > 0 and < 64 && (raw >> (v.BitLength - 1) & 1) != 0)
            return ((long)(raw | ~0UL << v.BitLength)).ToString(Invariant);
        if (v.DataType == DataType.Float32) return Text(BitConverter.UInt32BitsToSingle((uint)raw));
        if (v.DataType == DataType.BOOL) return raw != 0 ? "true" : "false";
        return raw.ToString(Invariant);
    }

    /// <summary>Random printable US-ASCII text (over-long strings for the negative write tests).</summary>
    public static byte[] RandomText(int length)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        return Enumerable.Range(0, length).Select(_ => (byte)alphabet[Random.Shared.Next(alphabet.Length)]).ToArray();
    }
}
