using System.Text.Json;
using System.Text.Json.Serialization;

namespace OneDevice.Master.IoLink.Products.JsonIntegration
{
    /// <summary>How the master expects requests to be authenticated (spec: <c>securitySchemes</c>).</summary>
    public enum JsonIntegrationAuth
    {
        /// <summary>No authentication.</summary>
        None,

        /// <summary>HTTP basic authentication with <see cref="JsonIntegrationMaster.Username" /> and <see cref="JsonIntegrationMaster.Password" />.</summary>
        Basic,

        /// <summary>Bearer token (<c>Authorization: Bearer …</c>) with <see cref="JsonIntegrationMaster.Token" />.</summary>
        Token
    }

    /// <summary>How the device alias of a port is found.</summary>
    public enum JsonIntegrationAliasMode
    {
        /// <summary>
        ///     Use <see cref="JsonIntegrationDeviceAliasSettings.Template" />. The spec guarantees that the default name
        ///     <c>master{N}port{M}</c> always addresses the device, even after a new alias was assigned.
        /// </summary>
        Template,

        /// <summary>Look the alias up with <c>GET /devices</c>; falls back to the template.</summary>
        Resolve
    }

    /// <summary>Which endpoint is used to read process data.</summary>
    public enum JsonIntegrationProcessDataAccess
    {
        /// <summary><c>/devices/{alias}/processdata/getdata/value</c> (inputs) and <c>…/setdata/value</c> (outputs).</summary>
        GetData,

        /// <summary><c>/devices/{alias}/processdata/value</c>, which returns <c>getData</c> and <c>setData</c> together.</summary>
        Combined
    }

    /// <summary>Which event log is polled.</summary>
    public enum JsonIntegrationEventSource
    {
        /// <summary><c>GET /gateway/events</c>: port and device events of all ports, filtered by master number.</summary>
        Gateway,

        /// <summary><c>GET /devices/{alias}/events</c>: device events of the selected port only.</summary>
        Device
    }

    /// <summary>Port count and numbering.</summary>
    public sealed record JsonIntegrationPortSettings
    {
        /// <summary>Number of ports. Null: read <c>numberOfPorts</c> from <c>/masters/{n}/capabilities</c>.</summary>
        public int? Count { get; init; }

        /// <summary>Port number of channel 0 (the spec numbers ports from 1).</summary>
        public int First { get; init; } = 1;
    }

    /// <summary>Device alias used in the <c>/devices/{deviceAlias}/…</c> paths.</summary>
    public sealed record JsonIntegrationDeviceAliasSettings
    {
        public JsonIntegrationAliasMode Mode { get; init; } = JsonIntegrationAliasMode.Template;

        /// <summary>Alias template; <c>{master}</c> and <c>{port}</c> are replaced by the numbers.</summary>
        public string Template { get; init; } = "master{master}port{port}";
    }

    /// <summary>Authentication scheme. The credentials themselves are set on the master, never in a profile file.</summary>
    public sealed record JsonIntegrationAuthSettings
    {
        public JsonIntegrationAuth Type { get; init; } = JsonIntegrationAuth.None;
    }

    /// <summary>Endpoints that the spec marks optional or that some masters leave out.</summary>
    public sealed record JsonIntegrationEndpointSettings
    {
        /// <summary><c>GET /gateway/identification</c> (used by <c>GetMasterInfo</c>; otherwise the master identification is used).</summary>
        public bool GatewayIdentification { get; init; } = true;

        /// <summary><c>POST …/ports/{p}/configuration</c>. False: port mode changes return "not implemented".</summary>
        public bool PortConfigurationWrite { get; init; } = true;

        /// <summary>Reading back the output process data.</summary>
        public bool ProcessDataOutRead { get; init; } = true;

        /// <summary>Event log polling.</summary>
        public bool Events { get; init; } = true;
    }

    /// <summary>Process data access.</summary>
    public sealed record JsonIntegrationProcessDataSettings
    {
        public JsonIntegrationProcessDataAccess Read { get; init; } = JsonIntegrationProcessDataAccess.GetData;
    }

    /// <summary>
    ///     Event log access. The spec's event log has no sequence numbers and reading does not clear it: the master
    ///     reads the youngest <see cref="Window" /> entries (<c>?bottom=</c>) and reports the ones it has not seen in the
    ///     previous read.
    /// </summary>
    public sealed record JsonIntegrationEventSettings
    {
        public JsonIntegrationEventSource Source { get; init; } = JsonIntegrationEventSource.Gateway;

        /// <summary>Number of youngest log entries read per poll.</summary>
        public int Window { get; init; } = 32;
    }

    /// <summary>Poll intervals.</summary>
    public sealed record JsonIntegrationPollingSettings
    {
        public int ProcessDataMs { get; init; } = 50;
        public int EventsMs { get; init; } = 200;
    }

    /// <summary>Timeouts.</summary>
    public sealed record JsonIntegrationTimeoutSettings
    {
        /// <summary>Timeout of one HTTP request.</summary>
        public int RequestMs { get; init; } = 5000;

        /// <summary>How long connecting a sensor waits for <c>DEVICE_ONLINE</c>.</summary>
        public int OperateMs { get; init; } = 5000;
    }

