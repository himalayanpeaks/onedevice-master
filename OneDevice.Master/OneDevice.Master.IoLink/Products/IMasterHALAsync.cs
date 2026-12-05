using OneDevice.Framework.Libs.Validator;
using static OneDevice.Master.IoLink.Products.Definition;

namespace OneDevice.Master.IoLink.Products
{
    /// <summary>Result of <see cref="IMasterHALAsync.ReadRecordAsync" />.</summary>
    public readonly record struct RecordReadResult(
        t_eInternal_Return_Codes Status,
        byte[] Data,
        byte ErrorCode,
        byte AdditionalCode);

    /// <summary>Result of <see cref="IMasterHALAsync.WriteRecordAsync" />.</summary>
    public readonly record struct RecordWriteResult(
        t_eInternal_Return_Codes Status,
        byte ErrorCode,
        byte AdditionalCode);

    /// <summary>Result of <see cref="IMasterHALAsync.GetModeAsync" />, same meaning as the outs of <see cref="IMasterHAL.GetMode" />.</summary>
    public readonly record struct PortModeResult(
        t_eInternal_Return_Codes Status,
        string ComPort,
        byte[] DeviceId,
        byte[] VendorId,
        byte[] FunctionId,
        byte ActualMode,
        byte SensorState,
        byte MasterCycle,
        byte BaudRate);

    /// <summary>Result of <see cref="IMasterHALAsync.GetSensorStatusAsync" />.</summary>
    public readonly record struct SensorStatusResult(t_eInternal_Return_Codes Status, uint SensorStatus);

    /// <summary>
    ///     Asynchronous access to a master that talks over the network (REST, OPC UA). Implemented next to
    ///     <see cref="IMasterHAL" /> by the Ethernet masters only: USB and CAN masters call blocking native drivers, so an
    ///     async variant would only move the blocking thread into the library.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The cancellation token reaches the network request: a call to a master that stopped answering ends as soon
    ///         as the token is cancelled, with an <see cref="OperationCanceledException" />. Timeouts of the master
    ///         itself are reported as return codes, as with the synchronous methods.
    ///     </para>
    ///     <para>
    ///         The methods select the port with <see cref="IMasterHAL.SensorPortNumber" />, like the synchronous ones.
    ///         Calls on one master must not overlap (the caller serialises them).
    ///     </para>
    /// </remarks>
    public interface IMasterHALAsync : IMasterHAL
    {
        Task<OneDevice.Module.Definition.ConnectionError> OpenAsync(string initString, IValidator validator,
            CancellationToken ct = default);

        Task<t_eInternal_Return_Codes> ConnectSensorWithMasterAsync(
            t_eTargetMode mode = t_eTargetMode.SM_MODE_IOLINK_OPERATE, CancellationToken ct = default);

        Task<t_eInternal_Return_Codes> SetModeAsync(t_eTargetMode mode, t_ePortModeDetails portDetails,
            t_eDsConfigureCommands dsConfigure, t_eIoLinkVersion crid, CancellationToken ct = default);

        Task<RecordReadResult> ReadRecordAsync(ushort index, byte subIndex, CancellationToken ct = default);

        Task<RecordWriteResult> WriteRecordAsync(ushort index, byte subIndex, byte[] writeBuffer,
            CancellationToken ct = default);

        Task<PortModeResult> GetModeAsync(CancellationToken ct = default);

        Task<SensorStatusResult> GetSensorStatusAsync(CancellationToken ct = default);
    }

    /// <summary>Runs the async core of a master from its synchronous <see cref="IMasterHAL" /> methods.</summary>
    /// <remarks>
    ///     Safe because every await in this library uses <c>ConfigureAwait(false)</c>: the continuation never needs the
    ///     blocked caller's thread or synchronisation context.
    /// </remarks>
    internal static class SyncOverAsync
    {
        public static T Run<T>(Task<T> task) => task.GetAwaiter().GetResult();
        public static void Run(Task task) => task.GetAwaiter().GetResult();
    }
}
