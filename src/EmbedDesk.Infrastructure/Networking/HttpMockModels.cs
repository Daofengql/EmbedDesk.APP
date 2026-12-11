namespace EmbedDesk.Infrastructure.Networking;

public enum HttpMockResponseMode
{
    Template,
    Echo,
    FileOrDirectory,
    Fault,
    ManualIntercept
}

public enum HttpMockFaultAction
{
    None,
    CloseConnectionImmediately,
    SendPartialHeadersAndDrop
}

public enum HttpMockCertificateMode
{
    AutoSelfSigned,
    PfxFile
}

public sealed record HttpMockHeader(string Name, string Value);

public sealed record HttpMockMultipartPart(string Name, string? FileName, string ContentType, byte[] Data);

public sealed record HttpMockRouteRule
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public bool Enabled { get; init; } = true;
    public string Name { get; init; } = "新路由规则";
    public string Method { get; init; } = "ANY";
    public string PathPattern { get; init; } = "/api/test";
    public string QueryFilter { get; init; } = string.Empty;
    public string HeaderFilter { get; init; } = string.Empty;
    public HttpMockResponseMode Mode { get; init; } = HttpMockResponseMode.Template;
    public int StatusCode { get; init; } = 200;
    public string ContentType { get; init; } = "application/json; charset=utf-8";
    public string CustomHeaders { get; init; } = string.Empty;
    public string ResponseBody { get; init; } = "{\"ok\":true,\"time\":\"{{iso_time}}\"}";
    public string FileOrDirectoryPath { get; init; } = string.Empty;
    public int DelayMs { get; init; }
    public HttpMockFaultAction FaultAction { get; init; } = HttpMockFaultAction.None;
}

public sealed record HttpMockFallbackConfig
{
    public bool EchoRequest { get; init; }
    public int StatusCode { get; init; } = 200;
    public string ContentType { get; init; } = "application/json; charset=utf-8";
    public string CustomHeaders { get; init; } = string.Empty;
    public string ResponseBody { get; init; } = "{\"ok\":true,\"matched\":\"fallback\",\"method\":\"{{method}}\",\"path\":\"{{path}}\"}";
    public int DelayMs { get; init; }
}

public sealed record HttpMockServerOptions
{
    public string ListenAddress { get; init; } = "0.0.0.0";
    public int Port { get; init; } = 8080;
    public bool UseHttps { get; init; }
    public HttpMockCertificateMode CertificateMode { get; init; } = HttpMockCertificateMode.AutoSelfSigned;
    public string PfxPath { get; init; } = string.Empty;
    public string PfxPassword { get; init; } = string.Empty;
    public bool EnableCors { get; init; } = true;
    public int ManualInterceptTimeoutMs { get; init; } = 30000;
    public HttpMockFallbackConfig Fallback { get; init; } = new();
    public IReadOnlyList<HttpMockRouteRule> Rules { get; init; } = [];
}

public sealed record HttpMockManualReply(
    int StatusCode,
    string ContentType,
    string CustomHeaders,
    string Body,
    HttpMockFaultAction FaultAction = HttpMockFaultAction.None);

public sealed record HttpMockServerStatus(
    bool IsListening,
    string Scheme,
    string BoundEndpoint,
    int BoundPort,
    IReadOnlyList<string> AccessibleUrls,
    int ActiveConnections,
    long TotalRequests,
    long TotalBytesReceived,
    long TotalBytesSent,
    int PendingManualReplies,
    string CertificateSummary,
    string LastError);

public sealed record HttpMockRequestRecord
{
    public long Sequence { get; init; }
    public Guid RequestId { get; init; }
    public DateTimeOffset Timestamp { get; init; }
    public string ClientEndpoint { get; init; } = string.Empty;
    public string Scheme { get; init; } = "http";
    public string Method { get; init; } = string.Empty;
    public string RawTarget { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string QueryString { get; init; } = string.Empty;
    public string Protocol { get; init; } = string.Empty;
    public IReadOnlyList<HttpMockHeader> QueryParameters { get; init; } = [];
    public IReadOnlyList<HttpMockHeader> Headers { get; init; } = [];
    public byte[] BodyBytes { get; init; } = [];
    public bool BodyTruncated { get; init; }
    public byte[] RawWireBytes { get; init; } = [];
    public bool RawWireTruncated { get; init; }
    public bool IsMalformed { get; init; }
    public string ParseError { get; init; } = string.Empty;
    public string MatchedRuleId { get; init; } = string.Empty;
    public string MatchedRuleName { get; init; } = string.Empty;
    public HttpMockResponseMode EffectiveMode { get; init; }
    public int ResponseStatusCode { get; init; }
    public IReadOnlyList<HttpMockHeader> ResponseHeaders { get; init; } = [];
    public string ResponsePreview { get; init; } = string.Empty;
    public long DurationMs { get; init; }
    public bool IsPendingManualReply { get; init; }
    public IReadOnlyList<HttpMockMultipartPart> MultipartParts { get; init; } = [];
}
