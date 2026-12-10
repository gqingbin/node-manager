using System.Text.RegularExpressions;

namespace NodeManager2;

internal static class LogSanitizer
{
    private static readonly Regex AnsiEscape = new(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07]*(?:\x07|\x1B\\))", RegexOptions.Compiled);
    private static readonly Regex Links = new("(?i)\\b(?:https?|socks5?|vmess|vless|trojan|ss|hysteria2?|hy2)://[^\\s'\"<>]+", RegexOptions.Compiled);
    private static readonly Regex AuthorizationValue = new(@"(?i)\b(?:Bearer|Basic)\s+[A-Za-z0-9+/=_\-.]+", RegexOptions.Compiled);
    private static readonly Regex Secrets = new("(?i)([\"']?(?:password|passwd|token|secret|authorization|uuid|private_key|public_key|short_id|auth|access_token|api_key)[\"']?\\s*[:=]\\s*)(?:[\"'][^\"']*[\"']|[^\\s,;]+)", RegexOptions.Compiled);

    public static string Sanitize(string line)
    {
        var withoutAnsi = AnsiEscape.Replace(line, "");
        var printable = new string(withoutAnsi.Where(character => character == '\t' || character >= ' ').ToArray());
        var withoutLinks = Links.Replace(printable, match =>
        {
            if (Uri.TryCreate(match.Value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0)
                return $"{uri.Scheme}://{uri.Host}/[已隐藏路径和参数]";
            return "[已隐藏分享链接]";
        });
        return Secrets.Replace(AuthorizationValue.Replace(withoutLinks, "[已隐藏认证值]"), "$1[已隐藏]");
    }
}
