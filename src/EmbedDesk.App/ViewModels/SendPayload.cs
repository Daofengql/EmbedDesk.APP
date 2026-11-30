using System.Text;

namespace EmbedDesk.App.ViewModels;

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
    public static byte[] Encode(string text, bool asHex, bool appendCrLf) =>
        Encode(text, asHex, appendCrLf ? SerialLineEnding.CrLf : SerialLineEnding.None, "UTF-8");

    public static byte[] Encode(string text, bool asHex, SerialLineEnding lineEnding, string? encodingName)
    {
        if (asHex)
            return Convert.FromHexString(string.Concat(text.Where(character => !char.IsWhiteSpace(character))));
        var suffix = lineEnding switch
        {
            SerialLineEnding.CrLf => "\r\n",
            SerialLineEnding.Lf => "\n",
            SerialLineEnding.Cr => "\r",
            _ => string.Empty
        };
        return SerialEncodingCatalog.Resolve(encodingName).GetBytes(text + suffix);
    }
}
