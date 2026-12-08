# OneDevice.Master: public API summary

For consumers (OneDevice.Agent and others). Keep this short; update it with every public API change.

## Packages (net10.0, versions from git tags)
| Package | Contains | Depends on |
|---|---|---|
| OneDevice.Master.Abstract | `IMaster`, `CommonDevice`, params, error codes | OneDevice.Module 1.2.1, DeviceDescriptor.Abstract 4.6.1, OneDevice.Helper 2.0.0 |
| OneDevice.Master.IoLink | IO-Link device and master products | Abstract, DeviceDescriptor.Factory 4.6.1, Master.IoLink.Tmg 2.0.1, OPC UA client |
| OneDevice.Master.CanOpen | CANopen device, Ixxat master | Abstract, DeviceDescriptor.CanOpen 4.6.1, Ixxat.Vci4 |
| OneDevice.Master.Factory | `MasterFactory` | IoLink, CanOpen |
| OneDevice.Master.Testing | device test cases: target interface, device snapshot, runner, results | DeviceDescriptor.Abstract/.IoLink/.CanOpen 4.6.1 |
| OneDevice.Master.IoLink.Testing | IO-Link test cases (10.032), ISDU error mapping | Testing, DeviceDescriptor.IoLink 4.6.1 |
| OneDevice.Master.CanOpen.Testing | CANopen test cases (CiA 301), SDO abort mapping | Testing, DeviceDescriptor.CanOpen 4.6.1 |

The three `*.Testing` packages do not depend on the master packages, so the Agent, the Portal or a CI runner can run
the test cases over any master (or a simulator) by implementing `ITestTarget`.

## Entry point: `OneDevice.Master.Factory.MasterFactory` (static)
```csharp
enum MasterType { TmgMaster2 = 0, ComtrolMaster = 1, IxxatCanOpen = 2, LiftEthernetMaster = 3, JsonIntegration = 4 }

IMaster?            CreateCommonMaster(MasterType, IMasterHAL hal, IoLink.Descriptor descriptor, IValidator? validator = null)
IoLink.Device?      CreateIoLinkMaster(MasterType, IMasterHAL hal, IoLink.Descriptor descriptor, IValidator? validator = null)
IMaster?            CreateCommonMaster(MasterType, ICanOpenMasterHAL hal, ...)
CanOpen.Device?     CreateCanOpenMaster(MasterType, ICanOpenMasterHAL hal, ...)
```

## Generic master (`OneDevice.Master.Abstract`)
- `IMaster : IFunctions` (Module): `Connect`/`Disconnect`/`GetErrorMessage`, plus
  `SelectSensorAtPort(port)`, `ConnectSensor()`, `DisconnectSensor()`, `UpdateDataFromSensor()`, `UpdateDataFromAllSensors()`,
  `ReadParameterFromSensor(name, out value)` / `<T>`, `WriteParameterToSensor(name, value)` / `<T>`, `WriteCommandToSensor(name, value)` / `<T>`, `GetAllParamsFromSensor()`.
  Methods return `int` error codes; `0` is success.
- `CommonDevice<TDeviceParams, TChannelParams, TSensorVariable>`: implements `IMaster` on top of Module `BaseDeviceWithChannels` and a DeviceDescriptor `BasicDescriptor`. Derived classes implement `ConnectSensor`, `DisconnectSensor`, `ReadParam`, `WriteParam`, `WriteCommand`, `GetErrorAsText`.
- `CommonDeviceParams(name)`: `ProtocolId`, `Mode`, `SelectedChannel`. `CommonChannelParams(name)`: `IsActive`.
- `Contracts.Definition.Error`: NoError = 0, ChannelError, ParameterNotFound, DatabaseNotConnected, SensorCommunicationError, CommandNotFound, SensorNotFound, UptNotConnected, HasdIdNotFound (negative values from `int.MinValue`). `Mode`: Communication, ProcessData, StandardInputOutput.

