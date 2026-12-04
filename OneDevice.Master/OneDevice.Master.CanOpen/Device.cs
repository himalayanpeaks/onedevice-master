using System.ComponentModel;
using DeviceDescriptor.Abstract.Variables;
using DeviceDescriptor.CanOpen;
using DeviceDescriptor.CanOpen.Variables;
using OneDevice.Framework.Libs.Validator;
using OneDevice.Master.Abstract;
using OneDevice.Master.CanOpen.Channels;
using OneDevice.Master.CanOpen.Events;
using OneDevice.Master.CanOpen.Products;
using Serilog;
using MasterError = OneDevice.Master.Abstract.Contracts.Definition.Error;
using MasterMode = OneDevice.Master.Abstract.Contracts.Definition.Mode;

namespace OneDevice.Master.CanOpen
{
    /// <summary>
    ///     CANopen master as an <see cref="Abstract.Contracts.IMaster" />: the selected channel
    ///     (<see cref="IMaster.SelectSensorAtPort" />) is the node-ID, and every call afterwards talks to that node.
    ///     Parameters are the EDS entries of the descriptor; they are read and written over SDO.
    /// </summary>
    public class Device : CommonDevice<DeviceParams, ChannelParams, Variable>
    {
        private readonly ICanOpenMasterHAL _hal;
        private ProcessDataSnapshot? _latestProcessData;

        public Device(string name, IValidator validator, ICanOpenMasterHAL hal, Descriptor? descriptor = null)
            : base(new DeviceParams(name), validator, [], descriptor ?? EmptyDescriptor())
        {
            _hal = hal;
            Parameters.PropertyChanged += Parameters_PropertyChanged;
            _hal.AttachToProcessDataEvent(OnHalData);
            for (var i = 0; i < _hal.NumberOfChannels; i++)
                Elements.Add(new Channel(new ChannelParams($"Node {i}")));
        }

        /// <summary>The HAL, for CANopen services beyond <see cref="Abstract.Contracts.IMaster" /> (NMT, scan, raw SDO).</summary>
        public ICanOpenMasterHAL Hal => _hal;

        /// <summary>Node-ID currently selected (<see cref="IMaster.SelectSensorAtPort" />).</summary>
        public int NodeId => _hal.SensorPortNumber;

        /// <summary>Identity of the selected node, read by <see cref="ConnectSensor" />.</summary>
        public CanOpenIdentity? Identity { get; private set; }

        /// <summary>TPDO mapping of the selected node, read by <see cref="ConnectSensor" />.</summary>
        public TpdoMapping Mapping => _hal.CurrentTpdoMapping;

        public ProcessDataSnapshot? LatestProcessData => Volatile.Read(ref _latestProcessData);

        /// <summary>Raised once per change of the selected node's process data (on the announcer thread).</summary>
        public event EventHandler<ProcessDataSnapshot>? ProcessDataUpdated;

        /// <summary>Raised for an EMCY of any node (on the announcer thread).</summary>
        public event EventHandler<EmergencyEventArgs>? EmergencyReceived;

        /// <summary>Raised when a node's NMT state changed, it booted or its heartbeat stopped (on the announcer thread).</summary>
        public event EventHandler<NmtStateChangedEventArgs>? NmtStateChanged;

        /// <summary>Sets the EDS used to name and decode the selected node's objects.</summary>
        public void UseDescriptor(Descriptor descriptor) => _descriptor = descriptor;

        private static Descriptor EmptyDescriptor() => new(new DeviceVariables<Variable>(),
            new EdsFileInfo(null, null, null, null, null, null, null, null),
            new EdsDeviceInfo(null, null, null, null, null, null, [], false, false, 0, 0, 0, false), [], null);

        private Descriptor Eds => (Descriptor)_descriptor;

