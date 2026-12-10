using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using NodeManager2;

internal static class ExitIpProtocolTests
{
    public static async Task RunAsync(string home, string root, X509Certificate2 certificate,
        Func<int, HttpMessageHandler> pinnedHandler, Action<bool, string> require)
    {
        await using var primary = new Origin(certificate);
        await using var backup = new Origin(certificate);
        await using var peer = new Origin(certificate);
        await using var relay = new HttpProxyFixture("relay");
        await using var reject = new HttpProxyFixture("reject");
        var shared = relay.Node("shared-exit-fixture");
        var blocked = reject.Node("blocked-exit-fixture");
        shared.SubscriptionId = blocked.SubscriptionId = ""; // Standalone, enabled fixture nodes.
        var ports = Bindings(shared, shared, blocked);
        var other = ports[0];
        var selected = ports[1]; // Matching the first port with the same outbound must fail.
        using var core = new CoreController(home, Path.Combine(root, "exit-ip-core"));
        var snapshots = Channel.CreateUnbounded<IReadOnlyList<ActiveConnection>>();
        core.ConnectionsUpdated += rows => snapshots.Writer.TryWrite(rows);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        await core.StartAsync(new NodePoolState { Nodes = [shared, blocked], FixedPorts = ports }, token);

        async Task AssertPairAsync(Origin selectedOrigin)
        {
            // Identify each socket by its distinct target, never by the tag under test.
            while (true)
            {
                var rows = await snapshots.Reader.ReadAsync(token);
                var a = rows.SingleOrDefault(c => c.Destination == selectedOrigin.Url.Authority);
                var b = rows.SingleOrDefault(c => c.Destination == peer.Url.Authority);
                if (a is null || b is null) continue;
                foreach (var (row, port) in new[] { (a, selected), (b, other) })
                    require(row.Route == shared.Tag && row.InboundTag == $"fixed-port-{port.Port}" &&
                        ExitIpService.MatchPort(row, ports) == port,
                        $"/connections {row.Destination}: expected fixed-port-{port.Port} via {shared.Tag}, got '{row.InboundTag}' via '{row.Route}'.");
                return;
            }
        }

        Uri[] urls = [primary.Url, backup.Url];
        var service = new ExitIpService(urls, pinnedHandler);
        var measured = service.GetExitIpAsync(selected.Port, token);
        var parallel = new ExitIpService([peer.Url], pinnedHandler).GetExitIpAsync(other.Port, token);
        var firstGet = await primary.NextGetAsync(token);
        var peerGet = await peer.NextGetAsync(token);
        await AssertPairAsync(primary);
        firstGet.SetResult(("503 Service Unavailable", "8.8.8.8"));
        var fallbackGet = await backup.NextGetAsync(token);
        await AssertPairAsync(backup);
        fallbackGet.SetResult(("200 OK", "9.9.9.9"));
        peerGet.SetResult(("200 OK", "1.1.1.1"));
        require(await measured == "9.9.9.9" && await parallel == "1.1.1.1", "Wrong fixture IP after fallback or crossed same-node probes.");
        var wanted = new[] { primary.Connect, backup.Connect, peer.Connect };
        require(Connects(relay).Order().SequenceEqual(wanted.Order()), "The three HTTPS requests did not each traverse the shared HTTP node.");
        Console.WriteLine($"PASS live /connections: primary and backup on fixed-port-{selected.Port}, concurrent peer on fixed-port-{other.Port}, same outbound");

        (int Tunnels, int Primary, int Backup) Observed() => (relay.Requests.Count, primary.Accepts, backup.Accepts);
        var before = Observed();
        var failed = service.GetExitIpAsync(selected.Port, token);
        (await primary.NextGetAsync(token)).SetResult(("502 Bad Gateway", "8.8.8.8"));
        (await backup.NextGetAsync(token)).SetResult(("200 OK", "127.0.0.1"));
        require(await FailsAsync<InvalidOperationException>(failed), "HTTP failure and a non-public reply produced an exit IP.");
        require(Connects(relay).Skip(before.Tunnels).SequenceEqual([primary.Connect, backup.Connect]) &&
            (primary.Accepts, backup.Accepts) == (before.Primary + 1, before.Backup + 1), "Dual failure did not use exactly the expected tunnels and HTTPS connections.");

        before = Observed();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var cancelled = service.GetExitIpAsync(selected.Port, cancel.Token);
        var pending = await primary.NextGetAsync(token); // Cancel an observed in-flight HTTPS GET, not a pre-cancelled task.
        cancel.Cancel();
        require(await FailsAsync<OperationCanceledException>(cancelled), "An in-flight exit check swallowed caller cancellation.");
        pending.SetResult(("200 OK", "8.8.8.8"));
        require(Connects(relay).Skip(before.Tunnels).SequenceEqual([primary.Connect]) &&
            (primary.Accepts, backup.Accepts) == (before.Primary + 1, before.Backup), "Cancellation retried, contacted the backup, or bypassed the fixed port.");

        // Exercise the production handler. An accidental direct retry is visible before TLS;
        // an accidental default-proxy retry hits a process-local trap, not the user's proxy.
        before = Observed();
        await using var trap = new HttpProxyFixture("reject");
        var previousProxy = HttpClient.DefaultProxy;
        try
        {
            HttpClient.DefaultProxy = new WebProxy(new Uri($"http://127.0.0.1:{trap.Port}"), false);
            var denied = new ExitIpService(urls).GetExitIpAsync(ports[2].Port, token);
            require(await FailsAsync<InvalidOperationException>(denied), "Rejected tunnels produced a fictitious exit IP.");
            require(Connects(reject).Distinct().SequenceEqual([primary.Connect, backup.Connect]) && before == Observed() && trap.Requests.IsEmpty,
                "Expected CONNECT to both origins at the rejecting node, no direct TCP accept, and no default-proxy request.");
        }
        finally { HttpClient.DefaultProxy = previousProxy; }
        Console.WriteLine("PASS dual HTTPS failure, in-flight cancellation without fallback, rejected production CONNECTs without direct or default-proxy contact");
    }

