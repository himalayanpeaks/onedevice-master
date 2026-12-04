using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using OneDevice.Framework.Libs.Announcer;
using OneDevice.Framework.Libs.Validator;
using Serilog;
using ConnectionError = OneDevice.Module.Definition.ConnectionError;

namespace OneDevice.Master.CanOpen.Products
{
    /// <summary>
    ///     CANopen master on a CAN adapter (Ixxat by default): NMT master, SDO client, heartbeat / boot-up / EMCY
    ///     consumer and TPDO decoder for up to 127 nodes.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The bus is made to look like a point-to-point master: <see cref="SensorPortNumber" /> is the node-ID, and
    ///         SDO, identity and PDO calls refer to that node only. NMT states and EMCY messages are tracked for all nodes
    ///         and published with the sending node's ID as <see cref="CanOpenDataHAL.ChannelNumber" />.
    ///     </para>
    ///     <para>
    ///         Process data: CANopen TPDOs are configurable per device, so the master never assumes a layout. It reads the
    ///         node's current TPDO communication (0x1800..0x1803) and mapping (0x1A00..0x1A03) parameters
    ///         (<see cref="ReadTpdoMapping" />), listens for those COB-IDs, and publishes the concatenation of the valid
    ///         TPDOs. The mapping is only read, never written. PDOs only flow while the node is NMT operational; the
    ///         master never changes a node's NMT state by itself.
    ///     </para>
    /// </remarks>
    public sealed class CanOpenMaster : DataTunnel<CanOpenDataHAL>, ICanOpenMasterHAL, IDisposable
    {
        public const int MaxNodeId = 127;
        private const int MaxQueuedEvents = 500;
        private const int MaxSegmentedBytes = 1024 * 1024;

        private readonly ICanBus _bus;

        // SDO: one transfer at a time; the receive thread hands answers of the node in transfer to the waiting caller.
        private readonly object _sdoLock = new();
        private readonly BlockingCollection<byte[]> _sdoResponses = new(new ConcurrentQueue<byte[]>());
        private volatile int _sdoNode;

        // NMT state per node from heartbeat / boot-up.
        private readonly object _stateLock = new();
        private readonly NmtState[] _nmt = new NmtState[MaxNodeId + 1];
        private readonly DateTime[] _lastHeartbeat = new DateTime[MaxNodeId + 1];
        private readonly TimeSpan[] _heartbeatInterval = new TimeSpan[MaxNodeId + 1];
        private readonly bool[] _heard = new bool[MaxNodeId + 1];

        private readonly ConcurrentQueue<CanOpenDataHAL> _events = new();

        // PDO: mapping and process data buffer per node, and which COB-ID belongs to which node / TPDO.
        private readonly object _pdoLock = new();
        private readonly Dictionary<int, (TpdoMapping Mapping, byte[] Buffer)> _pdo = new();
        private readonly Dictionary<uint, (int Node, TpdoInfo Tpdo)> _cobIds = new();
        private bool _processDataChanged;

        private readonly object _announcerLock = new();
        private bool _isAnnouncerRunning;
        private int _selectedNode = 1;

        public CanOpenMaster(ICanBus? bus = null)
        {
            _bus = bus ?? (OperatingSystem.IsWindowsVersionAtLeast(7)
                ? new IxxatCanBus()
                : throw new PlatformNotSupportedException("The Ixxat VCI driver is only available on Windows."));
            _bus.FrameReceived += OnFrame;
            Array.Fill(_nmt, NmtState.Unknown);
        }

        /// <summary>Node-IDs 0..127; channel 0 is not a node (only used for NMT "all nodes").</summary>
        public int NumberOfChannels => MaxNodeId + 1;

        public int SensorPortNumber
        {
            get => Volatile.Read(ref _selectedNode);
            set
            {
                Volatile.Write(ref _selectedNode, value);
                lock (_pdoLock) _processDataChanged = _pdo.ContainsKey(value);
            }
        }

        public TimeSpan SdoTimeout { get; set; } = TimeSpan.FromMilliseconds(500);

        /// <summary>Announcer poll interval in milliseconds (default 20 ms).</summary>
        public uint ProcessDataReadDelayMs { get; set; } = 20;

        protected override TimeSpan PollInterval => TimeSpan.FromMilliseconds(ProcessDataReadDelayMs);

        /// <summary>A heartbeat counts as lost after this many missed intervals (at least <see cref="MinHeartbeatTimeout" />).</summary>
        public double HeartbeatLossFactor { get; set; } = 3;