## IO-Link (`OneDevice.Master.IoLink`)
- `Device(name, validator, IMasterHAL hal, Descriptor descriptor)`: events `ProcessDataReceived` (`ProcessDataEventArgs`), `IoLinkEventReceived` (`IoLinkEventArgs`), `ProcessDataUpdated` (`ProcessDataSnapshot`); `LatestProcessData`; raw `ReadParam(index, subindex, out data)`, `WriteParam(index, subindex, data)`, `ReadEvent(...)`.
- HAL: `IMasterHAL : IHalLayer<InternalDataHAL>` (sync); `IMasterHALAsync : IMasterHAL` with result records (`RecordReadResult`, `RecordWriteResult`, `PortModeResult`, `SensorStatusResult`).
- Products: `TmgMaster2`, `Comtrol.ComtrolMaster`, `LiftEthernet.LiftEthernetMaster`, `JsonIntegration.JsonIntegrationMaster`.
- `JsonIntegration.JsonIntegrationMaster(JsonIntegrationProfile? profile = null, HttpMessageHandler? handler = null)`: any IO-Link JSON Integration REST master (`IMasterHALAsync`). Init string `host[:port]`. Settings: `Username`/`Password` (basic), `Token` (bearer), `RestTimeout`, `OperateTimeout`, `NoDeviceSettleTime`, `ProcessDataReadDelayMs`, `EventPollIntervalMs`; `NumberOfChannels`, `MasterDescription` after `Open`; diagnostics `ProcessDataPollCount`, `EventLossCount`. Default base path `/iolink/v2`.
  `JsonIntegrationProfile`: `Default`, `Parse(json)`, `Load(path)`, `LoadBuiltIn(name)`, `BuiltInNames` ("default", "comtrol"), `Validate()`; settings records `Ports`, `DeviceAlias`, `Auth`, `Endpoints`, `ProcessData`, `Events`, `Polling`, `Timeouts`; enums `JsonIntegrationAuth`, `JsonIntegrationAliasMode`, `JsonIntegrationProcessDataAccess`, `JsonIntegrationEventSource`. Invalid profiles throw `FormatException`.

## CANopen (`OneDevice.Master.CanOpen`)
- `Device(name, validator, ICanOpenMasterHAL hal, Descriptor? descriptor = null)`: `NodeId`, `Identity`, `Mapping` (TPDO), `LatestProcessData`, `NmtState`; events `ProcessDataUpdated`, `EmergencyReceived`, `NmtStateChanged`; `UseDescriptor`, `Decode`, `SendNmt`, `ScanNodes`, `ReadObject`/`WriteObject` (SDO).
- HAL: `ICanOpenMasterHAL : IHalLayer<CanOpenDataHAL>`; product `CanOpenMaster` (Ixxat).
- `EmergencyCodes.Describe(code)`.

## Device testing (`OneDevice.Master.Testing` + `.IoLink.Testing` / `.CanOpen.Testing`)

The test cases of the IO-Link Test Specification (10.032 V1.1.4) and of CiA 301 as code, independent of the master and
of the protocol stack. Same implementation for the Agent (`runTest`), the Portal's TEST button and a CI runner.

```csharp
// How a test case reaches the device. One implementation per protocol; the caller supplies its master's two operations.
interface ITestTarget {
    string Protocol { get; }   // TestProtocols.IoLink | TestProtocols.CanOpen
    int Port { get; }          // 0-based port; CANopen: the node-ID
    Task<AccessResult> ReadAsync (int index, int subindex, CancellationToken ct = default);
    Task<AccessResult> WriteAsync(int index, int subindex, byte[] data, CancellationToken ct = default);
}
enum AccessOutcome { Ok, OutOfRange, ReadOnly, NotFound, AccessDenied, Other }
record AccessResult(AccessOutcome Outcome, byte[] Data, uint? ProtocolCode = null, string? Error = null) {
    bool Success { get; }      // Outcome == Ok
    int IsduError { get; }     // ProtocolCode when it fits 16 bits, else 0
    static AccessResult Ok(byte[] data); static AccessResult Failed(string error);
}
```
- `IoLink.Testing`: `IoLinkTestTarget(port, read, write)` over `IsduAnswer(Success, Data, IsduError, Error)`;
  `IoLinkErrors.ToOutcome/Describe/ToResult` (0x8011/0x8012 → NotFound, 0x8023 → AccessDenied,
  0x8030/31/32 → OutOfRange); `DirectParameterPage1.From(result)`.
