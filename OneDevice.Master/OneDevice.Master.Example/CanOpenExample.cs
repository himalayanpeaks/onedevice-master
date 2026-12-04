using System.Runtime.Versioning;
using DeviceDescriptor.CanOpen;
using OneDevice.Master.CanOpen.Products;
using OneDevice.Master.Factory;
using Serilog;
using CanOpenDevice = OneDevice.Master.CanOpen.Device;

namespace OneDevice.Master.Example
{
    /// <summary>
    ///     CANopen on an Ixxat adapter: lists the adapters, opens the bus, scans for nodes, selects one (the selected
    ///     channel is the node-ID), reads its identity and TPDO mapping, reads parameters by EDS name and prints process
    ///     data, EMCY and NMT events for 10 s. Nothing is written to the node.
    /// </summary>
    /// <example>dotnet run -- can HW123456@250k c:\temp\sensor.eds 5</example>
    [SupportedOSPlatform("windows7.0")]
    internal static class CanOpenExample
    {
        public static void Run(string[] args)
        {
            Log.Information("--- Ixxat adapters ---");
            var adapters = IxxatCanBus.ListAdapters();
            foreach (var a in adapters)
                Log.Information("{Index}: {Id} {Description} (hardware {Hw}, driver {Driver})", a.Index, a.HardwareId,
                    a.Description, a.HardwareVersion, a.DriverVersion);
            if (adapters.Count == 0)
            {
                Log.Error("No Ixxat adapter found. Is the VCI driver installed and the adapter plugged in?");
                return;
            }

            var connection = args.Length > 0 ? args[0] : $"{adapters[0].HardwareId}@{CanConnection.DefaultBitrateKbit}k";
            Descriptor? eds = null;
            if (args.Length > 1 && !string.IsNullOrWhiteSpace(args[1]) && args[1] != "-")
            {
                eds = EdsParser.Load(args[1]);
                Log.Information("EDS: {Product} with {Count} entries", eds.DeviceInfo.ProductName,
                    eds.Variables.ParamsCollection.Count);
            }

            using var hal = new CanOpenMaster();
            if (MasterFactory.CreateCanOpenMaster(MasterType.IxxatCanOpen, hal, eds) is not CanOpenDevice master) return;
            var connect = master.Connect(connection);
            if (connect != 0)
            {
                Log.Error("Cannot open {Connection}: {Error}", connection, master.GetErrorMessage(connect));
                return;
            }

            try
            {
                int nodeId;
                if (args.Length > 2 && int.TryParse(args[2], out var given))
                    nodeId = given;
                else
                {
                    Log.Information("--- Scanning node-IDs 1..127 (read-only) ---");
                    var nodes = master.ScanNodes();
                    if (nodes.Count == 0)
                    {
                        Log.Error("No CANopen node answered on {Connection}. Check bit rate and termination.", connection);
                        return;
                    }

                    nodeId = nodes[0];
                }

                master.SelectSensorAtPort(nodeId);
                if (master.ConnectSensor() != 0)
                {
                    Log.Error("Node {Node} does not answer", nodeId);
                    return;
                }

                var id = master.Identity!;
                Log.Information("Node {Node}: vendor 0x{Vendor:X8}, product 0x{Product:X8}, revision 0x{Rev:X8}, serial {Serial}, name {Name}, NMT {State}",
                    nodeId, id.VendorId, id.ProductCode, id.RevisionNumber, id.SerialNumber, id.DeviceName, master.NmtState);
                foreach (var tpdo in master.Mapping.Tpdos)
                    Log.Information("TPDO{Number}: COB-ID 0x{Cob:X3} {Valid}, {Bytes} bytes: {Objects}", tpdo.Number,
                        tpdo.CobId, tpdo.Valid ? "valid" : "off", tpdo.ByteLength,
                        string.Join(", ", tpdo.Entries.Select(e => $"0x{e.Index:X4}.{e.Subindex} ({e.BitLength} bits)")));

                if (eds != null)
                    foreach (var name in eds.Variables.ParamsCollection.Where(v => v.EdsAccess.CanRead()).Take(10).Select(v => v.Name))
                        Log.Information("{Name} = {Value}", name,
                            master.ReadParameterFromSensor(name, out var value) == 0 ? value : "(read failed)");

                master.ProcessDataUpdated += (_, s) => Log.Information("PD node {Node}: {Hex} {Values}", s.NodeId, s.RawHex,
                    string.Join(", ", s.Values.Select(v => $"{v.Key}={v.Value}")));
                master.EmergencyReceived += (_, e) => Log.Warning("EMCY node {Node}: 0x{Code:X4} {Text}, error register 0x{Reg:X2}",
                    e.NodeId, e.ErrorCode, e.Describe(), e.ErrorRegister);
                master.NmtStateChanged += (_, e) => Log.Information("NMT node {Node}: {Previous} -> {State}{Boot}{Lost}",
                    e.NodeId, e.PreviousState, e.State, e.BootUp ? " (boot-up)" : "", e.HeartbeatLost ? " (heartbeat lost)" : "");

                Log.Information("--- Listening for 10 s (PDOs only flow while the node is operational) ---");
                Thread.Sleep(TimeSpan.FromSeconds(10));
            }
            finally
            {
                master.DisconnectSensor();
                master.Disconnect();
            }
        }
    }
}
