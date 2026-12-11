using EmbedDesk.Core.Abstractions;
using EmbedDesk.Infrastructure.SerialRouting;

namespace EmbedDesk.Infrastructure.Serial;

/// <summary>
/// Unified <see cref="IVirtualSerialMapper"/> implementation backed directly by <see cref="VirtualSerialHub"/> (usbip-win2).
/// </summary>
public sealed class UsbIpVirtualSerialMapper : IVirtualSerialMapper
{
    private readonly VirtualSerialHub _hub;

    public UsbIpVirtualSerialMapper(VirtualSerialHub hub)
    {
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
    }

    public async Task<IReadOnlyList<string>> CreatePairAsync(string displayName, CancellationToken cancellationToken = default)
    {
        var (portA, portB) = await _hub.CreatePairAsync(ct: cancellationToken).ConfigureAwait(false);
        return [portA.ComPortName, portB.ComPortName];
    }

    public async Task RemovePairAsync(IReadOnlyList<string> portNames, CancellationToken cancellationToken = default)
    {
        if (portNames is null || portNames.Count == 0) return;
        foreach (var portName in portNames)
        {
            if (_hub.TryGetPort(portName, out var managed) && managed is not null)
                await _hub.RemovePortAsync(managed.PortId, cancellationToken).ConfigureAwait(false);
        }
    }
}
