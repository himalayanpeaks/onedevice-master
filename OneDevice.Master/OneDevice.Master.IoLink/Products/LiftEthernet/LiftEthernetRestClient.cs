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
    ///     Async client for the LiftEthernetMaster REST API (<c>/iolink/v1</c>). Requests are serialised: the
    ///     firmware serves one connection at a time.
    /// </summary>
    internal sealed class LiftEthernetRestClient : IDisposable
    {
        internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

        private readonly HttpClient _http;
        private readonly SemaphoreSlim _gate = new(1, 1);

        public LiftEthernetRestClient(Uri baseAddress, TimeSpan timeout, HttpMessageHandler? handler = null)
        {
            _http = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
            _http.BaseAddress = baseAddress;
            _http.Timeout = timeout;
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        public void Dispose()
        {
            _http.Dispose();
            _gate.Dispose();
        }

        public static string Alias(int port) => $"master1port{port}";

        // ------------------------------------------------------------------ gateway / master / ports

        public Task<LiftRestResult<GatewayIdentificationDto>> GetGatewayIdentificationAsync(CancellationToken ct = default)
            => GetAsync<GatewayIdentificationDto>("gateway/identification", ct);

        public Task<LiftRestResult<MasterIdentificationDto>> GetMasterIdentificationAsync(CancellationToken ct = default)
            => GetAsync<MasterIdentificationDto>("masters/1/identification", ct);

        public Task<LiftRestResult<PortStatusDto>> GetPortStatusAsync(int port, CancellationToken ct = default)
            => GetAsync<PortStatusDto>($"masters/1/ports/{port}/status", ct);

        public Task<LiftRestResult<PortConfigurationDto>> GetPortConfigurationAsync(int port, CancellationToken ct = default)
            => GetAsync<PortConfigurationDto>($"masters/1/ports/{port}/configuration", ct);

        public Task<LiftRestResult<PortConfigurationDto>> SetPortConfigurationAsync(int port, PortConfigurationDto config,
            CancellationToken ct = default)
            => SendAsync<PortConfigurationDto>(HttpMethod.Post, $"masters/1/ports/{port}/configuration", config, ct);

        // ------------------------------------------------------------------ ISDU

        private static string ParameterPath(int port, ushort index, byte subIndex) => subIndex == 0
            ? $"devices/{Alias(port)}/parameters/{index}/value"
            : $"devices/{Alias(port)}/parameters/{index}/subindices/{subIndex}/value";

        public async Task<LiftRestResult<byte[]>> ReadParameterAsync(int port, ushort index, byte subIndex,
            CancellationToken ct = default)
        {
            var r = await GetAsync<ValueDto>(ParameterPath(port, index, subIndex), ct).ConfigureAwait(false);
            return new LiftRestResult<byte[]>(r.Outcome, r.Value?.Value is { } v ? ToBytes(v) : null,
                r.IoLinkErrorCode, r.Message);
        }

        public Task<LiftRestResult<object>> WriteParameterAsync(int port, ushort index, byte subIndex, byte[] data,
            CancellationToken ct = default)
            => SendAsync<object>(HttpMethod.Post, ParameterPath(port, index, subIndex), new ValueDto(ToInts(data)), ct);

        // ------------------------------------------------------------------ process data

        public async Task<LiftRestResult<IoLinkProcessDataDto>> ReadProcessDataInAsync(int port,
            CancellationToken ct = default)
        {
            var r = await GetAsync<ProcessDataPartDto>($"devices/{Alias(port)}/processdata/getdata/value", ct)
                .ConfigureAwait(false);
            return new LiftRestResult<IoLinkProcessDataDto>(r.Outcome, r.Value?.Iolink, r.IoLinkErrorCode, r.Message);
        }

        public async Task<LiftRestResult<IoLinkProcessDataDto>> ReadProcessDataOutAsync(int port,
            CancellationToken ct = default)
        {
            var r = await GetAsync<ProcessDataPartDto>($"devices/{Alias(port)}/processdata/setdata/value", ct)
                .ConfigureAwait(false);
            return new LiftRestResult<IoLinkProcessDataDto>(r.Outcome, r.Value?.Iolink, r.IoLinkErrorCode, r.Message);
        }

        public Task<LiftRestResult<object>> WriteProcessDataOutAsync(int port, byte[] data, bool valid = true,
            CancellationToken ct = default)
            => SendAsync<object>(HttpMethod.Post, $"devices/{Alias(port)}/processdata/setdata/value",
                new ProcessDataPartDto(new IoLinkProcessDataDto(valid, ToInts(data))), ct);

        // ------------------------------------------------------------------ events

        public Task<LiftRestResult<EventsDto>> GetEventsAsync(long since, int top = 32, CancellationToken ct = default)
            => GetAsync<EventsDto>($"events?since={since}&top={top}", ct);

        // ------------------------------------------------------------------ helpers

        internal static byte[] ToBytes(int[] values) => values.Select(v => (byte)v).ToArray();

        internal static int[] ToInts(byte[] data) => data.Select(b => (int)b).ToArray();

        private Task<LiftRestResult<T>> GetAsync<T>(string path, CancellationToken ct)
            => SendAsync<T>(HttpMethod.Get, path, null, ct);

        /// <summary>
        ///     One request. Cancelling <paramref name="ct" /> aborts it (also while waiting for the master) and throws
        ///     <see cref="OperationCanceledException" />; the HTTP timeout and network errors are a
        ///     <see cref="LiftRestOutcome.CommunicationError" />.
        /// </summary>
        private async Task<LiftRestResult<T>> SendAsync<T>(HttpMethod method, string path, object? body,
            CancellationToken ct)
        {
            using var request = new HttpRequestMessage(method, path);
            if (body != null)
                request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), Json),
                    Encoding.UTF8, "application/json");
            try
            {
                HttpResponseMessage response;
                string text;
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                    text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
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
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException
                                           or TaskCanceledException or IOException or JsonException
                                           or OperationCanceledException)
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