        public TimeSpan MinHeartbeatTimeout { get; set; } = TimeSpan.FromSeconds(1.5);

        // ---------------------------------------------------------------- connection

        public ConnectionError Open(string initString, IValidator validator)
        {
            Close();
            if (!CanConnection.TryParse(initString, out var connection))
            {
                Log.Error("CANopen: '{Connection}' is not a CAN connection (e.g. {Example})", initString,
                    new CanConnectionValidator().GetExample());
                return ConnectionError.InvalidName;
            }

            try
            {
                _bus.Open(connection.Adapter, connection.BitrateKbit);
                return ConnectionError.NoError;
            }
            catch (CanBusException ex)
            {
                Log.Error("CANopen: {Error}", ex.Message);
                return ConnectionError.CommunicationError;
            }
        }

        public ConnectionError Close()
        {
            StopProcessDataAnnouncer();
            _bus.Close();
            lock (_stateLock)
            {
                Array.Fill(_nmt, NmtState.Unknown);
                Array.Clear(_lastHeartbeat);
                Array.Clear(_heard);
            }

            return ConnectionError.NoError;
        }

        public void Dispose()
        {
            Close();
            _bus.FrameReceived -= OnFrame;
            _bus.Dispose();
        }

        // ---------------------------------------------------------------- announcer

        public void StartProcessDataAnnouncer()
        {
            lock (_announcerLock)
            {
                if (_isAnnouncerRunning) return;
                StartAnnouncingData();
                _isAnnouncerRunning = true;
            }
        }

        public void StopProcessDataAnnouncer()
        {
            lock (_announcerLock)
            {
                if (!_isAnnouncerRunning) return;
                StopAnnouncingData();
                _isAnnouncerRunning = false;
            }
        }

        public void AttachToProcessDataEvent(DataEventHandler processDataEventHandler) => DataEvent += processDataEventHandler;

        // One sample per poll: queued events first, then the selected node's process data when it changed.
        protected override void FetchDataForTunnel(ref CanOpenDataHAL data)
        {
            CheckHeartbeats();
            if (_events.TryDequeue(out var queued))
            {
                data = queued;
                return;
            }

            var node = SensorPortNumber;
            lock (_pdoLock)
            {
                if (!_processDataChanged || !_pdo.TryGetValue(node, out var pdo)) return;
                _processDataChanged = false;
                data = new CanOpenDataHAL
                {
                    Kind = CanOpenSampleKind.ProcessData, ChannelNumber = node, ProcessData = (byte[])pdo.Buffer.Clone()
                };
            }
        }

        private void Enqueue(CanOpenDataHAL sample)
        {
            _events.Enqueue(sample);
            while (_events.Count > MaxQueuedEvents && _events.TryDequeue(out _))
            {
            }
        }

        // ---------------------------------------------------------------- receive

        private void OnFrame(CanFrame frame)
        {
            var id = frame.Id;
            if (id is 0x000 or 0x080) return; // NMT, SYNC

            lock (_pdoLock)
            {
                if (_cobIds.TryGetValue(id, out var target))
                {
                    if (_pdo.TryGetValue(target.Node, out var pdo))
                    {
                        var length = Math.Min(Math.Min(frame.Data.Length, target.Tpdo.ByteLength),
                            pdo.Buffer.Length - target.Tpdo.ByteOffset);
                        var slot = pdo.Buffer.AsSpan(target.Tpdo.ByteOffset, Math.Max(length, 0));
                        if (!slot.SequenceEqual(frame.Data.AsSpan(0, slot.Length)))
                        {
                            frame.Data.AsSpan(0, slot.Length).CopyTo(slot);
                            if (target.Node == SensorPortNumber) _processDataChanged = true;
                        }
                    }

                    return;
                }
            }

            switch (id)
            {
                case >= 0x581 and <= 0x5FF:
                    if (id - 0x580 == _sdoNode)
                        _sdoResponses.Add(Pad8(frame.Data));
                    break;
                case >= 0x701 and <= 0x77F:
                    if (frame.Data.Length > 0) OnHeartbeat((int)(id - 0x700), frame.Data[0]);
                    break;
                case >= 0x081 and <= 0x0FF:
                    OnEmergency((int)(id - 0x080), frame.Data);
                    break;
            }
        }

