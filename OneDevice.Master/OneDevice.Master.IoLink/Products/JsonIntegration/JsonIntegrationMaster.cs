using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using OneDevice.Framework.Libs.Announcer;
using OneDevice.Framework.Libs.Validator;
using Serilog;
using static OneDevice.Master.IoLink.Products.Definition;
using static OneDevice.Master.IoLink.Products.JsonIntegration.JsonIntegrationMapping;

namespace OneDevice.Master.IoLink.Products.JsonIntegration
{
    /// <summary>
    ///     HAL for any IO-Link master that implements the IO-Link JSON Integration REST API (order no. 10.222).
    ///     Vendor differences (base path, port numbering, auth, optional endpoints, polling) come from a
    ///     <see cref="JsonIntegrationProfile" />; without one the plain spec is used.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Everything goes over REST: port mode and status, ISDU read/write by index/subindex, process data in/out
    ///         (byteArray format) and events. Process data and events are polled by the announcer thread
    ///         (<see cref="ProcessDataReadDelayMs" />, <see cref="EventPollIntervalMs" />).
    ///     </para>
    ///     <para>
    ///         Events: the spec's event log has no sequence numbers and is not cleared by reading. Each poll reads the
    ///         youngest <see cref="JsonIntegrationEventSettings.Window" /> entries; an event is identified by its time,
    ///         code, mode and origin and reported once. Entries already in the log at <see cref="Open" /> are not reported.
    ///         If the oldest entry of a read is newer than the newest entry of the previous read, events may have been
    ///         lost: this is logged as a warning and counted in <see cref="EventLossCount" />. The API reports no event
    ///         instance, so <c>Instance</c> is 0; an event whose origin names no device is reported as a port event.
    ///     </para>
    ///     <para>
    ///         Init string: the master's host name or IP address, optionally with the HTTP port, e.g.
    ///         <c>192.168.1.10</c> or <c>192.168.1.10:8080</c>. The scheme (http/https) comes from the profile.
    ///     </para>
    ///     <para>
    ///         Channel numbers are 0-based: channel 0 is the port <see cref="JsonIntegrationPortSettings.First" />
    ///         (port 1 by the spec).
    ///     </para>
    /// </remarks>
    public class JsonIntegrationMaster : DataTunnel<InternalDataHAL>, IMasterHALAsync
    {
        /// <summary>Port count used until <see cref="Open" /> reads it from the master (if the profile sets none).</summary>
        public const int DefaultNumberOfPorts = 4;

        private readonly HttpMessageHandler? _handler;

        /// <summary>Master for the plain spec (<see cref="JsonIntegrationProfile.Default" />).</summary>
        public JsonIntegrationMaster() : this(null, null)
        {
        }

        /// <summary>
        ///     Master for <paramref name="profile" /> (null: <see cref="JsonIntegrationProfile.Default" />), optionally with
        ///     a custom HTTP handler (tests, proxies). The handler is not disposed by this class.
        /// </summary>
        /// <exception cref="FormatException">The profile has invalid values.</exception>
        public JsonIntegrationMaster(JsonIntegrationProfile? profile, HttpMessageHandler? handler = null)
        {
            Profile = profile ?? JsonIntegrationProfile.Default;
            Profile.Validate();
            _handler = handler;
            NumberOfChannels = Profile.Ports.Count ?? DefaultNumberOfPorts;
            RestTimeout = TimeSpan.FromMilliseconds(Profile.Timeouts.RequestMs);
            OperateTimeout = TimeSpan.FromMilliseconds(Profile.Timeouts.OperateMs);
            ProcessDataReadDelayMs = (uint)Profile.Polling.ProcessDataMs;
            EventPollIntervalMs = (uint)Profile.Polling.EventsMs;
        }

        // ---------------------------------------------------------------- settings (set before Open)

        /// <summary>The profile this master was created with.</summary>
        public JsonIntegrationProfile Profile { get; }

        /// <summary>User name for <see cref="JsonIntegrationAuth.Basic" />.</summary>
        public string? Username { get; set; }

