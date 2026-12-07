using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace OneDevice.Master.IoLink.Products.JsonIntegration
{
    internal enum JiOutcome
    {
        Ok,

        /// <summary>ISDU error reported by the device (HTTP 400, code 311 with <c>iolinkError</c>).</summary>
        IoLinkError,

        /// <summary>The master answered 408 / 504 (it timed out itself).</summary>
        Timeout,

        /// <summary>Port not in IO-Link mode (307), action locked by another client (104), HTTP 409.</summary>
        StateConflict,

        /// <summary>Device alias not found (304) or IO-Link device not accessible (308).</summary>
        DeviceNotAvailable,

        /// <summary>Operation or IODD feature not supported (103, 105, 601, HTTP 501), or a route the master does not have.</summary>
        NotSupported,

        /// <summary>Authentication missing, invalid or not sufficient (HTTP 401, 403).</summary>
        Unauthorized,

        /// <summary>Invalid request: bad JSON or value, unknown master/port/parameter (other 4xx).</summary>
        BadRequest,

        /// <summary>
        ///     No HTTP answer (network down, master off, no answer within the request timeout), a 5xx answer, or an
        ///     unreadable answer.
        /// </summary>
        CommunicationError,
    }

    /// <param name="ApiErrorCode">The <c>code</c> of the spec's error body (e.g. 311), 0 if none.</param>
    /// <param name="IoLinkErrorCode">ISDU error: ErrorCode &lt;&lt; 8 | AdditionalCode, 0 if none.</param>
    internal readonly record struct JiResult<T>(JiOutcome Outcome, T? Value, int ApiErrorCode = 0,
        ushort IoLinkErrorCode = 0, string? Message = null)
    {
        public bool IsOk => Outcome == JiOutcome.Ok;

        public JiResult<TOther> With<TOther>(TOther? value) =>
            new(Outcome, value, ApiErrorCode, IoLinkErrorCode, Message);
    }

    /// <summary>
    ///     Async client for the IO-Link JSON Integration REST API. Paths, alias and options come from a
    ///     <see cref="JsonIntegrationProfile" />. Requests are serialised when the profile asks for it.
    /// </summary>
    internal sealed class JsonIntegrationRestClient : IDisposable
    {
        internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

        private readonly HttpClient _http;
        private readonly SemaphoreSlim? _gate;
        private readonly JsonIntegrationProfile _profile;
        private readonly Dictionary<int, string> _aliases = new();

        public JsonIntegrationRestClient(Uri baseAddress, JsonIntegrationProfile profile, TimeSpan timeout,
            HttpMessageHandler? handler = null, AuthenticationHeaderValue? authorization = null)
        {
            _profile = profile;
            _http = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
            _http.BaseAddress = baseAddress;
            _http.Timeout = timeout;
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (authorization != null)
                _http.DefaultRequestHeaders.Authorization = authorization;
            if (profile.SerializeRequests)
                _gate = new SemaphoreSlim(1, 1);
        }

        public void Dispose()
        {
            _http.Dispose();
            _gate?.Dispose();
        }

        private static string N(int value) => value.ToString(CultureInfo.InvariantCulture);

        private string MasterPath => $"masters/{N(_profile.MasterNumber)}";
        private string PortPath(int port) => $"{MasterPath}/ports/{N(port)}";

        // ------------------------------------------------------------------ gateway / master / ports

        public Task<JiResult<JiGatewayIdentificationDto>> GetGatewayIdentificationAsync(CancellationToken ct = default)
            => GetAsync<JiGatewayIdentificationDto>("gateway/identification", ct);

        public Task<JiResult<JiMasterIdentificationDto>> GetMasterIdentificationAsync(CancellationToken ct = default)
            => GetAsync<JiMasterIdentificationDto>($"{MasterPath}/identification", ct);

        public Task<JiResult<JiMasterCapabilitiesDto>> GetMasterCapabilitiesAsync(CancellationToken ct = default)
            => GetAsync<JiMasterCapabilitiesDto>($"{MasterPath}/capabilities", ct);

        public Task<JiResult<JiPortEntryDto[]>> GetPortsAsync(CancellationToken ct = default)
            => GetAsync<JiPortEntryDto[]>($"{MasterPath}/ports", ct);

        public Task<JiResult<JiPortStatusDto>> GetPortStatusAsync(int port, CancellationToken ct = default)
            => GetAsync<JiPortStatusDto>($"{PortPath(port)}/status", ct);

        public Task<JiResult<JiPortConfigurationDto>> GetPortConfigurationAsync(int port, CancellationToken ct = default)
            => GetAsync<JiPortConfigurationDto>($"{PortPath(port)}/configuration", ct);

        public Task<JiResult<object>> SetPortConfigurationAsync(int port, JiPortConfigurationDto config,
            CancellationToken ct = default)
            => SendAsync<object>(HttpMethod.Post, $"{PortPath(port)}/configuration", config, ct);

        // ------------------------------------------------------------------ devices

        /// <summary>Device alias of <paramref name="port" />, see <see cref="JsonIntegrationDeviceAliasSettings" />.</summary>
        public async Task<string> GetAliasAsync(int port, CancellationToken ct = default)
        {
            lock (_aliases)
                if (_aliases.TryGetValue(port, out var cached))
                    return cached;

            var alias = _profile.AliasFor(port);
            if (_profile.DeviceAlias.Mode == JsonIntegrationAliasMode.Resolve)
            {
                var devices = await GetAsync<JiDeviceEntryDto[]>("devices", ct).ConfigureAwait(false);
                if (!devices.IsOk || devices.Value == null)
                    return alias; // not cached: try again next time
                var found = devices.Value.FirstOrDefault(d =>
                    d.MasterNumber == _profile.MasterNumber && d.PortNumber == port && !string.IsNullOrEmpty(d.DeviceAlias));
                if (found != null) alias = found.DeviceAlias!;
            }
            lock (_aliases) _aliases[port] = alias;
            return alias;
        }

        /// <summary>Forgets resolved aliases (after a port configuration change).</summary>
        public void ForgetAliases()
        {
            lock (_aliases) _aliases.Clear();
        }

        private async Task<string> DevicePathAsync(int port, CancellationToken ct)
            => $"devices/{Uri.EscapeDataString(await GetAliasAsync(port, ct).ConfigureAwait(false))}";

        public async Task<JiResult<JiDeviceIdentificationDto>> GetDeviceIdentificationAsync(int port,
            CancellationToken ct = default)
            => await GetAsync<JiDeviceIdentificationDto>($"{await DevicePathAsync(port, ct).ConfigureAwait(false)}/identification", ct)
                .ConfigureAwait(false);

        // ------------------------------------------------------------------ ISDU

        private async Task<string> ParameterPathAsync(int port, ushort index, byte subIndex, CancellationToken ct)
        {
            var device = await DevicePathAsync(port, ct).ConfigureAwait(false);
            return subIndex == 0
                ? $"{device}/parameters/{N(index)}/value"
                : $"{device}/parameters/{N(index)}/subindices/{N(subIndex)}/value";
        }

        public async Task<JiResult<byte[]>> ReadParameterAsync(int port, ushort index, byte subIndex,
            CancellationToken ct = default)
        {
            var path = await ParameterPathAsync(port, index, subIndex, ct).ConfigureAwait(false);
            var r = await GetAsync<JiValueDto>(path + "?format=byteArray", ct).ConfigureAwait(false);
            return r.With(r.Value?.Value is { } v ? ToBytes(v) : r.IsOk ? Array.Empty<byte>() : null);
        }

        public async Task<JiResult<object>> WriteParameterAsync(int port, ushort index, byte subIndex, byte[] data,
            CancellationToken ct = default)
        {
            var path = await ParameterPathAsync(port, index, subIndex, ct).ConfigureAwait(false);
            return await SendAsync<object>(HttpMethod.Post, path, new JiValueDto(ToInts(data)), ct).ConfigureAwait(false);
        }

        // ------------------------------------------------------------------ process data

        /// <summary>Input process data. Value null with outcome Ok: the port is not in IO-Link mode.</summary>
        public Task<JiResult<JiIoLinkProcessDataDto>> ReadProcessDataInAsync(int port, CancellationToken ct = default)
            => ReadProcessDataAsync(port, input: true, ct);

        /// <summary>Output process data as last written.</summary>
        public Task<JiResult<JiIoLinkProcessDataDto>> ReadProcessDataOutAsync(int port, CancellationToken ct = default)
            => ReadProcessDataAsync(port, input: false, ct);

        private async Task<JiResult<JiIoLinkProcessDataDto>> ReadProcessDataAsync(int port, bool input,
            CancellationToken ct)
        {
            var device = await DevicePathAsync(port, ct).ConfigureAwait(false);
            if (_profile.ProcessData.Read == JsonIntegrationProcessDataAccess.Combined)
            {
                var all = await GetAsync<JiProcessDataDto>($"{device}/processdata/value?format=byteArray", ct)
                    .ConfigureAwait(false);
                return all.With((input ? all.Value?.GetData : all.Value?.SetData)?.IoLink);
            }
            var part = await GetAsync<JiProcessDataPartDto>(
                $"{device}/processdata/{(input ? "getdata" : "setdata")}/value?format=byteArray", ct).ConfigureAwait(false);
            return part.With(part.Value?.IoLink);
        }

        /// <summary><c>POST /devices/{alias}/processdata/value</c> with the IO-Link output data.</summary>
        public async Task<JiResult<object>> WriteProcessDataOutAsync(int port, byte[] data, bool valid = true,
            CancellationToken ct = default)
        {
            var device = await DevicePathAsync(port, ct).ConfigureAwait(false);
            return await SendAsync<object>(HttpMethod.Post, $"{device}/processdata/value",
                new JiProcessDataPartDto(new JiIoLinkProcessDataDto(valid, ToInts(data))), ct).ConfigureAwait(false);
        }

        // ------------------------------------------------------------------ events

        /// <summary>The youngest <paramref name="count" /> entries of the gateway event log.</summary>
        public Task<JiResult<JiEventDto[]>> GetGatewayEventsAsync(int count, CancellationToken ct = default)
            => GetAsync<JiEventDto[]>($"gateway/events?bottom={N(count)}", ct);

        /// <summary>The youngest <paramref name="count" /> entries of the event log of the device at <paramref name="port" />.</summary>
        public async Task<JiResult<JiEventDto[]>> GetDeviceEventsAsync(int port, int count, CancellationToken ct = default)
            => await GetAsync<JiEventDto[]>($"{await DevicePathAsync(port, ct).ConfigureAwait(false)}/events?bottom={N(count)}", ct)
                .ConfigureAwait(false);

        // ------------------------------------------------------------------ helpers

        internal static byte[] ToBytes(int[] values) => values.Select(v => (byte)v).ToArray();

        internal static int[] ToInts(byte[] data) => data.Select(b => (int)b).ToArray();

        private Task<JiResult<T>> GetAsync<T>(string path, CancellationToken ct)
            => SendAsync<T>(HttpMethod.Get, path, null, ct);

        /// <summary>
        ///     One request. Cancelling <paramref name="ct" /> aborts it (also while waiting for the master or for the
        ///     request gate) and throws <see cref="OperationCanceledException" />. The HTTP timeout and network errors are a
        ///     <see cref="JiOutcome.CommunicationError" />.
        /// </summary>
        private async Task<JiResult<T>> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(method, path);
            if (body != null)
                request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), Json),
                    Encoding.UTF8, "application/json");
            try
            {
                HttpResponseMessage response;
                string text;
                if (_gate != null) await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                    text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _gate?.Release();
                }
                using (response)
                {
                    if (response.IsSuccessStatusCode)
                    {
                        if (response.StatusCode == HttpStatusCode.NoContent || string.IsNullOrWhiteSpace(text))
                            return new JiResult<T>(JiOutcome.Ok, default);
                        return new JiResult<T>(JiOutcome.Ok, JsonSerializer.Deserialize<T>(text, Json));
                    }
                    return Failure<T>(response.StatusCode, text);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is TaskCanceledException
                                           { InnerException: TimeoutException })
            {
                return new JiResult<T>(JiOutcome.CommunicationError, default, 0, 0,
                    $"no answer within {_http.Timeout.TotalMilliseconds:0} ms");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException
                                           or TaskCanceledException or IOException or JsonException
                                           or OperationCanceledException)
            {
                return new JiResult<T>(JiOutcome.CommunicationError, default, 0, 0, ex.Message);
            }
        }

        /// <summary>Maps an error response to an outcome by the spec's error code, else by the HTTP status.</summary>
        internal static JiResult<T> Failure<T>(HttpStatusCode status, string text)
        {
            JiErrorDto? error = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(text) && text.TrimStart().StartsWith('{'))
                    error = JsonSerializer.Deserialize<JiErrorDto>(text, Json);
            }
            catch (JsonException)
            {
                // not a JSON error body
            }

            var code = error?.Code ?? 0;
            var message = error?.Message ?? $"HTTP {(int)status}";
            if (error?.IoLinkError is { } ioLinkError)
                return new JiResult<T>(JiOutcome.IoLinkError, default, code, (ushort)ioLinkError.Code,
                    ioLinkError.Message ?? message);

            var outcome = code switch
            {
                311 => JiOutcome.IoLinkError, // ISDU error without iolinkError detail
                104 or 307 => JiOutcome.StateConflict,
                304 or 308 => JiOutcome.DeviceNotAvailable,
                103 or 105 or 601 => JiOutcome.NotSupported,
                150 or 151 => JiOutcome.Unauthorized,
                101 or 102 => JiOutcome.CommunicationError,
                _ => status switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => JiOutcome.Unauthorized,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => JiOutcome.Timeout,
                    HttpStatusCode.Conflict => JiOutcome.StateConflict,
                    HttpStatusCode.NotImplemented => JiOutcome.NotSupported,
                    // 404 without a spec error code: the master doesn't have this route
                    HttpStatusCode.NotFound when code == 0 => JiOutcome.NotSupported,
                    HttpStatusCode.MethodNotAllowed => JiOutcome.NotSupported,
                    >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError => JiOutcome.BadRequest,
                    _ => JiOutcome.CommunicationError
                }
            };
            return new JiResult<T>(outcome, default, code, 0, message);
        }
    }
}