- `CanOpen.Testing`: `CanOpenTestTarget(nodeId, upload, download)` over `SdoAnswer(Success, Data, AbortCode, Error)`;
  `CanOpenErrors.ToOutcome/Describe/ToResult` (0x06020000/0x06090011 → NotFound, 0x06010002 → ReadOnly,
  0x06010001 → AccessDenied, 0x06090030/31/32 → OutOfRange).

**Optional target capabilities** (since 3.7.0). A case that needs more than read and write checks whether the target
also implements one of these; if it does not, the case is skipped (or reports an error) and sends nothing.
```csharp
interface IDeviceEventSource {      // IO-Link port events; SystemCommand cases (0155, 0316, 0317, 0318)
    Task<DeviceEvents> EventsAfterAsync(long after, CancellationToken ct = default); // long.MaxValue: only LastSequence
}
record DeviceEvents(bool Success, long LastSequence, IReadOnlyList<DeviceEvent> Events, string? Error = null);
record DeviceEvent(long Sequence, DateTimeOffset Timestamp, DeviceEventKind Kind, int Code = 0, int Mode = 0,
                   int Type = 0, bool LocalGenerated = false);   // const DsUploadRequest = 0xFF91, Mode* consts
enum DeviceEventKind { Event, CommunicationLost, CommunicationStarted, Emergency }
interface IMasterDataStorage {      // the master's Data Storage on the port; 0317 and 0318 switch it off and back
    Task<bool> IsDataStorageEnabledAsync(CancellationToken ct = default);
    Task<AccessResult> SetDataStorageAsync(bool enabled, CancellationToken ct = default);
}
interface ICanOpenNodeState {       // CANOPEN_TC_PDO
    Task<CanOpenNodeState?> GetNodeStateAsync(CancellationToken ct = default);
}
record CanOpenNodeState(string NmtState, IReadOnlyList<TpdoObject> TpdoMapping, int? HeartbeatTimeMs = null)
                       { string NmtStateText { get; } }  // NmtState: operational, preOperational, stopped, unknown, ...
record TpdoObject(int Tpdo, int Index, int Subindex, int BitLength, int BitOffset);
interface IProcessDataSource {      // CANOPEN_TC_PDO: data arriving within the timeout, or received just before
    Task<ProcessDataResult> WaitForProcessDataAsync(TimeSpan timeout, CancellationToken ct = default);
}
record ProcessDataResult(byte[]? Data, string? Error = null);
```

