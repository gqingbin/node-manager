using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NodeManager.Importers;
using NodeManager2;

var assertions = 0;
void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); assertions++; }
async Task Throws<T>(Func<Task> action, string message) where T : Exception
{
    try { await action(); } catch (T) { assertions++; return; }
    throw new InvalidOperationException(message);
}
var home = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
Require(File.Exists(Path.Combine(home, "core", "sing-box.exe")), "Missing local core.");
var unsupportedRow = new SubscriptionNodeItem(new NodeRecord
{
    Tag = "unsupported-xhttp", Type = "vless", Missing = true,
    Config = new JsonObject { ["type"] = "vless", ["transport"] = new JsonObject { ["type"] = "xhttp" } }
}, "未测试", true, "38081", 0, true, true);
Require(unsupportedRow.LatencyText == "暂不支持" && unsupportedRow.Description.Contains("暂不支持") && !unsupportedRow.CanTest && unsupportedRow.CanDelete,
    "unsupported transport was mislabeled as missing or lost independent delete eligibility");
var notReturnedRow = new SubscriptionNodeItem(new NodeRecord
{
    Tag = "not-returned", Type = "vless", Missing = true, Config = new JsonObject { ["type"] = "vless" }
}, "未测试", true, "", 1, true, true);
Require(notReturnedRow.LatencyText == "订阅未返回" && notReturnedRow.Description.Contains("订阅中未找到"),
    "a node omitted by subscription refresh was mislabeled as unsupported");