    private static string[] Connects(HttpProxyFixture proxy) => proxy.Requests.Select(line => line[..line.LastIndexOf(' ')]).ToArray();

    private static async Task<bool> FailsAsync<T>(Task task) where T : Exception
    {
        try { await task; return false; } catch (T) { return true; }
    }

    private static List<FixedPortRecord> Bindings(params NodeRecord[] nodes)
    {
        var listeners = nodes.Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToArray();
        try
        {
            foreach (var listener in listeners) listener.Start();
            return listeners.Zip(nodes, (listener, node) => new FixedPortRecord { Port = ((IPEndPoint)listener.LocalEndpoint).Port, NodeTag = node.Tag }).ToList();
        }
        finally { foreach (var listener in listeners) listener.Stop(); }
    }

    // The test releases each response after observing the real GET and (where needed) the core poll.
    private sealed class Origin : IAsyncDisposable
    {
        private readonly LocalServer _server;
        private readonly Channel<(string Line, TaskCompletionSource<(string, string)> Reply)> _gets =
            Channel.CreateUnbounded<(string, TaskCompletionSource<(string, string)>)>();
        private int _accepts;
        public int Accepts => Volatile.Read(ref _accepts);
        public Uri Url => new($"https://127.0.0.1:{_server.Port}/exit");
        public string Connect => $"CONNECT {Url.Authority}";

        public Origin(X509Certificate2 certificate) => _server = new LocalServer(async (client, token) =>
        {
            Interlocked.Increment(ref _accepts);
            using var tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
            var headers = await LocalServer.ReadHeadersAsync(tls, token);
            var reply = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _gets.Writer.TryWrite((headers.Split("\r\n")[0], reply));
            var (status, body) = await reply.Task.WaitAsync(token);
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), token);
        });

        public async Task<TaskCompletionSource<(string, string)>> NextGetAsync(CancellationToken token)
        {
            var (line, reply) = await _gets.Reader.ReadAsync(token);
            if (line != "GET /exit HTTP/1.1") throw new InvalidDataException($"Unexpected HTTPS request at {Url.Authority}: {line}");
            return reply;
        }

        public ValueTask DisposeAsync() => _server.DisposeAsync();
    }
}
