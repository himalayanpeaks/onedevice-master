using DeviceDescriptor.Abstract.Helper;
using DeviceDescriptor.Abstract.Variables;
using DeviceDescriptor.IoLink;
using DeviceDescriptor.IoLink.Variables;
using OneDevice.Framework.Base;
using OneDevice.Framework.Libs.Validator;
using OneDevice.Master.Abstract;
using OneDevice.Master.IoLink.Channels;
using OneDevice.Master.IoLink.Events;
using OneDevice.Master.IoLink.Products;
using OneDevice.Module.Channel;
using Serilog;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.NetworkInformation;
using static DeviceDescriptor.Abstract.Definition;
using static OneDevice.Master.IoLink.Products.Definition;

namespace OneDevice.Master.IoLink
{
    public class Device : CommonDevice<DeviceParams, ChannelParams, Variable>
    {
        private IMasterHAL DeviceHAL { get; set; }

        /// <summary>Raised per PdIn item when the process data changed (on the polling thread).</summary>
        public event EventHandler<ProcessDataEventArgs>? ProcessDataReceived;

        /// <summary>Raised when an IO-Link event (event code ≠ 0) was received (on the polling thread).</summary>
        public event EventHandler<IoLinkEventArgs>? IoLinkEventReceived;

        /// <summary>Raised once per change with a complete, immutable sample (on the polling thread).</summary>
        public event EventHandler<ProcessDataSnapshot>? ProcessDataUpdated;

        private ProcessDataSnapshot? _latestProcessData;

        /// <summary>
        ///     Most recent process data, or null before the first sample. Safe to read from any thread; prefer this
        ///     over the values in the descriptor's PdInCollection, which are updated on the polling thread.
        /// </summary>
        public ProcessDataSnapshot? LatestProcessData => Volatile.Read(ref _latestProcessData);


        public Device(string name, IValidator validator, IMasterHAL deviceHAL, Descriptor descriptor) :
            base(new DeviceParams(name), validator,
                [], descriptor)
        {
            DeviceHAL = deviceHAL;
            Init();
        }

        private void Init()
        {
            Parameters.PropertyChanging += Parameters_PropertyChanging;
            Parameters.PropertyChanged += Parameters_PropertyChanged;
            Parameters.PropertyReadRequested += Parameters_PropertyReadRequested;
            DeviceHAL.AttachToProcessDataEvent(ProcessDataChanged);            

            for (var i = 0; i < DeviceHAL.NumberOfChannels; i++)
            {
                var channel = new Channels.Channel(new ChannelParams(""));
                Elements.Add(channel);
                Elements[i].Parameters.PropertyChanged += Parameters_PropertyChanged;
                Elements[i].Parameters.PropertyChanging += Parameters_PropertyChanging;
            }
        }

        private const int HashIndex = 253;

        private void Parameters_PropertyReadRequested(object sender, PropertyReadRequestedEventArgs e)
        {
            switch (e.PropertyName)
            {
            }
        }

        // Called by the HAL's poll thread only when process data changed or an IO-Link event arrived.
        private void ProcessDataChanged(object sender, InternalDataHAL e)
        {
            if (e.ProcessDataChanged && e.ProcessData is { Length: > 0 })
            {
                var raw = (byte[])e.ProcessData.Clone();
                var items = _descriptor.Variables.PdInCollection.ToList();
                var values = new Dictionary<string, string>(items.Count);
                foreach (var parameter in items)
                    values[parameter.Name] = DataConverter.MaskByteArray(raw, parameter.Offset, parameter.LengthInBits,
                        parameter.DataType, false);

                var snapshot = new ProcessDataSnapshot(e.ChannelNumber, raw, e.IsProcessDataValid, values, e.TimeStamp);
                Volatile.Write(ref _latestProcessData, snapshot);
                ProcessDataUpdated?.Invoke(this, snapshot);

                // Backwards compatible: per-item variables and events.
                foreach (var parameter in items)
                {
                    TrySetVariableValue(parameter, values[parameter.Name]);
                    ProcessDataReceived?.Invoke(this, new ProcessDataEventArgs(parameter, e.ChannelNumber, e.TimeStamp));
                }
            }

            if (e.HasEvent)
                IoLinkEventReceived?.Invoke(this, new IoLinkEventArgs(e.Number, e.EventCode, e.Instance, e.Mode, e.Type,
                    e.PdValid, e.LocalGenerated, e.SensorStatus, e.ChannelNumber, e.TimeStamp));
        }

