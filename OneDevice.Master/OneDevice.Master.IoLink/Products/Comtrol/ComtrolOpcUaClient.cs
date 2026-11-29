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
        public bool Connect()
        {
            try
            {
                var config = CreateConfiguration();
                var endpointDescription = Run(CoreClientUtils.SelectEndpointAsync(config, _endpointUrl, false, 15000, Telemetry, Timeout()));
                var endpoint = new ConfiguredEndpoint(null, endpointDescription, EndpointConfiguration.Create(config));
                IUserIdentity identity = string.IsNullOrEmpty(_username)
                    ? new UserIdentity(new AnonymousIdentityToken())
                    : new UserIdentity(_username, System.Text.Encoding.UTF8.GetBytes(_password ?? ""));

                _session = Run(new DefaultSessionFactory(Telemetry).CreateAsync(config, endpoint, false,
                    "OneDevice.Master.Comtrol", 60000, identity, null, Timeout()));
                _session.KeepAlive += Session_KeepAlive;
                _faulted = false;

                DiscoverPorts();
                SubscribeToEvents();
                Log.Information("Comtrol OPC UA: connected to {Endpoint}, {Count} port(s) found", _endpointUrl, _ports.Count);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning("Comtrol OPC UA: connection to {Endpoint} failed: {Error}", _endpointUrl, ex.Message);
                Disconnect();
                return false;
            }
        }

        public void Disconnect()
        {
            try
            {
                if (_eventSubscription != null)
                {
                    if (_session != null) Run(_session.RemoveSubscriptionAsync(_eventSubscription, Timeout()));
                    _eventSubscription.Dispose();
                    _eventSubscription = null;
                }
                if (_session != null)
                {
                    _session.KeepAlive -= Session_KeepAlive;
                    Run(_session.CloseAsync(5000, true, Timeout()));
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
        private static readonly object ConfigurationLock = new();

        private ApplicationConfiguration CreateConfiguration()
        {
            lock (ConfigurationLock) return CreateConfigurationCore();
        }

        private ApplicationConfiguration CreateConfigurationCore()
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
            Run(config.ValidateAsync(ApplicationType.Client, Timeout()));
            config.CertificateValidator.CertificateValidation += (_, e) =>
            {
                if (_autoAcceptUntrustedCertificates) e.Accept = true;
            };
            return config;
        }

        // ---------------------------------------------------------------- discovery

        /// <summary>Browses the address space for the port nodes (again). Call after a device has been connected.</summary>
        public void DiscoverPorts()
        {
            var session = _session;
            if (session == null) return;

            var found = new Dictionary<int, PortNodes>();
            var parents = new Dictionary<int, NodeId>();
            var visited = new HashSet<NodeId>();
            FindPorts(session, ObjectIds.ObjectsFolder, 0, visited, found, parents);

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

        private static void FindPorts(ISession session, NodeId node, int depth, HashSet<NodeId> visited,
            Dictionary<int, PortNodes> found, Dictionary<int, NodeId> parents)
        {
            if (depth > MaxBrowseDepthToPorts || !visited.Add(node)) return;
            foreach (var reference in Browse(session, node))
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
                    CollectPortNodes(session, child, child, 0, nodes);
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
                FindPorts(session, child, depth + 1, visited, found, parents);
            }
        }

        private static void CollectPortNodes(ISession session, NodeId parent, NodeId node, int depth, PortNodes nodes)
        {
            nodes.SubTree.Add(node);
            if (depth > MaxBrowseDepthInPort) return;
            foreach (var reference in Browse(session, node))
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
                        CollectPortNodes(session, parent, child, depth + 1, nodes);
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

        private static ReferenceDescriptionCollection Browse(ISession session, NodeId node)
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
                var response = Run(session.BrowseAsync(null, null, 0, new BrowseDescriptionCollection { description },
                    Timeout()));
                var result = response.Results[0];
                all.AddRange(result.References);
                var continuationPoint = result.ContinuationPoint;
                while (continuationPoint is { Length: > 0 })
                {
                    var next = Run(session.BrowseNextAsync(null, false,
                        new ByteStringCollection { continuationPoint }, Timeout()));
                    all.AddRange(next.Results[0].References);
                    continuationPoint = next.Results[0].ContinuationPoint;
                }
            }
            catch (Exception ex)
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

        public OpcUaOutcome ReadIsdu(int port, ushort index, byte subIndex, out byte[] data, out ushort ioLinkError)
        {
            data = [];
            ioLinkError = 0;
            var method = GetPort(port)?.ReadIsdu;
            if (method == null) return OpcUaOutcome.NotAvailable;

            var outcome = Call(method.Value, [index, subIndex], out var outputs, out ioLinkError);
            if (outcome != OpcUaOutcome.Ok) return outcome;
            data = outputs.Select(ToBytes).FirstOrDefault(b => b != null) ?? [];
            return OpcUaOutcome.Ok;
        }

        public OpcUaOutcome WriteIsdu(int port, ushort index, byte subIndex, byte[] data, out ushort ioLinkError)
        {
            ioLinkError = 0;
            var method = GetPort(port)?.WriteIsdu;
            if (method == null) return OpcUaOutcome.NotAvailable;
            return Call(method.Value, [index, subIndex, data], out _, out ioLinkError);
        }

        private OpcUaOutcome Call((NodeId Object, NodeId Method) method, object[] values, out IList<object> outputs,
            out ushort ioLinkError)
        {
            outputs = [];
            ioLinkError = 0;
            var session = _session;
            if (session == null) return OpcUaOutcome.NotAvailable;
            try
            {
                var arguments = ConvertArguments(session, method.Method, values);
                var request = new CallMethodRequestCollection
                {
                    new CallMethodRequest { ObjectId = method.Object, MethodId = method.Method, InputArguments = arguments }
                };
                var result = Run(session.CallAsync(null, request, Timeout())).Results[0];
                outputs = result.OutputArguments.Select(v => v.Value).ToList();

                // Devices report ISDU errors either in an output argument (ErrorCode << 8 | AdditionalCode) or
                // as a bad status of the call.
                foreach (var output in outputs)
                    if (output is not byte[] && TryToInt(output, out var code) && code != 0)
                    {
                        ioLinkError = (ushort)code;
                        return OpcUaOutcome.IoLinkError;
                    }

                if (StatusCode.IsGood(result.StatusCode)) return OpcUaOutcome.Ok;
                if (result.StatusCode == StatusCodes.BadNotImplemented || result.StatusCode == StatusCodes.BadMethodInvalid ||
                    result.StatusCode == StatusCodes.BadNotSupported || result.StatusCode == StatusCodes.BadNodeIdUnknown)
                    return OpcUaOutcome.NotAvailable;

                Log.Debug("Comtrol OPC UA: call {Method} returned {Status}", method.Method, result.StatusCode);
                // The ICE2/ICE3 firmware reports a missing index as BadInvalidArgument: IO-Link 0x8011 "index not
                // available". Everything else: device application error without details.
                ioLinkError = result.StatusCode == StatusCodes.BadInvalidArgument ? (ushort)0x8011 : (ushort)0x8000;
                return OpcUaOutcome.IoLinkError;
            }
            catch (Exception ex)
            {
                Log.Debug("Comtrol OPC UA: call {Method} failed: {Error}", method.Method, ex.Message);
                return OpcUaOutcome.NotAvailable;
            }
        }

        // Converts the values to the data types the method's InputArguments declare.
        private static VariantCollection ConvertArguments(ISession session, NodeId method, object[] values)
        {
            Argument[]? declared = null;
            foreach (var reference in Browse(session, method))
                if (reference.BrowseName.Name == BrowseNames.InputArguments)
                {
                    var node = ExpandedNodeId.ToNodeId(reference.NodeId, session.NamespaceUris);
                    var value = Run(session.ReadValueAsync(node, Timeout())).Value;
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
        public OpcUaOutcome ReadProcessDataIn(int port, out byte[] data, out bool? isValid)
        {
            data = [];
            isValid = null;
            var nodes = GetPort(port);
            var session = _session;
            if (nodes?.PdIn == null || session == null) return OpcUaOutcome.NotAvailable;
            try
            {
                var values = ReadValues(session, nodes.PdIn, nodes.PdValid, nodes.EventUnread);
                if (values[0] is not { } value) return OpcUaOutcome.NotAvailable;
                if (values[2] is { } unread) FetchEvents(session, nodes, unread);

                if (StatusCode.IsBad(value.StatusCode))
                {
                    // Bad value: device not in OPERATE or PD invalid. The function itself exists.
                    isValid = false;
                    return OpcUaOutcome.Ok;
                }
                var bytes = ToBytes(value.Value);
                if (bytes == null) return OpcUaOutcome.NotAvailable; // unknown representation: let REST try
                data = bytes;
                isValid = values[1] is { } valid && StatusCode.IsGood(valid.StatusCode) && valid.Value is bool b
                    ? b
                    : StatusCode.IsGood(value.StatusCode) ? true : null;
                return OpcUaOutcome.Ok;
            }
            catch (Exception ex)
            {
                Log.Debug("Comtrol OPC UA: reading PDin of port {Port} failed: {Error}", port, ex.Message);
                return OpcUaOutcome.NotAvailable;
            }
        }

        /// <summary>Reads the given nodes in one request; null entries stay null.</summary>
        private static DataValue?[] ReadValues(ISession session, params NodeId?[] nodes)
        {
            var ids = new ReadValueIdCollection();
            foreach (var node in nodes.Where(n => n != null))
                ids.Add(new ReadValueId { NodeId = node, AttributeId = Attributes.Value });
            var results = Run(session.ReadAsync(null, 0, TimestampsToReturn.Neither, ids, Timeout())).Results;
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
        public OpcUaOutcome ReadPortState(int port, out string? mode, out string? state)
        {
            mode = state = null;
            var nodes = GetPort(port);
            var session = _session;
            if (nodes?.State == null || session == null) return OpcUaOutcome.NotAvailable;
            try
            {
                var values = ReadValues(session, nodes.Mode, nodes.State, nodes.EventUnread);
                mode = values[0] is { } m && StatusCode.IsGood(m.StatusCode) ? m.Value?.ToString() : null;
                state = values[1] is { } s && StatusCode.IsGood(s.StatusCode) ? s.Value?.ToString() : null;
                if (values[2] is { } unread) FetchEvents(session, nodes, unread);
                return state != null ? OpcUaOutcome.Ok : OpcUaOutcome.NotAvailable;
            }
            catch (Exception ex)
            {
                Log.Debug("Comtrol OPC UA: reading the state of port {Port} failed: {Error}", port, ex.Message);
                return OpcUaOutcome.NotAvailable;
            }
        }

        // ---------------------------------------------------------------- master identity

        /// <summary>Identity of the master (from the object that holds the ports), null when the master has none.</summary>
        public ComtrolMasterIdentity? ReadMasterIdentity()
        {
            var session = _session;
            NodeId? master;
            int ports;
            lock (_discoveryLock)
            {
                master = _masterNode;
                ports = _ports.Count;
            }
            return session == null || master == null ? null : ReadIdentity(session, master, ports);
        }

        private static ComtrolMasterIdentity? ReadIdentity(ISession session, NodeId master, int portCount)
        {
            NodeId? serial = null, model = null, manufacturer = null, version = null;
            foreach (var reference in Browse(session, master))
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
            var values = ReadValues(session, serial, model, manufacturer, version);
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
        {
            var client = new ComtrolOpcUaClient(endpointUrl, null, null, true);
            try
            {
                var config = client.CreateConfiguration();
                using var cts = new CancellationTokenSource(timeout);
                var description = Run(CoreClientUtils.SelectEndpointAsync(config, endpointUrl, false,
                    (int)timeout.TotalMilliseconds, Telemetry, cts.Token));
                var endpoint = new ConfiguredEndpoint(null, description, EndpointConfiguration.Create(config));
                // Short session timeout: masters allow only a few sessions, and one left open by an interrupted
                // identification blocks a slot until it times out.
                client._session = Run(new DefaultSessionFactory(Telemetry).CreateAsync(config, endpoint, false,
                    "OneDevice.Master.Comtrol.Identify", 10000, new UserIdentity(new AnonymousIdentityToken()), null,
                    cts.Token));
                var session = client._session;
                foreach (var reference in Browse(session, ObjectIds.ObjectsFolder))
                {
                    if (reference.NodeClass != NodeClass.Object) continue;
                    var node = ExpandedNodeId.ToNodeId(reference.NodeId, session.NamespaceUris);
                    if (node == null || node == ObjectIds.Server) continue;
                    var ports = Browse(session, node).Count(r =>
                        r.NodeClass == NodeClass.Object && PortNameRegex.IsMatch(r.BrowseName.Name ?? ""));
                    if (ports == 0) continue;
                    return ReadIdentity(session, node, ports);
                }
                return null;
            }
            catch (Exception ex)
            {
                Log.Debug("Comtrol OPC UA: identifying {Endpoint} failed: {Error}", endpointUrl, ex.Message);
                return null;
            }
            finally
            {
                client.Disconnect();
            }
        }

        /// <summary>Writes PDout of <paramref name="port" />.</summary>
        public OpcUaOutcome WriteProcessDataOut(int port, byte[] data)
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
                var results = Run(session.WriteAsync(null, write, Timeout())).Results;
                return StatusCode.IsGood(results[0]) ? OpcUaOutcome.Ok : OpcUaOutcome.NotAvailable;
            }
            catch (Exception ex)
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
        private void FetchEvents(ISession session, PortNodes nodes, DataValue unread)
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
                    var result = Run(session.CallAsync(null, request, Timeout())).Results[0];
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
                catch (Exception ex)
                {
                    Log.Debug("Comtrol OPC UA: reading an event failed: {Error}", ex.Message);
                    return;
                }
            }
        }

        // Field order of the event filter's select clauses.
        private const int FieldSourceNode = 0, FieldSourceName = 1, FieldTime = 2, FieldSeverity = 3, FieldFirstCode = 4;

        private void SubscribeToEvents()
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
                Run(subscription.CreateAsync(Timeout()));
                _eventSubscription = subscription;
            }
            catch (Exception ex)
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

        // The HAL interface is synchronous: block on the stack's async calls (it uses no synchronization context).
        private static T Run<T>(Task<T> task) => task.GetAwaiter().GetResult();
        private static void Run(Task task) => task.GetAwaiter().GetResult();
        private static T Run<T>(ValueTask<T> task) => task.AsTask().GetAwaiter().GetResult();
        private static void Run(ValueTask task) => task.AsTask().GetAwaiter().GetResult();

        // The stack logs through Microsoft.Extensions.Logging; without providers its output is dropped (errors are
        // reported through Serilog here).
        private static readonly ITelemetryContext Telemetry = DefaultTelemetry.Create(_ => { });
        private static CancellationToken Timeout() => new CancellationTokenSource(OperationTimeout).Token;
        private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(15);

        public void Dispose() => Disconnect();
    }
}
