using System.IO.Ports;

namespace EmbedDesk.Infrastructure.SerialRouting;

public enum SerialRouteMode
{
    Splitter, // 分流 1 -> N
    Merger,   // 合并 N -> 1
    Bridge,   // 桥接 1 <-> 1
    Bus       // 总线 N <-> N
}

public enum SerialEndpointKind
{
    VirtualCom,
    PhysicalCom,
    TcpClient,
    TcpServer,
    Udp,
    FileSource,
    Nmea0183Simulator,
    Nmea2000Simulator
}

public enum SerialEndpointRole
{
    Primary, // Splitter's source / Merger's merged destination / Bridge's side A
    Peer,    // Splitter's output / Merger's input / Bridge's side B / Bus member
    Monitor  // Passive read-only tap branch (receives forwarded traffic, never writes back)
}

public enum MergeFramingMode
{
    Raw,
    LineDelimited
}

public enum FileReplayFormat
{
    RawBytes,
    Lines,
    EdbgTrace
}

public enum NmeaMotionMode
{
    Static,
    AlongHeading,
    Circle
}

public enum NmeaFixQuality
{
    None = 0,
    Gps = 1,
    Dgps = 2,
    RtkFixed = 4,
    RtkFloat = 5
}

public enum Nmea2000WireFormat
{
    ActisenseAscii,
    SeaSmartPcdin
}

public sealed record Nmea0183Config
{
    public double StartLatitude { get; init; } = 31.2304;
    public double StartLongitude { get; init; } = 121.4737;
    public NmeaMotionMode MotionMode { get; init; } = NmeaMotionMode.AlongHeading;
    public double TrueHeadingDeg { get; init; } = 90.0;
    public double SpeedKnots { get; init; } = 5.0;
    public double PositionNoiseMeters { get; init; }
    public NmeaFixQuality FixQuality { get; init; } = NmeaFixQuality.Gps;
    public int Satellites { get; init; } = 8;
    public double Hdop { get; init; } = 1.0;
    public double Vdop { get; init; } = 1.5;
    public double Pdop { get; init; } = 1.8;
    public double AltitudeMeters { get; init; } = 35.0;
    public double? MagneticVariationDeg { get; init; }
    public string TalkerId { get; init; } = "GP";
    public bool EnableRmc { get; init; } = true;
    public bool EnableGga { get; init; } = true;
    public bool EnableGll { get; init; }
    public bool EnableGsa { get; init; }
    public bool EnableGsv { get; init; }
    public bool EnableVtg { get; init; } = true;
    public bool EnableZda { get; init; }
    public bool EnableHdt { get; init; }
    public int IntervalMs { get; init; } = 1000;
}

public sealed record Nmea2000Config
{
    public Nmea2000WireFormat Format { get; init; } = Nmea2000WireFormat.ActisenseAscii;
    public double StartLatitude { get; init; } = 31.2304;
    public double StartLongitude { get; init; } = 121.4737;
    public double HeadingDeg { get; init; } = 90.0;
    public double SpeedKnots { get; init; } = 6.0;
    public double WaterDepthMeters { get; init; } = 12.5;
    public double WindSpeedKnots { get; init; } = 8.4;
    public double WindAngleDeg { get; init; } = 42.0;
    public byte SourceAddress { get; init; } = 0x15;
    public int IntervalMs { get; init; } = 1000;
    public bool EnablePosition { get; init; } = true;
    public bool EnableCogSog { get; init; } = true;
    public bool EnableHeading { get; init; } = true;
    public bool EnableDepth { get; init; } = true;
    public bool EnableWind { get; init; } = true;
}

