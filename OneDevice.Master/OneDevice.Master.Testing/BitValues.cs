namespace OneDevice.Master.Testing;

/// <summary>
///     Placing a value inside a record, as the IODD describes it: the bit offset is counted from the least significant
///     bit of the last byte. Moved here from the Portal's ValueEncoder, unchanged, because the write tests build record
///     values from item values.
/// </summary>
public static class BitValues
{
    /// <summary>
    ///     Returns a copy of <paramref name="record" /> with <paramref name="lengthInBits" /> bits at
    ///     <paramref name="bitOffset" /> replaced by <paramref name="value" />.
    /// </summary>
    public static byte[] SetBits(byte[] record, int bitOffset, int lengthInBits, ulong value)
    {
        if (lengthInBits is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(lengthInBits));
        if (bitOffset < 0 || bitOffset + lengthInBits > record.Length * 8)
            throw new ArgumentOutOfRangeException(nameof(bitOffset), "Item does not fit into the record");
        var result = (byte[])record.Clone();
        for (var bit = 0; bit < lengthInBits; bit++)
        {
            var absolute = bitOffset + bit;
            var i = result.Length - 1 - absolute / 8;
            var mask = (byte)(1 << (absolute % 8));
            result[i] = (value >> bit & 1) != 0 ? (byte)(result[i] | mask) : (byte)(result[i] & ~mask);
        }

        return result;
    }

    /// <summary>Copies a byte-aligned item (e.g. text inside a record) into a record copy.</summary>
    public static byte[] SetBytes(byte[] record, int bitOffset, int lengthInBits, byte[] data)
    {
        if (bitOffset % 8 != 0 || lengthInBits % 8 != 0)
            throw new ArgumentException("Only byte-aligned items can be set as bytes");
        var length = lengthInBits / 8;
        var start = record.Length - bitOffset / 8 - length;
        if (start < 0 || data.Length > length) throw new ArgumentOutOfRangeException(nameof(data));
        var result = (byte[])record.Clone();
        Array.Clear(result, start, length);
        Array.Copy(data, 0, result, start, data.Length);
        return result;
    }
}
