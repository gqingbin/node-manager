using System.Text.RegularExpressions;

namespace NodeManager2;

internal sealed class CoreLogFormatter
{
    private readonly object _sync = new();
    private readonly Dictionary<string, int> _connections = new();
    private Dictionary<int, string> _ports = new();
    private static readonly Regex ConnectionId = new(@"\[(\d+)\s+[^\]]*\]", RegexOptions.Compiled);
    private static readonly Regex Inbound = new(@"inbound/[^\[]+\[fixed-port-(\d+)\]", RegexOptions.Compiled);
    private static readonly Regex Target = new(@"\bopen (?:packet )?connection to (?<target>\S+) using outbound/", RegexOptions.Compiled);
    private static readonly Regex ErrorLevel = new(@"\b(?:ERROR|FATAL)\b", RegexOptions.Compiled);

    public void SetPorts(IEnumerable<FixedPortRecord> ports)
    {
        var snapshot = ports.ToDictionary(port => port.Port, port => port.NodeTag);
        lock (_sync) { _ports = snapshot; _connections.Clear(); }
    }

    public string Format(string line)
    {
        line = LogSanitizer.Sanitize(line);
        lock (_sync)
        {
            var id = ConnectionId.Match(line);
            var inbound = Inbound.Match(line);
            var observed = inbound.Success && int.TryParse(inbound.Groups[1].Value, out var port) ? (int?)port : null;
            if (id.Success && observed is int inboundPort && _ports.ContainsKey(inboundPort))
            {
                if (_connections.Count >= 2048) _connections.Clear();
                _connections[id.Groups[1].Value] = inboundPort;
            }
            if (!ErrorLevel.IsMatch(line)) return line;
            if (!line.Contains("connection", StringComparison.OrdinalIgnoreCase)) return "[核心错误] " + line;
            var kind = line.Contains("i/o timeout", StringComparison.OrdinalIgnoreCase) || line.Contains("deadline exceeded", StringComparison.OrdinalIgnoreCase)
                ? "代理请求超时" : "代理请求失败";
            var target = Target.Match(line);
            var destination = target.Success ? " · 目标 " + target.Groups["target"].Value : "";
            if (id.Success && _connections.TryGetValue(id.Groups[1].Value, out var exactPort) && _ports.TryGetValue(exactPort, out var tag))
                return $"[{kind} · 固定端口 {exactPort} · 节点 {tag}{destination}] {line}";
            return $"[{kind} · 固定端口未匹配{destination}] {line}";
        }
    }
}
