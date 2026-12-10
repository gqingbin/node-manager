using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace NodeManager2;

internal sealed class ProxyDelayService
{
    public static Uri DefaultUrl { get; } = new("https://www.gstatic.com/generate_204");
    private static readonly ConcurrentDictionary<CoreController, byte> ActiveCores = new();
    private readonly string _home;
    private readonly Func<int, HttpMessageHandler>? _handlerFactory;
    public event Action<string>? LogLine;

    public ProxyDelayService(string home, Func<int, HttpMessageHandler>? handlerFactory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(home);
        _home = Path.GetFullPath(home);
        _handlerFactory = handlerFactory;
    }

    internal static HttpMessageHandler CreateProxyHandler(int port) => new HttpClientHandler
    {
        UseProxy = true, Proxy = new WebProxy(new Uri($"http://127.0.0.1:{port}"), false), AllowAutoRedirect = false
    };

    internal static void StopOwnedTests()
    {
        foreach (var core in ActiveCores.Keys) core.Stop();
    }

    public Task<IReadOnlyList<NodeProbeResult>> TestAsync(IReadOnlyList<NodeRecord> nodes,
        IProgress<NodeProbeResult>? progress = null, CancellationToken cancellationToken = default) =>
        TestAsync(nodes, DefaultUrl, progress, cancellationToken);

    private const int BatchSize = 32;

    public async Task<IReadOnlyList<NodeProbeResult>> TestAsync(IReadOnlyList<NodeRecord> nodes, Uri url,
        IProgress<NodeProbeResult>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        cancellationToken.ThrowIfCancellationRequested();
        CoreController.ValidateDelayUrl(url);
        var results = new List<NodeProbeResult>(nodes.Count);
        foreach (var batch in nodes.Chunk(BatchSize))
            results.AddRange(await TestBatchAsync(batch, url, progress, cancellationToken));
        return results;
    }

    private async Task<IReadOnlyList<NodeProbeResult>> TestBatchAsync(IReadOnlyList<NodeRecord> nodes, Uri url,
        IProgress<NodeProbeResult>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var runtime = Path.Combine(Path.GetTempPath(), "node-manager-probe-" + Guid.NewGuid().ToString("N"));
        CoreController? core = null;
        var reservations = new List<TcpListener>();
        try
        {
            var state = new NodePoolState
            {
                Nodes = nodes.Select(node => new NodeRecord
                {
                    Tag = node.Tag, SourceTag = node.SourceTag, Type = node.Type,
                    Config = node.Config.DeepClone().AsObject()
                }).ToList()
            };
            foreach (var node in state.Nodes.Where(node => node.Type.Equals("hysteria2", StringComparison.OrdinalIgnoreCase)))
                if (node.Config["tls"] is System.Text.Json.Nodes.JsonObject tls) tls.Remove("utls");
            foreach (var node in state.Nodes)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                reservations.Add(listener);
                state.FixedPorts.Add(new FixedPortRecord { Name = "临时测速", Port = ((IPEndPoint)listener.LocalEndpoint).Port, NodeTag = node.Tag });
            }
            foreach (var reservation in reservations) reservation.Stop();
            core = new CoreController(_home, runtime);
            core.LogLine += line => LogLine?.Invoke("[协议测速核心] " + LogSanitizer.Sanitize(line));
            ActiveCores.TryAdd(core, 0);
            try { await core.StartAsync(state, cancellationToken); }
            catch (OperationCanceledException) { throw; }
            catch (InvalidDataException) when (nodes.Count > 1)
            {
                // A malformed outbound must not suppress tests for all other nodes.
                core.Dispose();
                var isolated = new NodeProbeResult[nodes.Count];
                await Parallel.ForEachAsync(Enumerable.Range(0, nodes.Count), new ParallelOptions
                {
                    MaxDegreeOfParallelism = 1, CancellationToken = cancellationToken
                }, async (index, token) => isolated[index] = (await TestAsync(new[] { nodes[index] }, url, progress, token))[0]);
                return isolated;
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var failures = state.Nodes.Select(node => Failure(node.Tag, ex, "测试核心启动失败")).ToArray();
                foreach (var failure in failures) { cancellationToken.ThrowIfCancellationRequested(); progress?.Report(failure); }
                return failures;
            }
            var results = new NodeProbeResult[state.Nodes.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, state.Nodes.Count), new ParallelOptions
            {
                MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken
            }, async (index, token) =>
            {
                var tag = state.Nodes[index].Tag;
                NodeProbeResult result;
                try
                {
                    var milliseconds = _handlerFactory is null
                        ? await core.TestDelayAsync(tag, url, token)
                        : await MeasureAsync(state.FixedPorts[index].Port, url, token);
                    result = new(tag, "可用", milliseconds,
                        _handlerFactory is null
                            ? $"sing-box 延迟接口返回 {milliseconds} ms（HTTPS 目标；核心握手、协议处理及响应时间）"
                            : $"本地代理 HTTPS 往返 {milliseconds} ms；包含握手及目标响应，不等同于 ICMP ping");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { result = Failure(tag, ex, "代理协议测速失败"); }
                token.ThrowIfCancellationRequested();
                results[index] = result;
                progress?.Report(result);
            });
            cancellationToken.ThrowIfCancellationRequested();
            return results;
        }
        finally
        {
            foreach (var reservation in reservations) reservation.Stop();
            if (core is not null) { ActiveCores.TryRemove(core, out _); core.Dispose(); }
            if (Directory.Exists(runtime)) Directory.Delete(runtime, recursive: true);
        }
    }

    internal async Task<long> MeasureAsync(int port, Uri url, CancellationToken cancellationToken = default)
    {
        CoreController.ValidateDelayUrl(url);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var client = new HttpClient((_handlerFactory ?? CreateProxyHandler)(port)) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        var timer = Stopwatch.StartNew();
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            timer.Stop();
            if (!response.IsSuccessStatusCode) throw new HttpRequestException($"测试目标返回 HTTP {(int)response.StatusCode}，未判定为可用。");
            return timer.ElapsedMilliseconds;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("经所选节点请求测试目标超过 5 秒。");
        }
    }

    private static NodeProbeResult Failure(string tag, Exception error, string phase)
    {
        var details = new List<string>();
        for (Exception? current = error; current is not null && details.Count < 3; current = current.InnerException)
            details.Add(LogSanitizer.Sanitize(current.Message));
        return new(tag, error is TimeoutException ? "超时" : "失败", null, phase + "：" + string.Join(" → ", details));
    }
}
