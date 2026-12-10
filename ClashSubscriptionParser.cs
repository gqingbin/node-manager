using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace NodeManager.Importers;

internal static class ClashSubscriptionParser
{
    private const string NoNodesMessage = "没有识别到可导入的 Clash 节点。当前支持 VMess、VLESS、Trojan、Shadowsocks、Hysteria2、TUIC、AnyTLS、SOCKS5、HTTP(S)；ssr / snell / wireguard / xhttp 传输不支持。";
    private static readonly ConditionalWeakTable<ImportBatch, IReadOnlyList<string>> SkipReasons = new();

    public static ImportBatch Parse(string text)
    {
        var batch = new ImportBatch { Source = "HTTP 订阅（Clash YAML）" };
        var reasons = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in ScanProxies(text, reasons))
        {
            try
            {
                if (entry.Lines.Count == 0) throw new YamlSyntaxException(entry.Number);
                int next = 0;
                var map = ReadMapping(entry.Lines, ref next, entry.Lines[0].Indent, 0);
                if (next != entry.Lines.Count) throw new YamlSyntaxException(entry.Lines[next].Number);
                var node = MapOutbound(map);
                string tag = (string)node["tag"];
                string unique = tag;
                int suffix = 2;
                while (!seen.Add(unique)) unique = tag + " [" + (suffix++).ToString(CultureInfo.InvariantCulture) + "]";
                if (unique != tag) batch.DuplicateTags = true;
                node["tag"] = unique;
                batch.Nodes.Add(node);
            }
            catch (YamlSyntaxException ex)
            {
                reasons.Add(UnsupportedSyntax(ex.Line));
            }
            catch (InvalidDataException ex)
            {
                reasons.Add($"第 {entry.Number} 行：{ex.Message}");
            }
        }

