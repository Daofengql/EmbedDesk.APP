namespace EmbedDesk.Infrastructure.Networking;

public enum LanPeerContentKind
{
    Files,
    Text,
    ShareInvite
}

public sealed record LanPeerFileOffer(string Id, string RelativePath, string FileName, long Length);

public sealed record LanPeerShareInvite(string ServerName, string[] Addresses, string AccessCode);

public sealed record LanPeerPrepareRequest(
    string SenderId,
    string SenderName,
    string SenderPlatform,
    int SenderPort,
    string Kind,
    string? Pin,
    LanPeerFileOffer[]? Files,
    string? Text,
    LanPeerShareInvite? ShareInvite);

public sealed record LanPeerPrepareResponse(
    bool Accepted,
    string SessionId,
    string TransferToken,
    string[] AcceptedFileIds,
    string? Message = null);

public sealed class LanIncomingOffer
{
    public required string OfferId { get; init; }
    public required string SenderId { get; init; }
    public required string SenderName { get; init; }
    public required string SenderPlatform { get; init; }
    public required string SenderAddress { get; init; }
    public required int SenderPort { get; init; }
    public required LanPeerContentKind Kind { get; init; }
    public IReadOnlyList<LanPeerFileOffer> Files { get; init; } = [];
    public string? Text { get; init; }
    public LanPeerShareInvite? ShareInvite { get; init; }
    public long TotalBytes => Files.Sum(file => file.Length);
}

public sealed record LanIncomingDecision(
    bool Accepted,
    string SaveDirectory = "",
    IReadOnlyList<string>? SelectedFileIds = null,
    string? RejectReason = null);

public sealed record LanPeerReceiveProgress(
    string SessionId,
    string FileId,
    string FileName,
    string SavedPath,
    long BytesReceived,
    long TotalBytes,
    bool Completed,
    string? Error = null);
