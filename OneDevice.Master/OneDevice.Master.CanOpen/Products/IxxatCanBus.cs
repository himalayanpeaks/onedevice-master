using System.Runtime.Versioning;
using Ixxat.Vci4;
using Ixxat.Vci4.Bal;
using Ixxat.Vci4.Bal.Can;
using Serilog;

namespace OneDevice.Master.CanOpen.Products
{
    /// <summary>
    ///     <see cref="ICanBus" /> on an Ixxat adapter through the Ixxat VCI 4 driver (Ixxat.Vci4). Classic CAN
    ///     (ICanControl / ICanChannel) is used where the adapter offers it; CAN FD adapters such as the USB-to-CAN FD
    ///     are run with ICanControl2 / ICanChannel2 in classic mode (no FD frames), which is what CANopen (CiA 301) uses.
    /// </summary>
    [SupportedOSPlatform("windows7.0")]
    public sealed class IxxatCanBus : ICanBus
    {
        private readonly object _sync = new();
        private IVciDevice? _device;
        private IBalObject? _bal;
        private ICanControl? _control;
        private ICanControl2? _control2;
        private ICanChannel? _channel;
        private ICanChannel2? _channel2;
        private ICanMessageReader? _reader;
        private ICanMessageWriter? _writer;
        private AutoResetEvent? _rxEvent;
        private Thread? _rxThread;
        private volatile bool _running;

        public event Action<CanFrame>? FrameReceived;

        public bool IsOpen => _running;

        /// <summary>
        ///     The line was already controlled by another application or master when opened: frames go over a shared
        ///     channel at that line's bit rate, and this bus does not stop the line when closed.
        /// </summary>
        public bool SharedLine { get; private set; }

        /// <summary>Ixxat adapters known to the VCI driver; empty when the driver is not installed.</summary>
        public static IReadOnlyList<CanAdapterInfo> ListAdapters()
        {
            var result = new List<CanAdapterInfo>();
            try
            {
                using var list = VciServer.Instance()!.DeviceManager.GetDeviceList();
                var index = 0;
                foreach (IVciDevice device in list)
                {
                    using (device)
                        result.Add(new CanAdapterInfo(HardwareIdOf(device), device.Description, index,
                            device.Manufacturer, device.HardwareVersion.ToString(), device.DriverVersion.ToString()));
                    index++;
                }
            }
            catch (Exception ex)
            {
                Log.Warning("Ixxat VCI: adapters could not be listed: {Error}", ex.Message);
            }

            return result;
        }

        public void Open(string adapter, int bitrateKbit)
        {
            lock (_sync)
            {
                Close();
                SharedLine = false;
                try
                {
                    _device = FindDevice(adapter) ??
                              throw new CanBusException($"No Ixxat adapter '{adapter}' found. Is it plugged in?");
                    _bal = _device.OpenBusAccessLayer();
                    if (!TryOpenClassic(bitrateKbit) && !TryOpenFd(bitrateKbit))
                        throw new CanBusException($"The adapter {adapter} could not be opened at {bitrateKbit} kbit/s.");

                    _rxEvent = new AutoResetEvent(false);
                    _reader!.Threshold = 1;
                    _reader.AssignEvent(_rxEvent);
                    _running = true;
                    _rxThread = new Thread(ReceiveLoop) { IsBackground = true, Name = $"Ixxat CAN {adapter}" };
                    _rxThread.Start();
                    Log.Information("Ixxat {Adapter}: CAN opened at {Bitrate} kbit/s ({Api})", adapter, bitrateKbit,
                        (_channel != null ? "classic" : "CAN FD controller, classic frames") + (SharedLine ? ", line shared" : ""));
                }
                catch (CanBusException)
                {
                    Close();
                    throw;
                }
                catch (Exception ex)
                {
                    Close();
                    throw new CanBusException($"The adapter {adapter} could not be opened: {ex.Message}", ex);
                }
            }
        }

        private bool TryOpenClassic(int bitrateKbit)
        {
            try
            {
                _channel = (ICanChannel)_bal!.OpenSocket(0, typeof(ICanChannel));
                _channel.Initialize(1024, 128, false);
                _reader = _channel.GetMessageReader();
                _writer = _channel.GetMessageWriter();
                _channel.Activate();
                AcquireControl(bitrateKbit);
                return true;
            }
            catch (Exception ex) when (ex is not CanBusException)
            {
                Log.Debug("Ixxat: classic CAN interface not available ({Error}), trying the CAN FD interface", ex.Message);
                DisposeSockets();
                return false;
            }
        }

