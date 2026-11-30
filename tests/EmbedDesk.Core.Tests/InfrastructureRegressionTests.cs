using System.Net;
using System.Net.Sockets;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Diagnostics;
using EmbedDesk.Infrastructure.Networking;
using EmbedDesk.Infrastructure.Remote;
using Xunit;

namespace EmbedDesk.Core.Tests;

public sealed class InfrastructureRegressionTests
{
    [Fact]
    public async Task CancelledUdpStartTransitionsOutOfStartingAndRecovers()
    {
        var service = new TcpUdpTransportService();
        var options = new TransportOptions
        {
            Protocol = TransportProtocol.Udp,
            Mode = TransportMode.Client,
            LocalHost = "127.0.0.1",
            LocalPort = 0,
            RemoteHost = "127.0.0.1",
            RemotePort = 9999
        };
        await using var session = service.CreateSession(options);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await session.StartAsync(cancelled.Token);
        Assert.Equal(TransportSessionState.Stopped, session.State);

        await session.StartAsync();
        Assert.Equal(TransportSessionState.Connected, session.State);
        await session.StopAsync();
        Assert.Equal(TransportSessionState.Stopped, session.State);
    }

    [Fact]
    public async Task TcpServerPortConflictFaultsAndAllowsStop()
    {
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var port = ((IPEndPoint)occupied.LocalEndpoint).Port;

        var service = new TcpUdpTransportService();
        await using var session = service.CreateSession(new TransportOptions
        {
            Protocol = TransportProtocol.Tcp,
            Mode = TransportMode.Server,
            LocalHost = "127.0.0.1",
            LocalPort = port
        });

        await Assert.ThrowsAnyAsync<SocketException>(() => session.StartAsync());
        Assert.Equal(TransportSessionState.Faulted, session.State);
        await session.StopAsync();
        Assert.Equal(TransportSessionState.Stopped, session.State);
    }

    [Fact]
    public async Task TrafficRecordingRoundTripsRecordsAndChecksum()
    {
        var records = new TrafficRecord[]
        {
            new(DateTimeOffset.UtcNow, true, [0x01, 0x02, 0x03]),
            new(DateTimeOffset.UtcNow.AddMilliseconds(10), false, [])
        };
        using var stream = new MemoryStream();
        await TrafficRecordingFile.SaveAsync(stream, new TrafficRecording("COM3", records));
        stream.Position = 0;

        var loaded = await TrafficRecordingFile.LoadAsync(stream);
        Assert.Equal("COM3", loaded.Source);
        Assert.Equal(2, loaded.Records.Count);
        Assert.Equal([0x01, 0x02, 0x03], loaded.Records[0].Data);
        Assert.Empty(loaded.Records[1].Data);
    }

    [Fact]
    public async Task VncPointerBeforeDesktopDimensionsFailsSafely()
    {
        await using var client = new VncClient();
        await Assert.ThrowsAsync<IOException>(() => client.SendPointerAsync(10, 10, 1));
    }

    [Fact]
    public async Task LanFileDiscoveryCompletesWithoutAdapterErrors()
    {
        await using var service = new LanFileService();
        var servers = await service.DiscoverAsync(TimeSpan.FromMilliseconds(150));
        Assert.NotNull(servers);
    }

    [Fact]
    public void SerialPortSettingsAndPinStateExposeExpectedDefaults()
    {
        var settings = new SerialPortSettings { PortName = "COM5" };
        Assert.Equal(64 * 1024, settings.ReadBufferSize);
        Assert.Equal(500, settings.ReadTimeoutMs);
        Assert.Equal(500, settings.WriteTimeoutMs);
        Assert.False(settings.DtrEnable);
        Assert.False(settings.RtsEnable);

        var pins = new SerialPinState(CtsHolding: true, DsrHolding: false, CarrierDetect: true);
        Assert.True(pins.CtsHolding);
        Assert.False(pins.DsrHolding);
        Assert.True(pins.CarrierDetect);
        Assert.Equal(new SerialPinState(true, false, true), pins);
    }
}