        private void OnHeartbeat(int node, byte value)
        {
            var now = DateTime.UtcNow;
            var bootUp = value == 0;
            var state = bootUp ? NmtState.Initializing : ToState(value & 0x7F);
            NmtState previous;
            lock (_stateLock)
            {
                previous = _nmt[node];
                if (_lastHeartbeat[node] != default && !bootUp && previous != NmtState.Unknown)
                    _heartbeatInterval[node] = now - _lastHeartbeat[node];
                if (bootUp) _heartbeatInterval[node] = default;
                _lastHeartbeat[node] = now;
                _heard[node] = true;
                _nmt[node] = state;
            }

            if (bootUp || state != previous)
                Enqueue(new CanOpenDataHAL
                {
                    Kind = CanOpenSampleKind.NmtStateChanged, ChannelNumber = node, NmtState = state,
                    PreviousNmtState = previous, BootUp = bootUp
                });
        }

        private static NmtState ToState(int value) => value switch
        {
            0x04 => NmtState.Stopped,
            0x05 => NmtState.Operational,
            0x7F => NmtState.PreOperational,
            0x00 => NmtState.Initializing,
            _ => NmtState.Unknown
        };

        private void OnEmergency(int node, byte[] data)
        {
            if (data.Length < 3) return;
            lock (_stateLock) _heard[node] = true;
            Enqueue(new CanOpenDataHAL
            {
                Kind = CanOpenSampleKind.Emergency, ChannelNumber = node,
                EmergencyCode = BinaryPrimitives.ReadUInt16LittleEndian(data),
                ErrorRegister = data[2],
                ManufacturerData = data.Length > 3 ? data[3..] : [],
                NmtState = GetNmtState(node)
            });
        }

        private void CheckHeartbeats()
        {
            var now = DateTime.UtcNow;
            List<(int Node, NmtState Previous)>? lost = null;
            lock (_stateLock)
            {
                for (var node = 1; node <= MaxNodeId; node++)
                {
                    if (_nmt[node] == NmtState.Unknown || _lastHeartbeat[node] == default) continue;
                    if (now - _lastHeartbeat[node] <= HeartbeatTimeout(node)) continue;
                    (lost ??= []).Add((node, _nmt[node]));
                    _nmt[node] = NmtState.Unknown;
                }
            }

            if (lost == null) return;
            foreach (var (node, previous) in lost)
            {
                Log.Warning("CANopen node {Node}: heartbeat lost", node);
                Enqueue(new CanOpenDataHAL
                {
                    Kind = CanOpenSampleKind.NmtStateChanged, ChannelNumber = node, NmtState = NmtState.Unknown,
                    PreviousNmtState = previous, HeartbeatLost = true
                });
            }
        }

        // Caller holds _stateLock. Without a measured interval (one heartbeat so far) a generous default applies.
        private TimeSpan HeartbeatTimeout(int node)
        {
            var interval = _heartbeatInterval[node];
            if (interval <= TimeSpan.Zero) return TimeSpan.FromSeconds(5);
            var timeout = TimeSpan.FromTicks((long)(interval.Ticks * HeartbeatLossFactor));
            return timeout < MinHeartbeatTimeout ? MinHeartbeatTimeout : timeout;
        }

        public NmtState GetNmtState(int nodeId)
        {
            if (nodeId is < 1 or > MaxNodeId) return NmtState.Unknown;
            lock (_stateLock) return _nmt[nodeId];
        }

        public DateTime? LastHeartbeat(int nodeId)
        {
            if (nodeId is < 1 or > MaxNodeId) return null;
            lock (_stateLock) return _lastHeartbeat[nodeId] == default ? null : _lastHeartbeat[nodeId];
        }

        // ---------------------------------------------------------------- NMT

        public bool SendNmt(NmtCommand command, int nodeId)
        {
            if (nodeId is < 0 or > MaxNodeId) return false;
            try
            {
                _bus.Send(new CanFrame(0x000, [(byte)command, (byte)nodeId]));
                Log.Information("CANopen: NMT {Command} to node {Node}", command, nodeId == 0 ? "all" : nodeId);
                return true;
            }
            catch (CanBusException ex)
            {
                Log.Warning("CANopen: NMT {Command} could not be sent: {Error}", command, ex.Message);
                return false;
            }
        }

        // ---------------------------------------------------------------- SDO

        public SdoResult SdoUpload(ushort index, byte subIndex) => SdoUploadFrom(SensorPortNumber, index, subIndex, SdoTimeout);

