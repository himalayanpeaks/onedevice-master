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
                       EdsAccessType? CanOpenAccess = null);
```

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
  the case: each check while the case reports it, then the case's result (since 3.5.1; 3.5.0 passed checks on through
  `Progress<T>`, so one could arrive after its result).
- Available cases: `IoLinkTests.All()`/`Catalog()` → `SDCI_TC_0149` (TCD_IODD_PARV_IDENT, read-only),
  `SDCI_TC_0152` (TCD_IODD_PARV_WRITEVERIFY, writes and restores); `CanOpenTests.All()`/`Catalog()` →
  `CANOPEN_TC_IDENT`. The remaining cases move here from the Portal one at a time (onedevice-portal issue #5).
- Rules every write case keeps: store each parameter before writing it and write the stored content back at the end,
  also when the run was cancelled or a check failed; never write index 0 (Direct Parameter Page 1).

## Open issues
- Built on Framework/Module APIs that are obsolete since Framework 2.5 (`IValidator` in constructors and `Open`, `DataTunnel` as base of `TmgMaster2`). They go away with Framework 3.0 / Module 2.0.
- `OneDevice.Helper` 2.0.0 is referenced but is not one of the OneDevice repos documented here.
- `Definition.Error.HasdIdNotFound` looks like a typo (public, so renaming it is breaking).
- JSON Integration events: the spec's event log has no sequence numbers; events are identified by time + code + mode + origin, more than `events.window` events between two polls are lost (logged, `EventLossCount`), and the event instance is not reported (0). Pending diagnosis (`/gateway/diagnosis`) is not used yet.
- JSON Integration `comtrol` profile is untested on hardware.