        /// <summary>Password for <see cref="JsonIntegrationAuth.Basic" />.</summary>
        public string? Password { get; set; }

        /// <summary>Bearer token for <see cref="JsonIntegrationAuth.Token" />.</summary>
        public string? Token { get; set; }

        /// <summary>REST request timeout (default from the profile, 5 s).</summary>
        public TimeSpan RestTimeout { get; set; }

        /// <summary>How long <see cref="ConnectSensorWithMaster" /> waits for <c>DEVICE_ONLINE</c> (default from the profile, 5 s).</summary>
        public TimeSpan OperateTimeout { get; set; }

        /// <summary>
        ///     How long a port must report no device (<c>NOT_AVAILABLE</c> or <c>COMMUNICATION_LOST</c>) before
        ///     <see cref="ConnectSensorWithMaster" /> treats it as empty and returns <c>RETURN_OK</c> (default 2.5 s). The
        ///     port stays configured and the device connects by itself when it is plugged in.
        /// </summary>
        public TimeSpan NoDeviceSettleTime { get; set; } = TimeSpan.FromSeconds(2.5);

        /// <summary>Process-data poll interval in milliseconds (default from the profile, 50 ms).</summary>
        public uint ProcessDataReadDelayMs { get; set; }

        /// <summary>Event poll interval in milliseconds (default from the profile, 200 ms); rounded to process-data polls.</summary>
        public uint EventPollIntervalMs { get; set; }

        protected override TimeSpan PollInterval => TimeSpan.FromMilliseconds(ProcessDataReadDelayMs);

        // ---------------------------------------------------------------- state

        public int NumberOfChannels { get; private set; }

        public int SensorPortNumber { get; set; }

        private int PhysicalPort => SensorPortNumber + Profile.Ports.First;

        private string _host = "";
        private JsonIntegrationRestClient? _rest;

        private readonly object _announcerLock = new();
        private bool _isAnnouncerRunning;

        // Events: per-port queues (key: master port number), filled by PollEvents.
        private readonly ConcurrentDictionary<int, ConcurrentQueue<JiEventDto>> _events = new();
        private readonly object _eventPollLock = new();

        // What the last read of each log saw (key 0: gateway log, else the port of a device log).
        private sealed class EventLogState
        {
            public HashSet<string> Keys = new();
            public EventTime? Newest;
        }

        private readonly Dictionary<int, EventLogState> _seenEvents = new();
        private long _eventLossCount;
        private bool _eventsUnavailable;
        private int _eventNumber;

        // Change detection (only touched by the poll thread).
        private int _lastPolledPort = -1;
        private byte[]? _lastProcessData;
        private bool? _lastPdValid;
        private bool _lastReadFailed;
        private long _pollCount;

        /// <summary>Number of process-data polls since creation (diagnostics: shows that polling is alive).</summary>
        public long ProcessDataPollCount => Interlocked.Read(ref _pollCount);

        /// <summary>
        ///     Number of event-log reads whose oldest entry was newer than the newest entry of the previous read: events
        ///     may have been lost (more than <see cref="JsonIntegrationEventSettings.Window" /> events between two polls).
        /// </summary>
        public long EventLossCount => Interlocked.Read(ref _eventLossCount);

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
            var port = Profile.EffectiveHttpPort;
            var colon = address.LastIndexOf(':');
            if (colon > 0 && address.IndexOf(':') == colon && int.TryParse(address[(colon + 1)..], out var p))
            {
                port = p;
                address = address[..colon];
            }
            _host = address;
            ResetChangeDetection();
            _events.Clear();
            lock (_eventPollLock)
            {
                _seenEvents.Clear();
                _eventsUnavailable = false;
            }

            var basePath = "/" + Profile.BasePath.Trim('/') + "/";
            _rest = new JsonIntegrationRestClient(new UriBuilder(Profile.Scheme, _host, port, basePath).Uri, Profile,
                RestTimeout, _handler, CreateAuthorization());

