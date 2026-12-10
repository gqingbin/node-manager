using System.Net;
using System.Net.Sockets;

namespace NodeManager2;

internal sealed class ExitIpService
{
    private static readonly Uri[] DefaultCheckUris = [new("https://api.ipify.org"), new("https://checkip.amazonaws.com")];
    private readonly IReadOnlyList<Uri> _checkUris;
    private readonly Func<int, HttpMessageHandler>? _handlerFactory;

    public ExitIpService() : this(DefaultCheckUris) { }

    internal ExitIpService(IReadOnlyList<Uri> checkUris, Func<int, HttpMessageHandler>? handlerFactory = null)
    {
        if (checkUris.Count == 0 || checkUris.Any(uri => !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("出口检测地址必须是 HTTPS。", nameof(checkUris));
        _checkUris = checkUris.ToArray();
        _handlerFactory = handlerFactory;
    }

    public async Task<string> GetExitIpAsync(int localProxyPort, CancellationToken cancellationToken = default)
    {
        if (localProxyPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(localProxyPort));
        var proxy = new WebProxy(new Uri($"http://127.0.0.1:{localProxyPort}")) { BypassProxyOnLocal = false };
        using var handler = _handlerFactory?.Invoke(localProxyPort) ?? new HttpClientHandler { Proxy = proxy, UseProxy = true, AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        Exception? lastError = null;
        foreach (var uri in _checkUris)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            attempt.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, attempt.Token);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(attempt.Token);
                var bytes = new byte[129];
                var count = 0;
                while (count < bytes.Length)
                {
                    var read = await stream.ReadAsync(bytes.AsMemory(count), attempt.Token);
                    if (read == 0) break;
                    count += read;
                }
                if (count > 128) throw new InvalidDataException("出口检测响应超过允许长度。");
                return ValidatePublicIp(System.Text.Encoding.UTF8.GetString(bytes, 0, count));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                lastError = new TimeoutException("经固定端口请求出口检测服务超时。");
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or IOException)
            {
                lastError = ex;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) break;
        }
        throw new InvalidOperationException("经所选固定端口检测出口 IP 未成功；没有回退到系统代理或直连。", lastError);
    }

    private static readonly IPNetwork[] NonPublicV4 = [.. new[] {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
        "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15",
        "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4"
    }.Select(IPNetwork.Parse)];
    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] SpecialV6 = [.. new[] {
        "2001::/23", "2001:db8::/32", "3ffe::/16", "3fff::/20"
    }.Select(IPNetwork.Parse)];

    internal static string ValidatePublicIp(string value)
    {
        var text = value.Trim();
        if (text.StartsWith('[') || text.Contains('%') || !IPAddress.TryParse(text, out var address) ||
            (address.AddressFamily == AddressFamily.InterNetwork && address.ToString() != text))
            throw new InvalidDataException("出口检测服务未返回单个有效 IP。");
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var isPublic = address.AddressFamily == AddressFamily.InterNetwork
            ? !NonPublicV4.Any(range => range.Contains(address))
            : GlobalV6.Contains(address) && !SpecialV6.Any(range => range.Contains(address));
        if (!isPublic) throw new InvalidDataException("出口检测服务返回的不是公网地址。");
        return address.ToString();
    }

    internal static string DescribeUnmatched(ActiveConnection connection) =>
        string.IsNullOrWhiteSpace(connection.InboundTag)
            ? "固定出口未确认：核心未提供明确的入口标签；出口 IP 未实测。"
            : $"固定出口未匹配：核心入口 {connection.InboundTag} 未匹配当前启用的固定出口；出口 IP 未实测。";

    internal static FixedPortRecord? MatchPort(ActiveConnection connection, IReadOnlyList<FixedPortRecord> ports)
    {
        var inbound = connection.InboundTag;
        if (!string.IsNullOrWhiteSpace(inbound))
            return ports.FirstOrDefault(port => string.Equals(inbound, $"fixed-port-{port.Port}", StringComparison.OrdinalIgnoreCase));
        return null;
    }
}
