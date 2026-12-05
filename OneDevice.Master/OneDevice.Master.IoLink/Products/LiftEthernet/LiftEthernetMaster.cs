using System.Collections.Concurrent;
using OneDevice.Framework.Libs.Announcer;
using OneDevice.Framework.Libs.Validator;
using Serilog;
using static OneDevice.Master.IoLink.Products.Definition;

namespace OneDevice.Master.IoLink.Products.LiftEthernet
{
    /// <summary>
    ///     HAL for the Lift Ethernet IO-Link master: STM32H753 (NUCLEO-H753ZI) + MAX14819 (Pinetek PT-1201), 2 ports,
    ///     RT-Labs i-Link stack, controlled over its REST API (IO-Link JSON Integration subset, <c>/iolink/v1</c>).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Everything goes over REST: port mode and status, ISDU read/write, process data in/out and events. Process
    ///         data and events are polled by the announcer thread (<see cref="ProcessDataReadDelayMs" />); events are
    ///         read incrementally with <c>GET /events?since=&lt;last sequence&gt;</c>.
    ///     </para>
    ///     <para>
    ///         Init string: the master's IP address, e.g. <c>192.168.10.2</c>, optionally with the HTTP port,
    ///         e.g. <c>192.168.10.2:80</c>.
    ///     </para>
    ///     <para>
    ///         Channel numbers are 0-based (channel 0 = port X1); <see cref="SensorPortNumber" /> + 1 is the port
    ///         number used by the master.
    ///     </para>
    /// </remarks>
    public class LiftEthernetMaster : DataTunnel<InternalDataHAL>, IMasterHALAsync
    {
        public const int DefaultNumberOfPorts = 2;

        private readonly HttpMessageHandler? _handler;

        public LiftEthernetMaster() : this(null)
        {
        }

        /// <summary>
        ///     Creates the HAL with a custom HTTP handler (tests, proxies). The handler is not disposed by this class.
        /// </summary>
        public LiftEthernetMaster(HttpMessageHandler? handler, int numberOfPorts = DefaultNumberOfPorts)
        {
            if (numberOfPorts < 1) throw new ArgumentOutOfRangeException(nameof(numberOfPorts));
            _handler = handler;
            NumberOfChannels = numberOfPorts;
        }

        // ---------------------------------------------------------------- settings (set before Open)

        /// <summary>HTTP port of the REST API (default 80). Overridden by a port in the init string.</summary>
        public int RestPort { get; set; } = 80;

        /// <summary>Base path of the REST API (default <c>/iolink/v1</c>).</summary>
        public string RestBasePath { get; set; } = "/iolink/v1";