**Device snapshot.** `DeviceModel` is the device description a run works from: flat, JSON-serializable, so the side
that has the IODD or EDS (the Portal) can build it and send it to the side that has the master (the Agent) — which then
needs no IODD file and no IODD-Finder key.
```csharp
record DeviceModel(string Protocol, int VendorId, int DeviceId, DeviceIdentity? Identity,
                   IReadOnlyList<DeviceParameter> Parameters, string? Source = null,
                   EdsDeviceInfo? CanOpenDeviceInfo = null) {
    bool IsCanOpen { get; }
    DeviceParameter? Find(int index, int subindex);
    IReadOnlyList<DeviceParameter> ItemsOf(int index);          // a record's items, in subindex order
    static DeviceModel FromIodd(IoLink.Descriptor, int vendorId, int deviceId, string? source = null);
    static DeviceModel FromEds (CanOpen.Descriptor, int vendorId, int productCode, string? source = null);
}
record DeviceIdentity(int VendorId, int DeviceId, IReadOnlyList<int> AdditionalDeviceIds,
                      IReadOnlyList<DeviceVariant> Variants, string? VendorName = null, string? DeviceName = null,
                      uint? RevisionNumber = null);
record DeviceParameter(string Name, int Index, int Subindex, AccessType Access, DataType DataType, int BitLength,
                       int BitOffset = 0, string? Minimum = null, string? Maximum = null, string? Default = null,
                       string? Valid = null, bool SubindexSupported = false,
                       IReadOnlyDictionary<string, string>? ValueTexts = null, string? DisplayName = null,
                       string? ObjectName = null, CanOpenDataType? CanOpenDataType = null,
                       EdsAccessType? CanOpenAccess = null) {
    int ArrayCount { get; init; } = 1;      // IODD ArrayT count
    string? Encoding { get; init; }         // IODD StringT encoding
    bool ExcludedFromDataStorage { get; init; }
    bool Dynamic { get; init; }             // IODD dynamic (value changes by itself)
    bool PdoMappable { get; init; }         // EDS PDOMapping=1
}
```
Since 3.7.0 `DeviceModel` also carries, as init properties set by `FromIodd`: `DeviceCommunication? Communication`
(`IoLinkRevision, MinCycleTimeMicroseconds, SioSupported, Bitrate, MSequenceCapability`), `DeviceFeatures? Features`
(`BlockParameter, DataStorage, ParameterAccessLock, DataStorageLock, LocalParameterizationLock,
LocalUserInterfaceLock`) and `IReadOnlyList<int> SystemCommands` (with `SupportsSystemCommand(int)`); the builders
`FromIoddCommunication`, `FromIoddFeatures` and `SystemCommandValues` are public for a caller that builds the model
itself. A model without them (an older Portal) still runs: the cases that need them are skipped or fail as in the
Portal when the IODD lacked them. `ParameterValues` (static) holds the value helpers the write cases share (writable
parameters, limits, encoding, bit extraction).

**Test cases, runner and report.**
```csharp
record TestContext(ITestTarget Target, DeviceModel Device) { int Port { get; } }
interface IDeviceTest {
    string Id { get; } string Name { get; } string Purpose { get; } string Reference { get; }
    string? UserAction => null;            // text the user must accept first (e.g. a power cycle); null = unattended
    bool Writes => false;                  // writes parameters (and restores them)
    bool AppliesTo(DeviceModel device) => !device.IsCanOpen;
    Task<TestCaseResult> RunAsync(TestContext ctx, IProgress<TestCheck>? progress = null, CancellationToken ct = default);
}
record TestCaseInfo(string Id, string Name, string Purpose, string Reference, string Protocol, bool Writes,
                    string? UserAction = null) { static TestCaseInfo From(IDeviceTest, string protocol); }

enum TestVerdict { Passed, Failed, Skipped, Info }
record TestCheck(string Check, string SentToSensor, string ReceivedFromSensor, string Expected, TestVerdict Verdict,
                 string? Detail = null);
record TestCaseResult(string Id, string Name, DateTimeOffset StartedAt, DateTimeOffset FinishedAt,
                      IReadOnlyList<TestCheck> Checks, string? Error = null) { TestVerdict Verdict { get; } }
record TestRunResult(DateTimeOffset StartedAt, DateTimeOffset FinishedAt, string Protocol, int Port, int VendorId,
                     int DeviceId, IReadOnlyList<TestCaseResult> Tests, bool Cancelled = false)
                    { int Passed, Failed, Skipped { get; } }
record TestProgress(string TestId, TestCheck? Check = null, TestCaseResult? Result = null);

static class TestRunner {
    Task<TestRunResult> RunAsync(IEnumerable<IDeviceTest>, TestContext, IProgress<TestProgress>? = null,
                                 CancellationToken = default);
    JsonSerializerOptions Json { get; }     // camelCase, enums as names, nulls left out
    string ToJson(this TestRunResult);
}
static class JUnitReport { string ToJUnitXml(this TestRunResult, string? suiteName = null); }
```
- `TestCaseResult.Verdict`: Failed if the test did not finish (`Error`) or any check failed; Passed if at least one
  check passed and none failed; Skipped if every check was skipped; otherwise Failed.
