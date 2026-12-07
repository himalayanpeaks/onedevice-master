using System.Text.Json.Serialization;

namespace OneDevice.Master.IoLink.Products.JsonIntegration
{
    // JSON shapes of the IO-Link JSON Integration REST API (JSON for IO-Link, OpenAPI 2.0.0, order no. 10.222).
    // Only the fields this master uses. Byte arrays ("byteArray" format) are JSON number arrays, hence int[]
    // (System.Text.Json would use base64 for byte[]).

    /// <summary><c>GET /gateway/identification</c>.</summary>
    internal sealed record JiGatewayIdentificationDto(
        string? MacAddress,
        string? SerialNumber,
        string? OrderCode,
        string? ProductName,
        string? ProductId,
        string? HardwareRevision,
        string? FirmwareRevision,
        string? VendorName);

    /// <summary><c>GET /masters/{masterNumber}/identification</c>.</summary>
    internal sealed record JiMasterIdentificationDto(
        string? VendorName,
        int VendorId,
        long MasterId,
        string? MasterType,
        string? SerialNumber,
        string? OrderCode,
        string? ProductName,
        string? ProductId,
        string? HardwareRevision,
        string? FirmwareRevision);

    /// <summary><c>GET /masters/{masterNumber}/capabilities</c>.</summary>
    internal sealed record JiMasterCapabilitiesDto(int NumberOfPorts);

    /// <summary>Entry of <c>GET /masters/{masterNumber}/ports</c>.</summary>
    internal sealed record JiPortEntryDto(int PortNumber, string? DeviceAlias, string? StatusInfo);

    /// <summary>Entry of <c>GET /devices</c>.</summary>
    internal sealed record JiDeviceEntryDto(string? DeviceAlias, int MasterNumber, int PortNumber);

    /// <summary>Time value with unit (<c>{"value": 2.3, "unit": "ms"}</c>).</summary>
    internal sealed record JiTimeDto(double Value, string? Unit = "ms");

    /// <summary><c>portQualityInfo</c> of the port status (wireless masters).</summary>
    internal sealed record JiPortQualityInfoDto(bool PdInValid, bool PdOutValid);

    /// <summary><c>GET /masters/{masterNumber}/ports/{portNumber}/status</c>.</summary>
    internal sealed record JiPortStatusDto(
        string? StatusInfo,
        [property: JsonPropertyName("iolinkRevision")] string? IoLinkRevision,
        string? TransmissionRate,
        JiTimeDto? MasterCycleTime,
        JiPortQualityInfoDto? PortQualityInfo,
        int? InputDataLength,
        int? OutputDataLength,
        int? VendorId,
        long? DeviceId);

    /// <summary>
    ///     <c>GET/POST /masters/{masterNumber}/ports/{portNumber}/configuration</c>. In a POST, null fields are left
    ///     out and keep their value on the master.
    /// </summary>
    internal sealed record JiPortConfigurationDto
    {
        public string? Mode { get; init; }
        public string? ValidationAndBackup { get; init; }
        public string? IqConfiguration { get; init; }
        public JiTimeDto? CycleTime { get; init; }
        public int? VendorId { get; init; }
        public long? DeviceId { get; init; }
        public string? DeviceAlias { get; init; }
    }

    /// <summary><c>GET /devices/{deviceAlias}/identification</c>.</summary>
    internal sealed record JiDeviceIdentificationDto(int VendorId, long DeviceId,
        [property: JsonPropertyName("iolinkRevision")] string? IoLinkRevision, string? VendorName, string? ProductName,
        string? SerialNumber, string? FirmwareRevision);

    /// <summary>Parameter value (<c>{"value": [..]}</c>) in byteArray format.</summary>
    internal sealed record JiValueDto(int[] Value);

    /// <summary>IO-Link process data (<c>{"valid": true, "value": [..]}</c>) in byteArray format.</summary>
    internal sealed record JiIoLinkProcessDataDto(bool Valid, int[]? Value);

    /// <summary>
    ///     One direction of process data: <c>getdata/value</c>, <c>setdata/value</c> and the POST body of
    ///     <c>processdata/value</c>. <c>iolink</c> is missing when the port is not in IO-Link mode.
    /// </summary>
    internal sealed record JiProcessDataPartDto(
        [property: JsonPropertyName("iolink")] JiIoLinkProcessDataDto? IoLink,
        bool? CqValue = null,
        bool? IqValue = null);

    /// <summary><c>GET /devices/{deviceAlias}/processdata/value</c>.</summary>
    internal sealed record JiProcessDataDto(JiProcessDataPartDto? GetData, JiProcessDataPartDto? SetData);

    internal sealed record JiEventOriginDto(string? Gateway, int? MasterNumber, int? PortNumber, string? DeviceAlias);

    internal sealed record JiEventMessageDto(int? Code, string? Mode, string? Text);

    /// <summary>Entry of <c>GET /gateway/events</c> and <c>GET /devices/{deviceAlias}/events</c>.</summary>
    internal sealed record JiEventDto(string? Time, string? Severity, JiEventOriginDto? Origin, JiEventMessageDto? Message);

    /// <summary>ISDU error of an error response (code 311): <c>code</c> = ErrorCode &lt;&lt; 8 | AdditionalCode.</summary>
    internal sealed record JiIoLinkErrorDto(int Code, string? Message);

    /// <summary>Error response body: <c>{"code": 311, "message": "…", "iolinkError": {…}}</c>.</summary>
    internal sealed record JiErrorDto(int Code, string? Message,
        [property: JsonPropertyName("iolinkError")] JiIoLinkErrorDto? IoLinkError);
}