        /// <summary>REST request timeout (default 5 s; an ISDU request takes ~100-200 ms).</summary>
        public TimeSpan RestTimeout { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>How long <see cref="ConnectSensorWithMaster" /> waits for OPERATE (default 5 s).</summary>
        public TimeSpan OperateTimeout { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        ///     How long a port must report NO_DEVICE before <see cref="ConnectSensorWithMaster" /> treats it as empty and
        ///     returns <c>RETURN_OK</c> (default 2.5 s; a device answers the wake-up within about 1 s). The port is then
        ///     configured and connects by itself when a device is plugged in, as on the TMG master.
        /// </summary>
        public TimeSpan NoDeviceSettleTime { get; set; } = TimeSpan.FromSeconds(2.5);

        /// <summary>Process-data poll interval in milliseconds (default 50 ms = 20 Hz).</summary>
        public uint ProcessDataReadDelayMs { get; set; } = 50;

        /// <summary>Events are polled every N process-data polls (default 4, i.e. every 200 ms).</summary>
        public int EventPollDivider { get; set; } = 4;

        protected override TimeSpan PollInterval => TimeSpan.FromMilliseconds(ProcessDataReadDelayMs);

        // ---------------------------------------------------------------- state

        public int NumberOfChannels { get; private set; }

        public int SensorPortNumber { get; set; }

        private int PhysicalPort => SensorPortNumber + 1;

        private string _host = "";
        private LiftEthernetRestClient? _rest;

        private readonly object _announcerLock = new();
        private bool _isAnnouncerRunning;

        // Events: per-port queues, filled by PollEvents (announcer thread or ReadEvent).
        private readonly ConcurrentDictionary<int, ConcurrentQueue<EventDto>> _events = new();
        private readonly object _eventPollLock = new();
        private long _lastEventSequence;

        // Change detection (only touched by the poll thread).
        private int _lastPolledPort = -1;
        private byte[]? _lastProcessData;
        private bool? _lastPdValid;
        private bool _lastReadFailed;
        private long _pollCount;

        /// <summary>Number of process-data polls since creation (diagnostics: shows that polling is alive).</summary>
        public long ProcessDataPollCount => Interlocked.Read(ref _pollCount);

        /// <summary>Identification of the connected master (read in <see cref="Open" />).</summary>
        public string? MasterDescription { get; private set; }

        // Status bits, same meaning as for the TMG master (IOLUSBIF20.h).
        private const uint StatusConnected = 0x01;
        private const uint StatusEventAvailable = 0x04;
        private const uint StatusPdValid = 0x08;
        private const uint StatusStateKnown = 0x80;

        // ---------------------------------------------------------------- connection

        public OneDevice.Module.Definition.ConnectionError Open(string initString, IValidator validator)
            => SyncOverAsync.Run(OpenAsync(initString, validator));

        public async Task<OneDevice.Module.Definition.ConnectionError> OpenAsync(string initString, IValidator validator,
            CancellationToken ct = default)
        {
            Close();
            var match = validator.ValidationRegex.Match(initString);
            var address = (match.Success ? match.Value : initString).Trim();
            var port = RestPort;
            var colon = address.LastIndexOf(':');
            if (colon > 0 && int.TryParse(address[(colon + 1)..], out var p))
            {
                port = p;
                address = address[..colon];
            }
            _host = address;
            ResetChangeDetection();
            _events.Clear();

            var basePath = "/" + RestBasePath.Trim('/') + "/";
            _rest = new LiftEthernetRestClient(new UriBuilder("http", _host, port, basePath).Uri, RestTimeout, _handler);

            LiftRestResult<MasterIdentificationDto> ident;
            try
            {
                ident = await _rest.GetMasterIdentificationAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Close();
                throw;
            }
            if (!ident.IsOk || ident.Value == null)
            {
                Log.Error("Lift Ethernet master {Host}:{Port}: REST API not reachable ({Outcome} {Message})", _host,
                    port, ident.Outcome, ident.Message);
                Close();
                return OneDevice.Module.Definition.ConnectionError.CommunicationError;
            }
            if (ident.Value.NumberOfPorts > 0)
                NumberOfChannels = ident.Value.NumberOfPorts;
            MasterDescription =
                $"{ident.Value.VendorName} {ident.Value.ProductName} {ident.Value.FirmwareRevision}".Trim();

            // Start the event log at "now": events from before Open are not reported.
            var events = await _rest.GetEventsAsync(int.MaxValue, 1, ct).ConfigureAwait(false);
            _lastEventSequence = events.IsOk && events.Value != null ? events.Value.LastSequence : 0;

            Log.Information("Lift Ethernet master {Host}:{Port}: connected ({Master}, {Ports} ports)", _host, port,
                MasterDescription, NumberOfChannels);
            return OneDevice.Module.Definition.ConnectionError.NoError;
        }

        public OneDevice.Module.Definition.ConnectionError Close()
        {
            StopProcessDataAnnouncer();
            _rest?.Dispose();
            _rest = null;
            return OneDevice.Module.Definition.ConnectionError.NoError;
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
            var count = Interlocked.Increment(ref _pollCount);
            if (EventPollDivider <= 1 || count % EventPollDivider == 0)
                PollEvents();

            var port = SensorPortNumber;
            if (port != _lastPolledPort)
            {
                ResetChangeDetection();
                _lastPolledPort = port;
            }

            // Events of other ports are published on their own, with that port's channel number.
            if (TryDequeueEventOfOtherPort(port, out var otherPort, out var otherEvent))
            {
                data = ToEventSample(otherPort - 1, otherEvent, [], 0, null);
                return;
            }

            byte[] readBuffer = [];
            var err = ProcessDataReadInputs(ref readBuffer, out var length, out var status);
            var readOk = err == t_eInternal_Return_Codes.RETURN_OK;
            if (!readOk && !_lastReadFailed)
                Log.Warning("Process data of port {Port} couldn't be read: {Error}", port + 1, err);
            else if (readOk && _lastReadFailed)
                Log.Information("Process data of port {Port} readable again", port + 1);
            _lastReadFailed = !readOk;

            bool? isValid = readOk ? (status & StatusPdValid) != 0 : null;
            var ownQueue = _events.TryGetValue(port + 1, out var q) ? q : null;
            EventDto? ownEvent = null;
            if (ownQueue != null && ownQueue.TryDequeue(out var e))
                ownEvent = e;

            var pdValidChanged = isValid != null && isValid != _lastPdValid;
            var pdChanged = readOk && length > 0 &&
                            (_lastProcessData == null || !readBuffer.AsSpan().SequenceEqual(_lastProcessData));
            if (!pdChanged && !pdValidChanged && ownEvent == null)
                return; // nothing new: DataTunnel publishes nothing

            if (readOk)
            {
                _lastProcessData = readBuffer;
                _lastPdValid = isValid;
            }

            var pd = _lastProcessData ?? readBuffer;
            data = ownEvent != null
                ? ToEventSample(port, ownEvent, pd, status, isValid, pdChanged || pdValidChanged)
                : new InternalDataHAL(port, pd, 0, 0, 0, 0, 0, (byte)(isValid == true ? 1 : 0), 0, status)
                {
                    ProcessDataChanged = true,
                    IsProcessDataValid = isValid
                };
        }

        private static InternalDataHAL ToEventSample(int channel, EventDto e, byte[] pd, uint status, bool? isValid,
            bool processDataChanged = false)
        {
            var qualifier = (byte)e.Message.Qualifier;
            return new InternalDataHAL(channel, pd, (ushort)e.Sequence, (ushort)e.Message.Code,
                (byte)(qualifier & 0x07), (byte)((qualifier >> 6) & 0x03), (byte)((qualifier >> 4) & 0x03),
                (byte)(isValid == true ? 1 : 0), (byte)(e.Origin.Source == "PORT" ? 1 : 0), status | StatusEventAvailable)
            {
                ProcessDataChanged = processDataChanged,
                IsProcessDataValid = isValid
            };
        }

        private bool TryDequeueEventOfOtherPort(int ownChannel, out int port, out EventDto ioLinkEvent)
        {
            foreach (var (p, queue) in _events)
            {
                if (p == ownChannel + 1) continue;
                if (queue.TryDequeue(out var e))
                {
                    port = p;
                    ioLinkEvent = e;
                    return true;
                }
            }
            port = 0;
            ioLinkEvent = null!;
            return false;
        }

        /// <summary>Reads new events from the master into the per-port queues.</summary>
        private void PollEvents()
        {
            var rest = _rest;
            if (rest == null) return;
            lock (_eventPollLock)
            {
                for (var page = 0; page < 8; page++) // at most 8 x 32 events per poll
                {
                    var result = SyncOverAsync.Run(rest.GetEventsAsync(_lastEventSequence, 32));
                    if (!result.IsOk || result.Value == null) return;
                    var reply = result.Value;

                    if (reply.LastSequence < _lastEventSequence)
                    {
                        // The master restarted (sequence numbers start at 1 again): read its log from the start.
                        Log.Information("Lift Ethernet master {Host}: event log restarted", _host);
                        _lastEventSequence = 0;
                        continue;
                    }
                    foreach (var e in reply.Events.OrderBy(e => e.Sequence))
                    {
                        if (e.Sequence <= _lastEventSequence) continue;
                        _lastEventSequence = e.Sequence;
                        _events.GetOrAdd(e.Origin.PortNumber, _ => new ConcurrentQueue<EventDto>()).Enqueue(e);
                        Log.Debug("IO-Link event port {Port}: 0x{Code:X4} {Mode} {Type} ({Source})",
                            e.Origin.PortNumber, e.Message.Code, e.Message.Mode, e.Message.Type, e.Origin.Source);
                    }
                    if (_lastEventSequence >= reply.LastSequence || reply.Events.Length == 0) return;
                }
            }
        }

        // ---------------------------------------------------------------- sensor connection / port mode

        public t_eInternal_Return_Codes ConnectSensorWithMaster(t_eTargetMode mode = t_eTargetMode.SM_MODE_IOLINK_OPERATE)
            => SyncOverAsync.Run(ConnectSensorWithMasterAsync(mode));

        public async Task<t_eInternal_Return_Codes> ConnectSensorWithMasterAsync(
            t_eTargetMode mode = t_eTargetMode.SM_MODE_IOLINK_OPERATE, CancellationToken ct = default)
        {
            var err = await ConfigurePortAsync(mode, null, null, ct).ConfigureAwait(false);
            if (err != t_eInternal_Return_Codes.RETURN_OK || !IsIoLinkMode(mode))
                return err;
            return await WaitForDeviceStateAsync(mode is t_eTargetMode.SM_MODE_IOLINK_PREOP
                or t_eTargetMode.SM_MODE_IOLINK_PREOP_FALLBACK, ct).ConfigureAwait(false);
        }

        public t_eInternal_Return_Codes DisconnectSensorFromMaster()
        {
            StopProcessDataAnnouncer();
            return SetMode(t_eTargetMode.SM_MODE_RESET);
        }

        public t_eInternal_Return_Codes SetMode(t_eTargetMode mode)
            => SyncOverAsync.Run(ConfigurePortAsync(mode, null, null, default));

        public t_eInternal_Return_Codes SetMode(t_eTargetMode mode, uint cycleTimeInMicroSec)
            => SyncOverAsync.Run(ConfigurePortAsync(mode, cycleTimeInMicroSec, null, default));

        /// <summary>
        ///     Sets the port mode. <paramref name="dsConfigure" /> = <see cref="t_eDsConfigureCommands.DS_CFG_DISABLED" />
        ///     switches device validation / Data Storage off (<c>NO_CHECK</c>); otherwise the port keeps its current
        ///     validation setting. <paramref name="portDetails" /> and <paramref name="crid" /> are not configurable.
        /// </summary>
        public t_eInternal_Return_Codes SetMode(t_eTargetMode mode, t_ePortModeDetails portDetails,
            t_eDsConfigureCommands dsConfigure, t_eIoLinkVersion crid)
            => SyncOverAsync.Run(ConfigurePortAsync(mode, null, dsConfigure, default));

        /// <inheritdoc cref="SetMode(t_eTargetMode, t_ePortModeDetails, t_eDsConfigureCommands, t_eIoLinkVersion)" />
        public Task<t_eInternal_Return_Codes> SetModeAsync(t_eTargetMode mode, t_ePortModeDetails portDetails,
            t_eDsConfigureCommands dsConfigure, t_eIoLinkVersion crid, CancellationToken ct = default)
            => ConfigurePortAsync(mode, null, dsConfigure, ct);

        public t_eInternal_Return_Codes SetMode(t_eTargetMode mode, uint cycleTimeInMicroSec,
            t_eDsConfigureCommands dsConfigure, t_eIoLinkVersion crid, byte aInputLength, byte outputLength)
            => SyncOverAsync.Run(ConfigurePortAsync(mode, cycleTimeInMicroSec, dsConfigure, default));

        internal static bool IsIoLinkMode(t_eTargetMode mode) => mode is t_eTargetMode.SM_MODE_IOLINK_OPERATE
            or t_eTargetMode.SM_MODE_IOLINK_PREOP or t_eTargetMode.SM_MODE_IOLINK_OPER_FALLBACK
            or t_eTargetMode.SM_MODE_IOLINK_PREOP_FALLBACK;

        internal static string ToRestMode(t_eTargetMode mode) => mode switch
        {
            t_eTargetMode.SM_MODE_RESET => "DEACTIVATED",
            t_eTargetMode.SM_MODE_SIO_INPUT => "DIGITAL_INPUT",
            t_eTargetMode.SM_MODE_SIO_OUTPUT => "DIGITAL_OUTPUT",
            t_eTargetMode.SM_MODE_IOLINK_FALLBACK => "DIGITAL_INPUT", // leave IO-Link, port falls back to SIO
            _ => "IOLINK_AUTOSTART"
        };

        internal static byte FromRestMode(string? mode) => mode switch
        {
            "DEACTIVATED" => (byte)t_eTargetMode.SM_MODE_RESET,
            "DIGITAL_INPUT" => (byte)t_eTargetMode.SM_MODE_SIO_INPUT,
            "DIGITAL_OUTPUT" => (byte)t_eTargetMode.SM_MODE_SIO_OUTPUT,
            "IOLINK_AUTOSTART" or "IOLINK_MANUAL" => (byte)t_eTargetMode.SM_MODE_IOLINK_OPERATE,
            _ => 0
        };

        private async Task<t_eInternal_Return_Codes> ConfigurePortAsync(t_eTargetMode mode, uint? cycleTimeInMicroSec,
            t_eDsConfigureCommands? dsConfigure, CancellationToken ct)
        {
            var rest = _rest;
            if (rest == null) return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;

            // Partial update: fields left null keep their value on the master.
            var config = new PortConfigurationDto
            {
                Mode = ToRestMode(mode),
                CycleTimeUs = cycleTimeInMicroSec,
                ValidationAndBackup = dsConfigure == t_eDsConfigureCommands.DS_CFG_DISABLED ? "NO_CHECK" : null
            };
            var result = await rest.SetPortConfigurationAsync(PhysicalPort, config, ct).ConfigureAwait(false);
            if (!result.IsOk)
            {
                Log.Error("Lift Ethernet port {Port}: setting mode {Mode} failed: {Outcome} {Message}", PhysicalPort,
                    config.Mode, result.Outcome, result.Message);
                return ToReturnCode(result.Outcome);
            }
            Log.Information("Lift Ethernet port {Port}: mode set to {Mode}", PhysicalPort, config.Mode);
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        private async Task<t_eInternal_Return_Codes> WaitForDeviceStateAsync(bool preoperateIsEnough,
            CancellationToken ct)
        {
            var deadline = DateTime.UtcNow + OperateTimeout;
            string? lastStatus = null;
            DateTime? noDeviceSince = null;
            while (true)
            {
                var rest = _rest;
                LiftRestResult<PortStatusDto>? status = rest == null
                    ? null
                    : await rest.GetPortStatusAsync(PhysicalPort, ct).ConfigureAwait(false);
                if (status is { IsOk: true, Value: not null })
                {
                    lastStatus = status.Value.Value.StatusInfo;
                    if (lastStatus == "OPERATE" || (preoperateIsEnough && lastStatus == "PREOPERATE"))
                        return t_eInternal_Return_Codes.RETURN_OK;
                    // Empty port: configured, just nothing plugged in.
                    if (lastStatus == "NO_DEVICE")
                    {
                        noDeviceSince ??= DateTime.UtcNow;
                        if (DateTime.UtcNow - noDeviceSince >= NoDeviceSettleTime)
                        {
                            Log.Information("Lift Ethernet port {Port}: no device connected", PhysicalPort);
                            return t_eInternal_Return_Codes.RETURN_OK;
                        }
                    }
                    else noDeviceSince = null;
                }
                else if (status == null || status.Value.Outcome == LiftRestOutcome.CommunicationError)
                    return t_eInternal_Return_Codes.RETURN_CONNECTION_LOST;
                if (DateTime.UtcNow >= deadline) break;
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
            Log.Warning("Lift Ethernet port {Port}: device not in OPERATE after {Timeout} (status {Status})",
                PhysicalPort, OperateTimeout, lastStatus);
            return lastStatus is "NO_DEVICE" or "DEACTIVATED"
                ? t_eInternal_Return_Codes.RETURN_DEVICE_NOT_AVAILABLE
                : t_eInternal_Return_Codes.RETURN_DEVICE_ERROR;
        }

        internal static byte ToSensorState(string? statusInfo) => statusInfo switch
        {
            "OPERATE" => 0xFF,
            "PREOPERATE" => 0x80,
            "PORT_DIAG" => 0x40,
            _ => 0x00 // NO_DEVICE, DEACTIVATED, DIGITAL_INPUT/OUTPUT, ...
        };

        // IO-Link MasterCycleTime encoding (time base in bits 7-6, multiplier in bits 5-0).
        internal static byte EncodeCycleTime(long us)
        {
            if (us < 6400) return (byte)Math.Clamp((int)Math.Round(us / 100.0), 0, 63);
            if (us < 32000) return (byte)(0x40 | Math.Clamp((int)Math.Round((us - 6400) / 400.0), 0, 63));
            return (byte)(0x80 | Math.Clamp((int)Math.Round((us - 32000) / 1600.0), 0, 63));
        }

        /// <summary>
        ///     Current mode and state of the port. <paramref name="aSensorState" />: 0x00 = no device / inactive,
        ///     0x80 = PREOPERATE, 0x40 = port diagnosis, 0xFF = OPERATE. <paramref name="aComPort" /> returns the master's
        ///     host address, <paramref name="aBaudRate" /> the COM rate (1, 2, 3).
        /// </summary>
        public t_eInternal_Return_Codes GetMode(out string aComPort, out byte[] aDeviceId, out byte[] aVendorId,
            out byte[] aFunctionId, out byte aActualMode, out byte aSensorState, out byte aMasterCycle, out byte aBaudRate)
        {
            var r = SyncOverAsync.Run(GetModeAsync());
            aComPort = r.ComPort;
            aDeviceId = r.DeviceId;
            aVendorId = r.VendorId;
            aFunctionId = r.FunctionId;
            aActualMode = r.ActualMode;
            aSensorState = r.SensorState;
            aMasterCycle = r.MasterCycle;
            aBaudRate = r.BaudRate;
            return r.Status;
        }

        /// <inheritdoc cref="GetMode" />
        public async Task<PortModeResult> GetModeAsync(CancellationToken ct = default)
        {
            var result = new PortModeResult(t_eInternal_Return_Codes.RETURN_OK, _host, new byte[3], new byte[2],
                new byte[2], 0, 0, 0, 0);
            var rest = _rest;
            if (rest == null) return result with { Status = t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE };
            var status = await rest.GetPortStatusAsync(PhysicalPort, ct).ConfigureAwait(false);
            if (!status.IsOk || status.Value == null) return result with { Status = ToReturnCode(status.Outcome) };

            var s = status.Value;
            result = result with
            {
                SensorState = ToSensorState(s.StatusInfo),
                BaudRate = s.TransmissionRate is { Length: 4 } rate && rate.StartsWith("COM") ? (byte)(rate[3] - '0') : (byte)0,
                MasterCycle = s.MasterCycleTimeUs > 0 ? EncodeCycleTime(s.MasterCycleTimeUs) : (byte)0,
                VendorId = [(byte)(s.VendorId >> 8), (byte)s.VendorId],
                DeviceId = [(byte)(s.DeviceId >> 16), (byte)(s.DeviceId >> 8), (byte)s.DeviceId]
            };

            var config = await rest.GetPortConfigurationAsync(PhysicalPort, ct).ConfigureAwait(false);
            if (config.IsOk)
                result = result with { ActualMode = FromRestMode(config.Value?.Mode) };
            return result;
        }

        public t_eInternal_Return_Codes GetMasterInfo(out string version, out byte major, out byte minor, out byte build)
        {
            version = "";
            major = minor = build = 0;
            var rest = _rest;
            if (rest == null) return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;
            var result = SyncOverAsync.Run(rest.GetGatewayIdentificationAsync());
            if (!result.IsOk || result.Value == null) return ToReturnCode(result.Outcome);

            var g = result.Value;
            var firmware = g.FirmwareVersion ?? "";
            version = $"{g.VendorName} {g.ProductName} {firmware} ({g.Hardware}, S/N {g.SerialNumber})".Trim();
            var parts = firmware.TrimStart('V', 'v').Split('.');
            if (parts.Length > 0) byte.TryParse(parts[0], out major);
            if (parts.Length > 1) byte.TryParse(parts[1], out minor);
            if (parts.Length > 2) byte.TryParse(parts[2], out build);
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        public t_eInternal_Return_Codes GetDllInfo(out string build, out string aDate, out string version)
        {
            // No vendor DLL: report this assembly.
            var assembly = typeof(LiftEthernetMaster).Assembly.GetName();
            build = assembly.Name ?? "";
            aDate = "";
            version = assembly.Version?.ToString() ?? "";
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        public t_eInternal_Return_Codes GetSensorStatus(out uint sensorStatus)
        {
            var r = SyncOverAsync.Run(GetSensorStatusAsync());
            sensorStatus = r.SensorStatus;
            return r.Status;
        }

        public async Task<SensorStatusResult> GetSensorStatusAsync(CancellationToken ct = default)
        {
            var rest = _rest;
            if (rest == null) return new SensorStatusResult(t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE, 0);
            var status = await rest.GetPortStatusAsync(PhysicalPort, ct).ConfigureAwait(false);
            if (!status.IsOk || status.Value == null) return new SensorStatusResult(ToReturnCode(status.Outcome), 0);

            var sensorStatus = StatusStateKnown;
            if (status.Value.StatusInfo == "OPERATE")
                sensorStatus |= StatusConnected;
            if (status.Value.PdInValid)
                sensorStatus |= StatusPdValid;
            if (_events.TryGetValue(PhysicalPort, out var q) && !q.IsEmpty)
                sensorStatus |= StatusEventAvailable;
            return new SensorStatusResult(t_eInternal_Return_Codes.RETURN_OK, sensorStatus);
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

        // ---------------------------------------------------------------- ISDU

        public t_eInternal_Return_Codes ReadRecord(ushort index, byte subIndex, out byte[] readBuffer,
            out byte readBufferLength, out byte errorCode, out byte additionalCode)
        {
            var r = SyncOverAsync.Run(ReadRecordAsync(index, subIndex));
            readBuffer = r.Data;
            readBufferLength = (byte)Math.Min(r.Data.Length, byte.MaxValue);
            errorCode = r.ErrorCode;
            additionalCode = r.AdditionalCode;
            return r.Status;
        }

        public async Task<RecordReadResult> ReadRecordAsync(ushort index, byte subIndex, CancellationToken ct = default)
        {
            var rest = _rest;
            if (rest == null) return new RecordReadResult(t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE, [], 0, 0);

            var port = PhysicalPort;
            var result = await rest.ReadParameterAsync(port, index, subIndex, ct).ConfigureAwait(false);
            var data = result.IsOk ? result.Value ?? [] : [];
            var errorCode = (byte)(result.IoLinkErrorCode >> 8);
            var additionalCode = (byte)result.IoLinkErrorCode;
            var err = ToReturnCode(result.Outcome);
            Log.Information($"Read record port {port}, index {index}, subindex {subIndex}: status {err}, " +
                            $"error code 0x{errorCode:X2}, additional code 0x{additionalCode:X2}, data length {data.Length}");
            return new RecordReadResult(err, data, errorCode, additionalCode);
        }

        public t_eInternal_Return_Codes WriteRecord(ushort index, byte subIndex, byte[] writeBuffer, out byte errorCode,
            out byte additionalCode)
        {
            var r = SyncOverAsync.Run(WriteRecordAsync(index, subIndex, writeBuffer));
            errorCode = r.ErrorCode;
            additionalCode = r.AdditionalCode;
            return r.Status;
        }

        public async Task<RecordWriteResult> WriteRecordAsync(ushort index, byte subIndex, byte[] writeBuffer,
            CancellationToken ct = default)
        {
            var rest = _rest;
            if (rest == null) return new RecordWriteResult(t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE, 0, 0);

            var port = PhysicalPort;
            var result = await rest.WriteParameterAsync(port, index, subIndex, writeBuffer, ct).ConfigureAwait(false);
            var errorCode = (byte)(result.IoLinkErrorCode >> 8);
            var additionalCode = (byte)result.IoLinkErrorCode;
            var err = ToReturnCode(result.Outcome);
            Log.Information($"Write record port {port}, index {index}, subindex {subIndex}: status {err}, " +
                            $"error code 0x{errorCode:X2}, additional code 0x{additionalCode:X2}, data length {writeBuffer.Length}");
            return new RecordWriteResult(err, errorCode, additionalCode);
        }

        internal static t_eInternal_Return_Codes ToReturnCode(LiftRestOutcome outcome) => outcome switch
        {
            LiftRestOutcome.Ok => t_eInternal_Return_Codes.RETURN_OK,
            LiftRestOutcome.IoLinkError => t_eInternal_Return_Codes.RETURN_DEVICE_ERROR,
            LiftRestOutcome.Timeout => t_eInternal_Return_Codes.RETURN_UART_TIMEOUT,
            LiftRestOutcome.StateConflict => t_eInternal_Return_Codes.RETURN_STATE_CONFLICT,
            LiftRestOutcome.BadRequest => t_eInternal_Return_Codes.RETURN_WRONG_PARAMETER,
            _ => t_eInternal_Return_Codes.RETURN_CONNECTION_LOST
        };

        // ---------------------------------------------------------------- process data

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
            var rest = _rest;
            if (rest == null)
            {
                pData = [];
                return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;
            }
            var result = SyncOverAsync.Run(rest.ReadProcessDataInAsync(PhysicalPort));
            if (!result.IsOk || result.Value == null)
            {
                pData = [];
                return ToReturnCode(result.Outcome);
            }
            pData = LiftEthernetRestClient.ToBytes(result.Value.Value);
            length = (uint)pData.Length;
            status = StatusStateKnown | (result.Value.Valid ? StatusPdValid | StatusConnected : 0);
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        public t_eInternal_Return_Codes ProcessDataReadOutputs(ref byte[] pData, out uint length, out uint status)
        {
            length = 0;
            status = 0;
            var rest = _rest;
            if (rest == null) return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;
            var result = SyncOverAsync.Run(rest.ReadProcessDataOutAsync(PhysicalPort));
            if (!result.IsOk || result.Value == null) return ToReturnCode(result.Outcome);
            pData = LiftEthernetRestClient.ToBytes(result.Value.Value);
            length = (uint)pData.Length;
            status = StatusStateKnown | (result.Value.Valid ? StatusPdValid : 0);
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        public t_eInternal_Return_Codes ProcessDataWriteOutputs(ref byte[] pData, uint length)
        {
            var rest = _rest;
            if (rest == null) return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;
            var data = (pData ?? []).Take((int)Math.Min(length, (uint)(pData?.Length ?? 0))).ToArray();
            return ToReturnCode(SyncOverAsync.Run(rest.WriteProcessDataOutAsync(PhysicalPort, data)).Outcome);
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

        // ---------------------------------------------------------------- events

        /// <summary>
        ///     Next IO-Link event of the selected port. While the announcer runs, events are delivered with the process
        ///     data samples instead (and consumed there). <paramref name="aNumber" /> is the master's event sequence
        ///     number (low 16 bits), <paramref name="localGenerated" /> is 1 for port/master events.
        /// </summary>
        public t_eInternal_Return_Codes ReadEvent(out ushort aNumber, out ushort aEventCode, out byte aInstance,
            out byte mode, out byte aType, out byte pdValid, out byte localGenerated, out uint sensorStatus)
        {
            aNumber = aEventCode = 0;
            aInstance = mode = aType = pdValid = localGenerated = 0;
            sensorStatus = 0;
            if (_rest == null) return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;

            var queue = _events.GetOrAdd(PhysicalPort, _ => new ConcurrentQueue<EventDto>());
            if (queue.IsEmpty)
                PollEvents();
            if (!queue.TryDequeue(out var e))
                return t_eInternal_Return_Codes.RETURN_NO_EVENT;

            var qualifier = (byte)e.Message.Qualifier;
            aNumber = (ushort)e.Sequence;
            aEventCode = (ushort)e.Message.Code;
            aInstance = (byte)(qualifier & 0x07);
            mode = (byte)((qualifier >> 6) & 0x03);
            aType = (byte)((qualifier >> 4) & 0x03);
            localGenerated = (byte)(e.Origin.Source == "PORT" ? 1 : 0);
            sensorStatus = StatusStateKnown | (queue.IsEmpty ? 0 : StatusEventAvailable);
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        // ---------------------------------------------------------------- not supported by this master

        public t_eInternal_Return_Codes SetCommand(t_eCommands command)
            => t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED;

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