- `TestRunner.RunAsync` turns an exception from a test case into a failed result, and cancellation into
  `Cancelled = true` plus a failed result for the running case. A write test restores what it wrote in a `finally`
  block, so a cancelled run still leaves the device as it was. Progress comes in order, on the thread that runs
  the case: each check while the case reports it, then the case's result (since 3.6.0; 3.5.0 passed checks on through
  `Progress<T>`, so one could arrive after its result).
- Available cases (all moved from the Portal, onedevice-portal issue #5; W = writes and restores):
  - `IoLinkTests.All()`/`Catalog()`: `SDCI_TC_0149` identification, `SDCI_TC_0152` write verify (W), `SDCI_TC_0123`
    application specific tag invalid (W), `SDCI_TC_0150` communication parameters, `SDCI_TC_0151` read verify,
    `SDCI_TC_0155` restore factory settings (W), `SDCI_TC_0156` access lock (W), `SDCI_TC_0157` index consistency (W),
    `SDCI_TC_0316` device reset (W), `SDCI_TC_0317` application reset (W), `SDCI_TC_0318` back-to-box (W,
    `UserAction`: needs a power cycle), `OD_TC_NEG_LIMITS` out-of-range writes (W).
  - `CanOpenTests.All()`/`Catalog()`: `CANOPEN_TC_IDENT`, `CANOPEN_TC_MANDATORY`, `CANOPEN_TC_EDS_READ`,
    `CANOPEN_TC_DEFAULTS`, `CANOPEN_TC_RO` (W: writes back the value just read), `CANOPEN_TC_WRITEONLY`,
    `CANOPEN_TC_UNKNOWN`, `CANOPEN_TC_RANGE` (W), `CANOPEN_TC_LENGTH` (W), `CANOPEN_TC_PDO`.
  - Protocol-neutral in `OneDevice.Master.Testing`, one class per check with an own id per protocol, the `Reference`
    naming both specs: `ParameterReadTest(protocol)` (`SDCI_TC_0151` / `CANOPEN_TC_EDS_READ`) and
    `OutOfRangeWriteTest(protocol)` (`OD_TC_NEG_LIMITS` / `CANOPEN_TC_RANGE`).
  - A runner that runs "all" unattended leaves out cases with a `UserAction` (the Agent does).
  - Changes against the Portal's versions: verdicts are the same; `CANOPEN_TC_RANGE` and `CANOPEN_TC_LENGTH` now
    store every object first and write it back in `finally`, so their results gain `Backup …` / `Restore …` checks;
    `SDCI_TC_0123` restores the tag in `finally` too; `Writes` is set per case, not guessed from the purpose text.
- Rules every write case keeps: store each parameter before writing it and write the stored content back at the end,
  also when the run was cancelled or a check failed; never write index 0 (Direct Parameter Page 1).

## Open issues
- Built on Framework/Module APIs that are obsolete since Framework 2.5 (`IValidator` in constructors and `Open`, `DataTunnel` as base of `TmgMaster2`). They go away with Framework 3.0 / Module 2.0.
- `OneDevice.Helper` 2.0.0 is referenced but is not one of the OneDevice repos documented here.
- `Definition.Error.HasdIdNotFound` looks like a typo (public, so renaming it is breaking).
- JSON Integration events: the spec's event log has no sequence numbers; events are identified by time + code + mode + origin, more than `events.window` events between two polls are lost (logged, `EventLossCount`), and the event instance is not reported (0). Pending diagnosis (`/gateway/diagnosis`) is not used yet.
- JSON Integration `comtrol` profile is untested on hardware.