        private bool TryOpenFd(int bitrateKbit)
        {
            try
            {
                _channel2 = (ICanChannel2)_bal!.OpenSocket(0, typeof(ICanChannel2));
                _channel2.Initialize(1024, 128, 0, CanFilterModes.Pass, false);
                _reader = _channel2.GetMessageReader();
                _writer = _channel2.GetMessageWriter();
                _channel2.Activate();
                AcquireControl(bitrateKbit);
                return true;
            }
            catch (Exception ex) when (ex is not CanBusException)
            {
                Log.Warning("Ixxat: CAN FD interface could not be opened: {Error}", ex.Message);
                DisposeSockets();
                return false;
            }
        }

        /// <summary>How long <see cref="Open" /> keeps asking for the line before sharing it with another holder.</summary>
        public TimeSpan ControlWait { get; set; } = TimeSpan.FromSeconds(5);

        private int _bitrateKbit;
        private DateTime _nextControlAttempt;

        /// <summary>
        ///     Takes control of the CAN line (init + start at the bit rate). When another holder has it (another
        ///     application, a closing process, a temporary scan), keeps asking for <see cref="ControlWait" />, then shares
        ///     the line: the receive loop asks again every 2 s and takes over when the other holder is gone, so the bus does
        ///     not stay dead when that holder stops the line.
        /// </summary>
        private void AcquireControl(int bitrateKbit)
        {
            _bitrateKbit = bitrateKbit;
            var until = DateTime.UtcNow + ControlWait;
            string? error;
            while ((error = TryTakeControl()) != null && DateTime.UtcNow < until) Thread.Sleep(250);
            SharedLine = error != null;
            if (SharedLine)
            {
                Log.Warning("Ixxat: the CAN line is controlled elsewhere ({Error}); sharing it until it is free", error);
                _nextControlAttempt = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            }
        }

        // Null when this bus controls the line now, otherwise why not.
        private string? TryTakeControl()
        {
            try
            {
                if (_channel != null)
                {
                    _control = (ICanControl)_bal!.OpenSocket(0, typeof(ICanControl));
                    _control.InitLine(CanOperatingModes.Standard | CanOperatingModes.Extended | CanOperatingModes.ErrFrame,
                        ClassicBitrate(_bitrateKbit));
                    _control.StartLine();
                }
                else
                {
                    _control2 = (ICanControl2)_bal!.OpenSocket(0, typeof(ICanControl2));
                    var bitrate = FdArbitrationBitrate(_bitrateKbit);
                    _control2.InitLine(CanOperatingModes.Standard | CanOperatingModes.Extended | CanOperatingModes.ErrFrame,
                        CanExtendedOperatingModes.Undefined, CanFilterModes.Pass, 0, CanFilterModes.Pass, 0, bitrate, bitrate);
                    _control2.StartLine();
                }

                return null;
            }
            catch (Exception ex) when (ex is not CanBusException)
            {
                (_control as IDisposable)?.Dispose();
                (_control2 as IDisposable)?.Dispose();
                _control = null;
                _control2 = null;
                return ex.Message;
            }
        }

        // Receive thread: a shared line is taken over as soon as its holder lets go.
        private void RetakeControlIfShared()
        {
            if (!SharedLine || DateTime.UtcNow < _nextControlAttempt) return;
            _nextControlAttempt = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            // Close() holds the lock while it waits for this thread: never block on it here.
            if (!Monitor.TryEnter(_sync)) return;
            try
            {
                if (!_running || TryTakeControl() != null) return;
                SharedLine = false;
                Log.Information("Ixxat: CAN line taken over at {Bitrate} kbit/s (its previous holder let go)", _bitrateKbit);
            }
            finally
            {
                Monitor.Exit(_sync);
            }
        }

        public void Send(CanFrame frame)
        {
            var writer = _writer;
            if (!_running || writer == null) throw new CanBusException("The CAN adapter is not open.");
            try
            {
                var message = (ICanMessage)VciServer.Instance()!.MsgFactory.CreateMsg(typeof(ICanMessage));
                message.TimeStamp = 0;
                message.Identifier = frame.Id;
                message.FrameType = CanMsgFrameType.Data;
                message.DataLength = (byte)frame.Data.Length;
                message.SelfReceptionRequest = false;
                for (var i = 0; i < frame.Data.Length; i++) message[i] = frame.Data[i];
                lock (writer)
                {
                    if (!writer.SendMessage(message))
                        throw new CanBusException("The CAN transmit queue is full (bus off or no other node acknowledges).");
                }
            }
            catch (CanBusException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new CanBusException($"CAN frame could not be sent: {ex.Message}", ex);
            }
        }