        private void Parameters_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(Parameters.SelectedChannel):
                    DeviceHAL.SensorPortNumber = Parameters.SelectedChannel;
                    break;
                case nameof(Parameters.Mode):
                    switch (Parameters.Mode)
                    {
                        case Abstract.Contracts.Definition.Mode.Communication:
                            DeviceHAL.StopProcessDataAnnouncer();
                            break;
                        case Abstract.Contracts.Definition.Mode.ProcessData:
                            DeviceHAL.StartProcessDataAnnouncer();
                            break;
                        case Abstract.Contracts.Definition.Mode.StandardInputOutput:
                            DeviceHAL.StopProcessDataAnnouncer();
                            break;
                    }
                    break;
            }
        }

        private void Parameters_PropertyChanging(object sender, PropertyValidationEventArgs e)
        {
            //Write validity before property is changed here
            switch (e.PropertyName)
            {

            }
        }

        public int ReadEvent(ushort number, ushort eventCode, out byte type, out byte pdValid)
        {
            var result = (int)DeviceHAL.ReadEvent(out number, out eventCode, out var instance, out var mode, out type, 
                out pdValid, out var localGenerated, out var sensorStatus);

            // Raise event if successful
            if (result == (int)Products.Definition.t_eInternal_Return_Codes.RETURN_OK && IoLinkEventReceived != null)
            {
                var eventArgs = new IoLinkEventArgs(
                    eventNumber: number,
                    eventCode: eventCode,
                    instance: instance,
                    mode: mode,
                    type: type,
                    pdValid: pdValid,
                    localGenerated: localGenerated,
                    sensorStatus: sensorStatus,
                    channelNumber: DeviceHAL.SensorPortNumber,
                    timeStamp: DateTime.UtcNow
                );

                IoLinkEventReceived?.Invoke(this, eventArgs);
            }

            return result;
        }
        protected override int CloseConnection()
        {
            DeviceHAL.StopProcessDataAnnouncer();
            return (int)DeviceHAL.Close();
        }
        protected override int OpenConnection(string initString) => (int)DeviceHAL.Open(initString, Validator);

        public override int ConnectSensor()
        {
            var err = DeviceHAL.ConnectSensorWithMaster();
            Log.Information(err.ToString());
            if (err == Products.Definition.t_eInternal_Return_Codes.RETURN_OK)
            {
                //UpdateDataFromSensor();
                DeviceHAL.StartProcessDataAnnouncer();
                return 0;
            }
            else
                return (int)Abstract.Contracts.Definition.Error.SensorCommunicationError;
        }

        public override int DisconnectSensor()
        {
            DeviceHAL.StopProcessDataAnnouncer();
            return (int)DeviceHAL.DisconnectSensorFromMaster();
        }

        protected override string GetErrorAsText(int errorCode)
        {
            if (Enum.IsDefined(typeof(Products.Definition.t_eInternal_Return_Codes), errorCode))
                return ((Products.Definition.t_eInternal_Return_Codes)errorCode).ToString();

            return "UnknownError";
        }

        public int ReadParam(int index, int subindex, out byte[]? data)
        {
            
            var err = DeviceHAL.ReadRecord((ushort)index, (byte)subindex, out data, out _, out _, out _);
            if (data == null)
                throw new Exception("index: " + index + " read value is null");
            if (data.Length == 0)
                throw new Exception("index: " + index + " no data available");
            return (int)err;
        }
        public int WriteParam(int index, int subindex, byte[] data)
        {
            var err = DeviceHAL.WriteRecord((ushort)index, (byte)subindex, data, out _, out _);
            return (int)err;
        }
        
        protected override int ReadParam(BasicVariable param)
        {
            Log.Information($"Read {param.Name}");

            TrySetVariableValue(param, null);
            var subindex = (param as Variable)?.Subindex ?? 0;
            var err = DeviceHAL.ReadRecord(Convert.ToUInt16(param.Index),
                Convert.ToByte(subindex), out var data, out _, out var errorCode, out var additionalCode);

            // ISDU error 0x80/0x12 "subindex not available": the device only allows access to the whole record.
            if (subindex > 0 && (data == null || data.Length == 0) &&
                errorCode == IsduErrorDeviceApplication && additionalCode == IsduSubindexNotAvailable)
                return ReadRecordItem(param, subindex);

            if (Equals(data, null))
                throw new Exception("index: " + param.Index + " read value is null");
            if (data.Length == 0)
                throw new Exception("index: " + param.Index + " no data available");


            if (param.DataType == DataType.UINT || param.DataType == DataType.INT || param.DataType == DataType.Float32 ||
                param.DataType == DataType.Byte || param.DataType == DataType.BOOL)
            {
                DataConverter.ToNumber(data, param.DataType, param.LengthInBits, true, out var valueData);
                if (valueData == null)
                {
                    TrySetVariableValue(param, string.Join(";", data.Select(x => x.ToString()).ToArray()));
                    throw new Exception("index: " + param.Index + " data length mismatch");
                }

                TrySetVariableValue(param, string.Join(";", valueData));
            }
            else if (param.DataType == DataType.CHAR)
            {
                DataConverter.ToString(data, out var val);
                TrySetVariableValue(param, val);
            }
            else
            {
                // For RecordT and other unsupported types, return raw bytes as comma-separated values
                TrySetVariableValue(param, string.Join(",", data.Select(x => x.ToString()).ToArray()));
            }
            return (int)err;
        }

        private const byte IsduErrorDeviceApplication = 0x80;
        private const byte IsduSubindexNotAvailable = 0x12;

        // Reads the whole record (subindex 0) and extracts one item using its IODD bit offset and length.
        private int ReadRecordItem(BasicVariable param, int subindex)
        {
            var err = DeviceHAL.ReadRecord(Convert.ToUInt16(param.Index), 0, out var record, out _,
                out var errorCode, out var additionalCode);
            if (record == null || record.Length == 0)
                throw new Exception($"index: {param.Index} subindex {subindex} is not supported and the whole record " +
                                    $"could not be read (ISDU error 0x{errorCode:X2}{additionalCode:X2})");

            var value = DataConverter.MaskByteArray(record, param.Offset, param.LengthInBits, param.DataType, false);
            if (value.Length == 0)
                throw new Exception($"index: {param.Index} subindex {subindex}: item (bit offset {param.Offset}, " +
                                    $"{param.LengthInBits} bits) does not fit the {record.Length}-byte record");

            Log.Information("Index {Index} subindex {Subindex} not accessible on the device; extracted from the " +
                            "whole record (bit offset {Offset}, {Bits} bits) = {Value}",
                param.Index, subindex, param.Offset, param.LengthInBits, value);
            TrySetVariableValue(param, value);
            return (int)err;
        }

        protected override int WriteParam(BasicVariable param)
        {
            if (string.IsNullOrEmpty(param.Value))
            {
                Log.Error(param.Name + " Data null");
                return (int)Abstract.Contracts.Definition.Error.ParameterNotFound;
            }
            Log.Information($"Write {param.Name}");
            string[] dataToWrite = [.. param.Value.Split(';')];
            DataConverter.DataError dataError;
            if ((dataError = DataConverter.ToByteArray(dataToWrite, param.DataType, param.LengthInBits,
                    true, out var returnedData, param.ArrayCount)) != DataConverter.DataError.NoError)
                return (int)dataError;
            return (int)DeviceHAL.WriteRecord((ushort)param.Index, (byte)((Variable)param).Subindex, returnedData,
                out _, out _);
        }

        protected override int WriteCommand(BasicVariable command) => WriteParam(command);
    }
}
