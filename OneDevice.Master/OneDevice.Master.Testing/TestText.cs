namespace OneDevice.Master.Testing;

/// <summary>Formatting shared by the test cases: what was sent, what came back, how much of it to show.</summary>
public static class TestText
{
    public static string Request(int index, int subindex, string what) =>
        $"ISDU Read index {index} (0x{index:X4}) subindex {subindex} – {what}";

    public static string WriteRequest(int index, int subindex, string what) =>
        $"ISDU Write index {index} (0x{index:X4}) subindex {subindex} – {what}";

    /// <summary>The error as the report shows it: the message plus the protocol's own code.</summary>
    public static string Failure(AccessResult r) =>
        $"Error: {r.Error ?? "read failed"}" + (r.ProtocolCode switch
        {
            null or 0 => "",
            <= 0xFFFF => $" (ISDU error 0x{r.ProtocolCode:X4})",
            var code => $" (SDO abort 0x{code:X8})"
        });

    /// <summary>Hex of the data, shortened for long parameters.</summary>
    public static string Short(byte[] data, int max = 40) =>
        data.Length <= max ? Hex(data) : $"{data.Length} bytes: {BitConverter.ToString(data, 0, max).Replace('-', ' ')} …";

    public static string Hex(byte[] data) =>
        data.Length == 0 ? "0 bytes" : $"{data.Length} bytes: {BitConverter.ToString(data).Replace('-', ' ')}";

    /// <summary>"Application Specific Tag (String, RW)" for a report label.</summary>
    public static string Describe(DeviceParameter p)
    {
        var name = string.IsNullOrWhiteSpace(p.DisplayName) ? p.Name : p.DisplayName;
        var type = p.DataType switch
        {
            DeviceDescriptor.Abstract.Definition.DataType.CHAR => "String",
            DeviceDescriptor.Abstract.Definition.DataType.Byte => "OctetString",
            var t => t.ToString()
        };
        return $"{name} ({type}, {p.Access})";
    }
}
