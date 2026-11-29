using OneDevice.Framework.Libs.Announcer;
using OneDevice.Framework.Libs.Validator;
using Serilog;
using System.Text.Json.Nodes;
using static OneDevice.Master.IoLink.Products.Definition;

namespace OneDevice.Master.IoLink.Products.Comtrol
{
    /// <summary>
    ///     HAL for the Comtrol (Pepperl+Fuchs Comtrol) Ethernet IO-Link master, 8 ports by default.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Two interfaces of the master are used together:
    ///         <list type="bullet">
    ///             <item>OPC UA (primary): ISDU read/write, process data and IO-Link events.</item>
    ///             <item>
    ///                 IO-Link JSON REST API: port mode / configuration and port status (REST only), and the fallback
    ///                 for every function that is not available over OPC UA (no OPC UA session, node not found or
    ///                 not implemented by the firmware).
    ///             </item>
    ///         </list>
    ///         An ISDU error reported by the device over OPC UA is returned as is; it is not retried over REST.
    ///     </para>
    ///     <para>
    ///         Init string: the master's IP address, e.g. <c>192.168.250.250</c>, optionally with the OPC UA port,
    ///         e.g. <c>192.168.250.250:4840</c>. The REST port is <see cref="RestPort" />.
    ///     </para>
    ///     <para>
    ///         Channel numbers are 0-based (channel 0 = port X1); <see cref="SensorPortNumber" /> + 1 is the
    ///         physical port number used by the master.
    ///     </para>
    /// </remarks>
    public class ComtrolMaster : DataTunnel<InternalDataHAL>, IMasterHAL
    {
        public const int DefaultNumberOfPorts = 8;

        public ComtrolMaster(int numberOfPorts = DefaultNumberOfPorts)
        {
            if (numberOfPorts < 1) throw new ArgumentOutOfRangeException(nameof(numberOfPorts));
            NumberOfChannels = numberOfPorts;
        }

        // ---------------------------------------------------------------- settings (set before Open)

        /// <summary>OPC UA server port (default 4840). Overridden by a port in the init string.</summary>
        public int OpcUaPort { get; set; } = 4840;

        /// <summary>Set to false to use the REST API only.</summary>
        public bool UseOpcUa { get; set; } = true;

        /// <summary>Accept the master's self-signed OPC UA certificate (default true).</summary>
        public bool AutoAcceptUntrustedCertificates { get; set; } = true;

        /// <summary>HTTP port of the REST API (default 80).</summary>
        public int RestPort { get; set; } = 80;

        /// <summary>Base path of the IO-Link JSON REST API (default <c>/iolink/v1</c>).</summary>
        public string RestBasePath { get; set; } = "/iolink/v1";

        /// <summary>Master number used in the REST paths (default 1).</summary>
        public int MasterNumber { get; set; } = 1;

        /// <summary>Optional user name for REST (basic auth) and OPC UA. Empty: anonymous.</summary>
        public string? Username { get; set; }

        /// <summary>Optional password for <see cref="Username" />.</summary>
        public string? Password { get; set; }