        private void ReceiveLoop()
        {
            while (_running)
            {
                try
                {
                    RetakeControlIfShared();
                    if (!_rxEvent!.WaitOne(100)) continue;
                    while (_running && _reader!.ReadMessage(out ICanMessage message))
                    {
                        if (message.FrameType != CanMsgFrameType.Data || message.RemoteTransmissionRequest ||
                            message.ExtendedFrameFormat)
                            continue;
                        var data = new byte[message.DataLength];
                        for (var i = 0; i < data.Length; i++) data[i] = message[i];
                        FrameReceived?.Invoke(new CanFrame(message.Identifier, data));
                    }
                }
                catch (Exception ex) when (_running)
                {
                    Log.Warning("Ixxat: CAN receive failed: {Error}", ex.Message);
                    Thread.Sleep(200);
                }
                catch
                {
                    return; // closed while reading
                }
            }
        }

        public void Close()
        {
            lock (_sync)
            {
                _running = false;
                _rxEvent?.Set();
                if (_rxThread != null && _rxThread != Thread.CurrentThread) _rxThread.Join(1000);
                _rxThread = null;
                try
                {
                    _control?.StopLine();
                    _control2?.StopLine();
                }
                catch
                {
                    // adapter already gone
                }

                DisposeSockets();
                (_bal as IDisposable)?.Dispose();
                _bal = null;
                (_device as IDisposable)?.Dispose();
                _device = null;
                _rxEvent?.Dispose();
                _rxEvent = null;
            }
        }

        public void Dispose() => Close();

        private void DisposeSockets()
        {
            foreach (var item in new object?[] { _reader, _writer, _channel, _channel2, _control, _control2 })
                try
                {
                    (item as IDisposable)?.Dispose();
                }
                catch
                {
                    // ignore
                }

            _reader = null;
            _writer = null;
            _channel = null;
            _channel2 = null;
            _control = null;
            _control2 = null;
        }

        private static IVciDevice? FindDevice(string adapter)
        {
            using var list = VciServer.Instance()!.DeviceManager.GetDeviceList();
            var index = 0;
            IVciDevice? found = null;
            foreach (IVciDevice device in list)
            {
                if (found == null && (string.Equals(HardwareIdOf(device), adapter, StringComparison.OrdinalIgnoreCase) ||
                                      (int.TryParse(adapter, out var wanted) && wanted == index)))
                    found = device;
                else
                    device.Dispose();
                index++;
            }

            return found;
        }

        private static string HardwareIdOf(IVciDevice device)
        {
            var id = device.UniqueHardwareId;
            return (id is Guid guid ? guid.ToString() : id?.ToString() ?? "").Trim().TrimEnd('\0');
        }

        private static CanBitrate ClassicBitrate(int kbit) => kbit switch
        {
            10 => CanBitrate.Cia10KBit,
            20 => CanBitrate.Cia20KBit,
            50 => CanBitrate.Cia50KBit,
            100 => CanBitrate._100KBit,
            125 => CanBitrate.Cia125KBit,
            250 => CanBitrate.Cia250KBit,
            500 => CanBitrate.Cia500KBit,
            800 => CanBitrate.Cia800KBit,
            1000 => CanBitrate.Cia1000KBit,
            _ => throw new CanBusException($"{kbit} kbit/s is not a supported CAN bit rate.")
        };

        private static CanBitrate2 FdArbitrationBitrate(int kbit) => kbit switch
        {
            10 => CanBitrate2.Cia10KBit,
            20 => CanBitrate2.Cia20KBit,
            50 => CanBitrate2.Cia50KBit,
            100 => CanBitrate2._100KBit,
            125 => CanBitrate2.Cia125KBit,
            250 => CanBitrate2.Cia250KBit,
            500 => CanBitrate2.Cia500KBit,
            800 => CanBitrate2.Cia800KBit,
            1000 => CanBitrate2.Cia1000KBit,
            _ => throw new CanBusException($"{kbit} kbit/s is not a supported CAN bit rate.")
        };
    }
}