        public SdoResult SdoDownload(ushort index, byte subIndex, byte[] data) =>
            SdoDownloadTo(SensorPortNumber, index, subIndex, data, SdoTimeout);

        internal SdoResult SdoUploadFrom(int node, ushort index, byte sub, TimeSpan timeout)
        {
            if (node is < 1 or > MaxNodeId) return SdoResult.Abort(SdoAbortCodes.GeneralError);
            lock (_sdoLock)
            {
                if (!_bus.IsOpen) return SdoResult.Abort(SdoAbortCodes.NotSent);
                BeginTransfer(node);
                try
                {
                    var request = Request(node, index, sub, 0x40, []);
                    if (!Exchange(node, request, timeout, out var r, out var failure)) return failure;
                    if (r[0] >> 5 != 2 || !SameObject(r, index, sub))
                        return AbortTransfer(node, index, sub, SdoAbortCodes.InvalidCommandSpecifier);

                    if ((r[0] & 0x02) != 0) // expedited: data in the response
                    {
                        var length = (r[0] & 0x01) != 0 ? 4 - (r[0] >> 2 & 0x03) : 4;
                        return SdoResult.Ok(r[4..(4 + length)]);
                    }

                    // Segmented upload.
                    var size = (r[0] & 0x01) != 0 ? (int)BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(4)) : -1;
                    if (size > MaxSegmentedBytes) return AbortTransfer(node, index, sub, SdoAbortCodes.OutOfMemory);
                    var data = new List<byte>(size > 0 ? size : 64);
                    var toggle = 0;
                    while (true)
                    {
                        if (!Exchange(node, [(byte)(0x60 | toggle << 4), 0, 0, 0, 0, 0, 0, 0], timeout, out r, out failure))
                            return failure;
                        if (r[0] >> 5 != 0) return AbortTransfer(node, index, sub, SdoAbortCodes.InvalidCommandSpecifier);
                        if ((r[0] >> 4 & 1) != toggle)
                            return AbortTransfer(node, index, sub, SdoAbortCodes.ToggleBitNotAlternated);
                        var unused = r[0] >> 1 & 0x07;
                        data.AddRange(r.AsSpan(1, 7 - unused).ToArray());
                        if (data.Count > MaxSegmentedBytes) return AbortTransfer(node, index, sub, SdoAbortCodes.OutOfMemory);
                        if ((r[0] & 0x01) != 0) break;
                        toggle ^= 1;
                    }

                    return SdoResult.Ok(size >= 0 && size < data.Count ? data.GetRange(0, size).ToArray() : data.ToArray());
                }
                finally
                {
                    _sdoNode = 0;
                }
            }
        }