        /// <summary>REST request timeout (default 5 s).</summary>
        public TimeSpan RestTimeout { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>How long <see cref="ConnectSensorWithMaster" /> waits for the device to come online (default 5 s).</summary>
        public TimeSpan DeviceOnlineTimeout { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>Process-data poll interval in milliseconds (default 50 ms = 20 Hz).</summary>
        public uint ProcessDataReadDelayMs { get; set; } = 50;

        protected override TimeSpan PollInterval => TimeSpan.FromMilliseconds(ProcessDataReadDelayMs);

        // ---------------------------------------------------------------- state

        public int NumberOfChannels { get; }

        public int SensorPortNumber { get; set; }

        private int PhysicalPort => SensorPortNumber + 1;

        private string _host = "";
        private ComtrolOpcUaClient? _opcUa;
        private ComtrolRestClient? _rest;
        private readonly Dictionary<int, string> _deviceAliases = new();
        private readonly object _aliasLock = new();

        private readonly object _announcerLock = new();
        private bool _isAnnouncerRunning;

        // Change detection (only touched by the poll thread).
        private int _lastPolledPort = -1;
        private byte[]? _lastProcessData;
        private bool? _lastPdValid;
        private bool _lastReadFailed;
        private DateTime _nextOpcUaReconnect = DateTime.MinValue;
        private static readonly TimeSpan OpcUaReconnectInterval = TimeSpan.FromSeconds(10);

        private long _processDataPollCount;

        /// <summary>Number of process-data polls since creation (diagnostics: shows that polling is alive).</summary>
        public long ProcessDataPollCount => Interlocked.Read(ref _processDataPollCount);

        /// <summary>True while the OPC UA session is up (otherwise everything goes over REST).</summary>
        public bool IsOpcUaConnected => _opcUa?.IsConnected == true;

        // Status bits, same meaning as for the TMG master (IOLUSBIF20.h).
        private const uint StatusConnected = 0x01;
        private const uint StatusEventAvailable = 0x04;
        private const uint StatusPdValid = 0x08;
        private const uint StatusStateKnown = 0x80;

        // ---------------------------------------------------------------- connection

        public OneDevice.Module.Definition.ConnectionError Open(string initString, IValidator validator)
        {
            Close();
            var match = validator.ValidationRegex.Match(initString);
            var address = (match.Success ? match.Value : initString).Trim();
            var opcUaPort = OpcUaPort;
            var colon = address.LastIndexOf(':');
            if (colon > 0 && int.TryParse(address[(colon + 1)..], out var port))
            {
                opcUaPort = port;
                address = address[..colon];
            }
            _host = address;
            ResetChangeDetection();
            lock (_aliasLock) _deviceAliases.Clear();

            _rest = new ComtrolRestClient(_host, RestPort, RestBasePath, MasterNumber, Username, Password, RestTimeout);
            var restOk = _rest.GetMasterIdentification().Outcome != RestOutcome.CommunicationError;
            if (!restOk)
                Log.Warning("Comtrol master {Host}: REST API not reachable on port {Port}", _host, RestPort);

            var opcUaOk = false;
            if (UseOpcUa)
            {
                _opcUa = new ComtrolOpcUaClient($"opc.tcp://{_host}:{opcUaPort}", Username, Password,
                    AutoAcceptUntrustedCertificates);
                opcUaOk = _opcUa.Connect();
                _nextOpcUaReconnect = DateTime.UtcNow + OpcUaReconnectInterval;
            }

            if (!restOk && !opcUaOk)
            {
                Log.Error("Comtrol master {Host}: neither REST nor OPC UA reachable", _host);
                Close();
                return OneDevice.Module.Definition.ConnectionError.CommunicationError;
            }
            Log.Information("Comtrol master {Host}: connected (OPC UA: {OpcUa}, REST: {Rest})", _host, opcUaOk, restOk);
            return OneDevice.Module.Definition.ConnectionError.NoError;
        }

        public OneDevice.Module.Definition.ConnectionError Close()
        {
            StopProcessDataAnnouncer();
            _opcUa?.Dispose();
            _opcUa = null;
            _rest?.Dispose();
            _rest = null;
            return OneDevice.Module.Definition.ConnectionError.NoError;
        }

        // Called from the poll thread: a lost OPC UA session is re-created now and then.
        private void TryReconnectOpcUa()
        {
            if (!UseOpcUa || _opcUa == null || _opcUa.IsConnected || DateTime.UtcNow < _nextOpcUaReconnect) return;
            _nextOpcUaReconnect = DateTime.UtcNow + OpcUaReconnectInterval;
            _opcUa.Disconnect();
            _opcUa.Connect();
        }

        // ---------------------------------------------------------------- announcer

        public void StartProcessDataAnnouncer()
        {
            lock (_announcerLock)
            {
                if (_isAnnouncerRunning) return;
                StartAnnouncingData();
                _isAnnouncerRunning = true;
                Log.Information("Process data announcer started successfully.");
            }
        }

        public void StopProcessDataAnnouncer()
        {
            lock (_announcerLock)
            {
                if (!_isAnnouncerRunning) return;
                try
                {
                    StopAnnouncingData(); // waits until the announcer loop has finished
                    Log.Information("Process data announcer stopped successfully.");
                }
                catch (Exception ex)
                {
                    Log.Error($"Error while stopping process data announcer: {ex.Message}");
                }
                _isAnnouncerRunning = false;
            }
        }

        public void AttachToProcessDataEvent(DataEventHandler processDataEventHandler)
            => DataEvent += processDataEventHandler;

        private void ResetChangeDetection()
        {
            _lastProcessData = null;
            _lastPdValid = null;
            _lastReadFailed = false;
        }

        protected override void FetchDataForTunnel(ref InternalDataHAL data)
        {
            Interlocked.Increment(ref _processDataPollCount);
            TryReconnectOpcUa();

            var port = SensorPortNumber;
            if (port != _lastPolledPort)
            {
                ResetChangeDetection();
                _lastPolledPort = port;
            }

            byte[] readBuffer = [];
            var err = ProcessDataReadInputs(ref readBuffer, out var length, out var status);
            var readOk = err == t_eInternal_Return_Codes.RETURN_OK && length > 0;
            if (!readOk && !_lastReadFailed)
                Log.Warning("Process data of port {Port} couldn't be read: {Error}", port + 1, err);
            else if (readOk && _lastReadFailed)
                Log.Information("Process data of port {Port} readable again", port + 1);
            _lastReadFailed = !readOk;

            bool? isValid = (status & StatusStateKnown) != 0 ? (status & StatusPdValid) != 0 : null;

            ushort eventCode = 0;
            byte type = 0, mode = 0, instance = 0, local = 0;
            if (_opcUa != null && _opcUa.TryDequeueAnyEvent(out var eventPort, out var ioLinkEvent))
            {
                if (eventPort - 1 != port)
                {
                    // Event of another port (read while the port state was polled): published on its own, with that
                    // port's channel number. A process-data change of this port is detected again on the next poll.
                    data = new InternalDataHAL(eventPort - 1, [], 0, ioLinkEvent.EventCode, ioLinkEvent.Instance,
                        ioLinkEvent.Mode, ioLinkEvent.Type, 0, (byte)(ioLinkEvent.LocalGenerated ? 1 : 0), 0)
                    {
                        ProcessDataChanged = false
                    };
                    return;
                }
                eventCode = ioLinkEvent.EventCode;
                type = ioLinkEvent.Type;
                mode = ioLinkEvent.Mode;
                instance = ioLinkEvent.Instance;
                local = (byte)(ioLinkEvent.LocalGenerated ? 1 : 0);
            }
            var hasEvent = eventCode != 0;

            var pdValidChanged = isValid != null && isValid != _lastPdValid;
            var pdChanged = readOk && (_lastProcessData == null || !readBuffer.AsSpan().SequenceEqual(_lastProcessData));
            if (!pdChanged && !pdValidChanged && !hasEvent)
                return; // nothing new: DataTunnel publishes nothing

            if (readOk)
            {
                _lastProcessData = readBuffer;
                _lastPdValid = isValid;
            }

            data = new InternalDataHAL(port, _lastProcessData ?? readBuffer, 0, eventCode, instance, mode, type,
                (byte)(isValid == true ? 1 : 0), local, status)
            {
                ProcessDataChanged = pdChanged || pdValidChanged,
                IsProcessDataValid = isValid
            };
        }

        // ---------------------------------------------------------------- sensor connection / port mode (REST)

        public t_eInternal_Return_Codes ConnectSensorWithMaster(t_eTargetMode mode = t_eTargetMode.SM_MODE_IOLINK_OPERATE)
        {
            var err = SetMode(mode);
            if (err != t_eInternal_Return_Codes.RETURN_OK || !IsIoLinkMode(mode))
                return err;
            return WaitForDeviceOnline();
        }

        public t_eInternal_Return_Codes DisconnectSensorFromMaster()
        {
            StopProcessDataAnnouncer();
            return SetMode(t_eTargetMode.SM_MODE_IOLINK_FALLBACK);
        }

        public t_eInternal_Return_Codes SetMode(t_eTargetMode mode)
            => ConfigurePort(mode, null, null);

        public t_eInternal_Return_Codes SetMode(t_eTargetMode mode, uint cycleTimeInMicroSec)
            => ConfigurePort(mode, cycleTimeInMicroSec, null);

        /// <summary>
        ///     Sets the port mode. <paramref name="dsConfigure" /> = <see cref="t_eDsConfigureCommands.DS_CFG_DISABLED" />
        ///     switches device validation and Data Storage off; otherwise the master's current validation/backup
        ///     setting is kept (type-compatible validation needs vendor and device ID, which are not known here).
        ///     <paramref name="portDetails" /> and <paramref name="crid" /> are not configurable on this master.
        /// </summary>
        public t_eInternal_Return_Codes SetMode(t_eTargetMode mode, t_ePortModeDetails portDetails,
            t_eDsConfigureCommands dsConfigure, t_eIoLinkVersion crid)
            => ConfigurePort(mode, null, dsConfigure);

        public t_eInternal_Return_Codes SetMode(t_eTargetMode mode, uint cycleTimeInMicroSec,
            t_eDsConfigureCommands dsConfigure, t_eIoLinkVersion crid, byte aInputLength, byte outputLength)
            => ConfigurePort(mode, cycleTimeInMicroSec, dsConfigure);

        private static bool IsIoLinkMode(t_eTargetMode mode) => mode is t_eTargetMode.SM_MODE_IOLINK_OPERATE
            or t_eTargetMode.SM_MODE_IOLINK_PREOP or t_eTargetMode.SM_MODE_IOLINK_OPER_FALLBACK
            or t_eTargetMode.SM_MODE_IOLINK_PREOP_FALLBACK;

        private static string ToRestMode(t_eTargetMode mode) => mode switch
        {
            t_eTargetMode.SM_MODE_RESET => "DEACTIVATED",
            t_eTargetMode.SM_MODE_SIO_INPUT => "DIGITAL_INPUT",
            t_eTargetMode.SM_MODE_SIO_OUTPUT => "DIGITAL_OUTPUT",
            t_eTargetMode.SM_MODE_IOLINK_FALLBACK => "DIGITAL_INPUT", // leave IO-Link, port falls back to SIO
            _ => "IOLINK_AUTOSTART"
        };

        private static byte FromRestMode(string? mode) => mode switch
        {
            "DEACTIVATED" => (byte)t_eTargetMode.SM_MODE_RESET,
            "DIGITAL_INPUT" => (byte)t_eTargetMode.SM_MODE_SIO_INPUT,
            "DIGITAL_OUTPUT" => (byte)t_eTargetMode.SM_MODE_SIO_OUTPUT,
            "IOLINK_AUTOSTART" or "IOLINK_MANUAL" => (byte)t_eTargetMode.SM_MODE_IOLINK_OPERATE,
            _ => 0
        };

        private t_eInternal_Return_Codes ConfigurePort(t_eTargetMode mode, uint? cycleTimeInMicroSec,
            t_eDsConfigureCommands? dsConfigure)
        {
            var rest = _rest;
            var port = PhysicalPort;
            var current = rest?.GetPortConfiguration(port);

            // Firmware without the REST API (e.g. ICE2/ICE3 EtherNet/IP): the port configuration is only readable,
            // over OPC UA. It is set in the master's web interface.
            if (current is not { IsOk: true } && ConfigurePortOverOpcUa(mode, dsConfigure) is { } viaOpcUa)
                return viaOpcUa;
            if (rest == null || current == null) return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;

            // Read-modify-write, so settings not handled here (cycle time, validation, ...) are kept.
            var config = current.Value.IsOk && current.Value.Body is JsonObject existing
                ? (JsonObject)existing.DeepClone()
                : new JsonObject();
            config["mode"] = ToRestMode(mode);

            if (dsConfigure == t_eDsConfigureCommands.DS_CFG_DISABLED)
                config["validationAndBackup"] = "NO_DEVICE_CHECK";

            if (cycleTimeInMicroSec is > 0)
            {
                var ms = cycleTimeInMicroSec.Value / 1000.0;
                // 0 / missing = "as fast as possible" (free running) on the master.
                if (config["cycleTime"] is JsonObject cycle)
                {
                    var unit = cycle["unit"]?.ToString();
                    cycle["value"] = unit == "us" || unit == "µs" ? cycleTimeInMicroSec.Value : ms;
                }
                else
                    config["cycleTime"] = new JsonObject { ["value"] = ms, ["unit"] = "ms" };
            }

            var result = rest.SetPortConfiguration(port, config);
            if (!result.IsOk)
            {
                Log.Error("Comtrol port {Port}: setting mode {Mode} failed: {Outcome} {Message}", port, config["mode"],
                    result.Outcome, result.Message);
                return ToReturnCode(result.Outcome);
            }

            Log.Information("Comtrol port {Port}: mode set to {Mode}", port, config["mode"]);
            lock (_aliasLock) _deviceAliases.Remove(port); // the device (alias) may change
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        private t_eInternal_Return_Codes WaitForDeviceOnline()
        {
            var deadline = DateTime.UtcNow + DeviceOnlineTimeout;
            string? lastStatus = null;
            while (true)
            {
                var status = _rest?.GetPortStatus(PhysicalPort);
                if (status is { IsOk: true })
                {
                    lastStatus = status.Value.Body?["statusInfo"]?.ToString();
                    if (lastStatus is "DEVICE_ONLINE" or "OPERATE")
                    {
                        // The device's nodes may only exist in the OPC UA address space once it is online.
                        _opcUa?.DiscoverPorts();
                        return t_eInternal_Return_Codes.RETURN_OK;
                    }
                }
                else if (status == null || status.Value.Outcome == RestOutcome.NotSupported)
                    return t_eInternal_Return_Codes.RETURN_OK; // no status available: assume success

                if (DateTime.UtcNow >= deadline) break;
                Thread.Sleep(200);
            }
            Log.Warning("Comtrol port {Port}: device not online after {Timeout} (status {Status})", PhysicalPort,
                DeviceOnlineTimeout, lastStatus);
            return lastStatus == "NOT_CONNECTED"
                ? t_eInternal_Return_Codes.RETURN_DEVICE_NOT_AVAILABLE
                : t_eInternal_Return_Codes.RETURN_DEVICE_ERROR;
        }

        // ---------------------------------------------------------------- port state over OPC UA (no REST API)

        private bool _readOnlyModeLogged;

        /// <summary>
        ///     Port "configuration" for firmware whose port mode is only readable (OPC UA): IO-Link operation is fine
        ///     when the port already is in an IO-Link mode; anything else cannot be done here. Null when the master
        ///     reports no port state over OPC UA either.
        /// </summary>
        private t_eInternal_Return_Codes? ConfigurePortOverOpcUa(t_eTargetMode mode, t_eDsConfigureCommands? dsConfigure)
        {
            if (_opcUa?.ReadPortState(PhysicalPort, out var portMode, out _) != OpcUaOutcome.Ok) return null;
            var isIoLink = portMode?.Contains("IOLink", StringComparison.OrdinalIgnoreCase) == true;
            if (IsIoLinkMode(mode) && isIoLink && dsConfigure != t_eDsConfigureCommands.DS_CFG_DISABLED)
                return t_eInternal_Return_Codes.RETURN_OK;
            if (mode == t_eTargetMode.SM_MODE_IOLINK_FALLBACK)
                return t_eInternal_Return_Codes.RETURN_OK; // leaving the port as configured on the master

            if (!_readOnlyModeLogged)
            {
                _readOnlyModeLogged = true;
                Log.Warning("Comtrol master {Host}: the port configuration cannot be changed over OPC UA; set it in the " +
                            "master's web interface (port {Port} is {PortMode}, requested {Mode}{Ds})", _host, PhysicalPort,
                    portMode, mode, dsConfigure == t_eDsConfigureCommands.DS_CFG_DISABLED ? ", Data Storage off" : "");
            }
            return t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED;
        }

        /// <summary>IO-Link state name of the master ("Operate", "Init", ...) as GetMode sensor state.</summary>
        internal static byte ToSensorState(string? state)
        {
            var s = (state ?? "").Replace(" ", "").Replace("_", "").ToUpperInvariant();
            if (s.Contains("OPERATE") && !s.Contains("PRE")) return 0xFF;
            if (s.Contains("PREOP") || s.Contains("STARTUP") || s.Contains("ESTAB")) return 0x80;
            if (s.Contains("WRONG") || s.Contains("FAULT") || s.Contains("ERROR") || s.Contains("DIAG")) return 0x40;
            return 0x00; // Init, Inactive, NotConnected, ...
        }

        internal static byte ToTargetMode(string? mode)
        {
            var m = (mode ?? "").ToUpperInvariant();
            if (m.Contains("IOLINK")) return (byte)t_eTargetMode.SM_MODE_IOLINK_OPERATE;
            if (m.Contains("DIGITALIN")) return (byte)t_eTargetMode.SM_MODE_SIO_INPUT;
            if (m.Contains("DIGITALOUT")) return (byte)t_eTargetMode.SM_MODE_SIO_OUTPUT;
            if (m.Contains("RESET") || m.Contains("DEACT") || m.Contains("DISABLE")) return (byte)t_eTargetMode.SM_MODE_RESET;
            return 0;
        }

        /// <summary>
        ///     Identity of the master at <paramref name="address" /> ("ip" or "ip:opcUaPort") over OPC UA (serial number,
        ///     model, ...), without discovering its ports; null when nothing answers. For recognising masters on the
        ///     network.
        /// </summary>
        public static ComtrolMasterIdentity? Identify(string address, TimeSpan? timeout = null)
        {
            var host = address.Trim();
            var port = 4840;
            var colon = host.LastIndexOf(':');
            if (colon > 0 && int.TryParse(host[(colon + 1)..], out var p))
            {
                port = p;
                host = host[..colon];
            }
            return ComtrolOpcUaClient.Identify($"opc.tcp://{host}:{port}", timeout ?? TimeSpan.FromSeconds(5));
        }

        /// <summary>Identity of the connected master (OPC UA), null when it reports none.</summary>
        public ComtrolMasterIdentity? GetIdentity() => _opcUa?.ReadMasterIdentity();

        /// <summary>
        ///     Current mode and state of the port (REST). <paramref name="aSensorState" />: 0x00 = not connected,
        ///     0x80 = connected but not operating, 0x40 = wrong device / error, 0xFF = online. <paramref name="aComPort" />
        ///     returns the master's host address, <paramref name="aBaudRate" /> the COM rate (1, 2, 3).
        /// </summary>
        public t_eInternal_Return_Codes GetMode(out string aComPort, out byte[] aDeviceId, out byte[] aVendorId,
            out byte[] aFunctionId, out byte aActualMode, out byte aSensorState, out byte aMasterCycle, out byte aBaudRate)
        {
            aComPort = _host;
            aDeviceId = new byte[3];
            aVendorId = new byte[2];
            aFunctionId = new byte[2];
            aActualMode = 0;
            aSensorState = 0;
            aMasterCycle = 0;
            aBaudRate = 0;
            var rest = _rest;
            var status = rest?.GetPortStatus(PhysicalPort);
            if (status is not { IsOk: true })
            {
                // No REST API: mode and state over OPC UA.
                if (_opcUa?.ReadPortState(PhysicalPort, out var portMode, out var state) == OpcUaOutcome.Ok)
                {
                    aSensorState = ToSensorState(state);
                    aActualMode = ToTargetMode(portMode);
                    return t_eInternal_Return_Codes.RETURN_OK;
                }
                return status == null ? t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE : ToReturnCode(status.Value.Outcome);
            }
            var body = status.Value.Body;

            aSensorState = body?["statusInfo"]?.ToString() switch
            {
                "DEVICE_ONLINE" or "OPERATE" => 0xFF,
                "NOT_CONNECTED" or "DEACTIVATED" => 0x00,
                "DEVICE_ERROR" or "WRONG_DEVICE" or "PORT_DIAG" => 0x40,
                _ => 0x80
            };
            var transmissionRate = body?["transmissionRate"]?.ToString();
            if (transmissionRate is { Length: 4 } && transmissionRate.StartsWith("COM"))
                aBaudRate = (byte)(transmissionRate[3] - '0');
            if (double.TryParse(body?["masterCycleTime"]?["value"]?.ToString(),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var cycle))
                aMasterCycle = EncodeCycleTime(cycle);
            var vendorId = ComtrolRestClient.TryGetInt(body?["vendorId"]);
            var deviceId = ComtrolRestClient.TryGetInt(body?["deviceId"]);
            if (vendorId != null) aVendorId = [(byte)(vendorId >> 8), (byte)vendorId];
            if (deviceId != null) aDeviceId = [(byte)(deviceId >> 16), (byte)(deviceId >> 8), (byte)deviceId];

            var config = rest!.GetPortConfiguration(PhysicalPort);
            if (config.IsOk)
                aActualMode = FromRestMode(config.Body?["mode"]?.ToString());
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        // IO-Link MasterCycleTime encoding (time base in bits 7-6, multiplier in bits 5-0), cycle time in ms.
        private static byte EncodeCycleTime(double ms)
        {
            var us = ms * 1000;
            if (us < 6400) return (byte)Math.Clamp((int)Math.Round(us / 100), 0, 63);
            if (us < 32000) return (byte)(0x40 | Math.Clamp((int)Math.Round((us - 6400) / 400), 0, 63));
            return (byte)(0x80 | Math.Clamp((int)Math.Round((us - 32000) / 1600), 0, 63));
        }

        public t_eInternal_Return_Codes GetMasterInfo(out string version, out byte major, out byte minor, out byte build)
        {
            version = "";
            major = minor = build = 0;
            var rest = _rest;
            var result = rest?.GetMasterIdentification();
            string firmware;
            if (result is { IsOk: true })
            {
                var body = result.Value.Body;
                firmware = body?["firmwareRevision"]?.ToString() ?? body?["softwareRevision"]?.ToString() ?? "";
                version = $"{body?["vendorName"]} {body?["productName"]} {firmware}".Trim();
            }
            else if (GetIdentity() is { } identity)
            {
                // e.g. "Comtrol (Pepperl+Fuchs Comtrol) ICE2-8IOL-G65L-V1D EtherNet/IP 1.6.54"
                firmware = identity.Version?.Split(' ').LastOrDefault() ?? "";
                version = $"{identity.Manufacturer} {identity.Model} {identity.Version}".Trim();
            }
            else
                return result == null ? t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE : ToReturnCode(result.Value.Outcome);

            var parts = firmware.TrimStart('V', 'v').Split('.');
            if (parts.Length > 0) byte.TryParse(parts[0], out major);
            if (parts.Length > 1) byte.TryParse(parts[1], out minor);
            if (parts.Length > 2) byte.TryParse(parts[2], out build);
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        public t_eInternal_Return_Codes GetDllInfo(out string build, out string aDate, out string version)
        {
            // No vendor DLL: report the OPC UA stack in use.
            var assembly = typeof(Opc.Ua.Client.Session).Assembly.GetName();
            build = assembly.Name ?? "";
            aDate = "";
            version = assembly.Version?.ToString() ?? "";
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        public t_eInternal_Return_Codes GetSensorStatus(out uint sensorStatus)
        {
            sensorStatus = 0;
            var status = _rest?.GetPortStatus(PhysicalPort);
            if (status is not { IsOk: true })
            {
                if (_opcUa?.ReadPortState(PhysicalPort, out _, out var state) == OpcUaOutcome.Ok)
                {
                    sensorStatus = StatusStateKnown;
                    if (ToSensorState(state) == 0xFF) sensorStatus |= StatusConnected | StatusPdValid;
                    return t_eInternal_Return_Codes.RETURN_OK;
                }
                return status == null ? t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE : ToReturnCode(status.Value.Outcome);
            }
            sensorStatus = StatusStateKnown;
            if (status.Value.Body?["statusInfo"]?.ToString() is "DEVICE_ONLINE" or "OPERATE")
                sensorStatus |= StatusConnected | StatusPdValid;
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        public t_eInternal_Return_Codes GetSensorStatus(out bool isConnected, out bool isEvent, out bool aIsPdValid,
            out bool aIsSensorStateKnown)
        {
            var err = GetSensorStatus(out uint status);
            isConnected = (status & StatusConnected) != 0;
            isEvent = (status & StatusEventAvailable) != 0;
            aIsPdValid = (status & StatusPdValid) != 0;
            aIsSensorStateKnown = (status & StatusStateKnown) != 0;
            return err;
        }

        // ---------------------------------------------------------------- ISDU (OPC UA, REST fallback)

        public t_eInternal_Return_Codes ReadRecord(ushort index, byte subIndex, out byte[] readBuffer,
            out byte readBufferLength, out byte errorCode, out byte additionalCode)
        {
            readBuffer = [];
            readBufferLength = 0;
            errorCode = additionalCode = 0;
            var port = PhysicalPort;
            t_eInternal_Return_Codes err;
            ushort ioLinkError = 0;

            var opcUa = _opcUa?.ReadIsdu(port, index, subIndex, out readBuffer, out ioLinkError) ?? OpcUaOutcome.NotAvailable;
            if (opcUa != OpcUaOutcome.NotAvailable)
                err = opcUa == OpcUaOutcome.Ok ? t_eInternal_Return_Codes.RETURN_OK : t_eInternal_Return_Codes.RETURN_DEVICE_ERROR;
            else
            {
                ioLinkError = 0;
                var rest = _rest;
                if (rest == null) return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;
                var result = rest.ReadParameter(GetDeviceAlias(port), index, subIndex);
                err = ToReturnCode(result.Outcome);
                if (result.IsOk)
                {
                    readBuffer = ComtrolRestClient.GetByteArray(result.Body) ?? [];
                    if (result.Body != null && readBuffer.Length == 0 && result.Body["value"] is not JsonArray)
                        err = t_eInternal_Return_Codes.RETURN_INTERNAL_ERROR; // unexpected answer
                }
                ioLinkError = result.IoLinkErrorCode;
            }

            errorCode = (byte)(ioLinkError >> 8);
            additionalCode = (byte)ioLinkError;
            readBufferLength = (byte)Math.Min(readBuffer.Length, byte.MaxValue);
            Log.Information($"Read record port {port}, index {index}, subindex {subIndex} via " +
                $"{(opcUa != OpcUaOutcome.NotAvailable ? "OPC UA" : "REST")}: status {err}, error code {errorCode}, " +
                $"additional code {additionalCode}, data length {readBuffer.Length}");
            return err;
        }

        public t_eInternal_Return_Codes WriteRecord(ushort index, byte subIndex, byte[] writeBuffer, out byte errorCode,
            out byte additionalCode)
        {
            errorCode = additionalCode = 0;
            var port = PhysicalPort;
            t_eInternal_Return_Codes err;
            ushort ioLinkError = 0;

            var opcUa = _opcUa?.WriteIsdu(port, index, subIndex, writeBuffer, out ioLinkError) ?? OpcUaOutcome.NotAvailable;
            if (opcUa != OpcUaOutcome.NotAvailable)
                err = opcUa == OpcUaOutcome.Ok ? t_eInternal_Return_Codes.RETURN_OK : t_eInternal_Return_Codes.RETURN_DEVICE_ERROR;
            else
            {
                var rest = _rest;
                if (rest == null) return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;
                var result = rest.WriteParameter(GetDeviceAlias(port), index, subIndex, writeBuffer);
                err = ToReturnCode(result.Outcome);
                ioLinkError = result.IoLinkErrorCode;
            }

            errorCode = (byte)(ioLinkError >> 8);
            additionalCode = (byte)ioLinkError;
            Log.Information($"Write record port {port}, index {index}, subindex {subIndex} via " +
                $"{(opcUa != OpcUaOutcome.NotAvailable ? "OPC UA" : "REST")}: status {err}, error code {errorCode}, " +
                $"additional code {additionalCode}, data length {writeBuffer.Length}");
            return err;
        }

        private string GetDeviceAlias(int port)
        {
            lock (_aliasLock)
                if (_deviceAliases.TryGetValue(port, out var alias))
                    return alias;
            var resolved = _rest?.ResolveDeviceAlias(port) ?? $"master{MasterNumber}port{port}";
            lock (_aliasLock) _deviceAliases[port] = resolved;
            return resolved;
        }

        private static t_eInternal_Return_Codes ToReturnCode(RestOutcome outcome) => outcome switch
        {
            RestOutcome.Ok => t_eInternal_Return_Codes.RETURN_OK,
            RestOutcome.IoLinkError => t_eInternal_Return_Codes.RETURN_DEVICE_ERROR,
            RestOutcome.NotSupported => t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED,
            _ => t_eInternal_Return_Codes.RETURN_CONNECTION_LOST
        };

        // ---------------------------------------------------------------- process data (OPC UA, REST fallback)

        public t_eInternal_Return_Codes SetProcessData(ushort index, out int lengthInBytes)
        {
            var err = ReadRecord(index, 0, out var readBuffer, out _, out _, out _);
            lengthInBytes = err == t_eInternal_Return_Codes.RETURN_OK ? readBuffer.Length : 0;
            return err;
        }

        public t_eInternal_Return_Codes ProcessDataReadInputs(ref byte[] pData, out uint length, out uint status)
        {
            length = 0;
            status = 0;
            var port = PhysicalPort;
            bool? isValid = null;

            var opcUa = _opcUa?.ReadProcessDataIn(port, out pData, out isValid) ?? OpcUaOutcome.NotAvailable;
            if (opcUa == OpcUaOutcome.NotAvailable)
            {
                var rest = _rest;
                if (rest == null)
                {
                    pData = [];
                    return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;
                }
                var result = rest.ReadProcessData(GetDeviceAlias(port));
                if (!result.IsOk)
                {
                    pData = [];
                    return ToReturnCode(result.Outcome);
                }
                pData = ComtrolRestClient.GetProcessDataIn(result.Body, out isValid) ?? [];
            }

            length = (uint)pData.Length;
            if (isValid != null)
                status = StatusStateKnown | (isValid.Value ? StatusPdValid | StatusConnected : 0);
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        public t_eInternal_Return_Codes ProcessDataWriteOutputs(ref byte[] pData, uint length)
        {
            if (pData == null || length == 0)
                return t_eInternal_Return_Codes.RETURN_OK;
            var data = pData.Take((int)Math.Min(length, (uint)pData.Length)).ToArray();
            var port = PhysicalPort;

            if (_opcUa?.WriteProcessDataOut(port, data) == OpcUaOutcome.Ok)
                return t_eInternal_Return_Codes.RETURN_OK;
            var rest = _rest;
            if (rest == null) return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;
            return ToReturnCode(rest.WriteProcessData(GetDeviceAlias(port), data).Outcome);
        }

        public t_eInternal_Return_Codes ProcessDataReadOutputs(ref byte[] pData, out uint length, out uint status)
        {
            length = 0;
            status = 0;
            var rest = _rest;
            if (rest == null) return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;
            var result = rest.ReadProcessData(GetDeviceAlias(PhysicalPort));
            if (!result.IsOk) return ToReturnCode(result.Outcome);
            var pdOut = result.Body?["getData"]?["pdOut"] ?? result.Body?["pdOut"];
            pData = ComtrolRestClient.GetByteArray(pdOut) ?? [];
            length = (uint)pData.Length;
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        public t_eInternal_Return_Codes ProcessDataTransfer(ref byte[] pDataOut, uint lengthOut, ref byte[] pDataIn,
            out uint lengthIn, out uint status)
        {
            var err = ProcessDataWriteOutputs(ref pDataOut, lengthOut);
            if (err != t_eInternal_Return_Codes.RETURN_OK)
            {
                lengthIn = 0;
                status = 0;
                return err;
            }
            return ProcessDataReadInputs(ref pDataIn, out lengthIn, out status);
        }

        // ---------------------------------------------------------------- events (OPC UA)

        public t_eInternal_Return_Codes ReadEvent(out ushort aNumber, out ushort aEventCode, out byte aInstance, out byte mode,
            out byte aType, out byte pdValid, out byte localGenerated, out uint sensorStatus)
        {
            aNumber = aEventCode = 0;
            aInstance = mode = aType = pdValid = localGenerated = 0;
            sensorStatus = 0;
            if (_opcUa == null || !_opcUa.HasEventSubscription)
                return t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED;
            if (!_opcUa.TryDequeueEvent(PhysicalPort, out var ioLinkEvent))
                return t_eInternal_Return_Codes.RETURN_NO_EVENT;
            aEventCode = ioLinkEvent.EventCode;
            aType = ioLinkEvent.Type;
            mode = ioLinkEvent.Mode;
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        // ---------------------------------------------------------------- not supported by this master

        public t_eInternal_Return_Codes SetCommand(t_eCommands command) => t_eInternal_Return_Codes.RETURN_OK;

        public t_eInternal_Return_Codes GetVariableInfo(string indexName, string subIndexName, out ushort index,
            out byte subIndex, out string type, out uint length, out long @default, out long min, out long max)
        {
            index = 0;
            subIndex = 0;
            type = "";
            length = 0;
            @default = min = max = 0;
            return t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED;
        }

        public t_eInternal_Return_Codes ProcessDataStartLogging(string filename, uint sampleTime)
            => t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED;

        public t_eInternal_Return_Codes ProcessDataStopLogging()
            => t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED;

        public t_eInternal_Return_Codes ProcessDataReadInputSwp(out uint adValue, out uint reserved, out uint binaryOut3,
            out uint binaryOut2, out uint binaryOut1, out bool isConnected, out bool hasEvent, out bool isPdValid)
        {
            adValue = reserved = binaryOut3 = binaryOut2 = binaryOut1 = 0;
            isConnected = hasEvent = isPdValid = false;
            return t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED;
        }

        public t_eInternal_Return_Codes GetLastError() => t_eInternal_Return_Codes.RETURN_OK;
    }
}
