namespace NodeManager2;

internal sealed record ExitIpCheck(string? Address, DateTimeOffset CheckedAt);

internal sealed class ExitIpMonitor(Func<int, CancellationToken, Task<string>> probe, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _slots = new(2, 2);
    private readonly Dictionary<(string Id, int Port, string Node), Task<ExitIpCheck>> _checks = [];
    private CancellationTokenSource? _run;
    private long _version;

    public void SetRun(long version)
    {
        if (_version == version) return;
        var previous = _run;
        _version = version;
        _run = version == 0 ? null : new CancellationTokenSource();
        _checks.Clear();
        previous?.Cancel();
        previous?.Dispose();
    }

    private Task<ExitIpCheck>? Recent(FixedPortRecord port)
    {
        if (!_checks.TryGetValue((port.Id, port.Port, port.NodeTag), out var task)) return null;
        if (!task.IsCompleted) return task;
        if (!task.IsCompletedSuccessfully) return null;
        var result = task.Result;
        var lifetime = result.Address is null ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(5);
        return _clock.GetUtcNow() - result.CheckedAt < lifetime ? task : null;
    }

    public Task<ExitIpCheck> CheckAsync(FixedPortRecord port, bool refresh = false)
    {
        // 核心未运行时不再同步抛出：调用方是 fire-and-forget（`_ = _exitIpChecks.CheckAsync(...)`），
        // 同步异常会直接冒到 UI 线程。返回不写入缓存的空结果，DescribeConnection 仍显示「出口 IP 未实测」。
        if (_run is null) return Task.FromResult(new ExitIpCheck(null, default));
        var recent = Recent(port);
        if (recent is not null && (!recent.IsCompleted || !refresh)) return recent;
        return _checks[(port.Id, port.Port, port.NodeTag)] = MeasureAsync(port.Port, _run.Token);
    }

    private async Task<ExitIpCheck> MeasureAsync(int port, CancellationToken token)
    {
        await _slots.WaitAsync(token);
        try
        {
            var address = await probe(port, token);
            token.ThrowIfCancellationRequested();
            return new(address, _clock.GetUtcNow());
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return new(null, _clock.GetUtcNow());
        }
        finally { _slots.Release(); }
    }

    public string DescribeIp(FixedPortRecord port) => Recent(port) switch
    {
        null => "出口 IP 未实测",
        { IsCompleted: false } => "正在经该固定端口实测出口 IP…",
        { Result.Address: { } ip } task => $"出口 IP：{ip}（{task.Result.CheckedAt.ToLocalTime():HH:mm:ss} 实测）",
        _ => "出口 IP 检测失败，可重试"
    };

    public string DescribeConnection(FixedPortRecord port) =>
        $"固定出口：127.0.0.1:{port.Port} → {port.NodeTag}；{DescribeIp(port)}";
}