        internal SdoResult SdoDownloadTo(int node, ushort index, byte sub, byte[] data, TimeSpan timeout)
        {
            if (node is < 1 or > MaxNodeId) return SdoResult.Abort(SdoAbortCodes.GeneralError);
            if (data.Length == 0) return SdoResult.Abort(SdoAbortCodes.LengthTooLow);
            if (data.Length > MaxSegmentedBytes) return SdoResult.Abort(SdoAbortCodes.OutOfMemory);
            lock (_sdoLock)
            {
                if (!_bus.IsOpen) return SdoResult.Abort(SdoAbortCodes.NotSent);
                BeginTransfer(node);
                try
                {
                    if (data.Length <= 4)
                    {
                        var cs = (byte)(0x23 | (4 - data.Length) << 2); // expedited, size indicated
                        if (!Exchange(node, Request(node, index, sub, cs, data), timeout, out var r, out var failure))
                            return failure;
                        return r[0] == 0x60 && SameObject(r, index, sub)
                            ? SdoResult.Ok([])
                            : AbortTransfer(node, index, sub, SdoAbortCodes.InvalidCommandSpecifier);
                    }

                    var size = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)data.Length);
                    if (!Exchange(node, Request(node, index, sub, 0x21, size), timeout, out var init, out var initFailure))
                        return initFailure;
                    if (init[0] != 0x60 || !SameObject(init, index, sub))
                        return AbortTransfer(node, index, sub, SdoAbortCodes.InvalidCommandSpecifier);

                    var toggle = 0;
                    for (var offset = 0; offset < data.Length;)
                    {
                        var chunk = Math.Min(7, data.Length - offset);
                        var last = offset + chunk == data.Length;
                        var segment = new byte[8];
                        segment[0] = (byte)(toggle << 4 | (7 - chunk) << 1 | (last ? 1 : 0));
                        data.AsSpan(offset, chunk).CopyTo(segment.AsSpan(1));
                        if (!Exchange(node, segment, timeout, out var r, out var failure)) return failure;
                        if ((r[0] & 0xE0) != 0x20) return AbortTransfer(node, index, sub, SdoAbortCodes.InvalidCommandSpecifier);
                        if ((r[0] >> 4 & 1) != toggle)
                            return AbortTransfer(node, index, sub, SdoAbortCodes.ToggleBitNotAlternated);
                        offset += chunk;
                        toggle ^= 1;
                    }

                    return SdoResult.Ok([]);
                }
                finally
                {
                    _sdoNode = 0;
                }
            }
        }

        private void BeginTransfer(int node)
        {
            while (_sdoResponses.TryTake(out _))
            {
            }

            _sdoNode = node;
        }

        private static byte[] Request(int node, ushort index, byte sub, byte commandSpecifier, byte[] data)
        {
            var frame = new byte[8];
            frame[0] = commandSpecifier;
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(1), index);
            frame[3] = sub;
            data.AsSpan(0, Math.Min(4, data.Length)).CopyTo(frame.AsSpan(4));
            return frame;
        }

        // Sends one SDO frame and waits for the answer. False with the result to return on timeout, abort or send error.
        private bool Exchange(int node, byte[] request, TimeSpan timeout, out byte[] response, out SdoResult failure)
        {
            response = [];
            failure = SdoResult.Abort(SdoAbortCodes.GeneralError);
            try
            {
                _bus.Send(new CanFrame((uint)(0x600 + node), request));
            }
            catch (CanBusException ex)
            {
                Log.Warning("CANopen node {Node}: SDO request could not be sent: {Error}", node, ex.Message);
                failure = SdoResult.Abort(SdoAbortCodes.NotSent);
                return false;
            }

            if (!_sdoResponses.TryTake(out var answer, timeout))
            {
                var index = BinaryPrimitives.ReadUInt16LittleEndian(request.AsSpan(1));
                failure = AbortTransfer(node, index, request[3], SdoAbortCodes.Timeout);
                return false;
            }

            if (answer[0] == 0x80) // abort from the node
            {
                failure = SdoResult.Abort(BinaryPrimitives.ReadUInt32LittleEndian(answer.AsSpan(4)));
                return false;
            }

            response = answer;
            return true;
        }

        // Tells the node the transfer is over (best effort) and returns the abort for the caller.
        private SdoResult AbortTransfer(int node, ushort index, byte sub, uint code)
        {
            var frame = Request(node, index, sub, 0x80, []);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), code);
            try
            {
                _bus.Send(new CanFrame((uint)(0x600 + node), frame));
            }
            catch (CanBusException)
            {
                // the transfer is aborted either way
            }

            return SdoResult.Abort(code);
        }

        private static bool SameObject(byte[] response, ushort index, byte sub) =>
            BinaryPrimitives.ReadUInt16LittleEndian(response.AsSpan(1)) == index && response[3] == sub;

        private static byte[] Pad8(byte[] data)
        {
            if (data.Length >= 8) return data;
            var padded = new byte[8];
            data.CopyTo(padded, 0);
            return padded;
        }

        // ---------------------------------------------------------------- identity, PDO mapping, scan

        public CanOpenIdentity? ReadIdentity(out SdoResult error)
        {
            var vendor = SdoUpload(0x1018, 1);
            error = vendor;
            if (!vendor.Success || vendor.Data.Length < 4) return null;
            var product = SdoUpload(0x1018, 2);
            return new CanOpenIdentity(
                BinaryPrimitives.ReadUInt32LittleEndian(vendor.Data),
                product is { Success: true, Data.Length: >= 4 } ? BinaryPrimitives.ReadUInt32LittleEndian(product.Data) : 0,
                ReadUInt32(0x1018, 3), ReadUInt32(0x1018, 4), ReadUInt32(0x1000, 0),
                ReadString(0x1008), ReadString(0x1009), ReadString(0x100A));
        }

        private uint? ReadUInt32(ushort index, byte sub)
        {
            var result = SdoUpload(index, sub);
            return result is { Success: true, Data.Length: >= 4 } ? BinaryPrimitives.ReadUInt32LittleEndian(result.Data) : null;
        }

        private string? ReadString(ushort index)
        {
            var result = SdoUpload(index, 0);
            if (!result.Success || result.Data.Length == 0) return null;
            var text = Encoding.Latin1.GetString(result.Data).TrimEnd('\0').Trim();
            return text.Length > 0 ? text : null;
        }

        public TpdoMapping CurrentTpdoMapping
        {
            get
            {
                lock (_pdoLock) return _pdo.TryGetValue(SensorPortNumber, out var pdo) ? pdo.Mapping : TpdoMapping.None;
            }
        }

        public TpdoMapping ReadTpdoMapping()
        {
            var node = SensorPortNumber;
            var tpdos = new List<TpdoInfo>();
            var byteOffset = 0;
            for (var p = 0; p < 4; p++)
            {
                var com = SdoUploadFrom(node, (ushort)(0x1800 + p), 1, SdoTimeout);
                if (!com.Success)
                {
                    if (com.AbortCode is SdoAbortCodes.Timeout or SdoAbortCodes.NotSent) break; // node not reachable
                    continue; // the TPDO does not exist
                }

                var raw = com.Data.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(com.Data) : 0x80000000u;
                var enabled = (raw & 0x80000000u) == 0;
                var cobId = raw & 0x7FF;
                var transmission = SdoUploadFrom(node, (ushort)(0x1800 + p), 2, SdoTimeout);
                var count = SdoUploadFrom(node, (ushort)(0x1A00 + p), 0, SdoTimeout);
                var objects = count is { Success: true, Data.Length: >= 1 } ? Math.Min((int)count.Data[0], 64) : 0;

                var mapped = new List<(int Index, int Sub, int Bits)>();
                for (var i = 1; i <= objects; i++)
                {
                    var entry = SdoUploadFrom(node, (ushort)(0x1A00 + p), (byte)i, SdoTimeout);
                    if (!entry.Success || entry.Data.Length < 4) break;
                    var value = BinaryPrimitives.ReadUInt32LittleEndian(entry.Data);
                    mapped.Add(((int)(value >> 16), (int)(value >> 8 & 0xFF), (int)(value & 0xFF)));
                }

                var bits = mapped.Sum(m => m.Bits);
                var length = (bits + 7) / 8;
                var valid = enabled && mapped.Count > 0 && length is > 0 and <= 8;
                var entries = new List<PdoMappingEntry>();
                if (valid)
                {
                    var bit = byteOffset * 8;
                    foreach (var (index, sub, width) in mapped)
                    {
                        entries.Add(new PdoMappingEntry(p + 1, index, sub, width, bit));
                        bit += width;
                    }
                }

                tpdos.Add(new TpdoInfo(p + 1, cobId, valid,
                    transmission is { Success: true, Data.Length: >= 1 } ? transmission.Data[0] : 0,
                    valid ? byteOffset : 0, valid ? length : 0, entries));
                if (valid) byteOffset += length;
            }

            var mapping = new TpdoMapping(tpdos);
            lock (_pdoLock)
            {
                _pdo[node] = (mapping, new byte[mapping.ByteLength]);
                _cobIds.Clear();
                foreach (var (n, pdo) in _pdo)
                foreach (var tpdo in pdo.Mapping.Valid)
                    _cobIds[tpdo.CobId] = (n, tpdo);
                _processDataChanged = false;
            }

            Log.Information("CANopen node {Node}: {Count} TPDO(s) mapped, {Bytes} bytes of process data", node,
                mapping.Valid.Count(), mapping.ByteLength);
            return mapping;
        }

        public IReadOnlyList<int> ScanNodes(TimeSpan timeoutPerNode, IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var found = new SortedSet<int>();
            lock (_stateLock)
                for (var node = 1; node <= MaxNodeId; node++)
                    if (_heard[node])
                        found.Add(node);

            for (var node = 1; node <= MaxNodeId; node++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(node);
                if (found.Contains(node)) continue;
                var result = SdoUploadFrom(node, 0x1018, 1, timeoutPerNode);
                if (result.AbortCode == SdoAbortCodes.NotSent) break; // adapter not usable: stop scanning
                // Any answer, also an abort, means a node with this ID exists.
                if (result.Success || result.AbortCode != SdoAbortCodes.Timeout) found.Add(node);
            }

            Log.Information("CANopen scan: {Count} node(s) found: {Nodes}", found.Count, string.Join(", ", found));
            return found.ToList();
        }
    }
}