public sealed record SerialEndpointConfig
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..10];
    public SerialEndpointKind Kind { get; init; } = SerialEndpointKind.VirtualCom;
    public SerialEndpointRole Role { get; init; } = SerialEndpointRole.Peer;
    public string Label { get; init; } = string.Empty;

    // Virtual COM settings (usbip-win2 single port / pair)
    public string VirtualPortId { get; init; } = string.Empty;
    public string VirtualSerialNumber { get; init; } = string.Empty;
    public string PreferredComPort { get; init; } = string.Empty;

    // Physical COM settings
    public string PhysicalPortName { get; init; } = string.Empty;
    public int BaudRate { get; init; } = 115200;
    public int DataBits { get; init; } = 8;
    public Parity Parity { get; init; } = Parity.None;
    public StopBits StopBits { get; init; } = StopBits.One;
    public Handshake Handshake { get; init; } = Handshake.None;

    // TCP / UDP settings
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 9000;
    public string LocalHost { get; init; } = "0.0.0.0";
    public int LocalPort { get; init; }

    // File replay settings
    public string FilePath { get; init; } = string.Empty;
    public FileReplayFormat FileFormat { get; init; } = FileReplayFormat.RawBytes;
    public bool LoopPlayback { get; init; } = true;
    public int BytesPerSecond { get; init; } = 480;

    // Simulators
    public Nmea0183Config Nmea0183 { get; init; } = new();
    public Nmea2000Config Nmea2000 { get; init; } = new();

    // Canvas layout coordinates (NaN => auto-layout)
    public double CanvasX { get; init; } = double.NaN;
    public double CanvasY { get; init; } = double.NaN;
}

public sealed record SerialRouteConfig
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; init; } = "新串口路由";
    public SerialRouteMode Mode { get; init; } = SerialRouteMode.Bridge;
    public bool AutoStart { get; init; }
    public MergeFramingMode MergeFraming { get; init; } = MergeFramingMode.LineDelimited;
    public bool AllowReverseWrite { get; init; } = true;
    public IReadOnlyList<SerialEndpointConfig> Endpoints { get; init; } = [];
    public double HubX { get; init; } = double.NaN;
    public double HubY { get; init; } = double.NaN;
}

public sealed record SavedVirtualPortConfig(string PortId, string SerialNumber, string PreferredComPort);

public sealed record SerialRouterWorkspaceDocument
{
    public int Version { get; init; } = 1;
    public IReadOnlyList<SavedVirtualPortConfig> VirtualPorts { get; init; } = [];
    public IReadOnlyList<SerialRouteConfig> Routes { get; init; } = [];
}

public sealed record SerialTrafficEntry(
    long Sequence,
    DateTimeOffset Timestamp,
    string RouteId,
    string SourceEndpointId,
    string SourceLabel,
    byte[] Data);

public sealed record SerialRouteTapFrame(
    long Sequence,
    DateTimeOffset Timestamp,
    string RouteId,
    string SourceEndpointId,
    string SourceLabel,
    string DirectionTag,
    bool IsForwardDirection,
    byte[] Data);

public sealed record SerialRouteTapDescriptor(
    string RouteId,
    string PortName,
    string DisplayName,
    string RouteName,
    SerialRouteMode Mode,
    string SideALabel,
    string SideBLabel,
    bool IsRunning,
    bool SideAWritable,
    bool SideBWritable);

public sealed record SerialEndpointRuntimeSnapshot(
    string EndpointId,
    SerialEndpointKind Kind,
    SerialEndpointRole Role,
    string DisplayName,
    string Subtitle,
    string FormatSummary,
    bool IsActive,
    bool IsClientAttached,
    long SentBytes,
    long ReceivedBytes,
    long DroppedBytes,
    double SendBytesPerSecond,
    double ReceiveBytesPerSecond,
    string? Error);

public sealed record SerialRouteRuntimeSnapshot(
    string RouteId,
    string Name,
    SerialRouteMode Mode,
    bool IsRunning,
    bool AutoStart,
    string StatusText,
    string? LastError,
    double TotalBytesPerSecond,
    long TotalBytesForwarded,
    IReadOnlyList<SerialEndpointRuntimeSnapshot> Endpoints);
