using System.Text.Json.Serialization;

namespace OneDevice.Master.IoLink.Products.LiftEthernet
{
    // JSON shapes of the LiftEthernetMaster REST API (firmware repo: docs/rest-api.md).
    // Byte arrays are JSON number arrays, hence int[] (System.Text.Json would use base64 for byte[]).

    internal sealed record GatewayIdentificationDto(
        string? VendorName,
        string? ProductName,
        string? Hardware,
        string? FirmwareVersion,
        string? ApiVersion,
        string? SerialNumber,
        string? MacAddress,
        string? IpAddress,
        long UptimeMs);

    internal sealed record MasterIdentificationDto(
        string? VendorName,
        string? ProductName,
        string? SerialNumber,
        string? HardwareRevision,
        string? FirmwareRevision,
        string? IoLinkRevision,
        int NumberOfPorts,
        string? VendorId = null,   // 4 hex digits, e.g. "4C46" (firmware 0.3.0+)
        string? ProductId = null); // 4 hex digits, e.g. "0001"

    internal sealed record PortStatusDto(
        int PortNumber,
        string? StatusInfo,
        string? IoLinkRevision,
        string? TransmissionRate,
        long MasterCycleTimeUs,
        int VendorId,
        long DeviceId,
        bool PdInValid,
        bool PdOutValid);

    /// <summary>Port configuration. In a POST, null fields are left out and keep their current value.</summary>
    internal sealed record PortConfigurationDto
    {
        public int? PortNumber { get; init; }
        public string? Mode { get; init; }
        public string? ValidationAndBackup { get; init; }
        public long? CycleTimeUs { get; init; }
        public int? VendorId { get; init; }
        public long? DeviceId { get; init; }
    }

    internal sealed record ValueDto(int[] Value);

    internal sealed record IoLinkProcessDataDto(bool Valid, int[] Value);

    internal sealed record ProcessDataPartDto(IoLinkProcessDataDto Iolink);

    internal sealed record EventOriginDto(int MasterNumber, int PortNumber, string? DeviceAlias, string? Source);

    internal sealed record EventMessageDto(int Code, string? Mode, string? Type, int Instance, int Qualifier);

    internal sealed record EventDto(long Sequence, long TimeMs, string? Severity, EventOriginDto Origin,
        EventMessageDto Message);

    internal sealed record EventsDto(long LastSequence, EventDto[] Events);

    internal sealed record IoLinkErrorDto(int Code, string? Message);

    internal sealed record ErrorDto(int Code, string? Message, [property: JsonPropertyName("iolinkError")] IoLinkErrorDto? IoLinkError);
}
