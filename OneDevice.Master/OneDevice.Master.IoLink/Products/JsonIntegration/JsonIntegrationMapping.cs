using static OneDevice.Master.IoLink.Products.Definition;

namespace OneDevice.Master.IoLink.Products.JsonIntegration
{
    /// <summary>Translation between the JSON Integration values and the IMasterHAL codes.</summary>
    internal static class JsonIntegrationMapping
    {
        // Port statusInfo values (spec enum).
        public const string DeviceOnline = "DEVICE_ONLINE";
        public const string DeviceStarting = "DEVICE_STARTING";
        public const string IncorrectDevice = "INCORRECT_DEVICE";
        public const string PairingFault = "PAIRING_FAULT";
        public const string NotAvailable = "NOT_AVAILABLE";
        public const string CommunicationLost = "COMMUNICATION_LOST";
        public const string Deactivated = "DEACTIVATED";
        public const string PortPowerOff = "PORT_POWER_OFF";

        public static t_eInternal_Return_Codes ToReturnCode(JiOutcome outcome) => outcome switch
        {
            JiOutcome.Ok => t_eInternal_Return_Codes.RETURN_OK,
            JiOutcome.IoLinkError => t_eInternal_Return_Codes.RETURN_DEVICE_ERROR,
            JiOutcome.Timeout => t_eInternal_Return_Codes.RETURN_UART_TIMEOUT,
            JiOutcome.StateConflict => t_eInternal_Return_Codes.RETURN_STATE_CONFLICT,
            JiOutcome.DeviceNotAvailable => t_eInternal_Return_Codes.RETURN_DEVICE_NOT_AVAILABLE,
            JiOutcome.NotSupported => t_eInternal_Return_Codes.RETURN_FUNCTION_NOT_IMPLEMENTED,
            JiOutcome.BadRequest => t_eInternal_Return_Codes.RETURN_WRONG_PARAMETER,
            _ => t_eInternal_Return_Codes.RETURN_CONNECTION_LOST // CommunicationError, Unauthorized
        };

        /// <summary>Splits the spec's 16-bit <c>iolinkError.code</c> into ErrorCode and AdditionalCode.</summary>
        public static (byte ErrorCode, byte AdditionalCode) SplitIsduError(ushort code)
            => ((byte)(code >> 8), (byte)code);

        public static bool IsIoLinkMode(t_eTargetMode mode) => mode is t_eTargetMode.SM_MODE_IOLINK_OPERATE
            or t_eTargetMode.SM_MODE_IOLINK_PREOP or t_eTargetMode.SM_MODE_IOLINK_OPER_FALLBACK
            or t_eTargetMode.SM_MODE_IOLINK_PREOP_FALLBACK;

        /// <summary>
        ///     Port configuration <c>mode</c>. The API has no PREOPERATE mode: every IO-Link mode is
        ///     <c>IOLINK_AUTOSTART</c>.
        /// </summary>
        public static string ToRestMode(t_eTargetMode mode) => mode switch
        {
            t_eTargetMode.SM_MODE_RESET => "DEACTIVATED",
            t_eTargetMode.SM_MODE_SIO_INPUT => "DIGITAL_INPUT",
            t_eTargetMode.SM_MODE_SIO_OUTPUT => "DIGITAL_OUTPUT",
            t_eTargetMode.SM_MODE_IOLINK_FALLBACK => "DIGITAL_INPUT", // leave IO-Link, port falls back to SIO
            _ => "IOLINK_AUTOSTART"
        };

        public static byte FromRestMode(string? mode) => mode switch
        {
            "DEACTIVATED" => (byte)t_eTargetMode.SM_MODE_RESET,
            "DIGITAL_INPUT" => (byte)t_eTargetMode.SM_MODE_SIO_INPUT,
            "DIGITAL_OUTPUT" => (byte)t_eTargetMode.SM_MODE_SIO_OUTPUT,
            "IOLINK_AUTOSTART" or "IOLINK_MANUAL" => (byte)t_eTargetMode.SM_MODE_IOLINK_OPERATE,
            _ => 0
        };

        /// <summary>
        ///     Sensor state as reported by the TMG master: 0xFF = OPERATE, 0x80 = starting up (PREOPERATE),
        ///     0x40 = port diagnosis, 0x00 = no device / inactive.
        /// </summary>
        public static byte ToSensorState(string? statusInfo) => statusInfo switch
        {
            DeviceOnline => 0xFF,
            DeviceStarting => 0x80,
            IncorrectDevice or PairingFault => 0x40,
            _ => 0x00
        };

