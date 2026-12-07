# OneDevice.Master: public API summary

For consumers (OneDevice.Agent and others). Keep this short; update it with every public API change.

## Packages (net10.0, versions from git tags)
| Package | Contains | Depends on |
|---|---|---|
| OneDevice.Master.Abstract | `IMaster`, `CommonDevice`, params, error codes | OneDevice.Module 1.2.1, DeviceDescriptor.Abstract 4.6.1, OneDevice.Helper 2.0.0 |
| OneDevice.Master.IoLink | IO-Link device and master products | Abstract, DeviceDescriptor.Factory 4.6.1, Master.IoLink.Tmg 2.0.1, OPC UA client |
| OneDevice.Master.CanOpen | CANopen device, Ixxat master | Abstract, DeviceDescriptor.CanOpen 4.6.1, Ixxat.Vci4 |
| OneDevice.Master.Factory | `MasterFactory` | IoLink, CanOpen |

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

## Open issues
- Built on Framework/Module APIs that are obsolete since Framework 2.5 (`IValidator` in constructors and `Open`, `DataTunnel` as base of `TmgMaster2`). They go away with Framework 3.0 / Module 2.0.
- `OneDevice.Helper` 2.0.0 is referenced but is not one of the OneDevice repos documented here.
- `Definition.Error.HasdIdNotFound` looks like a typo (public, so renaming it is breaking).
- JSON Integration events: the spec's event log has no sequence numbers; events are identified by time + code + mode + origin, more than `events.window` events between two polls are lost (logged, `EventLossCount`), and the event instance is not reported (0). Pending diagnosis (`/gateway/diagnosis`) is not used yet.
- JSON Integration `comtrol` profile is untested on hardware.
