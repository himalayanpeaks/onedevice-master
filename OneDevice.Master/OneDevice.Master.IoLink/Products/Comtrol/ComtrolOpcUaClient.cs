using Opc.Ua;
using Opc.Ua.Client;
using Serilog;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace OneDevice.Master.IoLink.Products.Comtrol
{
    /// <summary>Identity a Comtrol master reports over OPC UA, e.g. "Comtrol (Pepperl+Fuchs Comtrol)", "ICE2-8IOL-G65L-V1D", "9708-003047".</summary>
    public sealed record ComtrolMasterIdentity(
        string? Manufacturer,
        string? Model,
        string? SerialNumber,
        string? Version,
        int PortCount);

    /// <summary>Outcome of an OPC UA call to the master.</summary>
    internal enum OpcUaOutcome
    {
        Ok,
        /// <summary>The master executed the call, but the device reported an IO-Link (ISDU) error.</summary>
        IoLinkError,
        /// <summary>The function is not available over OPC UA (no session, node not found, not implemented).</summary>
        NotAvailable
    }

    /// <summary>IO-Link event received over OPC UA.</summary>
    internal readonly record struct OpcUaIoLinkEvent(ushort EventCode, byte Type, byte Mode, DateTime TimeStamp,
        byte Instance = 0, bool LocalGenerated = false);

    /// <summary>
    ///     OPC UA access to the Comtrol IO-Link master. Supports both the IO-Link OPC UA companion specification
    ///     (OPC 30139: ReadISDU/WriteISDU, ProcessDataInput, ...) and the Comtrol / Pepperl+Fuchs model of the
    ///     ICE2/ICE3 EtherNet/IP firmware (<c>IOLM/Port n</c> with "ISDU Read", "ISDU Write", "Event Read",
    ///     "Attached Device/PDI Data Byte Array", "Mode", "Status").
    /// </summary>
    /// <remarks>
    ///     Nodes are found by browse name (namespace independent; spaces, '_' and '-' ignored), so firmware with
    ///     slightly different node names can be supported by extending the name lists.
    /// </remarks>
    internal sealed class ComtrolOpcUaClient : IDisposable
    {
        private static readonly Regex PortNameRegex = new(@"^(?:IOLink)?Port[\s_]*0*(\d+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly string[] ReadIsduNames = ["ReadISDU", "ISDURead"];
        private static readonly string[] WriteIsduNames = ["WriteISDU", "ISDUWrite"];
        private static readonly string[] EventReadNames = ["EventRead", "ReadEvent"];
        private static readonly string[] PdInNames =
            ["ProcessDataInput", "ProcessDataIn", "PDIn", "PDI", "PDInput", "PDIDataByteArray"];
        private static readonly string[] PdOutNames =
            ["ProcessDataOutput", "ProcessDataOut", "PDOut", "PDO", "PDOutput", "PDODataByteArray"];
        private static readonly string[] PdValidNames = ["PDIValid", "PDInValid", "ProcessDataInputValid"];
        private static readonly string[] EventUnreadNames = ["Unread"];
        private static readonly string[] EventCodeNames = ["IOLinkEventCode", "EventCode"];

        // Directly below the port object only (the ISDU object of the port has a "Status" of its own).
        private static readonly string[] PortModeNames = ["Mode", "PortMode"];
        private static readonly string[] PortStateNames = ["Status", "PortStatus", "IOLinkState"];

        // Identity of the master object (the parent of the ports).
        private static readonly string[] SerialNames = ["Serial", "SerialNumber"];
        private static readonly string[] ModelNames = ["Model", "ProductName"];
        private static readonly string[] ManufacturerNames = ["Manufacturer", "VendorName"];
        private static readonly string[] VersionNames = ["Version", "SoftwareRevision", "FirmwareRevision"];

        private const int MaxBrowseDepthToPorts = 5;
        private const int MaxBrowseDepthInPort = 4;

        private sealed class PortNodes
        {
            public NodeId PortNode = NodeId.Null;
            public (NodeId Object, NodeId Method)? ReadIsdu;
            public (NodeId Object, NodeId Method)? WriteIsdu;
            public (NodeId Object, NodeId Method)? EventRead;
            public NodeId? PdIn;
            public NodeId? PdOut;
            public NodeId? PdValid;
            public NodeId? EventUnread;
            public NodeId? Mode;
            public NodeId? State;
            public readonly HashSet<NodeId> SubTree = new();
            public readonly ConcurrentQueue<OpcUaIoLinkEvent> Events = new();
        }

        private NodeId? _masterNode;

        private readonly string _endpointUrl;
        private readonly string? _username;
        private readonly string? _password;
        private readonly bool _autoAcceptUntrustedCertificates;
        private readonly object _discoveryLock = new();
        private readonly Dictionary<int, PortNodes> _ports = new();
        private ISession? _session;
        private Subscription? _eventSubscription;
        private volatile bool _faulted;

        public ComtrolOpcUaClient(string endpointUrl, string? username, string? password,
            bool autoAcceptUntrustedCertificates)
        {
            _endpointUrl = endpointUrl;
            _username = username;
            _password = password;
            _autoAcceptUntrustedCertificates = autoAcceptUntrustedCertificates;
        }

        public bool IsConnected => _session is { Connected: true } && !_faulted;

        /// <summary>Connects, discovers the port nodes and subscribes to events. Returns false on failure.</summary>
        public bool Connect() => SyncOverAsync.Run(ConnectAsync());

        /// <inheritdoc cref="Connect" />
        public async Task<bool> ConnectAsync(CancellationToken ct = default)
        {
            try
            {
                var config = await CreateConfigurationAsync(ct).ConfigureAwait(false);
                EndpointDescription? endpointDescription;
                using (var op = Operation(ct))
                    endpointDescription = await CoreClientUtils.SelectEndpointAsync(config, _endpointUrl, false, 15000,
                        Telemetry, op.Token).ConfigureAwait(false);
                var endpoint = new ConfiguredEndpoint(null, endpointDescription, EndpointConfiguration.Create(config));
                IUserIdentity identity = string.IsNullOrEmpty(_username)
                    ? new UserIdentity(new AnonymousIdentityToken())
                    : new UserIdentity(_username, System.Text.Encoding.UTF8.GetBytes(_password ?? ""));

                using (var op = Operation(ct))
                    _session = await new DefaultSessionFactory(Telemetry).CreateAsync(config, endpoint, false,
                        "OneDevice.Master.Comtrol", 60000, identity, null, op.Token).ConfigureAwait(false);
                _session.KeepAlive += Session_KeepAlive;
                _faulted = false;

                await DiscoverPortsAsync(ct).ConfigureAwait(false);
                await SubscribeToEventsAsync(ct).ConfigureAwait(false);
                Log.Information("Comtrol OPC UA: connected to {Endpoint}, {Count} port(s) found", _endpointUrl, _ports.Count);
                return true;
            }
            catch (Exception ex)
            {
                await DisconnectAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                Log.Warning("Comtrol OPC UA: connection to {Endpoint} failed: {Error}", _endpointUrl, ex.Message);
                return false;
            }
        }

        public void Disconnect() => SyncOverAsync.Run(DisconnectAsync());

        /// <summary>Closes the session. Not cancellable: it is cleanup, bounded by the operation timeout.</summary>
        public async Task DisconnectAsync()
        {
            try
            {
                if (_eventSubscription != null)
                {
                    if (_session != null)
                        using (var op = Operation(CancellationToken.None))
                            await _session.RemoveSubscriptionAsync(_eventSubscription, op.Token).ConfigureAwait(false);
                    _eventSubscription.Dispose();
                    _eventSubscription = null;
                }
                if (_session != null)
                {
                    _session.KeepAlive -= Session_KeepAlive;
                    using (var op = Operation(CancellationToken.None))
                        await _session.CloseAsync(5000, true, op.Token).ConfigureAwait(false);
                    _session.Dispose();
                }
            }
            catch (Exception ex)
            {
                Log.Debug("Comtrol OPC UA: error while disconnecting: {Error}", ex.Message);
            }
            finally
            {
                _session = null;
                lock (_discoveryLock) _ports.Clear();
            }
        }

        private void Session_KeepAlive(ISession session, KeepAliveEventArgs e)
        {
            var faulted = ServiceResult.IsBad(e.Status);
            if (faulted && !_faulted)
                Log.Warning("Comtrol OPC UA: connection lost ({Status}), using REST until it is back", e.Status);
            else if (!faulted && _faulted)
                Log.Information("Comtrol OPC UA: connection restored");
            _faulted = faulted;
        }

        // Validating the configuration creates the client certificate in a shared folder: never concurrently.
        private static readonly SemaphoreSlim ConfigurationGate = new(1, 1);

        private async Task<ApplicationConfiguration> CreateConfigurationAsync(CancellationToken ct)
        {
            await ConfigurationGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await CreateConfigurationCoreAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                ConfigurationGate.Release();
            }
        }

        private async Task<ApplicationConfiguration> CreateConfigurationCoreAsync(CancellationToken ct)
        {
            var pki = Path.Combine(Path.GetTempPath(), "OneDevice.Master.Comtrol", "pki");
            var config = new ApplicationConfiguration(Telemetry)
            {
                ApplicationName = "OneDevice.Master.Comtrol",
                ApplicationUri = Utils.Format("urn:{0}:OneDevice.Master.Comtrol", System.Net.Dns.GetHostName()),
                ApplicationType = ApplicationType.Client,
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier
                    {
                        StoreType = CertificateStoreType.Directory,
                        StorePath = Path.Combine(pki, "own"),
                        SubjectName = "CN=OneDevice.Master.Comtrol"
                    },
                    TrustedPeerCertificates = new CertificateTrustList
                        { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(pki, "trusted") },
                    TrustedIssuerCertificates = new CertificateTrustList
                        { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(pki, "issuer") },
                    RejectedCertificateStore = new CertificateTrustList
                        { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(pki, "rejected") },
                    AutoAcceptUntrustedCertificates = _autoAcceptUntrustedCertificates,
                    AddAppCertToTrustedStore = false
                },
                TransportConfigurations = new TransportConfigurationCollection(),
                TransportQuotas = new TransportQuotas { OperationTimeout = 15000 },
                ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = 60000 }
            };
            using (var op = Operation(ct))
                await config.ValidateAsync(ApplicationType.Client, op.Token).ConfigureAwait(false);
            config.CertificateValidator.CertificateValidation += (_, e) =>
            {
                if (_autoAcceptUntrustedCertificates) e.Accept = true;
            };
            return config;
        }

        // ---------------------------------------------------------------- discovery

        /// <summary>Browses the address space for the port nodes (again). Call after a device has been connected.</summary>
        public async Task DiscoverPortsAsync(CancellationToken ct = default)
        {
            var session = _session;
            if (session == null) return;

            var found = new Dictionary<int, PortNodes>();
            var parents = new Dictionary<int, NodeId>();
            var visited = new HashSet<NodeId>();
            await FindPortsAsync(session, ObjectIds.ObjectsFolder, 0, visited, found, parents, ct).ConfigureAwait(false);

            lock (_discoveryLock)
            {
                foreach (var (number, nodes) in found)
                {
                    // Keep queued events of ports that are found again.
                    if (_ports.TryGetValue(number, out var old))
                        while (old.Events.TryDequeue(out var ev)) nodes.Events.Enqueue(ev);
                    _ports[number] = nodes;
                    Log.Debug("Comtrol OPC UA: port {Port}: ReadISDU={Read}, WriteISDU={Write}, PDIn={PdIn}, PDOut={PdOut}, " +
                              "Status={State}, EventRead={Events}", number, nodes.ReadIsdu != null, nodes.WriteIsdu != null,
                        nodes.PdIn != null, nodes.PdOut != null, nodes.State != null, nodes.EventRead != null);
                }
                // The object that holds the ports describes the master itself (serial number, model, ...).
                _masterNode = found.Keys.OrderBy(k => k).Select(k => parents.GetValueOrDefault(k)).FirstOrDefault();
            }
        }

        private static async Task FindPortsAsync(ISession session, NodeId node, int depth, HashSet<NodeId> visited,
            Dictionary<int, PortNodes> found, Dictionary<int, NodeId> parents, CancellationToken ct)
        {
            if (depth > MaxBrowseDepthToPorts || !visited.Add(node)) return;
            foreach (var reference in await BrowseAsync(session, node, ct).ConfigureAwait(false))
            {
                if (reference.NodeClass != NodeClass.Object) continue;
                var child = ExpandedNodeId.ToNodeId(reference.NodeId, session.NamespaceUris);
                if (child == null) continue;
                // The standard Server object holds no ports, only many diagnostics nodes.
                if (child == ObjectIds.Server) continue;

                var match = PortNameRegex.Match(reference.BrowseName.Name ?? "");
                if (match.Success && int.TryParse(match.Groups[1].Value, out var portNumber))
                {
                    var nodes = new PortNodes { PortNode = child };
                    await CollectPortNodesAsync(session, child, child, 0, nodes, ct).ConfigureAwait(false);
                    // The same port can appear more than once (e.g. under diagnostics): prefer the one with functions.
                    var useful = nodes.ReadIsdu != null || nodes.PdIn != null;
                    if (!found.TryGetValue(portNumber, out var existing) ||
                        (useful && existing.ReadIsdu == null && existing.PdIn == null))
                    {
                        found[portNumber] = nodes;
                        parents[portNumber] = node;
                    }
                    continue;
                }
                await FindPortsAsync(session, child, depth + 1, visited, found, parents, ct).ConfigureAwait(false);
            }
        }

        private static async Task CollectPortNodesAsync(ISession session, NodeId parent, NodeId node, int depth,
            PortNodes nodes, CancellationToken ct)
        {
            nodes.SubTree.Add(node);
            if (depth > MaxBrowseDepthInPort) return;
            foreach (var reference in await BrowseAsync(session, node, ct).ConfigureAwait(false))
            {
                var child = ExpandedNodeId.ToNodeId(reference.NodeId, session.NamespaceUris);
                if (child == null || nodes.SubTree.Contains(child)) continue;
                var name = reference.BrowseName.Name ?? "";
                switch (reference.NodeClass)
                {
                    case NodeClass.Method when nodes.ReadIsdu == null && Matches(name, ReadIsduNames):
                        nodes.ReadIsdu = (node, child);
                        break;
                    case NodeClass.Method when nodes.WriteIsdu == null && Matches(name, WriteIsduNames):
                        nodes.WriteIsdu = (node, child);
                        break;
                    case NodeClass.Method when nodes.EventRead == null && Matches(name, EventReadNames):
                        nodes.EventRead = (node, child);
                        break;
                    case NodeClass.Variable when nodes.PdIn == null && Matches(name, PdInNames):
                        nodes.PdIn = child;
                        nodes.SubTree.Add(child);
                        break;
                    case NodeClass.Variable when nodes.PdOut == null && Matches(name, PdOutNames):
                        nodes.PdOut = child;
                        nodes.SubTree.Add(child);
                        break;
                    case NodeClass.Variable when nodes.PdValid == null && Matches(name, PdValidNames):
                        nodes.PdValid = child;
                        nodes.SubTree.Add(child);
                        break;
                    case NodeClass.Variable when nodes.EventUnread == null && Matches(name, EventUnreadNames):
                        nodes.EventUnread = child;
                        nodes.SubTree.Add(child);
                        break;
                    case NodeClass.Variable when depth == 0 && nodes.Mode == null && Matches(name, PortModeNames):
                        nodes.Mode = child;
                        nodes.SubTree.Add(child);
                        break;
                    case NodeClass.Variable when depth == 0 && nodes.State == null && Matches(name, PortStateNames):
                        nodes.State = child;
                        nodes.SubTree.Add(child);
                        break;
                    case NodeClass.Object:
                        await CollectPortNodesAsync(session, parent, child, depth + 1, nodes, ct).ConfigureAwait(false);
                        break;
                }
            }
        }

        /// <summary>Browse names are compared without case, spaces, '_' and '-' ("ISDU Read" = "ISDURead").</summary>
        internal static bool Matches(string name, string[] candidates)
        {
            var normalized = Normalize(name);
            return candidates.Any(c => string.Equals(Normalize(c), normalized, StringComparison.OrdinalIgnoreCase));
        }

        private static string Normalize(string name) =>
            string.Concat(name.Where(c => c is not (' ' or '_' or '-')));

        /// <summary>All references of <paramref name="node" />; empty when the browse fails (not when it is cancelled).</summary>
        private static async Task<ReferenceDescriptionCollection> BrowseAsync(ISession session, NodeId node,
            CancellationToken ct)
        {
            var all = new ReferenceDescriptionCollection();
            try
            {
                var description = new BrowseDescription
                {
                    NodeId = node,
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                    IncludeSubtypes = true,
                    NodeClassMask = (uint)(NodeClass.Object | NodeClass.Variable | NodeClass.Method),
                    ResultMask = (uint)BrowseResultMask.All
                };
                BrowseResponse response;
                using (var op = Operation(ct))
                    response = await session.BrowseAsync(null, null, 0, new BrowseDescriptionCollection { description },
                        op.Token).ConfigureAwait(false);
                var result = response.Results[0];
                all.AddRange(result.References);
                var continuationPoint = result.ContinuationPoint;
                while (continuationPoint is { Length: > 0 })
                {
                    BrowseNextResponse next;
                    using (var op = Operation(ct))
                        next = await session.BrowseNextAsync(null, false,
                            new ByteStringCollection { continuationPoint }, op.Token).ConfigureAwait(false);
                    all.AddRange(next.Results[0].References);
                    continuationPoint = next.Results[0].ContinuationPoint;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Debug("Comtrol OPC UA: browse of {Node} failed: {Error}", node, ex.Message);
            }
            return all;
        }

        private PortNodes? GetPort(int port)
        {
            if (!IsConnected) return null;
            lock (_discoveryLock) return _ports.TryGetValue(port, out var nodes) ? nodes : null;
        }

        // ---------------------------------------------------------------- ISDU

        public async Task<(OpcUaOutcome Outcome, byte[] Data, ushort IoLinkError)> ReadIsduAsync(int port, ushort index,
            byte subIndex, CancellationToken ct = default)
        {
            var method = GetPort(port)?.ReadIsdu;
            if (method == null) return (OpcUaOutcome.NotAvailable, [], 0);

            var (outcome, outputs, ioLinkError) =
                await CallAsync(method.Value, [index, subIndex], ct).ConfigureAwait(false);
            if (outcome != OpcUaOutcome.Ok) return (outcome, [], ioLinkError);
            return (OpcUaOutcome.Ok, outputs.Select(ToBytes).FirstOrDefault(b => b != null) ?? [], ioLinkError);
        }

        public async Task<(OpcUaOutcome Outcome, ushort IoLinkError)> WriteIsduAsync(int port, ushort index,
            byte subIndex, byte[] data, CancellationToken ct = default)
        {
            var method = GetPort(port)?.WriteIsdu;
            if (method == null) return (OpcUaOutcome.NotAvailable, 0);
            var (outcome, _, ioLinkError) = await CallAsync(method.Value, [index, subIndex, data], ct).ConfigureAwait(false);
            return (outcome, ioLinkError);
        }

        private async Task<(OpcUaOutcome Outcome, IList<object> Outputs, ushort IoLinkError)> CallAsync(
            (NodeId Object, NodeId Method) method, object[] values, CancellationToken ct)
        {
            var session = _session;
            if (session == null) return (OpcUaOutcome.NotAvailable, [], 0);
            try
            {
                var arguments = await ConvertArgumentsAsync(session, method.Method, values, ct).ConfigureAwait(false);
                var request = new CallMethodRequestCollection
                {
                    new CallMethodRequest { ObjectId = method.Object, MethodId = method.Method, InputArguments = arguments }
                };
                CallMethodResult result;
                using (var op = Operation(ct))
                    result = (await session.CallAsync(null, request, op.Token).ConfigureAwait(false)).Results[0];
                IList<object> outputs = result.OutputArguments.Select(v => v.Value).ToList();

                // Devices report ISDU errors either in an output argument (ErrorCode << 8 | AdditionalCode) or
                // as a bad status of the call.
                foreach (var output in outputs)
                    if (output is not byte[] && TryToInt(output, out var code) && code != 0)
                        return (OpcUaOutcome.IoLinkError, outputs, (ushort)code);

                if (StatusCode.IsGood(result.StatusCode)) return (OpcUaOutcome.Ok, outputs, 0);
                if (result.StatusCode == StatusCodes.BadNotImplemented || result.StatusCode == StatusCodes.BadMethodInvalid ||
                    result.StatusCode == StatusCodes.BadNotSupported || result.StatusCode == StatusCodes.BadNodeIdUnknown)
                    return (OpcUaOutcome.NotAvailable, outputs, 0);

                Log.Debug("Comtrol OPC UA: call {Method} returned {Status}", method.Method, result.StatusCode);
                // The ICE2/ICE3 firmware reports a missing index as BadInvalidArgument: IO-Link 0x8011 "index not
                // available". Everything else: device application error without details.
                return (OpcUaOutcome.IoLinkError, outputs,
                    result.StatusCode == StatusCodes.BadInvalidArgument ? (ushort)0x8011 : (ushort)0x8000);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Debug("Comtrol OPC UA: call {Method} failed: {Error}", method.Method, ex.Message);
                return (OpcUaOutcome.NotAvailable, [], 0);
            }
        }

        // Converts the values to the data types the method's InputArguments declare.
        private static async Task<VariantCollection> ConvertArgumentsAsync(ISession session, NodeId method,
            object[] values, CancellationToken ct)
        {
            Argument[]? declared = null;
            foreach (var reference in await BrowseAsync(session, method, ct).ConfigureAwait(false))
                if (reference.BrowseName.Name == BrowseNames.InputArguments)
                {
                    var node = ExpandedNodeId.ToNodeId(reference.NodeId, session.NamespaceUris);
                    object? value;
                    using (var op = Operation(ct))
                        value = (await session.ReadValueAsync(node, op.Token).ConfigureAwait(false)).Value;
                    declared = (value as ExtensionObject[])?.Select(e => e.Body as Argument).OfType<Argument>().ToArray();
                    break;
                }

            var arguments = new VariantCollection();
            for (var i = 0; i < values.Length; i++)
            {
                var value = values[i];
                var type = declared != null && i < declared.Length ? declared[i].DataType : null;
                if (value is not byte[] && type != null && type.NamespaceIndex == 0 && type.IdType == IdType.Numeric)
                    value = (uint)type.Identifier switch
                    {
                        DataTypes.Byte => Convert.ToByte(value),
                        DataTypes.SByte => Convert.ToSByte(value),
                        DataTypes.UInt16 => Convert.ToUInt16(value),
                        DataTypes.Int16 => Convert.ToInt16(value),
                        DataTypes.UInt32 => Convert.ToUInt32(value),
                        DataTypes.Int32 => Convert.ToInt32(value),
                        _ => value
                    };
                arguments.Add(new Variant(value));
            }
            return arguments;
        }

        // ---------------------------------------------------------------- process data

        /// <summary>
        ///     Reads PDin of <paramref name="port" /> (with its validity flag, when the master has one). Masters with an
        ///     event queue per port are asked for new events in the same request.
        /// </summary>
        public async Task<(OpcUaOutcome Outcome, byte[] Data, bool? IsValid)> ReadProcessDataInAsync(int port,
            CancellationToken ct = default)
        {
            var nodes = GetPort(port);
            var session = _session;
            if (nodes?.PdIn == null || session == null) return (OpcUaOutcome.NotAvailable, [], null);
            try
            {
                var values = await ReadValuesAsync(session, ct, nodes.PdIn, nodes.PdValid, nodes.EventUnread)
                    .ConfigureAwait(false);
                if (values[0] is not { } value) return (OpcUaOutcome.NotAvailable, [], null);
                if (values[2] is { } unread) await FetchEventsAsync(session, nodes, unread, ct).ConfigureAwait(false);

                // Bad value: device not in OPERATE or PD invalid. The function itself exists.
                if (StatusCode.IsBad(value.StatusCode)) return (OpcUaOutcome.Ok, [], false);
                var bytes = ToBytes(value.Value);
                if (bytes == null) return (OpcUaOutcome.NotAvailable, [], null); // unknown representation: let REST try
                bool? isValid = values[1] is { } valid && StatusCode.IsGood(valid.StatusCode) && valid.Value is bool b
                    ? b
                    : StatusCode.IsGood(value.StatusCode) ? true : null;
                return (OpcUaOutcome.Ok, bytes, isValid);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Debug("Comtrol OPC UA: reading PDin of port {Port} failed: {Error}", port, ex.Message);
                return (OpcUaOutcome.NotAvailable, [], null);
            }
        }

        /// <summary>Reads the given nodes in one request; null entries stay null.</summary>
        private static async Task<DataValue?[]> ReadValuesAsync(ISession session, CancellationToken ct,
            params NodeId?[] nodes)
        {
            var ids = new ReadValueIdCollection();
            foreach (var node in nodes.Where(n => n != null))
                ids.Add(new ReadValueId { NodeId = node, AttributeId = Attributes.Value });
            DataValueCollection results;
            using (var op = Operation(ct))
                results = (await session.ReadAsync(null, 0, TimestampsToReturn.Neither, ids, op.Token)
                    .ConfigureAwait(false)).Results;
            var values = new DataValue?[nodes.Length];
            for (int i = 0, r = 0; i < nodes.Length; i++)
                if (nodes[i] != null) values[i] = results[r++];
            return values;
        }

        // ---------------------------------------------------------------- port state

        /// <summary>
        ///     Port mode and IO-Link state as the master names them (e.g. "ModeIOLinkInput" / "Operate", "Init"), for
        ///     masters whose port configuration is only available over OPC UA. Also fetches new events of the port.
        /// </summary>
        public async Task<(OpcUaOutcome Outcome, string? Mode, string? State)> ReadPortStateAsync(int port,
            CancellationToken ct = default)
        {
            var nodes = GetPort(port);
            var session = _session;
            if (nodes?.State == null || session == null) return (OpcUaOutcome.NotAvailable, null, null);
            try
            {
                var values = await ReadValuesAsync(session, ct, nodes.Mode, nodes.State, nodes.EventUnread)
                    .ConfigureAwait(false);
                var mode = values[0] is { } m && StatusCode.IsGood(m.StatusCode) ? m.Value?.ToString() : null;
                var state = values[1] is { } s && StatusCode.IsGood(s.StatusCode) ? s.Value?.ToString() : null;
                if (values[2] is { } unread) await FetchEventsAsync(session, nodes, unread, ct).ConfigureAwait(false);
                return (state != null ? OpcUaOutcome.Ok : OpcUaOutcome.NotAvailable, mode, state);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Debug("Comtrol OPC UA: reading the state of port {Port} failed: {Error}", port, ex.Message);
                return (OpcUaOutcome.NotAvailable, null, null);
            }
        }

        // ---------------------------------------------------------------- master identity

        /// <summary>Identity of the master (from the object that holds the ports), null when the master has none.</summary>
        public async Task<ComtrolMasterIdentity?> ReadMasterIdentityAsync(CancellationToken ct = default)
        {
            var session = _session;
            NodeId? master;
            int ports;
            lock (_discoveryLock)
            {
                master = _masterNode;
                ports = _ports.Count;
            }
            return session == null || master == null
                ? null
                : await ReadIdentityAsync(session, master, ports, ct).ConfigureAwait(false);
        }

        private static async Task<ComtrolMasterIdentity?> ReadIdentityAsync(ISession session, NodeId master,
            int portCount, CancellationToken ct)
        {
            NodeId? serial = null, model = null, manufacturer = null, version = null;
            foreach (var reference in await BrowseAsync(session, master, ct).ConfigureAwait(false))
            {
                if (reference.NodeClass != NodeClass.Variable) continue;
                var node = ExpandedNodeId.ToNodeId(reference.NodeId, session.NamespaceUris);
                var name = reference.BrowseName.Name ?? "";
                if (serial == null && Matches(name, SerialNames)) serial = node;
                else if (model == null && Matches(name, ModelNames)) model = node;
                else if (manufacturer == null && Matches(name, ManufacturerNames)) manufacturer = node;
                else if (version == null && Matches(name, VersionNames)) version = node;
            }
            if (serial == null && model == null) return null;
            var values = await ReadValuesAsync(session, ct, serial, model, manufacturer, version).ConfigureAwait(false);
            string? Text(DataValue? v) => v != null && StatusCode.IsGood(v.StatusCode) && v.Value?.ToString() is { Length: > 0 } s
                ? s.Trim()
                : null;
            return new ComtrolMasterIdentity(Text(values[2]), Text(values[1]), Text(values[0]), Text(values[3]), portCount);
        }

        /// <summary>
        ///     Connects to <paramref name="endpointUrl" /> only to read the master's identity (no port discovery, no
        ///     events): used to recognise masters on the network. Null when nothing (or no master) answers.
        /// </summary>
        public static ComtrolMasterIdentity? Identify(string endpointUrl, TimeSpan timeout)
            => SyncOverAsync.Run(IdentifyAsync(endpointUrl, timeout));

        /// <inheritdoc cref="Identify" />
        public static async Task<ComtrolMasterIdentity?> IdentifyAsync(string endpointUrl, TimeSpan timeout,
            CancellationToken ct = default)
        {
            var client = new ComtrolOpcUaClient(endpointUrl, null, null, true);
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeout);
                var config = await client.CreateConfigurationAsync(cts.Token).ConfigureAwait(false);
                var description = await CoreClientUtils.SelectEndpointAsync(config, endpointUrl, false,
                    (int)timeout.TotalMilliseconds, Telemetry, cts.Token).ConfigureAwait(false);
                var endpoint = new ConfiguredEndpoint(null, description, EndpointConfiguration.Create(config));
                // Short session timeout: masters allow only a few sessions, and one left open by an interrupted
                // identification blocks a slot until it times out.
                client._session = await new DefaultSessionFactory(Telemetry).CreateAsync(config, endpoint, false,
                    "OneDevice.Master.Comtrol.Identify", 10000, new UserIdentity(new AnonymousIdentityToken()), null,
                    cts.Token).ConfigureAwait(false);
                var session = client._session;
                foreach (var reference in await BrowseAsync(session, ObjectIds.ObjectsFolder, cts.Token).ConfigureAwait(false))
                {
                    if (reference.NodeClass != NodeClass.Object) continue;
                    var node = ExpandedNodeId.ToNodeId(reference.NodeId, session.NamespaceUris);
                    if (node == null || node == ObjectIds.Server) continue;
                    var ports = (await BrowseAsync(session, node, cts.Token).ConfigureAwait(false)).Count(r =>
                        r.NodeClass == NodeClass.Object && PortNameRegex.IsMatch(r.BrowseName.Name ?? ""));
                    if (ports == 0) continue;
                    return await ReadIdentityAsync(session, node, ports, cts.Token).ConfigureAwait(false);
                }
                return null;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Debug("Comtrol OPC UA: identifying {Endpoint} failed: {Error}", endpointUrl, ex.Message);
                return null;
            }
            finally
            {
                await client.DisconnectAsync().ConfigureAwait(false);
            }
        }

        /// <summary>Writes PDout of <paramref name="port" />.</summary>
        public async Task<OpcUaOutcome> WriteProcessDataOutAsync(int port, byte[] data, CancellationToken ct = default)
        {
            var nodes = GetPort(port);
            var session = _session;
            if (nodes?.PdOut == null || session == null) return OpcUaOutcome.NotAvailable;
            try
            {
                var write = new WriteValueCollection
                {
                    new WriteValue { NodeId = nodes.PdOut, AttributeId = Attributes.Value, Value = new DataValue(new Variant(data)) }
                };
                StatusCodeCollection results;
                using (var op = Operation(ct))
                    results = (await session.WriteAsync(null, write, op.Token).ConfigureAwait(false)).Results;
                return StatusCode.IsGood(results[0]) ? OpcUaOutcome.Ok : OpcUaOutcome.NotAvailable;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Debug("Comtrol OPC UA: writing PDout of port {Port} failed: {Error}", port, ex.Message);
                return OpcUaOutcome.NotAvailable;
            }
        }

        // ---------------------------------------------------------------- events

        public bool HasEventSubscription => _eventSubscription != null && IsConnected;

        public bool TryDequeueEvent(int port, out OpcUaIoLinkEvent ioLinkEvent)
        {
            ioLinkEvent = default;
            PortNodes? nodes;
            lock (_discoveryLock) _ports.TryGetValue(port, out nodes);
            return nodes != null && nodes.Events.TryDequeue(out ioLinkEvent);
        }

        /// <summary>The next queued event of any port (ports are numbered from 1), oldest port first.</summary>
        public bool TryDequeueAnyEvent(out int port, out OpcUaIoLinkEvent ioLinkEvent)
        {
            List<(int Number, PortNodes Nodes)> ports;
            lock (_discoveryLock) ports = _ports.OrderBy(p => p.Key).Select(p => (p.Key, p.Value)).ToList();
            foreach (var (number, nodes) in ports)
                if (nodes.Events.TryDequeue(out ioLinkEvent))
                {
                    port = number;
                    return true;
                }
            port = 0;
            ioLinkEvent = default;
            return false;
        }

        // Output arguments of the Comtrol "Event Read" method.
        private const int EventOutInstance = 0, EventOutMode = 1, EventOutType = 2, EventOutLocal = 3, EventOutCode = 5;
        private const int MaxEventsPerFetch = 16;

        /// <summary>Reads the port's event queue ("Event Read") while the master reports unread events.</summary>
        private static async Task FetchEventsAsync(ISession session, PortNodes nodes, DataValue unread,
            CancellationToken ct)
        {
            if (nodes.EventRead is not { } method || !StatusCode.IsGood(unread.StatusCode) ||
                !TryToInt(unread.Value, out var count) || count <= 0)
                return;
            for (var i = 0; i < Math.Min(count, MaxEventsPerFetch); i++)
            {
                try
                {
                    var request = new CallMethodRequestCollection
                        { new CallMethodRequest { ObjectId = method.Object, MethodId = method.Method } };
                    CallMethodResult result;
                    using (var op = Operation(ct))
                        result = (await session.CallAsync(null, request, op.Token).ConfigureAwait(false)).Results[0];
                    var outputs = result.OutputArguments.Select(v => v.Value).ToList();
                    if (!StatusCode.IsGood(result.StatusCode) || outputs.Count <= EventOutCode ||
                        !TryToInt(outputs[EventOutCode], out var code) || code == 0)
                        return;
                    TryToInt(outputs[EventOutInstance], out var instance);
                    TryToInt(outputs[EventOutMode], out var mode);
                    TryToInt(outputs[EventOutType], out var type);
                    nodes.Events.Enqueue(new OpcUaIoLinkEvent((ushort)code, (byte)type, (byte)mode, DateTime.UtcNow,
                        (byte)instance, outputs[EventOutLocal] is true));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Log.Debug("Comtrol OPC UA: reading an event failed: {Error}", ex.Message);
                    return;
                }
            }
        }

        // Field order of the event filter's select clauses.
        private const int FieldSourceNode = 0, FieldSourceName = 1, FieldTime = 2, FieldSeverity = 3, FieldFirstCode = 4;

        private async Task SubscribeToEventsAsync(CancellationToken ct)
        {
            var session = _session;
            if (session == null) return;
            try
            {
                var filter = new EventFilter();
                AddSelect(filter, new QualifiedName(BrowseNames.SourceNode));
                AddSelect(filter, new QualifiedName(BrowseNames.SourceName));
                AddSelect(filter, new QualifiedName(BrowseNames.Time));
                AddSelect(filter, new QualifiedName(BrowseNames.Severity));
                // The event code property lives in the IO-Link (or vendor) namespace; its index is server specific.
                foreach (var ns in EventNamespaces(session))
                    foreach (var name in EventCodeNames)
                        AddSelect(filter, new QualifiedName(name, ns));

                var subscription = new Subscription(session.DefaultSubscription)
                {
                    DisplayName = "Comtrol IO-Link events",
                    PublishingInterval = 100,
                    PublishingEnabled = true
                };
                var item = new MonitoredItem(subscription.DefaultItem)
                {
                    StartNodeId = ObjectIds.Server,
                    AttributeId = Attributes.EventNotifier,
                    NodeClass = NodeClass.Object,
                    SamplingInterval = 0,
                    QueueSize = 1000,
                    DiscardOldest = true,
                    Filter = filter
                };
                item.Notification += EventNotification;
                subscription.AddItem(item);
                session.AddSubscription(subscription);
                using (var op = Operation(ct))
                    await subscription.CreateAsync(op.Token).ConfigureAwait(false);
                _eventSubscription = subscription;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Warning("Comtrol OPC UA: event subscription failed, no IO-Link events available: {Error}", ex.Message);
                _eventSubscription = null;
            }
        }

        private static IEnumerable<ushort> EventNamespaces(ISession session)
        {
            yield return 0;
            for (ushort i = 1; i < session.NamespaceUris.Count; i++)
            {
                var uri = session.NamespaceUris.GetString(i) ?? "";
                if (uri.Contains("iolink", StringComparison.OrdinalIgnoreCase) ||
                    uri.Contains("io-link", StringComparison.OrdinalIgnoreCase) ||
                    uri.Contains("comtrol", StringComparison.OrdinalIgnoreCase) ||
                    uri.Contains("pepperl", StringComparison.OrdinalIgnoreCase))
                    yield return i;
            }
        }

        private static void AddSelect(EventFilter filter, QualifiedName name)
            => filter.SelectClauses.Add(new SimpleAttributeOperand
            {
                TypeDefinitionId = ObjectTypeIds.BaseEventType,
                BrowsePath = new QualifiedNameCollection { name },
                AttributeId = Attributes.Value
            });

        private void EventNotification(MonitoredItem item, MonitoredItemNotificationEventArgs e)
        {
            if (e.NotificationValue is not EventFieldList list || list.EventFields.Count <= FieldFirstCode) return;
            var fields = list.EventFields;

            ushort? code = null;
            for (var i = FieldFirstCode; i < fields.Count && code == null; i++)
                if (TryToInt(fields[i].Value, out var value) && value != 0)
                    code = (ushort)value;
            if (code == null) return; // not an IO-Link event

            var port = FindPortOfEvent(fields[FieldSourceNode].Value as NodeId, fields[FieldSourceName].Value as string);
            if (port == null)
            {
                Log.Debug("Comtrol OPC UA: IO-Link event 0x{Code:X4} without a known port", code);
                return;
            }

            var time = fields[FieldTime].Value is DateTime t ? t : DateTime.UtcNow;
            // Severity ≥ 700: error, ≥ 400: warning, otherwise notification (IO-Link event type 3/2/1).
            var severity = TryToInt(fields[FieldSeverity].Value, out var s) ? s : 0;
            var type = (byte)(severity >= 700 ? 3 : severity >= 400 ? 2 : 1);
            lock (_discoveryLock)
                if (_ports.TryGetValue(port.Value, out var nodes))
                    nodes.Events.Enqueue(new OpcUaIoLinkEvent(code.Value, type, 0, time));
        }

        private int? FindPortOfEvent(NodeId? sourceNode, string? sourceName)
        {
            lock (_discoveryLock)
            {
                if (sourceNode != null)
                    foreach (var (number, nodes) in _ports)
                        if (nodes.SubTree.Contains(sourceNode))
                            return number;
            }
            var match = Regex.Match(sourceName ?? "", @"Port[\s_]*0*(\d+)", RegexOptions.IgnoreCase);
            return match.Success && int.TryParse(match.Groups[1].Value, out var port) ? port : null;
        }

        // ---------------------------------------------------------------- conversions

        private static byte[]? ToBytes(object? value) => value switch
        {
            byte[] bytes => bytes,
            sbyte[] sbytes => sbytes.Select(b => (byte)b).ToArray(),
            ExtensionObject { Body: byte[] body } => body,
            _ => null
        };

        private static bool TryToInt(object? value, out int result)
        {
            switch (value)
            {
                case byte or sbyte or short or ushort or int:
                    result = Convert.ToInt32(value);
                    return true;
                case uint or long or ulong:
                    result = unchecked((int)Convert.ToInt64(value));
                    return true;
                default:
                    result = 0;
                    return false;
            }
        }

        // The stack logs through Microsoft.Extensions.Logging; without providers its output is dropped (errors are
        // reported through Serilog here).
        private static readonly ITelemetryContext Telemetry = DefaultTelemetry.Create(_ => { });
        private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(15);

        /// <summary>
        ///     Token for one stack call: cancelled by the caller, or after <see cref="OperationTimeout" /> when the master
        ///     does not answer. Dispose it after the call.
        /// </summary>
        private static CancellationTokenSource Operation(CancellationToken ct)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(OperationTimeout);
            return cts;
        }

        public void Dispose() => Disconnect();
    }
}
