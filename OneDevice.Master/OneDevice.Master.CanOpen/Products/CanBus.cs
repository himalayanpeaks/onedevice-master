using System.Globalization;
using System.Text.RegularExpressions;
using OneDevice.Framework.Libs.Validator;

namespace OneDevice.Master.CanOpen.Products
{
    /// <summary>A classic CAN 2.0A data frame (11-bit identifier, 0..8 data bytes).</summary>
    public readonly record struct CanFrame(uint Id, byte[] Data)
    {
        public override string ToString() => $"0x{Id:X3} [{Data.Length}] {Convert.ToHexString(Data)}";
    }

    /// <summary>A CAN interface found on this PC.</summary>
    /// <param name="HardwareId">Unique hardware ID of the adapter, e.g. "HW123456": what <see cref="CanConnection" /> names.</param>
    /// <param name="Description">e.g. "USB-to-CAN FD".</param>
    /// <param name="Index">Position in the driver's device list (0-based).</param>
    public sealed record CanAdapterInfo(string HardwareId, string Description, int Index, string? Manufacturer = null,
        string? HardwareVersion = null, string? DriverVersion = null);

    /// <summary>Raw CAN access: what the CANopen master needs from an adapter.</summary>
    public interface ICanBus : IDisposable
    {
        /// <summary>Opens the adapter (hardware ID or list index) at <paramref name="bitrateKbit" />.</summary>
        /// <exception cref="CanBusException">The adapter is missing, busy or does not support the bit rate.</exception>
        void Open(string adapter, int bitrateKbit);

        void Close();

        bool IsOpen { get; }

        /// <exception cref="CanBusException">The frame could not be queued (bus off, adapter gone).</exception>
        void Send(CanFrame frame);

        /// <summary>Raised for every received data frame, on the bus's receive thread.</summary>
        event Action<CanFrame>? FrameReceived;
    }

    public sealed class CanBusException(string message, Exception? inner = null) : Exception(message, inner);

    /// <summary>
    ///     Connection string of a CAN master: "&lt;adapter&gt;@&lt;bit rate&gt;", e.g. "HW123456@250k", "0@500" or just
    ///     "HW123456" (250 kbit/s). The adapter is its unique hardware ID or its index in the device list.
    /// </summary>
    public sealed partial record CanConnection(string Adapter, int BitrateKbit)
    {
        public const int DefaultBitrateKbit = 250;

        /// <summary>CiA 301 bit rates in kbit/s (plus 100 kbit/s, which the adapters support too).</summary>
        public static IReadOnlyList<int> SupportedBitrates { get; } = [10, 20, 50, 100, 125, 250, 500, 800, 1000];

        public override string ToString() => $"{Adapter}@{BitrateKbit}k";

        public static bool TryParse(string? text, out CanConnection connection)
        {
            connection = new CanConnection("", DefaultBitrateKbit);
            var match = Pattern().Match(text?.Trim() ?? "");
            if (!match.Success) return false;
            var bitrate = DefaultBitrateKbit;
            if (match.Groups["rate"].Success)
            {
                bitrate = int.Parse(match.Groups["rate"].Value, CultureInfo.InvariantCulture);
                if (match.Groups["unit"].Value.Equals("m", StringComparison.OrdinalIgnoreCase)) bitrate *= 1000;
            }

            if (!SupportedBitrates.Contains(bitrate)) return false;
            connection = new CanConnection(match.Groups["adapter"].Value, bitrate);
            return true;
        }

        [GeneratedRegex(@"^(?<adapter>[A-Za-z0-9_\-.]{1,64})(?:@(?<rate>\d{1,4})(?<unit>k|K|m|M|kbit|kbit/s)?)?$")]
        internal static partial Regex Pattern();
    }

    /// <summary>Validates a <see cref="CanConnection" /> string ("HW123456@250k").</summary>
    public sealed class CanConnectionValidator : IValidator
    {
        public Regex ValidationRegex => CanConnection.Pattern();

        public bool Validate(string inputString) => CanConnection.TryParse(inputString, out _);

        public string GetExample() => "HW123456@250k";
    }
}
