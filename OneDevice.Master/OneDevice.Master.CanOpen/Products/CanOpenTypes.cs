namespace OneDevice.Master.CanOpen.Products
{
    /// <summary>NMT state of a node as reported in its heartbeat / boot-up message (CiA 301).</summary>
    public enum NmtState
    {
        /// <summary>No heartbeat or boot-up seen from the node (yet), or it stopped sending them.</summary>
        Unknown = -1,

        /// <summary>Boot-up message: the node has just (re)started and enters pre-operational.</summary>
        Initializing = 0x00,

        Stopped = 0x04,

        /// <summary>SDO, PDO, EMCY and heartbeat.</summary>
        Operational = 0x05,

        /// <summary>SDO, EMCY and heartbeat; no PDOs.</summary>
        PreOperational = 0x7F
    }

    /// <summary>NMT commands (CiA 301, COB-ID 0x000).</summary>
    public enum NmtCommand : byte
    {
        Start = 0x01,
        Stop = 0x02,
        EnterPreOperational = 0x80,
        ResetNode = 0x81,
        ResetCommunication = 0x82
    }

    /// <summary>Result of an SDO transfer: the data read, or the abort code (CiA 301, table 22).</summary>
    public sealed record SdoResult(bool Success, byte[] Data, uint AbortCode)
    {
        public static SdoResult Ok(byte[] data) => new(true, data, 0);
        public static SdoResult Abort(uint code) => new(false, [], code);

        public string Describe() => Success ? "OK" : SdoAbortCodes.Describe(AbortCode);
    }

    /// <summary>SDO abort codes (CiA 301, table 22).</summary>
    public static class SdoAbortCodes
    {
        public const uint ToggleBitNotAlternated = 0x05030000;
        public const uint Timeout = 0x05040000;
        public const uint InvalidCommandSpecifier = 0x05040001;
        public const uint OutOfMemory = 0x05040005;
        public const uint UnsupportedAccess = 0x06010000;
        public const uint WriteOnly = 0x06010001;
        public const uint ReadOnly = 0x06010002;
        public const uint ObjectDoesNotExist = 0x06020000;
        public const uint CannotBeMapped = 0x06040041;
        public const uint PdoLengthExceeded = 0x06040042;
        public const uint ParameterIncompatibility = 0x06040043;
        public const uint DeviceIncompatibility = 0x06040047;
        public const uint HardwareError = 0x06060000;
        public const uint LengthMismatch = 0x06070010;
        public const uint LengthTooHigh = 0x06070012;
        public const uint LengthTooLow = 0x06070013;
        public const uint SubindexDoesNotExist = 0x06090011;
        public const uint InvalidValue = 0x06090030;
        public const uint ValueTooHigh = 0x06090031;
        public const uint ValueTooLow = 0x06090032;
        public const uint MaxLessThanMin = 0x06090036;
        public const uint GeneralError = 0x08000000;
        public const uint CannotBeStored = 0x08000020;
        public const uint CannotBeStoredLocalControl = 0x08000021;
        public const uint CannotBeStoredDeviceState = 0x08000022;
        public const uint NoObjectDictionary = 0x08000023;
        public const uint NoDataAvailable = 0x08000024;

        /// <summary>Not an abort from the node: the adapter could not send (not open, bus off).</summary>
        public const uint NotSent = 0xFFFFFFFF;

        public static string Describe(uint code) => code switch
        {
            ToggleBitNotAlternated => "Toggle bit not alternated",
            Timeout => "SDO protocol timed out (no answer from the node)",
            InvalidCommandSpecifier => "Client/server command specifier not valid or unknown",
            0x05040002 => "Invalid block size",
            0x05040003 => "Invalid sequence number",
            0x05040004 => "CRC error",
            OutOfMemory => "Out of memory",
            UnsupportedAccess => "Unsupported access to an object",
            WriteOnly => "Attempt to read a write only object",
            ReadOnly => "Attempt to write a read only object",
            ObjectDoesNotExist => "Object does not exist in the object dictionary",
            CannotBeMapped => "Object cannot be mapped to the PDO",
            PdoLengthExceeded => "The number and length of the objects to be mapped would exceed PDO length",
            ParameterIncompatibility => "General parameter incompatibility",
            DeviceIncompatibility => "General internal incompatibility in the device",
            HardwareError => "Access failed due to a hardware error",
            LengthMismatch => "Data type does not match, length of service parameter does not match",
            LengthTooHigh => "Data type does not match, length of service parameter too high",
            LengthTooLow => "Data type does not match, length of service parameter too low",
            SubindexDoesNotExist => "Sub-index does not exist",
            InvalidValue => "Invalid value for parameter",
            ValueTooHigh => "Value of parameter written too high",
            ValueTooLow => "Value of parameter written too low",
            MaxLessThanMin => "Maximum value is less than minimum value",
            0x060A0023 => "Resource not available: SDO connection",
            GeneralError => "General error",
            CannotBeStored => "Data cannot be transferred or stored to the application",
            CannotBeStoredLocalControl => "Data cannot be transferred or stored because of local control",
            CannotBeStoredDeviceState => "Data cannot be transferred or stored because of the present device state",
            NoObjectDictionary => "Object dictionary dynamic generation fails or no object dictionary is present",
            NoDataAvailable => "No data available",
            NotSent => "The request could not be sent on the CAN bus",
            _ => $"SDO abort 0x{code:X8}"
        };
    }

    /// <summary>Identity of a node: object 0x1018 and the optional name / version objects.</summary>
    public sealed record CanOpenIdentity(
        uint VendorId,
        uint ProductCode,
        uint? RevisionNumber,
        uint? SerialNumber,
        uint? DeviceType,
        string? DeviceName,
        string? HardwareVersion,
        string? SoftwareVersion);

    /// <summary>One object mapped into a TPDO.</summary>
    /// <param name="Pdo">TPDO number 1..4 (0x1A00 = TPDO1).</param>
    /// <param name="BitOffset">Bit offset in the process data buffer (all valid TPDOs concatenated, each byte-aligned).</param>
    public sealed record PdoMappingEntry(int Pdo, int Index, int Subindex, int BitLength, int BitOffset);

    /// <summary>Communication and mapping parameters of one TPDO as read from the node.</summary>
    /// <param name="Number">1..4.</param>
    /// <param name="CobId">COB-ID the node sends the TPDO with (bit 31 of 0x18xx sub 1 cleared).</param>
    /// <param name="Valid">The TPDO exists and is enabled (bit 31 "invalid" not set) and maps at least one object.</param>
    /// <param name="ByteOffset">Start of the TPDO's data in the process data buffer.</param>
    public sealed record TpdoInfo(int Number, uint CobId, bool Valid, int TransmissionType, int ByteOffset, int ByteLength,
        IReadOnlyList<PdoMappingEntry> Entries);

    /// <summary>
    ///     The TPDO layout of the selected node. Process data is the concatenation of the valid TPDOs in number order;
    ///     a TPDO's bytes are replaced when the node sends it.
    /// </summary>
    public sealed record TpdoMapping(IReadOnlyList<TpdoInfo> Tpdos)
    {
        public static TpdoMapping None { get; } = new([]);

        public IEnumerable<TpdoInfo> Valid => Tpdos.Where(t => t.Valid);

        public IEnumerable<PdoMappingEntry> Entries => Valid.SelectMany(t => t.Entries);

        public int ByteLength => Valid.Sum(t => t.ByteLength);
    }
}
