using DeviceDescriptor.Factory;
using DeviceDescriptor.IoLink.Source;
using Microsoft.Extensions.Configuration;
using OneDevice.Master.Factory;
using OneDevice.Master.IoLink;
using OneDevice.Master.IoLink.Products;
using Serilog;

namespace OneDevice.Master.Example
{
    class Program
    {
        static void Main(string[] args)
        {
            ConfigureLogging();

            // "dotnet run -- can [adapter@bitrate] [path.eds] [node-id]": CANopen on an Ixxat adapter.
            if (args.Length > 0 && args[0].Equals("can", StringComparison.OrdinalIgnoreCase))
            {
                if (OperatingSystem.IsWindowsVersionAtLeast(7)) CanOpenExample.Run(args[1..]);
                else Log.Error("The Ixxat VCI driver is only available on Windows.");
                return;
            }

            var config = new ConfigurationBuilder().AddJsonFile("appsettings.local.json", optional: false).Build();
            string baseUrl = config["IODDFinder:Test:BaseUrl"]!;
            string apiKey = config["IODDFinder:Test:ApiKey"]!;

            Log.Information("--- Application configures descriptor ---");
            DeviceDescriptorFactory.ConfigureIoddFinder(baseUrl, apiKey);

            var descriptorRequest = new DescriptorRequest
            {
                Address = "c:\\temp\\F77.xml",
                DeviceId = "1116161",
                ProductName = "OQT150-R100-2EP-IO",
                IoLinkRevision = "1.1",
                ArticleNumber = "267075-100149",
            };

            var descriptor = DeviceDescriptorFactory.CreateIoLinkDescriptor(DescriptorType.LocalStorage, descriptorRequest);
            Log.Information($"Descriptor created with {descriptor.Variables.ParamsCollection.Count} parameters");

            Log.Information("--- Application creates HAL ---");
            var deviceHAL = new TmgMaster2();

            Log.Information("--- Factory creates Master with application-provided objects ---");
            var master = MasterFactory.CreateCommonMaster(MasterType.TmgMaster2, deviceHAL, descriptor);
            if (master == null)
            {
                Log.Error("Failed to create master");
                return;
            }

            Log.Information("Master created successfully");

            var connectResult = master.Connect("COM3");
            if (connectResult != 0)
            {
                Log.Error($"Failed to connect to master: {master.GetErrorMessage(connectResult)}");
                return;
            }

            Log.Information("Connected to master");

            var selectResult = master.SelectSensorAtPort(0);
            if (selectResult != OneDevice.Master.Abstract.Contracts.Definition.Error.NoError)
            {
                Log.Error($"Failed to select sensor at port 0");
                master.Disconnect();
                return;
            }

            var sensorConnectResult = master.ConnectSensor();
            if (sensorConnectResult != 0)
            {
                Log.Error($"Failed to connect to sensor: {master.GetErrorMessage(sensorConnectResult)}");
                master.Disconnect();
                return;
            }

            Log.Information("Connected to sensor at port 0");

            if (master is Device ioLinkDevice)
            {
                Log.Information("--- Accessing Descriptor (IoLink-Specific) ---");
                // var desc = ioLinkDevice._descriptor;
                Log.Information($"Descriptor has {descriptor.Variables.ParamsCollection.Count} parameters and {descriptor.Variables.CommandsCollection.Count} commands");

                var firstParam = descriptor.Variables.ParamsCollection.FirstOrDefault();
                if (firstParam != null)
                {
                    Log.Information($"First Parameter: Name={firstParam.Name}, Index={firstParam.Index}, Subindex={firstParam.Subindex}");
                }

                Log.Information("--- Accessing Channel Variables (IoLink-Specific) ---");
                var channel = ioLinkDevice.Elements[0];
                var channelVars = descriptor.Variables.ParamsCollection.Take(5);
                foreach (var variable in channelVars)
                {
                    Log.Information($"Channel Variable: {variable.Name}, Index={variable.Index}, Subindex={variable.Subindex}");
                }
            }
            string vendorName = "";
            var readResult = master.ReadParameterFromSensor("TN_ISDU_BDCH1_SETPOINTS.TN_SUBIDX_BDCH_SETPOINT1", out string? sub);
            readResult = master.ReadParameterFromSensor("TN_ISDU_BDCH1_SETPOINTS", out string? main);
            if (readResult == 0 && vendorName != null)
            {
                Log.Information($"Vendor Name: {vendorName}");
            }
            else
            {
                Log.Error($"Failed to read VendorName: {master.GetErrorMessage(readResult)}");
            }

            master.DisconnectSensor();
            master.Disconnect();

            Log.Information("Disconnected successfully");
        }

        static void ConfigureLogging()
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .WriteTo.Console()
                .CreateLogger();
        }
    }
}