Console.WriteLine("PASS node state distinguishes unsupported XHTTP from nodes omitted in subscription refresh");
var existingProbes = Directory.EnumerateDirectories(Path.GetTempPath(), "node-manager-probe-*").ToHashSet(StringComparer.OrdinalIgnoreCase);
var root = Path.Combine(Path.GetTempPath(), "protocol-tests-state-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var store = new NodePoolStore(root);
    var source = store.GetOrAddSubscription("fixture", new Uri("https://example.invalid/sub?token=fake"));
    var other = store.GetOrAddSubscription("other", new Uri("https://example.invalid/other"));
    ImportBatch Batch(params string[] names) => new() { Nodes = names.Select(tag => new Dictionary<string, object>
        { ["tag"] = tag, ["type"] = "socks", ["server"] = "127.0.0.1", ["server_port"] = 1080 }).ToList() };
    store.Merge(Batch("node A", "node B"), source.Id, DateTimeOffset.UtcNow);
    store.Merge(Batch("node A"), other.Id);
    var a = store.State.Nodes.First(node => node.SourceTag == "node A" && node.SubscriptionId == source.Id);
    var b = store.State.Nodes.First(node => node.SourceTag == "node B");
    store.AddFixedPort(new FixedPortRecord { Port = 48181, NodeTag = a.Tag });
    store.AddFixedPort(new FixedPortRecord { Port = 48182, NodeTag = b.Tag });
    var mapping = JsonSerializer.Serialize(store.State.FixedPorts);
    store.ReorderNodes(source.Id, new[] { b.Tag, a.Tag });
    Require(store.State.Nodes.Where(node => node.SubscriptionId == source.Id).OrderBy(node => node.SortOrder).Select(node => node.Tag).SequenceEqual(new[] { b.Tag, a.Tag }),
        "same-subscription node reorder did not persist the requested order");
    Require(JsonSerializer.Serialize(store.State.FixedPorts) == mapping, "node reorder changed fixed port assignments");
    var invalidOrder = false;
    try { store.ReorderNodes(source.Id, new[] { b.Tag }); } catch (InvalidDataException) { invalidOrder = true; }
    Require(invalidOrder, "incomplete subscription reorder was accepted");
    var reorderReload = new NodePoolStore(root);
    Require(reorderReload.State.Nodes.Where(node => node.SubscriptionId == source.Id).OrderBy(node => node.SortOrder).Select(node => node.Tag).SequenceEqual(new[] { b.Tag, a.Tag }),
        "node reorder did not persist across reload");
    store.SetSubscriptionEnabled(source.Id, false);
    Require(!store.State.FixedPorts.Any(port => NodePoolStore.IsPortActive(store.State, port)), "Disabled source still has active ports.");
    Require(SingBoxConfigBuilder.Build(store.State)["inbounds"]!.AsArray().Count == 0, "Disabled ports remain in runtime config.");
    Require(JsonSerializer.Serialize(store.State.FixedPorts) == mapping, "Disabling changed fixed assignments.");
    store.SetSubscriptionEnabled(source.Id, true);
    Require(store.State.FixedPorts.All(port => NodePoolStore.IsPortActive(store.State, port)), "Re-enable did not restore same ports.");
    store.Merge(Batch("node A"), source.Id, DateTimeOffset.UtcNow);
    Require(b.Missing && !NodePoolStore.IsPortActive(store.State, store.State.FixedPorts[1]), "Missing bound node was not suspended.");
    Require(store.State.Nodes.Any(node => node.SubscriptionId == other.Id && !node.Missing), "Updating one source affected another.");
    Require(JsonSerializer.Serialize(store.State.FixedPorts) == mapping, "Missing node changed fixed assignment.");
    var updatedConfig = SingBoxConfigBuilder.Build(store.State);
    Require(updatedConfig["inbounds"]!.AsArray().Count == 1, "Missing node still has a listener.");
    Require(updatedConfig["route"]!["rules"]!.AsArray().Last()!["action"]!.ToString() == "reject", "Unmatched traffic has a direct fallback.");
    var beforeEmpty = JsonSerializer.Serialize(store.State);
    await Throws<InvalidDataException>(() => Task.Run(() => store.Merge(new ImportBatch(), source.Id)), "Empty batch accepted.");
    Require(JsonSerializer.Serialize(store.State) == beforeEmpty, "Empty response changed existing data.");
    store.Merge(Batch("node A", "node B"), source.Id);
    Require(!store.State.Nodes.First(node => node.Tag == b.Tag).Missing && JsonSerializer.Serialize(store.State.FixedPorts) == mapping, "Reappearing node changed its original port.");
    store.EditSubscription(source.Id, "renamed", "https://example.invalid/replacement", "https://example.invalid/check");
    Require(source.Name == "renamed" && JsonSerializer.Serialize(store.State.FixedPorts) == mapping, "Edit changed fixed bindings.");
    await Throws<InvalidDataException>(() => Task.Run(() => store.EditSubscription(source.Id, "renamed", other.Url, source.TestUrl)), "Duplicate URL edit accepted.");
    await Throws<InvalidOperationException>(() => Task.Run(() => store.RemoveSubscription(source.Id)), "Bound source deleted.");
    var reload = new NodePoolStore(root);
    Require(JsonSerializer.Serialize(reload.State.FixedPorts) == mapping && reload.State.Subscriptions.First(record => record.Id == source.Id).Name == "renamed", "Persistent enable/edit/mapping state mismatch.");
    Console.WriteLine("PASS source enable/disable, missing/reappearing nodes, immutable fixed bindings, guarded deletion, empty response, edit and persistence");

    async Task WithApi(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler, Func<CoreController, Task> action)
    {
        using var core = new CoreController(home, Path.Combine(root, Guid.NewGuid().ToString("N")));
        var client = new HttpClient(new FakeApiHandler(handler)) { BaseAddress = new Uri("http://127.0.0.1:12345/"), Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.Authorization = new("Bearer", "test-secret");
        OwnedCore.SetField(core, "_apiClient", client);
        await action(core);
    }
    await WithApi((request, token) =>
    {
        Require(request.Headers.Authorization?.Scheme == "Bearer", "Delay API is not authenticated.");
        var escapedPath = request.RequestUri!.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        Require(escapedPath.Contains(Uri.EscapeDataString("测 试/A?")), "Node tag not escaped in API path.");
        Require(request.RequestUri.Query.Contains("url=" + Uri.EscapeDataString("https://example.invalid/check?a=1&b=2")), "Test URL query not escaped.");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"delay\":185}") });
    }, async core => Require(await core.TestDelayAsync("测 试/A?", new Uri("https://example.invalid/check?a=1&b=2")) == 185, "Real API delay was not used."));
    foreach (var body in new[] { "{}", "{\"delay\":0}", "{\"delay\":-1}", "{\"delay\":999999}", "{\"delay\":\"123\"}", "not-json", new string('x', 4097) })
        await WithApi((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }),
            core => Throws<InvalidDataException>(() => core.TestDelayAsync("fixture", ProxyDelayService.DefaultUrl), "Invalid API delay accepted."));
    await WithApi((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.GatewayTimeout)),
        core => Throws<TimeoutException>(() => core.TestDelayAsync("fixture", ProxyDelayService.DefaultUrl), "API timeout not classified."));
    await WithApi((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)),
        core => Throws<InvalidOperationException>(() => core.TestDelayAsync("fixture", ProxyDelayService.DefaultUrl), "Failed API was accepted."));
    await WithApi((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) }), async core =>
    {
        using var cancel = new CancellationTokenSource(150);
        await Throws<OperationCanceledException>(() => core.TestDelayAsync("fixture", ProxyDelayService.DefaultUrl, cancel.Token), "Delay response cancellation ignored.");
    });
    await WithApi((_, _) => throw new InvalidOperationException("Must not request invalid URL"),
        core => Throws<ArgumentException>(() => core.TestDelayAsync("fixture", new Uri("http://example.invalid")), "HTTP URL was allowed though this core rewrites it."));
    Console.WriteLine("PASS authenticated/escaped delay API, exact returned milliseconds, bounded/malformed response, error/timeout/cancellation handling");

    await using var target = new HttpsTarget();
    await using var proxy = new HttpProxyFixture("relay");
    HttpMessageHandler PinnedHandler(int port) => new HttpClientHandler
    {
        UseProxy = true, Proxy = new WebProxy(new Uri($"http://127.0.0.1:{port}"), false), AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (_, certificate, _, _) => certificate is not null && certificate.RawData.AsSpan().SequenceEqual(target.Certificate.RawData)
    };
    await ExitIpProtocolTests.RunAsync(home, root, target.Certificate, PinnedHandler, Require);
    var pinnedService = new ProxyDelayService(home, PinnedHandler);
    pinnedService.LogLine += Console.WriteLine;
    var httpNode = proxy.Node("HTTP 代理/测?试");
    var httpResults = await pinnedService.TestAsync([httpNode], target.Url);
    Require(httpResults[0].Milliseconds >= 180, "Protocol delay did not include the delayed HTTPS response: " + httpResults[0].Detail);
    Require(proxy.Requests.Any(request => request.StartsWith("CONNECT 127.0.0.1:")), "Delay test did not traverse HTTP proxy protocol.");
    Require(target.Requests.Any(request => request.Contains("token=fixture-secret&name=a%2Fb")), "Encoded target path/query was lost.");
    Console.WriteLine($"PASS actual local mixed -> HTTP CONNECT -> local HTTPS target, delay={httpResults[0].Milliseconds}ms; no system certificate changes");
    await using var hy2 = new UdpProxyFixture(target.Certificate);
    await hy2.StartAsync(home);
    var udpNode = hy2.Node("Hysteria2 UDP fixture");
    udpNode.Config["tls"]!.AsObject()["utls"] = new JsonObject { ["enabled"] = true, ["fingerprint"] = "chrome" };
    var originalUdpConfig = udpNode.Config.ToJsonString();
    var tcpProbe = await new NodeProbeService().ProbeTcpAsync(udpNode.Tag, "127.0.0.1", hy2.Port);
    Require(tcpProbe.Milliseconds is null, "Fixture unexpectedly exposes the UDP server on TCP.");
    var udpResults = await pinnedService.TestAsync([udpNode, hy2.Node("wrong-password", true)], target.Url);
    Require(udpResults[0].Milliseconds >= 180, "Hysteria2 actual protocol request did not reach HTTPS target: " + udpResults[0].Detail);
    Require(udpResults[1].Milliseconds is null, "Wrong Hysteria2 password accepted.");
    Require(udpNode.Config.ToJsonString() == originalUdpConfig, "Legacy Hysteria2 TLS uTLS was modified in the original node record.");
    var timedOut = await pinnedService.TestAsync([udpNode], new Uri(target.Url, "/hang"));
    Require(timedOut[0].Status == "超时" && timedOut[0].Milliseconds is null, "Unresponsive target did not time out.");
    var tlsFailure = await new ProxyDelayService(home).TestAsync([httpNode], target.Url);
    Require(tlsFailure[0].Milliseconds is null, "Production handler bypassed the self-signed certificate.");
    Console.WriteLine($"PASS TCP refused while actual Hysteria2 UDP HTTPS delay succeeds ({udpResults[0].Milliseconds}ms); bad credentials, target timeout and untrusted certificate remain failures");
    await using var rejectProxy = new HttpProxyFixture("reject");
    var progressCount = 0;
    var delayService = new ProxyDelayService(home);
    var failures = await delayService.TestAsync(Enumerable.Range(0, 9).Select(index => rejectProxy.Node("reject-" + index)).ToArray(),
        target.Url, new InlineProgress<NodeProbeResult>(_ => Interlocked.Increment(ref progressCount)));
    Require(failures.Count == 9 && failures.All(result => result.Milliseconds is null), "Rejected protocols got fictitious success delays.");
    Require(progressCount == 9 && rejectProxy.MaximumConcurrency <= 4, "Batch progress or concurrency bound failed.");
    await using var hangProxy = new HttpProxyFixture("hang");
    using (var cancel = new CancellationTokenSource())
    {
        var task = delayService.TestAsync([hangProxy.Node("hang")], target.Url, null, cancel.Token);
        await hangProxy.FirstRequest.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();
        await Throws<OperationCanceledException>(() => task, "Batch cancellation ignored.");
    }
    Require(!Directory.EnumerateDirectories(Path.GetTempPath(), "node-manager-probe-*").Any(directory => !existingProbes.Contains(directory) && File.Exists(Path.Combine(directory, "runtime.json"))), "Cancelled test left plaintext runtime config behind.");
    Console.WriteLine("PASS batch progress/concurrency and cancellation cleanup; all network fixtures are local and use invented credentials");
    Console.WriteLine($"PASS ProtocolTests: {assertions} assertions");
}
catch (Exception error) { Console.Error.WriteLine("FAIL " + error); Environment.ExitCode = 1; }
finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
