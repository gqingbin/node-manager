using System.Text.Json;
using NodeManager2;

internal static class ExitIpTests
{
    public static async Task RunAsync(Action<bool, string> require)
    {
        var first = new FixedPortRecord { Port = 38081, NodeTag = "shared" };
        var second = new FixedPortRecord { Port = 38082, NodeTag = "shared" };
        FixedPortRecord[] ports = [first, second];
        using var json = JsonDocument.Parse("""
            {"connections":[
              {"metadata":{"type":"mixed/fixed-port-38082","sourcePort":"38081","host":"fixed-port-38081","destinationPort":"38081"},"chains":["shared"]},
              {"metadata":{"type":"mixed/fixed-port-38081"},"chains":["shared"]},
              {"metadata":{"type":"mixed","inbound":"fixed-port-38082"}},
              {"metadata":{"type":"mixed/unconfigured","sourcePort":"38081"},"chains":["shared"]},
              {"metadata":{"type":"mixed","sourcePort":"38082"},"chains":["fixed-port-38082"]},
              {"metadata":{"type":"mixed/fixed-port-38081","inbound":"fixed-port-38082"}},
              {"metadata":{"type":"mixed/fixed-port-48082"}},{}]}
            """);
        var rows = CoreController.ParseConnections(json.RootElement);
        require(rows.Count == 8 && ExitIpService.MatchPort(rows[0], ports) == second && ExitIpService.MatchPort(rows[1], ports) == first,
            "Production type/tag did not identify distinct ports bound to the same node.");
        require(ExitIpService.MatchPort(rows[2], ports) == second, "Valid legacy inbound was lost.");
        foreach (var i in new[] { 3, 4, 5, 6, 7 })
        {
            require(ExitIpService.MatchPort(rows[i], ports) is null, "A missing, unknown or conflicting inbound was guessed.");
            var message = ExitIpService.DescribeUnmatched(rows[i]);
            require(message.Contains(i is 3 or 6 ? "未匹配" : "未确认") && message.Contains("未实测") && !message.Contains("主代理"),
                "Unmatched connections must not claim a measured IP or a main proxy.");
        }
        require(ExitIpService.MatchPort(rows[0], [first]) is null, "An inactive listener was attributed to the other port.");
        foreach (var invalid in new[] { "192.0.2.7", "198.51.100.4", "203.0.113.8", "2001:db8::1", "3fff::1", "::ffff:10.1.2.3", "fd00::1", "ff02::1", "134744072", "[2606:4700::1]:443", "8.8.8.8\n9.9.9.9" })
        {
            var rejected = false;
            try { ExitIpService.ValidatePublicIp(invalid); } catch (InvalidDataException) { rejected = true; }
            require(rejected, "Accepted invalid egress address: " + invalid);
        }

        var clock = new TestClock();
        var probes = new List<(int Port, TaskCompletionSource<string> Reply, CancellationToken Token)>();
        var monitor = new ExitIpMonitor((port, token) =>
        {
            var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            probes.Add((port, reply, token));
            return reply.Task;
        }, clock);
        monitor.SetRun(1);
        var automatic = monitor.CheckAsync(second);
        var manual = monitor.CheckAsync(second, refresh: true);
        require(ReferenceEquals(automatic, manual) && probes.Count == 1 && probes[0].Port == second.Port && monitor.DescribeConnection(second).Contains("正在"),
            "Automatic and manual checks must share a pending request for the confirmed port.");
        probes[0].Reply.SetResult("9.9.9.9");
        await manual;
        clock.Advance(TimeSpan.FromMinutes(4));
        require(ReferenceEquals(automatic, monitor.CheckAsync(second)) && monitor.DescribeConnection(second).Contains("9.9.9.9") && !monitor.DescribeConnection(first).Contains("9.9.9.9"),
            "Cache escaped its binding or was not reused for five minutes.");
        clock.Advance(TimeSpan.FromMinutes(1));
        var expired = monitor.CheckAsync(second);
        require(probes.Count == 2 && !monitor.DescribeIp(second).Contains("9.9.9.9"), "Expired IP stayed visible during a new check.");
        probes[1].Reply.SetException(new HttpRequestException("fixture failed"));
        require((await expired).Address is null && monitor.DescribeConnection(second).Contains("127.0.0.1:38082 → shared；出口 IP 检测失败") && !monitor.DescribeConnection(second).Contains("9.9.9.9"),
            "Failed probe lost confirmed port/node or retained a stale address.");
        clock.Advance(TimeSpan.FromSeconds(59));
        require(ReferenceEquals(expired, monitor.CheckAsync(second)), "Automatic failure retry was not throttled.");
        var retry = monitor.CheckAsync(second, refresh: true);
        require(probes.Count == 3, "Manual retry could not bypass the automatic retry interval.");
        probes[2].Reply.SetException(new HttpRequestException("fixture failed again"));
        await retry;
        clock.Advance(TimeSpan.FromMinutes(1));
        var retired = monitor.CheckAsync(second);
        require(probes.Count == 4, "Failed automatic check did not retry after the interval.");
        monitor.SetRun(0);
        require(probes[3].Token.IsCancellationRequested && monitor.DescribeIp(second).Contains("未实测"), "Stopping the core did not invalidate its pending/result state.");
        monitor.SetRun(2);
        var current = monitor.CheckAsync(second);
        probes[4].Reply.SetResult("1.1.1.1");
        await current;
        probes[3].Reply.SetResult("8.8.8.8");
        try { await retired; } catch (OperationCanceledException) { }
        require(retired.IsCanceled && monitor.DescribeIp(second).Contains("1.1.1.1") && !monitor.DescribeIp(second).Contains("8.8.8.8"),
            "A retired run overwrote the current result.");
        var rebound = new FixedPortRecord { Id = second.Id, Port = second.Port, NodeTag = "new binding" };
        require(monitor.DescribeIp(rebound).Contains("未实测"), "A changed node reused an old binding's IP.");
        var forced = monitor.CheckAsync(second, refresh: true);
        probes[5].Reply.SetException(new HttpRequestException("manual fixture failure"));
        await forced;
        require(monitor.DescribeConnection(second).Contains("127.0.0.1:38082 → shared；出口 IP 检测失败") && !monitor.DescribeIp(second).Contains("1.1.1.1"),
            "Failed manual check left a previously successful IP visible.");
        monitor.SetRun(0);

        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var bounded = new ExitIpMonitor((_, token) => { Interlocked.Increment(ref started); return release.Task.WaitAsync(token); });
        bounded.SetRun(1);
        var tasks = new[] { bounded.CheckAsync(first), bounded.CheckAsync(second, refresh: true), bounded.CheckAsync(new FixedPortRecord { Port = 38083, NodeTag = "third" }) };
        require(started == 2, "Manual and automatic checks did not share the two-request limit.");
        release.SetResult("1.1.1.1");
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        require(started == 3, "A queued check never ran.");
        bounded.SetRun(0);
        Console.WriteLine("PASS inbound type/legacy/unknown/conflict, shared-node mappings, public-IP validation, manual/auto deduplication and concurrency, expiry, failed attribution, throttled retry, restart isolation");
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}