    /// <summary>
    ///     Differences between masters that implement the IO-Link JSON Integration REST API. <see cref="Default" /> is the
    ///     plain spec; a profile file (JSON, camelCase, every field optional) overrides it.
    /// </summary>
    public sealed record JsonIntegrationProfile
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };

        private const string ResourcePrefix = "OneDevice.Master.IoLink.JsonIntegration.Profiles.";

        /// <summary>The plain spec: http, <c>/iolink/v2</c> (the spec's default), master 1, ports from 1, default aliases, no auth.</summary>
        public static JsonIntegrationProfile Default { get; } = new();

        public string Name { get; init; } = "IO-Link JSON Integration (plain spec)";

        /// <summary>True if the profile was not yet tried on real hardware.</summary>
        public bool Untested { get; init; }

        /// <summary><c>http</c> or <c>https</c>.</summary>
        public string Scheme { get; init; } = "http";

        /// <summary>HTTP port used when the init string has none. Null: 80 for http, 443 for https.</summary>
        public int? DefaultHttpPort { get; init; }

        /// <summary>Base path of the API (default <c>/iolink/v2</c>; set <c>/iolink/v1</c> for masters with the v1 path).</summary>
        public string BasePath { get; init; } = "/iolink/v2";

        public int MasterNumber { get; init; } = 1;

        public JsonIntegrationPortSettings Ports { get; init; } = new();
        public JsonIntegrationDeviceAliasSettings DeviceAlias { get; init; } = new();
        public JsonIntegrationAuthSettings Auth { get; init; } = new();
        public JsonIntegrationEndpointSettings Endpoints { get; init; } = new();
        public JsonIntegrationProcessDataSettings ProcessData { get; init; } = new();
        public JsonIntegrationEventSettings Events { get; init; } = new();
        public JsonIntegrationPollingSettings Polling { get; init; } = new();
        public JsonIntegrationTimeoutSettings Timeouts { get; init; } = new();

        /// <summary>Send one request at a time (needed by masters that serve one connection only).</summary>
        public bool SerializeRequests { get; init; } = true;

        /// <summary>Parses a profile. Missing fields keep the <see cref="Default" /> value.</summary>
        /// <exception cref="FormatException">Invalid JSON, an unknown field or an out-of-range value.</exception>
        public static JsonIntegrationProfile Parse(string json)
        {
            JsonIntegrationProfile? profile;
            try
            {
                profile = JsonSerializer.Deserialize<JsonIntegrationProfile>(json, Json);
            }
            catch (JsonException ex)
            {
                throw new FormatException($"Invalid JSON Integration profile: {ex.Message}", ex);
            }
            if (profile == null) throw new FormatException("Invalid JSON Integration profile: empty document");
            profile.Validate();
            return profile;
        }

        /// <summary>Reads a profile file.</summary>
        public static JsonIntegrationProfile Load(string path) => Parse(File.ReadAllText(path));

        /// <summary>Names of the profiles shipped with this package (e.g. <c>default</c>).</summary>
        public static IReadOnlyList<string> BuiltInNames { get; } = typeof(JsonIntegrationProfile).Assembly
            .GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal))
            .Select(n => n[ResourcePrefix.Length..^".json".Length])
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        /// <summary>Loads a profile shipped with this package, see <see cref="BuiltInNames" />.</summary>
        /// <exception cref="ArgumentException">No such profile.</exception>
        public static JsonIntegrationProfile LoadBuiltIn(string name)
        {
            using var stream = typeof(JsonIntegrationProfile).Assembly.GetManifestResourceStream(ResourcePrefix + name + ".json")
                               ?? throw new ArgumentException(
                                   $"Unknown built-in profile '{name}'. Available: {string.Join(", ", BuiltInNames)}",
                                   nameof(name));
            using var reader = new StreamReader(stream);
            return Parse(reader.ReadToEnd());
        }

        /// <summary>Checks the values.</summary>
        /// <exception cref="FormatException">A value is out of range; the message names the field.</exception>
        public void Validate()
        {
            static void Check(bool ok, string field, string rule)
            {
                if (!ok) throw new FormatException($"Invalid JSON Integration profile: '{field}' {rule}");
            }

            Check(Scheme is "http" or "https", "scheme", "must be http or https");
            Check(DefaultHttpPort is null or (> 0 and <= 65535), "defaultHttpPort", "must be null or 1..65535");
            Check(!string.IsNullOrWhiteSpace(BasePath), "basePath", "must not be empty");
            Check(MasterNumber >= 1, "masterNumber", "must be at least 1");
            Check(Ports != null && Ports.Count is null or >= 1, "ports.count", "must be null or at least 1");
            Check(Ports!.First is 0 or 1, "ports.first", "must be 0 or 1");
            Check(DeviceAlias != null && !string.IsNullOrWhiteSpace(DeviceAlias.Template) &&
                  DeviceAlias.Template.Contains("{port}"), "deviceAlias.template", "must contain {port}");
            Check(Auth != null, "auth", "must not be null");
            Check(Endpoints != null, "endpoints", "must not be null");
            Check(ProcessData != null, "processData", "must not be null");
            Check(Events != null && Events.Window >= 1, "events.window", "must be at least 1");
            Check(Polling != null && Polling.ProcessDataMs >= 1, "polling.processDataMs", "must be at least 1");
            Check(Polling!.EventsMs >= 1, "polling.eventsMs", "must be at least 1");
            Check(Timeouts != null && Timeouts.RequestMs >= 1, "timeouts.requestMs", "must be at least 1");
            Check(Timeouts!.OperateMs >= 0, "timeouts.operateMs", "must not be negative");
        }

        /// <summary>The HTTP port used when the init string has none.</summary>
        internal int EffectiveHttpPort => DefaultHttpPort ?? (Scheme == "https" ? 443 : 80);

        /// <summary>Device alias of <paramref name="port" /> by the template.</summary>
        internal string AliasFor(int port) => DeviceAlias.Template
            .Replace("{master}", MasterNumber.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("{port}", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
