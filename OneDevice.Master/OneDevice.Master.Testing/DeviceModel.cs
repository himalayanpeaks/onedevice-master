using System.Globalization;
using static DeviceDescriptor.Abstract.Definition;
using IoLinkDescriptor = DeviceDescriptor.IoLink.Descriptor;
using IoLinkVariable = DeviceDescriptor.IoLink.Variables.Variable;
using CanOpenDescriptor = DeviceDescriptor.CanOpen.Descriptor;
using CanOpenVariable = DeviceDescriptor.CanOpen.Variables.Variable;

namespace OneDevice.Master.Testing;

/// <summary>One variant of a device as its IODD describes it (DeviceVariantCollection).</summary>
public sealed record DeviceVariant(string ProductId, string? Name = null, string? Description = null);

/// <summary>
///     What the device description says the device is: the IODD's DeviceIdentity, or the EDS's [DeviceInfo].
/// </summary>
/// <param name="VendorId">IODD DeviceIdentity/@vendorId, or the EDS VendorNumber.</param>
/// <param name="DeviceId">IODD DeviceIdentity/@deviceId, or the EDS ProductNumber.</param>
/// <param name="AdditionalDeviceIds">IODD DeviceIdentity/@additionalDeviceIds (other DeviceIDs this IODD covers).</param>
/// <param name="RevisionNumber">EDS RevisionNumber; null for IO-Link.</param>
public sealed record DeviceIdentity(
    int VendorId,
    int DeviceId,
    IReadOnlyList<int> AdditionalDeviceIds,
    IReadOnlyList<DeviceVariant> Variants,
    string? VendorName = null,
    string? DeviceName = null,
    uint? RevisionNumber = null);

/// <summary>
///     One parameter of the device description, flat: index and subindex as the protocol addresses it, with everything
///     the test cases need to pick a value and judge an answer. Subindex 0 is the parameter itself; a record's items
///     follow with their subindex.
/// </summary>
/// <param name="BitOffset">Offset of a record item inside the record (IODD bitOffset); 0 otherwise.</param>
/// <param name="Valid">
///     The values the description allows: the IODD's single values ("1,2,3") or an EDS value list. Empty when any value
///     in the range is allowed.
/// </param>
/// <param name="SubindexSupported">
///     IO-Link: the IODD's subindexAccessSupported for this index. False means the device may refuse a subindex write
///     with 0x8012 or 0x8023.
/// </param>
/// <param name="ValueTexts">Texts of an enumeration (raw value → text), for the report.</param>
/// <param name="CanOpenDataType">CANopen: the exact CiA 301 type; null for IO-Link.</param>
/// <param name="CanOpenAccess">CANopen: access as the EDS writes it (ro, wo, rw, rwr, rww, const); null for IO-Link.</param>
public sealed record DeviceParameter(
    string Name,
    int Index,
    int Subindex,
    AccessType Access,
    DataType DataType,
    int BitLength,
    int BitOffset = 0,
    string? Minimum = null,
    string? Maximum = null,
    string? Default = null,
    string? Valid = null,
    bool SubindexSupported = false,
    IReadOnlyDictionary<string, string>? ValueTexts = null,
    string? DisplayName = null,
    string? ObjectName = null,
    DeviceDescriptor.CanOpen.CanOpenDataType? CanOpenDataType = null,
    DeviceDescriptor.CanOpen.EdsAccessType? CanOpenAccess = null)
{
    /// <summary>Whole bytes a value of this parameter takes.</summary>
    public int ByteLength => Math.Max(1, (BitLength + 7) / 8);

    /// <summary>IO-Link: number of elements of an ArrayT (1 for other types).</summary>
    public int ArrayCount { get; init; } = 1;

    /// <summary>IO-Link: encoding of a StringT ("UTF-8" or "US-ASCII"); null when the IODD gives none.</summary>
    public string? Encoding { get; init; }

    /// <summary>IO-Link: the IODD's excludedFromDataStorage (the parameter is not part of Data Storage).</summary>
    public bool ExcludedFromDataStorage { get; init; }

    /// <summary>IO-Link: the IODD's dynamic attribute (the Device changes the value by itself).</summary>
    public bool Dynamic { get; init; }

    /// <summary>CANopen: the EDS allows mapping this object into a PDO (PDOMapping=1).</summary>
    public bool PdoMappable { get; init; }
}