            try
            {
                var ident = await _rest.GetMasterIdentificationAsync(ct).ConfigureAwait(false);
                if (!ident.IsOk || ident.Value == null)
                {
                    if (ident.Outcome == JiOutcome.Unauthorized)
                        Log.Error("JSON Integration master {Host}:{Port}: authentication failed ({Message}); " +
                                  "check the profile's auth type and the credentials", _host, port, ident.Message);
                    else
                        Log.Error("JSON Integration master {Host}:{Port}: REST API not reachable ({Outcome} {Message})",
                            _host, port, ident.Outcome, ident.Message);
                    Close();
                    return OneDevice.Module.Definition.ConnectionError.CommunicationError;
                }
                var m = ident.Value;
                MasterDescription = $"{m.VendorName} {m.ProductName} {m.FirmwareRevision}".Trim();

                if (Profile.Ports.Count == null)
                    await ReadNumberOfPortsAsync(_rest, ct).ConfigureAwait(false);

                // Start the event log at "now": events from before Open are not reported.
                if (Profile.Endpoints.Events && Profile.Events.Source == JsonIntegrationEventSource.Gateway)
                    await PollEventsAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Close();
                throw;
            }

            Log.Information("JSON Integration master {Host}:{Port}: connected ({Master}, {Ports} ports, profile {Profile})",
                _host, port, MasterDescription, NumberOfChannels, Profile.Name);
            return OneDevice.Module.Definition.ConnectionError.NoError;
        }

