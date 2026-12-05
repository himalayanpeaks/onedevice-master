using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace OneDevice.Master.IoLink.Products.LiftEthernet
{
    internal enum LiftRestOutcome
    {
        Ok,
        /// <summary>IO-Link / ISDU error reported by the master (HTTP 500 with iolinkError).</summary>
        IoLinkError,
        /// <summary>The master's IO-Link request timed out (HTTP 504).</summary>
        Timeout,
        /// <summary>Device not in OPERATE (HTTP 409).</summary>
        StateConflict,
        /// <summary>Bad request or unknown port / alias / path (HTTP 400, 404, 405).</summary>
        BadRequest,
        /// <summary>No HTTP answer (network down, master off) or an unreadable answer.</summary>
        CommunicationError,
    }

    internal readonly record struct LiftRestResult<T>(LiftRestOutcome Outcome, T? Value, ushort IoLinkErrorCode = 0,
        string? Message = null)
    {
        public bool IsOk => Outcome == LiftRestOutcome.Ok;
    }

    /// <summary>
    ///     Synchronous client for the LiftEthernetMaster REST API (<c>/iolink/v1</c>). Requests are serialised: the
    ///     firmware serves one connection at a time.
    /// </summary>
    internal sealed class LiftEthernetRestClient : IDisposable
    {
        internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

        private readonly HttpClient _http;
        private readonly object _lock = new();

        public LiftEthernetRestClient(Uri baseAddress, TimeSpan timeout, HttpMessageHandler? handler = null)
        {
            _http = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
            _http.BaseAddress = baseAddress;
            _http.Timeout = timeout;
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        public void Dispose() => _http.Dispose();

        public static string Alias(int port) => $"master1port{port}";

        // ------------------------------------------------------------------ gateway / master / ports

        public LiftRestResult<GatewayIdentificationDto> GetGatewayIdentification()
            => Get<GatewayIdentificationDto>("gateway/identification");

        public LiftRestResult<MasterIdentificationDto> GetMasterIdentification()
            => Get<MasterIdentificationDto>("masters/1/identification");

        public LiftRestResult<PortStatusDto> GetPortStatus(int port)
            => Get<PortStatusDto>($"masters/1/ports/{port}/status");

        public LiftRestResult<PortConfigurationDto> GetPortConfiguration(int port)
            => Get<PortConfigurationDto>($"masters/1/ports/{port}/configuration");

        public LiftRestResult<PortConfigurationDto> SetPortConfiguration(int port, PortConfigurationDto config)
            => Send<PortConfigurationDto>(HttpMethod.Post, $"masters/1/ports/{port}/configuration", config);

        // ------------------------------------------------------------------ ISDU

        private static string ParameterPath(int port, ushort index, byte subIndex) => subIndex == 0
            ? $"devices/{Alias(port)}/parameters/{index}/value"
            : $"devices/{Alias(port)}/parameters/{index}/subindices/{subIndex}/value";

        public LiftRestResult<byte[]> ReadParameter(int port, ushort index, byte subIndex)
        {
            var r = Get<ValueDto>(ParameterPath(port, index, subIndex));
            return new LiftRestResult<byte[]>(r.Outcome, r.Value?.Value is { } v ? ToBytes(v) : null,
                r.IoLinkErrorCode, r.Message);
        }

        public LiftRestResult<object> WriteParameter(int port, ushort index, byte subIndex, byte[] data)
            => Send<object>(HttpMethod.Post, ParameterPath(port, index, subIndex), new ValueDto(ToInts(data)));

        // ------------------------------------------------------------------ process data

        public LiftRestResult<IoLinkProcessDataDto> ReadProcessDataIn(int port)
        {
            var r = Get<ProcessDataPartDto>($"devices/{Alias(port)}/processdata/getdata/value");
            return new LiftRestResult<IoLinkProcessDataDto>(r.Outcome, r.Value?.Iolink, r.IoLinkErrorCode, r.Message);
        }

        public LiftRestResult<IoLinkProcessDataDto> ReadProcessDataOut(int port)
        {
            var r = Get<ProcessDataPartDto>($"devices/{Alias(port)}/processdata/setdata/value");
            return new LiftRestResult<IoLinkProcessDataDto>(r.Outcome, r.Value?.Iolink, r.IoLinkErrorCode, r.Message);
        }

        public LiftRestResult<object> WriteProcessDataOut(int port, byte[] data, bool valid = true)
            => Send<object>(HttpMethod.Post, $"devices/{Alias(port)}/processdata/setdata/value",
                new ProcessDataPartDto(new IoLinkProcessDataDto(valid, ToInts(data))));

        // ------------------------------------------------------------------ events

        public LiftRestResult<EventsDto> GetEvents(long since, int top = 32)
            => Get<EventsDto>($"events?since={since}&top={top}");

        // ------------------------------------------------------------------ helpers

        internal static byte[] ToBytes(int[] values) => values.Select(v => (byte)v).ToArray();

        internal static int[] ToInts(byte[] data) => data.Select(b => (int)b).ToArray();

        private LiftRestResult<T> Get<T>(string path) => Send<T>(HttpMethod.Get, path, null);

        private LiftRestResult<T> Send<T>(HttpMethod method, string path, object? body)
        {
            using var request = new HttpRequestMessage(method, path);
            if (body != null)
                request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), Json),
                    Encoding.UTF8, "application/json");
            try
            {
                HttpResponseMessage response;
                string text;
                lock (_lock)
                {
                    response = _http.Send(request);
                    using var reader = new StreamReader(response.Content.ReadAsStream());
                    text = reader.ReadToEnd();
                }
                using (response)
                {
                    if (response.IsSuccessStatusCode)
                    {
                        if (response.StatusCode == HttpStatusCode.NoContent || string.IsNullOrWhiteSpace(text))
                            return new LiftRestResult<T>(LiftRestOutcome.Ok, default);
                        return new LiftRestResult<T>(LiftRestOutcome.Ok, JsonSerializer.Deserialize<T>(text, Json));
                    }
                    return Failure<T>(response.StatusCode, text);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException
                                           or JsonException or OperationCanceledException)
            {
                return new LiftRestResult<T>(LiftRestOutcome.CommunicationError, default, 0, ex.Message);
            }
        }

        private static LiftRestResult<T> Failure<T>(HttpStatusCode status, string text)
        {
            ErrorDto? error = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(text))
                    error = JsonSerializer.Deserialize<ErrorDto>(text, Json);
            }
            catch (JsonException)
            {
                // not a JSON error body
            }

            var message = error?.Message ?? $"HTTP {(int)status}";
            if (error?.IoLinkError is { } ioLinkError)
                return new LiftRestResult<T>(LiftRestOutcome.IoLinkError, default, (ushort)ioLinkError.Code,
                    ioLinkError.Message ?? message);

            var outcome = status switch
            {
                HttpStatusCode.GatewayTimeout => LiftRestOutcome.Timeout,
                HttpStatusCode.Conflict => LiftRestOutcome.StateConflict,
                HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                    or HttpStatusCode.RequestEntityTooLarge => LiftRestOutcome.BadRequest,
                _ => LiftRestOutcome.CommunicationError
            };
            return new LiftRestResult<T>(outcome, default, 0, message);
        }
    }
}
