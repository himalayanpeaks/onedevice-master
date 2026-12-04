using OneDevice.Master.CanOpen.Products;

namespace OneDevice.Master.CanOpen.Events
{
    /// <summary>One immutable sample of a node's TPDO process data.</summary>
    /// <param name="NodeId">Node the TPDOs came from.</param>
    /// <param name="RawData">All valid TPDOs concatenated (CANopen: little-endian fields). Do not modify.</param>
    /// <param name="Values">
    ///     Decoded value of every mapped object, keyed by its EDS name when the EDS knows the object, otherwise by
    ///     "0xIIII.S". Objects the EDS does not describe are given as hex.
    /// </param>
    public sealed record ProcessDataSnapshot(
        int NodeId,
        byte[] RawData,
        TpdoMapping Mapping,
        IReadOnlyDictionary<string, string> Values,
        DateTime TimeStamp)
    {
        public string RawHex => BitConverter.ToString(RawData);
    }

    /// <summary>An emergency message (EMCY) of a node.</summary>
    /// <param name="ErrorCode">CiA 301 error code, e.g. 0x8130 "life guard / heartbeat error"; 0x0000 = error reset.</param>
    public sealed record EmergencyEventArgs(int NodeId, ushort ErrorCode, byte ErrorRegister, byte[] ManufacturerData,
        DateTime TimeStamp)
    {
        public string Describe() => EmergencyCodes.Describe(ErrorCode);
    }

    /// <summary>A node's NMT state changed, it sent a boot-up message, or its heartbeat stopped.</summary>
    public sealed record NmtStateChangedEventArgs(int NodeId, NmtState State, NmtState PreviousState, bool BootUp,
        bool HeartbeatLost, DateTime TimeStamp);

    /// <summary>EMCY error code classes (CiA 301, table 21).</summary>
    public static class EmergencyCodes
    {
        public static string Describe(ushort code) => code switch
        {
            0x0000 => "Error reset or no error",
            0x8110 => "CAN overrun (objects lost)",
            0x8120 => "CAN in error passive mode",
            0x8130 => "Life guard error or heartbeat error",
            0x8140 => "Recovered from bus off",
            0x8150 => "CAN-ID collision",
            0x8210 => "PDO not processed due to length error",
            0x8220 => "PDO length exceeded",
            0x8240 => "Unexpected SYNC data length",
            0x8250 => "RPDO timeout",
            _ => (code >> 8) switch
            {
                0x10 => "Generic error",
                0x20 or 0x21 or 0x22 or 0x23 => "Current",
                0x30 or 0x31 or 0x32 or 0x33 => "Voltage",
                0x40 or 0x41 or 0x42 => "Temperature",
                0x50 => "Device hardware",
                0x60 or 0x61 or 0x62 or 0x63 => "Device software",
                0x70 => "Additional modules",
                0x80 or 0x81 or 0x82 => "Monitoring / communication",
                0x90 => "External error",
                0xF0 => "Additional functions",
                0xFF => "Device specific",
                _ => $"Error 0x{code:X4}"
            }
        };
    }
}