        private AuthenticationHeaderValue? CreateAuthorization()
        {
            switch (Profile.Auth.Type)
            {
                case JsonIntegrationAuth.Basic when !string.IsNullOrEmpty(Username):
                    return new AuthenticationHeaderValue("Basic",
                        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{Password}")));
                case JsonIntegrationAuth.Token when !string.IsNullOrEmpty(Token):
                    return new AuthenticationHeaderValue("Bearer", Token);
                case JsonIntegrationAuth.None:
                    return null;
                default:
                    Log.Warning("JSON Integration master: profile asks for {Auth} authentication, but no credentials are set",
                        Profile.Auth.Type);
                    return null;
            }
        }

        private async Task ReadNumberOfPortsAsync(JsonIntegrationRestClient rest, CancellationToken ct)
        {
            var capabilities = await rest.GetMasterCapabilitiesAsync(ct).ConfigureAwait(false);
            if (capabilities is { IsOk: true, Value.NumberOfPorts: > 0 })
            {
                NumberOfChannels = capabilities.Value.NumberOfPorts;
                return;
            }
            var ports = await rest.GetPortsAsync(ct).ConfigureAwait(false);
            if (ports is { IsOk: true, Value.Length: > 0 })
            {
                NumberOfChannels = ports.Value.Length;
                return;
            }
            Log.Warning("JSON Integration master {Host}: number of ports unknown, using {Ports}", _host, NumberOfChannels);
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

        private int EventPollDivider =>
            (int)Math.Max(1, EventPollIntervalMs / Math.Max(1u, ProcessDataReadDelayMs));

        protected override void FetchDataForTunnel(ref InternalDataHAL data)
        {
            var count = Interlocked.Increment(ref _pollCount);
            if (EventPollDivider <= 1 || count % EventPollDivider == 0)
                SyncOverAsync.Run(PollEventsAsync(default));

            var channel = SensorPortNumber;
            if (channel != _lastPolledPort)
            {
                ResetChangeDetection();
                _lastPolledPort = channel;
            }

            // Events of other ports are published on their own, with that port's channel number.
            if (TryDequeueEventOfOtherPort(PhysicalPort, out var otherPort, out var otherEvent))
            {
                data = ToEventSample(otherPort - Profile.Ports.First, otherEvent, [], 0, null);
                return;
            }

            byte[] readBuffer = [];
            var err = ProcessDataReadInputs(ref readBuffer, out var length, out var status);
            var readOk = err == t_eInternal_Return_Codes.RETURN_OK;
            if (!readOk && !_lastReadFailed)
                Log.Warning("Process data of port {Port} couldn't be read: {Error}", PhysicalPort, err);
            else if (readOk && _lastReadFailed)
                Log.Information("Process data of port {Port} readable again", PhysicalPort);
            _lastReadFailed = !readOk;

            bool? isValid = readOk && length > 0 ? (status & StatusPdValid) != 0 : null;
            JiEventDto? ownEvent = null;
            if (_events.TryGetValue(PhysicalPort, out var ownQueue) && ownQueue.TryDequeue(out var e))
                ownEvent = e;

            var pdValidChanged = isValid != null && isValid != _lastPdValid;
            var pdChanged = readOk && length > 0 &&
                            (_lastProcessData == null || !readBuffer.AsSpan().SequenceEqual(_lastProcessData));
            if (!pdChanged && !pdValidChanged && ownEvent == null)
                return; // nothing new: DataTunnel publishes nothing

            if (readOk && length > 0)
            {
                _lastProcessData = readBuffer;
                _lastPdValid = isValid;
            }

            var pd = _lastProcessData ?? readBuffer;
            data = ownEvent != null
                ? ToEventSample(channel, ownEvent, pd, status, isValid, pdChanged || pdValidChanged)
                : new InternalDataHAL(channel, pd, 0, 0, 0, 0, 0, (byte)(isValid == true ? 1 : 0), 0, status)
                {
                    ProcessDataChanged = true,
                    IsProcessDataValid = isValid
                };
        }

        private InternalDataHAL ToEventSample(int channel, JiEventDto e, byte[] pd, uint status, bool? isValid,
            bool processDataChanged = false)
            => new(channel, pd, NextEventNumber(), (ushort)(e.Message?.Code ?? 0), 0, ToEventMode(e.Message?.Mode),
                ToEventType(e.Severity), (byte)(isValid == true ? 1 : 0), (byte)(IsPortEvent(e) ? 1 : 0),
                status | StatusEventAvailable)
            {
                ProcessDataChanged = processDataChanged,
                IsProcessDataValid = isValid
            };

        private ushort NextEventNumber() => (ushort)Interlocked.Increment(ref _eventNumber);

        private bool TryDequeueEventOfOtherPort(int ownPort, out int port, out JiEventDto ioLinkEvent)
        {
            foreach (var (p, queue) in _events)
            {
                if (p == ownPort) continue;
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

        /// <summary>Reads the event log and queues the entries that are new since the previous read.</summary>
        private async Task PollEventsAsync(CancellationToken ct)
        {
            var rest = _rest;
            if (rest == null || !Profile.Endpoints.Events) return;
            lock (_eventPollLock)
                if (_eventsUnavailable) return;

            var fromGateway = Profile.Events.Source == JsonIntegrationEventSource.Gateway;
            var port = PhysicalPort;
            var result = fromGateway
                ? await rest.GetGatewayEventsAsync(Profile.Events.Window, ct).ConfigureAwait(false)
                : await rest.GetDeviceEventsAsync(port, Profile.Events.Window, ct).ConfigureAwait(false);

            lock (_eventPollLock)
            {
                if (!result.IsOk || result.Value == null)
                {
                    if (result.Outcome == JiOutcome.NotSupported)
                    {
                        _eventsUnavailable = true;
                        Log.Warning("JSON Integration master {Host}: event log not supported, events are off " +
                                    "({Message})", _host, result.Message);
                    }
                    return;
                }

                var key = fromGateway ? 0 : port;
                var times = result.Value.Select(e => ParseEventTime(e.Time)).Where(t => t != null)
                    .Select(t => t!.Value).ToList();
                var hadPrevious = _seenEvents.TryGetValue(key, out var previous);

                // The window must reach back to the newest entry of the previous read, else entries were missed.
                if (hadPrevious && previous!.Newest is { } lastSeen && times.Count > 0)
                {
                    var comparable = times.Where(t => t.IsComparableTo(lastSeen)).ToList();
                    if (comparable.Count == times.Count && comparable.Min(t => t.Ticks) > lastSeen.Ticks)
                    {
                        Interlocked.Increment(ref _eventLossCount);
                        Log.Warning("JSON Integration master {Host}: the {Window} youngest log entries are all newer " +
                                    "than the last event seen; events may have been lost (poll more often or raise " +
                                    "events.window)", _host, Profile.Events.Window);
                    }
                }

                // Port and device events of this master only (gateway and master entries have no port).
                var current = new HashSet<string>();
                foreach (var e in result.Value)
                {
                    if (e.Message?.Code == null || e.Origin?.PortNumber == null ||
                        (e.Origin.MasterNumber ?? Profile.MasterNumber) != Profile.MasterNumber)
                        continue;
                    var eventKey = EventKey(e);
                    if (!current.Add(eventKey) || !hadPrevious || previous!.Keys.Contains(eventKey))
                        continue; // repeated, baseline read, or already reported

                    var eventPort = e.Origin.PortNumber.Value;
                    _events.GetOrAdd(eventPort, _ => new ConcurrentQueue<JiEventDto>()).Enqueue(e);
                    Log.Debug("IO-Link event port {Port}: 0x{Code:X4} {Mode} {Severity} ({Origin})", eventPort,
                        e.Message.Code, e.Message.Mode, e.Severity, IsPortEvent(e) ? "port" : "device");
                }

                var newest = times.Count == 0 ? (EventTime?)null : times.MaxBy(t => t.Ticks);
                _seenEvents[key] = new EventLogState { Keys = current, Newest = newest ?? previous?.Newest };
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
            return await WaitForDeviceOnlineAsync(ct).ConfigureAwait(false);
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
        ///     switches device validation / Data Storage off (<c>NO_DEVICE_CHECK</c>); otherwise the port keeps its
        ///     current validation setting. <paramref name="portDetails" /> and <paramref name="crid" /> are not
        ///     configurable over the API.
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

        private async Task<t_eInternal_Return_Codes> ConfigurePortAsync(t_eTargetMode mode, uint? cycleTimeInMicroSec,
            t_eDsConfigureCommands? dsConfigure, CancellationToken ct)
        {
            var rest = _rest;
            if (rest == null) return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;
            if (!Profile.Endpoints.PortConfigurationWrite)
            {
                Log.Warning("JSON Integration port {Port}: port configuration is not writable on this master " +
                            "(profile), mode {Mode} not set", PhysicalPort, mode);
                return t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED;
            }

            // Partial update: fields left null keep their value on the master.
            var config = new JiPortConfigurationDto
            {
                Mode = ToRestMode(mode),
                CycleTime = cycleTimeInMicroSec is > 0 ? new JiTimeDto(cycleTimeInMicroSec.Value / 1000.0) : null,
                ValidationAndBackup = dsConfigure == t_eDsConfigureCommands.DS_CFG_DISABLED ? "NO_DEVICE_CHECK" : null
            };
            var result = await rest.SetPortConfigurationAsync(PhysicalPort, config, ct).ConfigureAwait(false);
            if (!result.IsOk)
            {
                Log.Error("JSON Integration port {Port}: setting mode {Mode} failed: {Outcome} {Code} {Message}",
                    PhysicalPort, config.Mode, result.Outcome, result.ApiErrorCode, result.Message);
                return ToReturnCode(result.Outcome);
            }
            rest.ForgetAliases();
            Log.Information("JSON Integration port {Port}: mode set to {Mode}", PhysicalPort, config.Mode);
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        private async Task<t_eInternal_Return_Codes> WaitForDeviceOnlineAsync(CancellationToken ct)
        {
            var deadline = DateTime.UtcNow + OperateTimeout;
            string? lastStatus = null;
            DateTime? noDeviceSince = null;
            while (true)
            {
                var rest = _rest;
                if (rest == null) return t_eInternal_Return_Codes.RETURN_CONNECTION_LOST;
                var status = await rest.GetPortStatusAsync(PhysicalPort, ct).ConfigureAwait(false);
                if (status is { IsOk: true, Value: not null })
                {
                    lastStatus = status.Value.StatusInfo;
                    if (lastStatus == DeviceOnline)
                        return t_eInternal_Return_Codes.RETURN_OK;
                    if (IsNoDevice(lastStatus))
                    {
                        // Empty port: configured, just nothing plugged in.
                        noDeviceSince ??= DateTime.UtcNow;
                        if (DateTime.UtcNow - noDeviceSince >= NoDeviceSettleTime)
                        {
                            Log.Information("JSON Integration port {Port}: no device connected ({Status})", PhysicalPort,
                                lastStatus);
                            return t_eInternal_Return_Codes.RETURN_OK;
                        }
                    }
                    else noDeviceSince = null;
                }
                else if (status.Outcome is JiOutcome.CommunicationError or JiOutcome.Unauthorized)
                    return t_eInternal_Return_Codes.RETURN_CONNECTION_LOST;
                if (DateTime.UtcNow >= deadline) break;
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
            Log.Warning("JSON Integration port {Port}: device not online after {Timeout} (status {Status})",
                PhysicalPort, OperateTimeout, lastStatus);
            return lastStatus is null || IsNoDevice(lastStatus) || lastStatus is Deactivated or PortPowerOff
                ? t_eInternal_Return_Codes.RETURN_DEVICE_NOT_AVAILABLE
                : t_eInternal_Return_Codes.RETURN_DEVICE_ERROR;
        }

        /// <summary>
        ///     Current mode and state of the port. <paramref name="aSensorState" />: 0x00 = no device / inactive,
        ///     0x80 = starting up, 0x40 = incorrect device / pairing fault, 0xFF = online (OPERATE).
        ///     <paramref name="aComPort" /> returns the master's host address, <paramref name="aBaudRate" /> the COM rate
        ///     (1, 2, 3).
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
            var port = PhysicalPort;
            var status = await rest.GetPortStatusAsync(port, ct).ConfigureAwait(false);
            if (!status.IsOk || status.Value == null) return result with { Status = ToReturnCode(status.Outcome) };

            var s = status.Value;
            var cycleUs = ToMicroseconds(s.MasterCycleTime);
            result = result with
            {
                SensorState = ToSensorState(s.StatusInfo),
                BaudRate = ToBaudRate(s.TransmissionRate),
                MasterCycle = cycleUs > 0 ? EncodeCycleTime(cycleUs) : (byte)0
            };

            int? vendorId = s.VendorId;
            long? deviceId = s.DeviceId;
            if ((vendorId == null || deviceId == null) && s.StatusInfo == DeviceOnline)
            {
                var ident = await rest.GetDeviceIdentificationAsync(port, ct).ConfigureAwait(false);
                if (ident is { IsOk: true, Value: not null })
                {
                    vendorId = ident.Value.VendorId;
                    deviceId = ident.Value.DeviceId;
                }
            }
            if (vendorId != null)
                result = result with { VendorId = [(byte)(vendorId.Value >> 8), (byte)vendorId.Value] };
            if (deviceId != null)
                result = result with
                {
                    DeviceId = [(byte)(deviceId.Value >> 16), (byte)(deviceId.Value >> 8), (byte)deviceId.Value]
                };

            var config = await rest.GetPortConfigurationAsync(port, ct).ConfigureAwait(false);
            if (config.IsOk)
                result = result with { ActualMode = FromRestMode(config.Value?.Mode) };
            return result;
        }

        /// <summary>
        ///     Identification of the gateway (<c>/gateway/identification</c>), or of the master if the gateway
        ///     endpoint is off in the profile or not supported. <paramref name="major" />.<paramref name="minor" />.
        ///     <paramref name="build" /> are parsed from the firmware revision.
        /// </summary>
        public t_eInternal_Return_Codes GetMasterInfo(out string version, out byte major, out byte minor, out byte build)
        {
            version = "";
            major = minor = build = 0;
            var rest = _rest;
            if (rest == null) return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;

            string? firmware;
            if (Profile.Endpoints.GatewayIdentification &&
                SyncOverAsync.Run(rest.GetGatewayIdentificationAsync()) is var gateway &&
                gateway.Outcome != JiOutcome.NotSupported)
            {
                if (!gateway.IsOk || gateway.Value == null) return ToReturnCode(gateway.Outcome);
                var g = gateway.Value;
                firmware = g.FirmwareRevision;
                version = $"{g.VendorName} {g.ProductName} {firmware}".Trim() +
                          (g.HardwareRevision != null || g.SerialNumber != null
                              ? $" ({g.HardwareRevision}, S/N {g.SerialNumber})"
                              : "");
            }
            else
            {
                var master = SyncOverAsync.Run(rest.GetMasterIdentificationAsync());
                if (!master.IsOk || master.Value == null) return ToReturnCode(master.Outcome);
                var m = master.Value;
                firmware = m.FirmwareRevision;
                version = $"{m.VendorName} {m.ProductName} {firmware}".Trim() +
                          (m.HardwareRevision != null || m.SerialNumber != null
                              ? $" ({m.HardwareRevision}, S/N {m.SerialNumber})"
                              : "");
            }

            var parts = (firmware ?? "").TrimStart('V', 'v').Split('.');
            if (parts.Length > 0) byte.TryParse(parts[0], out major);
            if (parts.Length > 1) byte.TryParse(parts[1], out minor);
            if (parts.Length > 2) byte.TryParse(parts[2], out build);
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        public t_eInternal_Return_Codes GetDllInfo(out string build, out string aDate, out string version)
        {
            // No vendor DLL: report this assembly.
            var assembly = typeof(JsonIntegrationMaster).Assembly.GetName();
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

        /// <summary>
        ///     Sensor status bits. PD-valid comes from the port status (<c>portQualityInfo</c>) where the master reports
        ///     it, else from the input process data of an online device.
        /// </summary>
        public async Task<SensorStatusResult> GetSensorStatusAsync(CancellationToken ct = default)
        {
            var rest = _rest;
            if (rest == null) return new SensorStatusResult(t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE, 0);
            var port = PhysicalPort;
            var status = await rest.GetPortStatusAsync(port, ct).ConfigureAwait(false);
            if (!status.IsOk || status.Value == null) return new SensorStatusResult(ToReturnCode(status.Outcome), 0);

            var sensorStatus = StatusStateKnown;
            var online = status.Value.StatusInfo == DeviceOnline;
            if (online)
                sensorStatus |= StatusConnected;
            bool pdValid;
            if (status.Value.PortQualityInfo is { } quality)
                pdValid = quality.PdInValid;
            else if (online)
            {
                var pd = await rest.ReadProcessDataInAsync(port, ct).ConfigureAwait(false);
                pdValid = pd is { IsOk: true, Value.Valid: true };
            }
            else pdValid = false;
            if (pdValid)
                sensorStatus |= StatusPdValid;
            if (_events.TryGetValue(port, out var q) && !q.IsEmpty)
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

        /// <summary>
        ///     ISDU read by index (subindex 0: the whole record). An ISDU error of the device is
        ///     <c>RETURN_DEVICE_ERROR</c> with the IO-Link ErrorCode / AdditionalCode (e.g. 0x80 / 0x11 for "index not
        ///     available").
        /// </summary>
        public async Task<RecordReadResult> ReadRecordAsync(ushort index, byte subIndex, CancellationToken ct = default)
        {
            var rest = _rest;
            if (rest == null) return new RecordReadResult(t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE, [], 0, 0);

            var port = PhysicalPort;
            var result = await rest.ReadParameterAsync(port, index, subIndex, ct).ConfigureAwait(false);
            var data = result.IsOk ? result.Value ?? [] : [];
            var (errorCode, additionalCode) = SplitIsduError(result.IoLinkErrorCode);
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

        /// <summary>ISDU write by index/subindex; errors as for <see cref="ReadRecordAsync" />.</summary>
        public async Task<RecordWriteResult> WriteRecordAsync(ushort index, byte subIndex, byte[] writeBuffer,
            CancellationToken ct = default)
        {
            var rest = _rest;
            if (rest == null) return new RecordWriteResult(t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE, 0, 0);

            var port = PhysicalPort;
            var result = await rest.WriteParameterAsync(port, index, subIndex, writeBuffer, ct).ConfigureAwait(false);
            var (errorCode, additionalCode) = SplitIsduError(result.IoLinkErrorCode);
            var err = ToReturnCode(result.Outcome);
            Log.Information($"Write record port {port}, index {index}, subindex {subIndex}: status {err}, " +
                            $"error code 0x{errorCode:X2}, additional code 0x{additionalCode:X2}, data length {writeBuffer.Length}");
            return new RecordWriteResult(err, errorCode, additionalCode);
        }

        // ---------------------------------------------------------------- process data

        public t_eInternal_Return_Codes SetProcessData(ushort index, out int lengthInBytes)
        {
            var err = ReadRecord(index, 0, out var readBuffer, out _, out _, out _);
            lengthInBytes = err == t_eInternal_Return_Codes.RETURN_OK ? readBuffer.Length : 0;
            return err;
        }

        /// <summary>Input process data. A port that is not in IO-Link mode gives RETURN_OK with no data.</summary>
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
            if (!result.IsOk)
            {
                pData = [];
                return ToReturnCode(result.Outcome);
            }
            if (result.Value == null)
            {
                pData = [];
                status = StatusStateKnown;
                return t_eInternal_Return_Codes.RETURN_OK;
            }
            pData = JsonIntegrationRestClient.ToBytes(result.Value.Value ?? []);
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
            if (!Profile.Endpoints.ProcessDataOutRead) return t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED;
            var result = SyncOverAsync.Run(rest.ReadProcessDataOutAsync(PhysicalPort));
            if (!result.IsOk) return ToReturnCode(result.Outcome);
            if (result.Value == null)
            {
                pData = [];
                status = StatusStateKnown;
                return t_eInternal_Return_Codes.RETURN_OK;
            }
            pData = JsonIntegrationRestClient.ToBytes(result.Value.Value ?? []);
            length = (uint)pData.Length;
            status = StatusStateKnown | (result.Value.Valid ? StatusPdValid : 0);
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        public t_eInternal_Return_Codes ProcessDataWriteOutputs(ref byte[] pData, uint length)
        {
            var rest = _rest;
            if (rest == null) return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;
            var data = (pData ?? []).Take((int)Math.Min(length, (uint)(pData?.Length ?? 0))).ToArray();
            var result = SyncOverAsync.Run(rest.WriteProcessDataOutAsync(PhysicalPort, data));
            if (!result.IsOk)
                Log.Warning("JSON Integration port {Port}: writing output process data failed: {Outcome} {Code} {Message}",
                    PhysicalPort, result.Outcome, result.ApiErrorCode, result.Message);
            return ToReturnCode(result.Outcome);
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
        ///     data samples instead (and consumed there). <paramref name="aNumber" /> counts the events received by this
        ///     master (the API has no sequence numbers); <paramref name="aInstance" /> is 0 (not reported by the API);
        ///     <paramref name="localGenerated" /> is 1 for port events.
        /// </summary>
        public t_eInternal_Return_Codes ReadEvent(out ushort aNumber, out ushort aEventCode, out byte aInstance,
            out byte mode, out byte aType, out byte pdValid, out byte localGenerated, out uint sensorStatus)
        {
            aNumber = aEventCode = 0;
            aInstance = mode = aType = pdValid = localGenerated = 0;
            sensorStatus = 0;
            if (_rest == null) return t_eInternal_Return_Codes.RETURN_UNKNOWN_HANDLE;
            if (!Profile.Endpoints.Events) return t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED;

            var queue = _events.GetOrAdd(PhysicalPort, _ => new ConcurrentQueue<JiEventDto>());
            if (queue.IsEmpty)
                SyncOverAsync.Run(PollEventsAsync(default));
            if (!queue.TryDequeue(out var e))
                return t_eInternal_Return_Codes.RETURN_NO_EVENT;

            aNumber = NextEventNumber();
            aEventCode = (ushort)(e.Message?.Code ?? 0);
            mode = ToEventMode(e.Message?.Mode);
            aType = ToEventType(e.Severity);
            localGenerated = (byte)(IsPortEvent(e) ? 1 : 0);
            sensorStatus = StatusStateKnown | (queue.IsEmpty ? 0 : StatusEventAvailable);
            return t_eInternal_Return_Codes.RETURN_OK;
        }

        // ---------------------------------------------------------------- not supported by the API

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
