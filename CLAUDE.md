# OneDevice.Master

Protocol-agnostic master abstraction plus concrete IO-Link and CANopen masters: select a sensor on a port/node, connect, read/write parameters and commands by name (via DeviceDescriptor), receive process data and events.
Builds on OneDevice.Module and DeviceDescriptor. Consumed by OneDevice.Agent.
Its public API, which consumers rely on, is described in docs/API.md. Read that file before changing anything public.

## Layout (OneDevice.Master/OneDevice.Master.sln)
- `OneDevice.Master.Abstract` (package): `IMaster`, `CommonDevice<,,>` (name-based parameter access via the descriptor), `CommonDeviceParams`, channels, `Contracts/Definition` (error codes, modes).
- `OneDevice.Master.IoLink` (package): IO-Link `Device`, HAL interfaces `IMasterHAL`/`IMasterHALAsync`, products: `TmgMaster2` (USB), `Comtrol/` (OPC UA + REST), `LiftEthernet/` (own STM32 Ethernet master, REST), `JsonIntegration/` (any master with the IO-Link JSON Integration REST API; vendor differences in a JSON profile, built-ins embedded from `Profiles/*.json`). Events in `Events/`.
- `OneDevice.Master.CanOpen` (package): CANopen `Device` (SDO, NMT, TPDO, EMCY), `ICanOpenMasterHAL`, `CanOpenMaster` on Ixxat adapters.
- `OneDevice.Master.Factory` (package): `MasterFactory` + `MasterType` enum.
- `OneDevice.Master.Testing` (package): device test cases, protocol-neutral: `ITestTarget`/`AccessResult`, the JSON device snapshot `DeviceModel` (from an IODD or EDS descriptor), `IDeviceTest`, `TestRunner`, results as JSON or JUnit XML. Depends only on DeviceDescriptor, not on the master packages.
- `OneDevice.Master.IoLink.Testing` (package): IO-Link test cases (IO-Link Test Specification 10.032 V1.1.4), `IoLinkTestTarget`, ISDU error mapping.
- `OneDevice.Master.CanOpen.Testing` (package): CANopen test cases (CiA 301), `CanOpenTestTarget`, SDO abort mapping.
- Not packed: `*.UnitTest` (xUnit + Moq), `Example`, `ConsoleClient`, `IoLink.gRPC` (gRPC + Azure IoT Hub host; see its *.md guides).

## Build and test
- .NET 10. `dotnet build OneDevice.Master/OneDevice.Master.sln` and `dotnet test OneDevice.Master/OneDevice.Master.sln`
- CI: `.github/workflows/dotnet-desktop.yml` builds, tests and packs on main/PRs. A version tag (`3.4.1` or `v3.4.1`) publishes the packages to nuget.org via Trusted Publishing.
- Package validation baseline is in each packable csproj; breaking public API changes fail the pack unless intended.
- Hardware (TMG USB master, Ixxat adapter, Comtrol, Lift Ethernet) is needed only for manual tests; unit tests mock the HALs.

## Conventions
- A new master product implements the protocol HAL interface (`IMasterHAL` or `ICanOpenMasterHAL`) and gets a `MasterType` value plus a factory branch.
- Parameters are addressed by name from the device descriptor; keep the generic `IMaster` methods protocol-neutral.
- Keep the DeviceDescriptor.* package references on the same version.
- Device test cases (`*.Testing`): keep the ids, names, purposes and spec references of the specification. A case that writes stores every parameter first and writes it back in a `finally` block, also when the run was cancelled; index 0 (Direct Parameter Page 1) is never written. A case reaches the device only through `ITestTarget`, never through a master type.

## Keeping docs current
- After changing any public type, member, or package dependency/version, update docs/API.md in the same change.
- Before finishing a task, update "Current status" below.

## Current status
- IO-Link (TMG, Comtrol, Lift Ethernet, generic JSON Integration) and CANopen (Ixxat) masters available through `MasterFactory`. JSON Integration: built-in profiles `default` (plain spec) and `comtrol` (untested). Registered in the agent's MasterCatalog as `JsonIntegration` (default profile only; the agent uses OneDevice.Master 3.6.0).
- Device testing packages (3.5.0, Dec 2026, onedevice-portal issue #5): the first three test cases moved here from the Portal — `SDCI_TC_0149` (read-only), `SDCI_TC_0152` (writes and restores), `CANOPEN_TC_IDENT` — with the target interface, the snapshot and the runner. 53 unit tests, ported from the Portal's. Run by the Agent (0.13.0) and offered by the Portal (0.14.0); tested 2026-12-07 through the Agent with a TMG USB master + UB6000: same verdicts and checks as the Portal gave before the move, every written parameter restored. `CANOPEN_TC_IDENT` only against the simulated node (no CANopen hardware).
- All remaining Portal cases moved here (3.7.0, branch `feature/port-remaining-tests`, PR open, not released yet): 12 IO-Link and 10 CANopen cases, two of them protocol-neutral (`ParameterReadTest`, `OutOfRangeWriteTest`, own id per protocol). New optional target capabilities `IDeviceEventSource`, `IMasterDataStorage`, `ICanOpenNodeState`, `IProcessDataSource`; `DeviceModel` gained Communication, Features, SystemCommands and per-parameter flags. `SDCI_TC_0318` (back-to-box) has a `UserAction` and is left out of unattended runs. 131 unit tests green. Hardware check through Agent 0.14.0 / Portal on TMG + UB6000 still to do by the user.
- Dependencies: OneDevice.Module 1.2.1, DeviceDescriptor 4.6.1. Known gaps: see "Open issues" in docs/API.md.
