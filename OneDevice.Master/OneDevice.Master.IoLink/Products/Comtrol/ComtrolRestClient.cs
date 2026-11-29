using Serilog;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace OneDevice.Master.IoLink.Products.Comtrol
{
    /// <summary>Outcome of a REST call to the master.</summary>
    internal enum RestOutcome
    {
        Ok,
        /// <summary>The master answered, but with an IO-Link (ISDU) error.</summary>
        IoLinkError,
        /// <summary>The endpoint does not exist on this master / firmware (HTTP 404, 405, 501).</summary>
        NotSupported,
        /// <summary>No (valid) answer: network error, timeout, unexpected HTTP status or body.</summary>
        CommunicationError
    }

    internal readonly record struct RestResult(RestOutcome Outcome, JsonNode? Body, ushort IoLinkErrorCode = 0, string? Message = null)
    {
        public bool IsOk => Outcome == RestOutcome.Ok;
    }

    /// <summary>
    ///     Minimal client for the IO-Link JSON REST API (IO-Link JSON Integration spec, <c>/iolink/v1</c>) of the
    ///     Comtrol IO-Link master.
    /// </summary>
    internal sealed class ComtrolRestClient : IDisposable
    {
        private readonly HttpClient _http;
        private readonly string _basePath;
        private readonly int _masterNumber;

        public ComtrolRestClient(string host, int port, string basePath, int masterNumber, string? username,
            string? password, TimeSpan timeout)
        {
            _basePath = "/" + basePath.Trim('/');
            _masterNumber = masterNumber;
            _http = new HttpClient { BaseAddress = new Uri($"http://{host}:{port}"), Timeout = timeout };
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrEmpty(username))
                _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));
        }

        private string PortPath(int port) => $"{_basePath}/masters/{_masterNumber}/ports/{port}";
        private string DevicePath(string alias) => $"{_basePath}/devices/{Uri.EscapeDataString(alias)}";

        // ---------------------------------------------------------------- master / port

        public RestResult GetMasterIdentification() => Get($"{_basePath}/masters/{_masterNumber}/identification");

        public RestResult GetPortStatus(int port) => Get($"{PortPath(port)}/status");

        public RestResult GetPortConfiguration(int port) => Get($"{PortPath(port)}/configuration");

        public RestResult SetPortConfiguration(int port, JsonObject configuration)
            => Send(HttpMethod.Post, $"{PortPath(port)}/configuration", configuration);

        /// <summary>Device alias of the device at <paramref name="port" /> (falls back to "master{m}port{p}").</summary>
        public string ResolveDeviceAlias(int port)
        {
            var result = Get($"{_basePath}/devices");
            if (result.IsOk && result.Body is JsonArray devices)
                foreach (var device in devices)
                {
                    if (device is not JsonObject obj) continue;
                    var master = TryGetInt(obj["masterNumber"]);
                    var portNumber = TryGetInt(obj["portNumber"]);
                    var alias = obj["deviceAlias"]?.ToString();
                    if (portNumber == port && (master == null || master == _masterNumber) && !string.IsNullOrEmpty(alias))
                        return alias;
                }
            return $"master{_masterNumber}port{port}";
        }

        // ---------------------------------------------------------------- device

        public RestResult ReadParameter(string alias, ushort index, byte subIndex)
            => Get($"{ParameterPath(alias, index, subIndex)}?format=byteArray");

        public RestResult WriteParameter(string alias, ushort index, byte subIndex, byte[] data)
            => Send(HttpMethod.Post, $"{ParameterPath(alias, index, subIndex)}?format=byteArray",
                new JsonObject { ["value"] = ToJsonArray(data) });

        public RestResult ReadProcessData(string alias) => Get($"{DevicePath(alias)}/processdata/value?format=byteArray");

        public RestResult WriteProcessData(string alias, byte[] data)
            => Send(HttpMethod.Post, $"{DevicePath(alias)}/processdata/value?format=byteArray",
                new JsonObject { ["pdOut"] = new JsonObject { ["valid"] = true, ["value"] = ToJsonArray(data) } });

        private string ParameterPath(string alias, ushort index, byte subIndex)
            => subIndex == 0
                ? $"{DevicePath(alias)}/parameters/{index}/value"
                : $"{DevicePath(alias)}/parameters/{index}/subindices/{subIndex}/value";

        // ---------------------------------------------------------------- helpers

        /// <summary>Extracts a byte array from a <c>{"value":[...]}</c> answer.</summary>
        public static byte[]? GetByteArray(JsonNode? node)
        {
            var array = node as JsonArray ?? node?["value"] as JsonArray;
            if (array == null) return null;
            var bytes = new byte[array.Count];
            for (var i = 0; i < array.Count; i++)
            {
                var value = TryGetInt(array[i]);
                if (value is null or < 0 or > 255) return null;
                bytes[i] = (byte)value.Value;
            }
            return bytes;
        }

        /// <summary>
        ///     Extracts PDin (and its validity) from a process-data answer. Accepts <c>{"getData":{"pdIn":{...}}}</c>,
        ///     <c>{"pdIn":{...}}</c> and <c>{"value":[...]}</c>.
        /// </summary>
        public static byte[]? GetProcessDataIn(JsonNode? body, out bool? isValid)
        {
            isValid = null;
            var pdIn = body?["getData"]?["pdIn"] ?? body?["pdIn"] ?? body;
            if (pdIn is JsonObject obj)
            {
                var valid = obj["valid"] ?? obj["isValid"];
                if (valid != null && bool.TryParse(valid.ToString(), out var v)) isValid = v;
            }
            return GetByteArray(pdIn);
        }

        public static int? TryGetInt(JsonNode? node)
            => node != null && int.TryParse(node.ToString(), out var value) ? value : null;

        private static JsonArray ToJsonArray(byte[] data)
        {
            var array = new JsonArray();
            foreach (var b in data) array.Add((int)b);
            return array;
        }

        private RestResult Get(string path) => Send(HttpMethod.Get, path, null);

        private RestResult Send(HttpMethod method, string path, JsonNode? body)
        {
            try
            {
                using var request = new HttpRequestMessage(method, path);
                if (body != null)
                    request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                using var response = _http.Send(request);
                using var reader = new StreamReader(response.Content.ReadAsStream());
                var text = reader.ReadToEnd();
                JsonNode? json = null;
                if (!string.IsNullOrWhiteSpace(text))
                    try { json = JsonNode.Parse(text); } catch { /* not JSON */ }

                if (response.IsSuccessStatusCode)
                    return new RestResult(RestOutcome.Ok, json);

                var message = json?["message"]?.ToString() ?? text;
                var ioLinkCode = TryGetInt(json?["iolinkError"]?["code"]);
                if (ioLinkCode != null)
                    return new RestResult(RestOutcome.IoLinkError, json, (ushort)ioLinkCode.Value, message);

                Log.Debug("REST {Method} {Path}: HTTP {Status} {Message}", method, path, (int)response.StatusCode, message);
                return response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                    or HttpStatusCode.NotImplemented
                    ? new RestResult(RestOutcome.NotSupported, json, 0, message)
                    : new RestResult(RestOutcome.CommunicationError, json, 0, message);
            }
            catch (Exception ex)
            {
                Log.Debug("REST {Method} {Path} failed: {Error}", method, path, ex.Message);
                return new RestResult(RestOutcome.CommunicationError, null, 0, ex.Message);
            }
        }

        public void Dispose() => _http.Dispose();
    }
}
