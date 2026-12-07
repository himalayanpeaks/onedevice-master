using OneDevice.Master.Testing;

namespace OneDevice.Master.IoLink.Testing;

/// <summary>One ISDU answer of an IO-Link device, as a master reports it.</summary>
/// <param name="Success">The device accepted the request.</param>
/// <param name="Data">Data read (empty for writes and failures).</param>
/// <param name="IsduError">Combined ISDU ErrorType, e.g. 0x8030; 0 when there is none.</param>
/// <param name="Error">Human readable error, null on success.</param>
public sealed record IsduAnswer(bool Success, byte[] Data, int IsduError = 0, string? Error = null);

/// <summary>Maps IO-Link ISDU ErrorTypes (Interface Specification, Annex C) to the neutral outcomes.</summary>
public static class IoLinkErrors
{
    public static AccessOutcome ToOutcome(bool success, int isduError) => success
        ? AccessOutcome.Ok
        : isduError switch
        {
            0x8011 or 0x8012 => AccessOutcome.NotFound,          // index / subindex not available
            0x8023 => AccessOutcome.AccessDenied,                // access denied
            0x8030 or 0x8031 or 0x8032 => AccessOutcome.OutOfRange, // value out of range / above / below limit
            _ => AccessOutcome.Other
        };

    /// <summary>Text of an ISDU ErrorType (Interface Specification, Annex C), or null for 0.</summary>
    public static string? Describe(int error) => error switch
    {
        0 => null,
        0x8000 => "Device application error, no details",
        0x8011 => "Index not available",
        0x8012 => "Subindex not available",
        0x8020 => "Service temporarily not available",
        0x8021 => "Service temporarily not available (local control)",
        0x8022 => "Service temporarily not available (device control)",
        0x8023 => "Access denied",
        0x8030 => "Parameter value out of range",
        0x8031 => "Parameter value above limit",
        0x8032 => "Parameter value below limit",
        0x8033 => "Parameter length overrun",
        0x8034 => "Parameter length underrun",
        0x8035 => "Function not available",
        0x8036 => "Function temporarily unavailable",
        0x8040 => "Invalid parameter set",
        0x8041 => "Inconsistent parameter set",
        0x8082 => "Application not ready",
        _ => $"ISDU error 0x{error:X4}"
    };

    /// <summary>Turns a master's ISDU answer into the neutral result the test cases work with.</summary>
    public static AccessResult ToResult(IsduAnswer answer) => new(
        ToOutcome(answer.Success, answer.IsduError), answer.Data,
        answer.IsduError == 0 ? null : (uint)answer.IsduError,
        answer.Success ? null : answer.Error ?? Describe(answer.IsduError) ?? "ISDU request failed");
}

/// <summary>
///     The IO-Link device on one port of a master, as the test cases reach it. The caller supplies the two ISDU
///     operations of its own master (the Agent's session, a OneDevice.Master.IoLink device, or a simulated device in a
///     unit test); the mapping of ISDU errors to neutral outcomes happens here.
/// </summary>
public sealed class IoLinkTestTarget(
    int port,
    Func<int, int, CancellationToken, Task<IsduAnswer>> read,
    Func<int, int, byte[], CancellationToken, Task<IsduAnswer>> write) : ITestTarget
{
    public string Protocol => TestProtocols.IoLink;
    public int Port { get; } = port;

    public async Task<AccessResult> ReadAsync(int index, int subindex, CancellationToken ct = default) =>
        IoLinkErrors.ToResult(await read(index, subindex, ct).ConfigureAwait(false));

    public async Task<AccessResult> WriteAsync(int index, int subindex, byte[] data, CancellationToken ct = default) =>
        IoLinkErrors.ToResult(await write(index, subindex, data, ct).ConfigureAwait(false));
}
