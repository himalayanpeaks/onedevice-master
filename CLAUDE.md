# OneDevice.Master

Protocol-agnostic master abstraction plus concrete IO-Link and CANopen masters: select a sensor on a port/node, connect, read/write parameters and commands by name (via DeviceDescriptor), receive process data and events.
Builds on OneDevice.Module and DeviceDescriptor. Consumed by OneDevice.Agent.
Its public API, which consumers rely on, is described in docs/API.md. Read that file before changing anything public.

## Layout (OneDevice.Master/OneDevice.Master.sln)
- `OneDevice.Master.Abstract` (package): `IMaster`, `CommonDevice<,,>` (name-based parameter access via the descriptor), `CommonDeviceParams`, channels, `Contracts/Definition` (error codes, modes).
- `OneDevice.Master.IoLink` (package): IO-Link `Device`, HAL interfaces `IMasterHAL`/`IMasterHALAsync`, products: `TmgMaster2` (USB), `Comtrol/` (OPC UA + REST), `LiftEthernet/` (own STM32 Ethernet master, REST), `JsonIntegration/` (any master with the IO-Link JSON Integration REST API; vendor differences in a JSON profile, built-ins embedded from `Profiles/*.json`). Events in `Events/`.
- `OneDevice.Master.CanOpen` (package): CANopen `Device` (SDO, NMT, TPDO, EMCY), `ICanOpenMasterHAL`, `CanOpenMaster` on Ixxat adapters.
- `OneDevice.Master.Factory` (package): `MasterFactory` + `MasterType` enum.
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

## Keeping docs current
- After changing any public type, member, or package dependency/version, update docs/API.md in the same change.
- Before finishing a task, update "Current status" below.

## Current status
- IO-Link (TMG, Comtrol, Lift Ethernet, generic JSON Integration) and CANopen (Ixxat) masters available through `MasterFactory`. JSON Integration: built-in profiles `default` (plain spec) and `comtrol` (untested); not yet in the agent's MasterCatalog.
- Dependencies: OneDevice.Module 1.2.1, DeviceDescriptor 4.6.1. Known gaps: see "Open issues" in docs/API.md.
