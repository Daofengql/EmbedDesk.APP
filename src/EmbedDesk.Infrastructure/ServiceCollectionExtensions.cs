using EmbedDesk.Core.Abstractions;
using EmbedDesk.Infrastructure.Bridging;
using EmbedDesk.Infrastructure.Diagnostics;
using EmbedDesk.Infrastructure.Networking;
using EmbedDesk.Infrastructure.Serial;
using EmbedDesk.Infrastructure.SerialRouting;
using EmbedDesk.Infrastructure.Remote;
using Microsoft.Extensions.DependencyInjection;

namespace EmbedDesk.Infrastructure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddEmbedDeskInfrastructure(this IServiceCollection services)
    {
        services.AddSingleton<ITransportService, TcpUdpTransportService>();
        services.AddSingleton<SerialPortService>();
        services.AddSingleton<ISerialPortAccessRecovery, WindowsSerialPortAccessRecovery>();
        services.AddSingleton<ISerialPortService>(provider => new SharedSerialPortService(provider.GetRequiredService<SerialPortService>()));
        services.AddSingleton<VirtualSerialHub>();
        services.AddSingleton<IVirtualSerialMapper, UsbIpVirtualSerialMapper>();
        services.AddSingleton<IHttpDiagnosticsParser, HttpDiagnosticsParser>();
        services.AddSingleton<ISerialBridgeService, SerialBridgeService>();
        services.AddSingleton<IRemoteSerialClient, RemoteSerialClient>();
        services.AddSingleton<IRemoteDebugService, RemoteDebugService>();
        services.AddSingleton<PrerequisiteInstallerService>();
        return services;
    }
}
