using OneDevice.Framework.Libs.Announcer;

namespace OneDevice.Master.CanOpen.Products
{
    /// <summary>What a <see cref="CanOpenDataHAL" /> sample carries.</summary>
    public enum CanOpenSampleKind
    {
        /// <summary>Nothing (the initial sample of the announcer).</summary>
        None,

        /// <summary>The selected node's TPDO data changed.</summary>
        ProcessData,

        /// <summary>An emergency message (EMCY, COB-ID 0x80 + node).</summary>
        Emergency,

        /// <summary>A node's NMT state changed (heartbeat), it booted (boot-up) or its heartbeat stopped.</summary>
        NmtStateChanged
    }

    /// <summary>
    ///     One sample of the CANopen master's announcer: process data of the selected node, or an event of any node.
    ///     <see cref="ChannelNumber" /> is the node-ID.
    /// </summary>
    public sealed class CanOpenDataHAL : BaseDataForAnnouncement
    {
        public CanOpenDataHAL() => TimeStamp = DateTime.Now;

        public CanOpenSampleKind Kind { get; init; }

        /// <summary>Node-ID the sample belongs to.</summary>
        public int ChannelNumber { get; init; }

        /// <summary>All valid TPDOs of the node, concatenated (see <see cref="TpdoMapping" />).</summary>
        public byte[] ProcessData { get; init; } = [];

        public bool ProcessDataChanged => Kind == CanOpenSampleKind.ProcessData;

        /// <summary>EMCY error code (CiA 301 table 21, e.g. 0x4210 "temperature exceeded"); 0x0000 = error reset.</summary>
        public ushort EmergencyCode { get; init; }

        /// <summary>Error register (object 0x1001) sent with the EMCY.</summary>
        public byte ErrorRegister { get; init; }

        /// <summary>Manufacturer-specific error field (5 bytes) of the EMCY.</summary>
        public byte[] ManufacturerData { get; init; } = [];

        public NmtState NmtState { get; init; } = NmtState.Unknown;

        public NmtState PreviousNmtState { get; init; } = NmtState.Unknown;

        /// <summary>The node sent a boot-up message.</summary>
        public bool BootUp { get; init; }

        /// <summary>The node's heartbeat stopped (state is <see cref="NmtState.Unknown" /> since).</summary>
        public bool HeartbeatLost { get; init; }
    }
}
