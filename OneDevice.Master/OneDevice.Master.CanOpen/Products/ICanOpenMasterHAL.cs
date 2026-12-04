using OneDevice.Module.Hal;

namespace OneDevice.Master.CanOpen.Products
{
    /// <summary>
    ///     HAL of a CANopen master (NMT master and SDO client on one CAN bus). The bus is made to look like a
    ///     point-to-point master: <see cref="SensorPortNumber" /> selects the node-ID, and every SDO, identity and PDO
    ///     call afterwards refers to that node only. Events (EMCY, heartbeat) are reported for every node.
    /// </summary>
    public interface ICanOpenMasterHAL : IHalLayer<CanOpenDataHAL>
    {
        /// <summary>Node-ID (1..127) all node-related calls refer to.</summary>
        int SensorPortNumber { get; set; }

        /// <summary>How long an SDO request waits for the node's answer (default 500 ms).</summary>
        TimeSpan SdoTimeout { get; set; }

        /// <summary>SDO upload (read) of index / subindex from the selected node; expedited or segmented.</summary>
        SdoResult SdoUpload(ushort index, byte subIndex);

        /// <summary>SDO download (write) to the selected node; expedited (1..4 bytes) or segmented.</summary>
        SdoResult SdoDownload(ushort index, byte subIndex, byte[] data);

        /// <summary>Sends an NMT command to <paramref name="nodeId" /> (0 = all nodes). False when it could not be sent.</summary>
        bool SendNmt(NmtCommand command, int nodeId);

        /// <summary>NMT state of a node from its heartbeat / boot-up messages.</summary>
        NmtState GetNmtState(int nodeId);

        /// <summary>When the node's last heartbeat or boot-up message arrived (UTC), or null.</summary>
        DateTime? LastHeartbeat(int nodeId);

        /// <summary>Reads 0x1018 (and 0x1000, 0x1008..0x100A when present) of the selected node; null when 0x1018 sub 1 fails.</summary>
        CanOpenIdentity? ReadIdentity(out SdoResult error);

        /// <summary>
        ///     Reads the selected node's TPDO1..4 communication (0x1800..) and mapping (0x1A00..) parameters and starts
        ///     decoding those TPDOs into process data. Nothing is written to the node.
        /// </summary>
        TpdoMapping ReadTpdoMapping();

        /// <summary>The mapping last read by <see cref="ReadTpdoMapping" /> for the selected node.</summary>
        TpdoMapping CurrentTpdoMapping { get; }

        /// <summary>
        ///     Finds the nodes on the bus: nodes heard from (heartbeat, boot-up, EMCY) plus every node-ID that answers an
        ///     SDO read of 0x1018 sub 1. Read-only; the selected node does not change.
        /// </summary>
        IReadOnlyList<int> ScanNodes(TimeSpan timeoutPerNode, IProgress<int>? progress = null,
            CancellationToken cancellationToken = default);
    }
}