        private void Parameters_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(Parameters.SelectedChannel):
                    _hal.SensorPortNumber = Parameters.SelectedChannel;
                    Identity = null;
                    break;
                case nameof(Parameters.Mode):
                    if (Parameters.Mode == MasterMode.ProcessData) _hal.StartProcessDataAnnouncer();
                    else _hal.StopProcessDataAnnouncer();
                    break;
            }
        }

        private void OnHalData(object sender, CanOpenDataHAL e)
        {
            switch (e.Kind)
            {
                case CanOpenSampleKind.ProcessData:
                    var snapshot = new ProcessDataSnapshot(e.ChannelNumber, e.ProcessData, _hal.CurrentTpdoMapping,
                        Decode(e.ProcessData, _hal.CurrentTpdoMapping), e.TimeStamp);
                    Volatile.Write(ref _latestProcessData, snapshot);
                    ProcessDataUpdated?.Invoke(this, snapshot);
                    break;
                case CanOpenSampleKind.Emergency:
                    EmergencyReceived?.Invoke(this, new EmergencyEventArgs(e.ChannelNumber, e.EmergencyCode,
                        e.ErrorRegister, e.ManufacturerData, e.TimeStamp));
                    break;
                case CanOpenSampleKind.NmtStateChanged:
                    NmtStateChanged?.Invoke(this, new NmtStateChangedEventArgs(e.ChannelNumber, e.NmtState,
                        e.PreviousNmtState, e.BootUp, e.HeartbeatLost, e.TimeStamp));
                    break;
            }
        }

        /// <summary>Values of the mapped objects in <paramref name="processData" />, typed by the EDS where it knows them.</summary>
        public IReadOnlyDictionary<string, string> Decode(byte[] processData, TpdoMapping mapping)
        {
            var values = new Dictionary<string, string>();
            foreach (var entry in mapping.Entries)
            {
                var bytes = CanOpenValueCodec.ExtractBits(processData, entry.BitOffset, entry.BitLength);
                var variable = Eds.Find(entry.Index, entry.Subindex);
                var key = variable?.Name ?? $"0x{entry.Index:X4}.{entry.Subindex}";
                values[key] = variable != null && CanOpenValueCodec.TryDecode(variable.CanOpenDataType, bytes, out var v)
                    ? v
                    : Convert.ToHexString(bytes);
            }

            return values;
        }

        // ---------------------------------------------------------------- connection

        protected override int OpenConnection(string initString) => (int)_hal.Open(initString, Validator);

        protected override int CloseConnection()
        {
            _hal.StopProcessDataAnnouncer();
            return (int)_hal.Close();
        }

        /// <summary>
        ///     Reads the selected node's identity and TPDO mapping and starts the announcer. The node's NMT state is not
        ///     changed: PDOs arrive once the node is operational (<see cref="SendNmt" />).
        /// </summary>
        public override int ConnectSensor()
        {
            Identity = _hal.ReadIdentity(out var error);
            if (Identity == null)
            {
                Log.Warning("CANopen node {Node}: identity could not be read: {Error}", NodeId, error.Describe());
                return (int)MasterError.SensorCommunicationError;
            }

            _hal.ReadTpdoMapping();
            _hal.StartProcessDataAnnouncer();
            Log.Information("CANopen node {Node}: vendor 0x{Vendor:X8}, product 0x{Product:X8}, {Name}", NodeId,
                Identity.VendorId, Identity.ProductCode, Identity.DeviceName ?? "no device name");
            return 0;
        }

        public override int DisconnectSensor()
        {
            _hal.StopProcessDataAnnouncer();
            return 0;
        }

        /// <summary>Sends an NMT command to the selected node (or all nodes with <paramref name="allNodes" />).</summary>
        public int SendNmt(NmtCommand command, bool allNodes = false) =>
            _hal.SendNmt(command, allNodes ? 0 : NodeId) ? 0 : (int)MasterError.SensorCommunicationError;

        public NmtState NmtState => _hal.GetNmtState(NodeId);

        /// <summary>Node-IDs that answer on the bus (read-only scan).</summary>
        public IReadOnlyList<int> ScanNodes(TimeSpan? timeoutPerNode = null, IProgress<int>? progress = null,
            CancellationToken cancellationToken = default) =>
            _hal.ScanNodes(timeoutPerNode ?? TimeSpan.FromMilliseconds(50), progress, cancellationToken);

        // ---------------------------------------------------------------- parameters

        /// <summary>Raw SDO read of the selected node.</summary>
        public SdoResult ReadObject(int index, int subindex) => _hal.SdoUpload((ushort)index, (byte)subindex);

        /// <summary>Raw SDO write to the selected node.</summary>
        public SdoResult WriteObject(int index, int subindex, byte[] data) =>
            _hal.SdoDownload((ushort)index, (byte)subindex, data);

        protected override int ReadParam(BasicVariable param)
        {
            TrySetVariableValue(param, null);
            if (param is not Variable variable) return (int)MasterError.ParameterNotFound;
            var result = _hal.SdoUpload((ushort)variable.Index, (byte)variable.Subindex);
            if (!result.Success)
            {
                Log.Warning("CANopen node {Node}: read {Name} failed: {Error}", NodeId, variable.Name, result.Describe());
                return (int)MasterError.SensorCommunicationError;
            }

            if (!CanOpenValueCodec.TryDecode(variable.CanOpenDataType, result.Data, out var value))
            {
                TrySetVariableValue(param, Convert.ToHexString(result.Data));
                Log.Warning("CANopen node {Node}: {Name}: {Length} bytes do not fit {Type}", NodeId, variable.Name,
                    result.Data.Length, variable.CanOpenDataType);
                return (int)MasterError.SensorCommunicationError;
            }

            TrySetVariableValue(param, value);
            return 0;
        }

        protected override int WriteParam(BasicVariable param)
        {
            if (param is not Variable variable || string.IsNullOrEmpty(param.Value))
                return (int)MasterError.ParameterNotFound;
            if (!CanOpenValueCodec.TryEncode(variable.CanOpenDataType, param.Value, out var data, out var error))
            {
                Log.Error("CANopen: {Name}: {Error}", variable.Name, error);
                return (int)MasterError.ParameterNotFound;
            }

            var result = _hal.SdoDownload((ushort)variable.Index, (byte)variable.Subindex, data);
            if (result.Success) return 0;
            Log.Warning("CANopen node {Node}: write {Name} failed: {Error}", NodeId, variable.Name, result.Describe());
            return (int)MasterError.SensorCommunicationError;
        }

        protected override int WriteCommand(BasicVariable command) => WriteParam(command);

        protected override string GetErrorAsText(int errorCode) =>
            Enum.IsDefined(typeof(MasterError), errorCode) ? ((MasterError)errorCode).ToString() : "UnknownError";
    }
}
