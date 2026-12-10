using System.Diagnostics;
using System.Net.Sockets;

namespace NodeManager2;

internal sealed record NodeProbeResult(string NodeTag, string Status, long? Milliseconds, string Detail);

internal sealed class NodeProbeService
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public async Task<NodeProbeResult> ProbeTcpAsync(string nodeTag, string host, int port, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host)) return new(nodeTag, "未测", null, "节点缺少服务器地址");
        if (port is < 1 or > 65535) return new(nodeTag, "未测", null, "节点服务器端口无效");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        using var client = new TcpClient();
        var timer = Stopwatch.StartNew();
        try
        {
            await client.ConnectAsync(host, port, timeout.Token);
            timer.Stop();
            return new(nodeTag, "可达", Math.Max(0, timer.ElapsedMilliseconds), $"TCP直连 {timer.ElapsedMilliseconds} ms");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(nodeTag, "超时", null, "连接节点服务器超过 5 秒；这不是代理协议可用性测试");
        }
        catch (SocketException ex)
        {
            return new(nodeTag, "失败", null, $"{ex.SocketErrorCode}: {ex.Message}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(nodeTag, "失败", null, ex.Message);
        }
    }
}