        batch.Skipped = reasons.Count;
        if (batch.Nodes.Count == 0)
        {
            var error = new InvalidDataException(NoNodesMessage);
            error.Data["ClashSkipReasons"] = reasons.AsReadOnly();
            throw error;
        }
        if (reasons.Count > 0) SkipReasons.Add(batch, reasons.AsReadOnly());
        return batch;
    }

    internal static IReadOnlyList<string> GetSkipReasons(ImportBatch batch) =>
        SkipReasons.TryGetValue(batch, out var reasons) ? reasons : Array.Empty<string>();

    private readonly record struct YamlLine(int Number, int Indent, string Text, bool HasTab);
    private sealed record ProxyEntry(int Number, List<YamlLine> Lines);
    private sealed class YamlSyntaxException(int line) : Exception
    {
        public int Line { get; } = line;
    }

    private static string UnsupportedSyntax(int line) => $"第 {line} 行使用了不支持的 YAML 语法";

    private static IEnumerable<ProxyEntry> ScanProxies(string text, List<string> reasons)
    {
        using var reader = new StringReader(text);
        bool inProxies = false;
        int? sequenceIndent = null;
        ProxyEntry? current = null;
        int number = 0;
        while (reader.ReadLine() is { } raw)
        {
            if (++number == 1) raw = raw.TrimStart('\uFEFF');
            int indent = 0;
            bool hasTab = false;
            while (indent < raw.Length && raw[indent] is ' ' or '\t')
            {
                hasTab |= raw[indent] == '\t';
                indent++;
            }
            string content = StripComment(raw[indent..]);
            if (content.Length == 0) continue;
            var line = new YamlLine(number, indent, content, hasTab);
            bool newItem = TrySequenceItem(content, out int itemStart);
            if (!inProxies || (indent == 0 && !newItem))
            {
                if (indent != 0) continue;
                if (current != null)
                {
                    yield return current;
                    current = null;
                }
                if (content is "---" or "..." || content.StartsWith("--- ", StringComparison.Ordinal))
                    reasons.Add(UnsupportedSyntax(number));
                else if (TryPair(content, out string key, out string value))
                {
                    if (key == "proxy-providers" || (key == "proxies" && (inProxies || value.Length > 0)))
                        reasons.Add(UnsupportedSyntax(number));
                    else if (key == "proxies")
                    {
                        inProxies = true;
                        continue;
                    }
                }
                else if (inProxies) reasons.Add(UnsupportedSyntax(number));
                if (inProxies) yield break;
                continue;
            }

            if (newItem && (sequenceIndent == null || indent <= sequenceIndent))
            {
                if (current != null) yield return current;
                current = new ProxyEntry(number, new List<YamlLine>());
                if (hasTab || (sequenceIndent != null && indent != sequenceIndent))
                    current.Lines.Add(line with { HasTab = true });
                else if (itemStart < content.Length)
                    current.Lines.Add(new YamlLine(number, indent + itemStart, content[itemStart..], false));
                sequenceIndent ??= indent;
            }
            else if (current != null) current.Lines.Add(line);
            else reasons.Add(UnsupportedSyntax(number));
        }
        if (current != null) yield return current;
    }

    private static Dictionary<string, object> ReadMapping(List<YamlLine> lines, ref int next, int indent, int depth)
    {
        if (depth > 8) throw new YamlSyntaxException(lines[next].Number);
        var map = new Dictionary<string, object>(StringComparer.Ordinal);
        while (next < lines.Count && lines[next].Indent >= indent)
        {
            var line = lines[next++];
            if (line.HasTab || line.Indent != indent || !TryPair(line.Text, out string key, out string raw))
                throw new YamlSyntaxException(line.Number);
            key = ReadScalar(key, line.Number);
            if (key is "" or "<<" || map.ContainsKey(key)) throw new YamlSyntaxException(line.Number);

            if (raw.Length != 0)
            {
                map.Add(key, ReadScalar(raw, line.Number));
                continue;
            }
            if (next < lines.Count)
            {
                int childIndent = lines[next].Indent;
                bool list = TrySequenceItem(lines[next].Text, out _);
                if (childIndent > indent || (childIndent == indent && list))
                {
                    map.Add(key, list ? ReadList(lines, ref next, childIndent) : ReadMapping(lines, ref next, childIndent, depth + 1));
                    continue;
                }
            }
            map.Add(key, "");
        }
        return map;
    }

    private static List<string> ReadList(List<YamlLine> lines, ref int next, int indent)
    {
        var items = new List<string>();
        while (next < lines.Count && lines[next].Indent == indent && TrySequenceItem(lines[next].Text, out int start))
        {
            var line = lines[next++];
            if (line.HasTab || start == line.Text.Length) throw new YamlSyntaxException(line.Number);
            items.Add(ReadScalar(line.Text[start..], line.Number));
        }
        return items;
    }

    private static bool TrySequenceItem(string text, out int start)
    {
        start = 0;
        if (text.Length == 0 || text[0] != '-' || (text.Length > 1 && !char.IsWhiteSpace(text[1]))) return false;
        start = 1;
        while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
        return true;
    }

    private static bool TryPair(string text, out string key, out string value)
    {
        int start = (text.Length > 0 && text[0] is '\'' or '"') ? ClosingQuote(text, 0) + 1 : 0;
        for (int i = start; i < text.Length; i++)
        {
            if (text[i] != ':' || (i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]))) continue;
            key = text[..i].TrimEnd();
            value = text[(i + 1)..].Trim();
            return key.Length > 0;
        }
        key = value = "";
        return false;
    }

    private static string StripComment(string text)
    {
        bool canQuote = true;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '#' && (i == 0 || char.IsWhiteSpace(text[i - 1]))) return text[..i].TrimEnd();
            if (canQuote && ch is '\'' or '"')
            {
                int end = ClosingQuote(text, i);
                if (end < 0) break;
                i = end;
                canQuote = false;
            }
            else if (ch == ':' && (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1]))) canQuote = true;
            else if (!char.IsWhiteSpace(ch) && !(i == 0 && ch == '-' && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1]))) canQuote = false;
        }
        return text.TrimEnd();
    }

    private static int ClosingQuote(string text, int start)
    {
        char quote = text[start];
        for (int i = start + 1; i < text.Length; i++)
        {
            if (quote == '"' && text[i] == '\\') { i++; continue; }
            if (text[i] != quote) continue;
            if (quote == '\'' && i + 1 < text.Length && text[i + 1] == quote) { i++; continue; }
            return i;
        }
        return -1;
    }

    private static string ReadScalar(string text, int line)
    {
        if (text.Length == 0) return "";
        if (text[0] is '\'' or '"')
        {
            if (ClosingQuote(text, 0) != text.Length - 1) throw new YamlSyntaxException(line);
            if (text[0] == '\'') return text[1..^1].Replace("''", "'", StringComparison.Ordinal);
            try { return JsonSerializer.Deserialize<string>(text)!; }
            catch (JsonException) { throw new YamlSyntaxException(line); }
        }
        if (text[0] is '&' or '*' or '[' or '{' or '!' or '|' or '>' || TryPair(text, out _, out _))
            throw new YamlSyntaxException(line);
        return text;
    }

    private static Dictionary<string, object> MapOutbound(Dictionary<string, object> proxy)
    {
        string sourceType = Value(proxy, "type")?.ToLowerInvariant() ?? "";
        string type = sourceType switch
        {
            "ss" => "shadowsocks",
            "socks5" => "socks",
            "vless" or "trojan" or "hysteria2" or "vmess" or "http" or "tuic" or "anytls" => sourceType,
            _ => throw new InvalidDataException($"不支持的协议 {sourceType}")
        };
        string? server = Value(proxy, "server");
        if (string.IsNullOrWhiteSpace(server) || !TryPort(Value(proxy, "port"), out long port))
            throw new InvalidDataException("缺少有效的 server 或 port");

        string network = Value(proxy, "network")?.ToLowerInvariant() ?? "tcp";
        if (network == "xhttp") throw new InvalidDataException("sing-box 不支持 xhttp 传输");
        var node = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["type"] = type,
            ["tag"] = Value(proxy, "name") ?? $"{sourceType}-{server}:{port.ToString(CultureInfo.InvariantCulture)}",
            ["server"] = server,
            ["server_port"] = port
        };

        if (type is "vmess" or "vless" or "tuic") CopyText(proxy, node, "uuid");
        if (type is not ("vmess" or "vless")) CopyText(proxy, node, "password");
        if (type is "socks" or "http") CopyText(proxy, node, "username");
        if (type == "vless") CopyText(proxy, node, "flow");
        if (type == "vmess")
        {
            string? alterId = Value(proxy, "alterId");
            if (!long.TryParse(alterId ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out long id))
                throw new InvalidDataException("alterId 不是有效的整数");
            node["alter_id"] = id;
            node["security"] = Value(proxy, "cipher") ?? "auto";
        }
        if (type == "shadowsocks")
        {
            CopyText(proxy, node, "cipher", "method");
            AddShadowsocksPlugin(proxy, node);
        }
        if (type == "hysteria2")
        {
            if (Value(proxy, "ports") is { } ports) node["server_ports"] = MapPortRanges(ports);
            if (Value(proxy, "obfs")?.Equals("salamander", StringComparison.OrdinalIgnoreCase) == true)
            {
                var obfs = new Dictionary<string, object> { ["type"] = "salamander" };
                CopyText(proxy, obfs, "obfs-password", "password");
                node["obfs"] = obfs;
            }
        }
        if (type is "vmess" or "vless" or "trojan") AddTransport(proxy, node, network);
        AddTls(proxy, node, type);
        return node;
    }

    private static void AddTls(Dictionary<string, object> proxy, Dictionary<string, object> node, string type)
    {
        bool? requested = bool.TryParse(Value(proxy, "tls"), out bool enabled) ? enabled : null;
        var reality = type == "vless" ? Map(proxy, "reality-opts") : null;
        string? realityKey = Value(reality, "public-key");
        bool alwaysTls = type is "hysteria2" or "tuic" or "anytls";
        bool optionalTls = type is "vmess" or "vless" or "trojan" or "http";
        if (!alwaysTls && (!optionalTls || !(requested ?? (type == "trojan" || realityKey != null)))) return;

        var tls = new Dictionary<string, object> { ["enabled"] = true };
        if ((Value(proxy, "servername") ?? Value(proxy, "sni")) is { } serverName) tls["server_name"] = serverName;
        var network = Value(proxy, "network") ?? "tcp";
        if (network is "ws" or "httpupgrade")
            tls["alpn"] = new List<string> { "http/1.1" };
        else if (proxy.TryGetValue("alpn", out var protocols) && protocols is List<string> { Count: > 0 }) tls["alpn"] = protocols;
        if (IsTrue(proxy, "skip-cert-verify")) tls["insecure"] = true;
        // QUIC protocols do not use uTLS; retain fingerprints only for TCP TLS.
        if (Value(proxy, "client-fingerprint") is { } fingerprint && type is not "hysteria2" and not "tuic")
            tls["utls"] = new Dictionary<string, object> { ["enabled"] = true, ["fingerprint"] = fingerprint };
        if (realityKey != null)
        {
            var settings = new Dictionary<string, object> { ["enabled"] = true, ["public_key"] = realityKey };
            CopyText(reality, settings, "short-id", "short_id");
            tls["reality"] = settings;
        }
        node["tls"] = tls;
    }

    private static void AddTransport(Dictionary<string, object> proxy, Dictionary<string, object> node, string network)
    {
        if (network == "tcp") return;
        var opts = Map(proxy, network + "-opts");
        var transport = new Dictionary<string, object>();
        switch (network)
        {
            case "ws":
                transport["type"] = "ws";
                CopyText(opts, transport, "path");
                if (Map(opts, "headers") is { Count: > 0 } headers) transport["headers"] = headers;
                break;
            case "grpc":
                transport["type"] = "grpc";
                CopyText(opts, transport, "grpc-service-name", "service_name");
                break;
            case "h2":
            case "http":
                transport["type"] = "http";
                if (Values(opts, "path")?.FirstOrDefault() is { } path) transport["path"] = path;
                var hosts = Values(opts, "host") ?? Values(Map(opts, "headers"), "Host");
                if (hosts is { Count: > 0 }) transport["host"] = hosts;
                break;
            default:
                throw new InvalidDataException($"不支持的传输 {network}");
        }
        node["transport"] = transport;
    }

    private static void AddShadowsocksPlugin(Dictionary<string, object> proxy, Dictionary<string, object> node)
    {
        string? plugin = Value(proxy, "plugin");
        if (plugin == null) return;
        var opts = Map(proxy, "plugin-opts");
        if (plugin == "v2ray-plugin" && (Value(opts, "mode") ?? "websocket") == "websocket")
        {
            var args = new List<string> { "mode=websocket" };
            if (Value(opts, "host") is { } host) args.Add("host=" + host);
            if (Value(opts, "path") is { } path) args.Add("path=" + path);
            if (IsTrue(opts, "tls")) args.Add("tls");
            node["plugin"] = "v2ray-plugin";
            node["plugin_opts"] = string.Join(";", args);
        }
        else if (plugin == "obfs" && (Value(opts, "mode") ?? "http") == "http")
        {
            node["plugin"] = "obfs-local";
            node["plugin_opts"] = Value(opts, "host") is { } host ? "obfs=http;obfs-host=" + host : "obfs=http";
        }
        else throw new InvalidDataException("不支持的 Shadowsocks 插件或模式");
    }

    private static List<string> MapPortRanges(string ports)
    {
        var ranges = new List<string>();
        foreach (string range in ports.Split(','))
        {
            string[] parts = range.Split('-', 2, StringSplitOptions.TrimEntries);
            if (!TryPort(parts[0], out long start) || !TryPort(parts[^1], out long end) || end < start)
                throw new InvalidDataException("Hysteria2 端口范围无效");
            ranges.Add(FormattableString.Invariant($"{start}:{end}"));
        }
        return ranges;
    }

    private static bool TryPort(string? text, out long port) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= 65535;

    private static Dictionary<string, object>? Map(Dictionary<string, object>? map, string key) =>
        map?.GetValueOrDefault(key) as Dictionary<string, object>;

    private static string? Value(Dictionary<string, object>? map, string key) =>
        map?.GetValueOrDefault(key) is string { Length: > 0 } text ? text : null;

    private static IReadOnlyList<string>? Values(Dictionary<string, object>? map, string key) =>
        map?.GetValueOrDefault(key) switch
        {
            List<string> list => list,
            string { Length: > 0 } text => new[] { text },
            _ => null
        };

    private static void CopyText(Dictionary<string, object>? from, Dictionary<string, object> to, string key, string? field = null)
    {
        if (from?.GetValueOrDefault(key) is string text) to[field ?? key] = text;
    }

    private static bool IsTrue(Dictionary<string, object>? map, string key) =>
        bool.TryParse(Value(map, key), out bool value) && value;
}
