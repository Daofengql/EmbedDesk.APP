namespace EmbedDesk.Core.Abstractions;

public sealed record SerialPortLockOwner(int ProcessId, string ProcessName, int HandleCount);
public sealed record SerialPortReleaseResult(int ReleasedHandles, IReadOnlyList<string> Errors);

/// <summary>Inspects local Windows COM handles without releasing them.</summary>
public interface ISerialPortAccessRecovery
{
    Task<ISerialPortRecoveryAttempt> InspectAsync(string portName, CancellationToken cancellationToken = default);
}

/// <summary>A snapshot of specific handles. Release requires explicit confirmation by the caller.</summary>
public interface ISerialPortRecoveryAttempt : IDisposable
{
    string PortName { get; }
    IReadOnlyList<SerialPortLockOwner> Owners { get; }
    Task<SerialPortReleaseResult> ReleaseAsync(CancellationToken cancellationToken = default);
}
