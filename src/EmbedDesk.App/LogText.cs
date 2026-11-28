using System.Text.RegularExpressions;

namespace EmbedDesk.App;

internal static partial class LogText
{
    internal static string Clean(string text)
    {
        text = CredentialValue().Replace(text, "$1$2[已隐藏]");
        text = UrlCredentials().Replace(text, "$1[已隐藏]@");
        return text.Length <= 8192 ? text : text[..8192] + "\n…内容已截断";
    }

    [GeneratedRegex("""\b((?:[a-z0-9]+[_-])?(?:password|passwd|passphrase|token|secret|authorization|api[_-]?key|access[_-]?key))(["']?\s*[=:]\s*)(?:"[^"\r\n]*"|'[^'\r\n]*'|(?:(?:Bearer|Basic)\s+)?[^\s&,;}\]]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CredentialValue();
    [GeneratedRegex(@"([a-z][a-z0-9+.-]*://)[^\s/@]+(?::[^\s/@]*)?@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentials();
}