/// <summary>
///     IODD CommNetworkProfile and PhysicalLayer: what a connected Device must report in Direct Parameter Page 1
///     (SDCI_TC_0150).
/// </summary>
/// <param name="IoLinkRevision">CommNetworkProfile/@iolinkRevision, e.g. "V1.1".</param>
/// <param name="MinCycleTimeMicroseconds">PhysicalLayer/@minCycleTime in µs.</param>
/// <param name="SioSupported">PhysicalLayer/@sioSupported.</param>
/// <param name="Bitrate">PhysicalLayer/@bitrate (COM1 / COM2 / COM3).</param>
public sealed record DeviceCommunication(
    string? IoLinkRevision,
    int MinCycleTimeMicroseconds,
    bool SioSupported,
    string? Bitrate = null,
    int MSequenceCapability = 0);

/// <summary>IODD DeviceFunction/Features: block parameterization, Data Storage and the supported access locks.</summary>
public sealed record DeviceFeatures(
    bool BlockParameter,
    bool DataStorage,
    bool ParameterAccessLock,
    bool DataStorageLock = false,
    bool LocalParameterizationLock = false,
    bool LocalUserInterfaceLock = false);

/// <summary>
///     The device description a test run works from: identity and the flat parameter list, built once from a
///     DeviceDescriptor descriptor (IODD or EDS). It is JSON-serializable, so the Portal can build it and send it to
///     the Agent, which then needs no IODD file and no IODD-Finder key.
/// </summary>
/// <param name="Protocol">One of <see cref="TestProtocols" />.</param>
/// <param name="VendorId">Vendor ID the device itself reported (not the description's).</param>
/// <param name="DeviceId">Device ID the device itself reported (CANopen: product code).</param>
/// <param name="Identity">What the description says; null when it has no identity section.</param>
/// <param name="Source">Where the description came from, for the report, e.g. "IODD-Finder" or a file name.</param>
public sealed record DeviceModel(
    string Protocol,
    int VendorId,
    int DeviceId,
    DeviceIdentity? Identity,
    IReadOnlyList<DeviceParameter> Parameters,
    string? Source = null,
    DeviceDescriptor.CanOpen.EdsDeviceInfo? CanOpenDeviceInfo = null)
{
    public bool IsCanOpen => Protocol == TestProtocols.CanOpen;

    /// <summary>IO-Link: what the IODD says about communication; null for CANopen or when the IODD has no profile.</summary>
    public DeviceCommunication? Communication { get; init; }

    /// <summary>IO-Link: the IODD's Features; null for CANopen or when the IODD has none.</summary>
    public DeviceFeatures? Features { get; init; }

    /// <summary>
    ///     IO-Link: the values the IODD allows for V_SystemCommand (index 2), e.g. 0x80 Device reset. Empty when the
    ///     IODD restricts none.
    /// </summary>
    public IReadOnlyList<int> SystemCommands { get; init; } = [];

    /// <summary>The Device supports this SystemCommand according to its IODD.</summary>
    public bool SupportsSystemCommand(int command) => SystemCommands.Contains(command);

    /// <summary>The parameter at this address, or null.</summary>
    public DeviceParameter? Find(int index, int subindex) =>
        Parameters.FirstOrDefault(p => p.Index == index && p.Subindex == subindex);

    /// <summary>Items of a record (subindex &gt; 0), in subindex order.</summary>
    public IReadOnlyList<DeviceParameter> ItemsOf(int index) =>
        Parameters.Where(p => p.Index == index && p.Subindex > 0).OrderBy(p => p.Subindex).ToList();

    /// <summary>Builds the snapshot from an IODD (<see cref="DeviceDescriptor.IoLink.Descriptor" />).</summary>
    /// <param name="vendorId">Vendor ID the sensor reported.</param>
    /// <param name="deviceId">Device ID the sensor reported.</param>
    public static DeviceModel FromIodd(IoLinkDescriptor descriptor, int vendorId, int deviceId, string? source = null)
    {
        var parameters = descriptor.Variables.ParamsCollection
            .Concat(descriptor.Variables.SpecificVariables)
            .Concat(descriptor.Variables.StandardVariables)
            .GroupBy(v => (v.Index, v.Subindex))
            .Select(g => FromIoddVariable(g.First()))
            .OrderBy(p => p.Index).ThenBy(p => p.Subindex)
            .ToList();
        return new DeviceModel(TestProtocols.IoLink, vendorId, deviceId, FromIoddIdentity(descriptor), parameters, source)
        {
            Communication = FromIoddCommunication(descriptor.Communication),
            Features = FromIoddFeatures(descriptor.Features),
            SystemCommands = SystemCommandValues(descriptor)
        };
    }

    /// <summary>IODD CommNetworkProfile / PhysicalLayer as the snapshot carries them; null when the IODD has none.</summary>
    public static DeviceCommunication? FromIoddCommunication(DeviceDescriptor.IoLink.Variables.CommunicationProfile? profile) =>
        profile == null
            ? null
            : new DeviceCommunication(profile.IoLinkRevision, profile.MinCycleTimeMicroseconds, profile.SioSupported,
                profile.Bitrate, profile.MSequenceCapability);

    /// <summary>IODD Features as the snapshot carries them; null when the IODD has none.</summary>
    public static DeviceFeatures? FromIoddFeatures(DeviceDescriptor.IoLink.Variables.DeviceFeatures? f) =>
        f == null
            ? null
            : new DeviceFeatures(f.BlockParameter, f.DataStorage, f.ParameterAccessLock, f.DataStorageLock,
                f.LocalParameterizationLock, f.LocalUserInterfaceLock);

    /// <summary>Values of V_SystemCommand (index 2) as the Device's IODD restricts them.</summary>
    public static IReadOnlyList<int> SystemCommandValues(IoLinkDescriptor descriptor)
    {
        var command = descriptor.Variables.ParamsCollection.Concat(descriptor.Variables.CommandsCollection)
            .FirstOrDefault(v => v.Index == 2 && v.Subindex == 0);
        return (command?.Valid ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) ? x : (int?)null)
            .OfType<int>()
            .ToList();
    }

    /// <summary>Builds the snapshot from an EDS (<see cref="DeviceDescriptor.CanOpen.Descriptor" />).</summary>
    /// <param name="vendorId">Vendor-ID the node reported (0x1018 sub 1).</param>
    /// <param name="productCode">Product code the node reported (0x1018 sub 2).</param>
    public static DeviceModel FromEds(CanOpenDescriptor descriptor, int vendorId, int productCode, string? source = null)
    {
        var parameters = descriptor.Variables.ParamsCollection
            .GroupBy(v => (v.Index, v.Subindex))
            .Select(g => FromEdsVariable(g.First()))
            .OrderBy(p => p.Index).ThenBy(p => p.Subindex)
            .ToList();
        var info = descriptor.DeviceInfo;
        var identity = info == null
            ? null
            : new DeviceIdentity(unchecked((int)(info.VendorNumber ?? 0)), unchecked((int)(info.ProductNumber ?? 0)), [],
                [], info.VendorName, info.ProductName, info.RevisionNumber);
        return new DeviceModel(TestProtocols.CanOpen, vendorId, productCode, identity, parameters, source, info);
    }

    /// <summary>One IODD variable as a snapshot parameter (for a caller that has the variables, not the descriptor).</summary>
    public static DeviceParameter FromIoddVariable(IoLinkVariable v) => new(
        v.Name, v.Index, v.Subindex, v.Access, v.DataType, v.LengthInBits, v.Offset, v.Minimum, v.Maximum, v.Default,
        v.Valid, v.IsSubIndexSupported, v.ValidDisplayTexts,
        string.IsNullOrWhiteSpace(v.DisplayName) ? null : v.DisplayName)
    {
        ArrayCount = v.ArrayCount,
        Encoding = v.Encoding,
        ExcludedFromDataStorage = v.ExcludedFromDataStorage,
        Dynamic = v.IsDynamic
    };

    /// <summary>One EDS entry as a snapshot parameter.</summary>
    public static DeviceParameter FromEdsVariable(CanOpenVariable v) => new(
        v.Name, v.Index, v.Subindex, v.Access, v.DataType, v.LengthInBits, 0, v.Minimum, v.Maximum, v.Default, v.Valid,
        true, null, string.IsNullOrWhiteSpace(v.DisplayName) ? null : v.DisplayName, v.ObjectName, v.CanOpenDataType,
        v.EdsAccess)
    {
        PdoMappable = v.PdoMappable
    };

    /// <summary>IODD ProfileBody/DeviceIdentity; null when the IODD has none or its IDs are not numbers.</summary>
    private static DeviceIdentity? FromIoddIdentity(IoLinkDescriptor descriptor)
    {
        var identification = descriptor.Identification;
        if (identification == null || !TryId(identification.VendorId, out var vendorId) ||
            !TryId(identification.DeviceId, out var deviceId))
            return null;
        var additional = (identification.AdditionalDeviceIds ?? [])
            .Select(id => TryId(id, out var v) ? v : (int?)null)
            .OfType<int>()
            .ToList();
        var variants = (identification.DeviceVariants ?? [])
            .Select(v => new DeviceVariant(v.ProductId, NullIfEmpty(v.Name), NullIfEmpty(v.Description)))
            .ToList();
        return new DeviceIdentity(vendorId, deviceId, additional, variants, identification.VendorName,
            identification.DeviceName);
    }

    private static bool TryId(string? text, out int value) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