        /// <summary>Port states in which a configured IO-Link port has no device answering.</summary>
        public static bool IsNoDevice(string? statusInfo) => statusInfo is NotAvailable or CommunicationLost;

        /// <summary><c>transmissionRate</c> COM1/COM2/COM3 to 1/2/3, else 0.</summary>
        public static byte ToBaudRate(string? rate)
            => rate is { Length: 4 } && rate.StartsWith("COM", StringComparison.Ordinal) && rate[3] is >= '1' and <= '3'
                ? (byte)(rate[3] - '0')
                : (byte)0;

        /// <summary>A time value of the API (<c>value</c> + <c>unit</c>) in microseconds; only "ms" (the spec's unit) and "us" are known.</summary>
        public static long ToMicroseconds(JiTimeDto? time) => time == null
            ? 0
            : time.Unit switch
            {
                "us" or "µs" => (long)Math.Round(time.Value),
                "s" => (long)Math.Round(time.Value * 1_000_000),
                _ => (long)Math.Round(time.Value * 1000)
            };

        /// <summary>IO-Link MasterCycleTime encoding (time base in bits 7-6, multiplier in bits 5-0).</summary>
        public static byte EncodeCycleTime(long us)
        {
            if (us < 6400) return (byte)Math.Clamp((int)Math.Round(us / 100.0), 0, 63);
            if (us < 32000) return (byte)(0x40 | Math.Clamp((int)Math.Round((us - 6400) / 400.0), 0, 63));
            return (byte)(0x80 | Math.Clamp((int)Math.Round((us - 32000) / 1600.0), 0, 63));
        }

        /// <summary>Event qualifier MODE: 1 = single shot, 2 = disappears, 3 = appears; 0 = unknown.</summary>
        public static byte ToEventMode(string? mode) => mode switch
        {
            "SINGLESHOT" => 1,
            "DISAPPEARS" => 2,
            "APPEARS" => 3,
            _ => 0
        };

        /// <summary>
        ///     Event qualifier TYPE from the severity: 1 = notification, 2 = warning, 3 = error. The spec maps
        ///     NOTIFICATION to NOTICE, WARNING to WARNING and ERROR to ERROR.
        /// </summary>
        public static byte ToEventType(string? severity) => severity switch
        {
            "EMERGENCY" or "ALERT" or "CRITICAL" or "ERROR" => 3,
            "WARNING" => 2,
            _ => 1
        };

        /// <summary>Port (master) event: the origin names no device.</summary>
        public static bool IsPortEvent(JiEventDto e) => string.IsNullOrEmpty(e.Origin?.DeviceAlias);

        /// <summary>
        ///     Identity of a log entry: time + code + mode + origin. The log has no sequence numbers; two entries with
        ///     the same key are the same event.
        /// </summary>
        public static string EventKey(JiEventDto e) =>
            $"{e.Time}|{e.Message?.Code}|{e.Message?.Mode}|{e.Origin?.Gateway}|{e.Origin?.MasterNumber}|{e.Origin?.PortNumber}|" +
            $"{e.Origin?.DeviceAlias}";

        /// <summary>
        ///     Parses an event <c>time</c>: absolute (<c>2018-05-18T07:31:54.123Z</c>) or relative to the start of the
        ///     system (ISO 8601 duration, <c>P3Y6M4DT12H30M17.123S</c>). Null if it is neither.
        /// </summary>
        public static EventTime? ParseEventTime(string? time)
        {
            if (string.IsNullOrWhiteSpace(time)) return null;
            time = time.Trim();
            if (time[0] == 'P')
            {
                try
                {
                    return new EventTime(true, System.Xml.XmlConvert.ToTimeSpan(time).Ticks);
                }
                catch (FormatException)
                {
                    return null;
                }
                catch (OverflowException)
                {
                    return null;
                }
            }
            return DateTimeOffset.TryParse(time, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var absolute)
                ? new EventTime(false, absolute.UtcTicks)
                : null;
        }

        /// <summary>An event time in ticks; absolute (UTC) and relative times can't be compared with each other.</summary>
        internal readonly record struct EventTime(bool Relative, long Ticks)
        {
            public bool IsComparableTo(EventTime other) => Relative == other.Relative;
        }
    }
}
