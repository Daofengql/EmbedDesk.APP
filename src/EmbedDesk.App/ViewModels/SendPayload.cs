using System.Text;
using EmbedDesk.Infrastructure.Diagnostics;

namespace EmbedDesk.App.ViewModels;

public interface IProtocolHelperHost
{
    bool IsNetworkDefault { get; }
    bool CanDirectSend { get; }
    void FillSendBuffer(string text, bool asHex, bool appendCrLf = false, bool clearChecksum = true);
    void EnqueuePayload(string text);
    Task DirectSendRawAsync(byte[] bytes, string summary);
    event EventHandler<byte[]>? FrameReceived;
}

public enum SerialLineEnding
{
    None,
    CrLf,
    Lf,
    Cr
}

internal static class SerialEncodingCatalog
{
    static SerialEncodingCatalog()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public const string Default = "UTF-8";

    public static string[] Options { get; } = ["UTF-8", "GBK", "ASCII", "Latin1"];

    public static string Normalize(string? name) => name?.Trim().ToUpperInvariant() switch
    {
        "GBK" or "GB2312" or "GB18030" => "GBK",
        "ASCII" => "ASCII",
        "LATIN1" or "ISO-8859-1" => "Latin1",
        _ => Default
    };

    public static Encoding Resolve(string? name) => name?.Trim().ToUpperInvariant() switch
    {
        "GBK" or "GB2312" or "GB18030" => Encoding.GetEncoding(936),
        "ASCII" => Encoding.ASCII,
        "LATIN1" or "ISO-8859-1" => Encoding.Latin1,
        _ => Encoding.UTF8
    };
}

internal static class SendPayload
{
    public static byte[] Encode(string text, bool asHex, bool appendCrLf, PayloadChecksumMode checksumMode = PayloadChecksumMode.None) =>
        Encode(text, asHex, appendCrLf ? SerialLineEnding.CrLf : SerialLineEnding.None, "UTF-8", checksumMode);

    public static byte[] Encode(string text, bool asHex, SerialLineEnding lineEnding, string? encodingName, PayloadChecksumMode checksumMode = PayloadChecksumMode.None)
    {
        byte[] raw;
        if (asHex)
        {
            raw = Convert.FromHexString(string.Concat(text.Where(character => !char.IsWhiteSpace(character))));
        }
        else
        {
            var suffix = lineEnding switch
            {
                SerialLineEnding.CrLf => "\r\n",
                SerialLineEnding.Lf => "\n",
                SerialLineEnding.Cr => "\r",
                _ => string.Empty
            };
            raw = SerialEncodingCatalog.Resolve(encodingName).GetBytes(text + suffix);
        }
        return PayloadChecksumCodec.AppendChecksum(raw, checksumMode);
    }

    public static string TryPreviewChecksum(string text, bool asHex, SerialLineEnding lineEnding, string? encodingName, PayloadChecksumMode checksumMode)
    {
        if (checksumMode == PayloadChecksumMode.None || string.IsNullOrWhiteSpace(text)) return string.Empty;
        try
        {
            var raw = Encode(text, asHex, lineEnding, encodingName, PayloadChecksumMode.None);
            return PayloadChecksumCodec.FormatPreview(raw, checksumMode);
        }
        catch
        {
            return "HEX 无效";
        }
    }
}
