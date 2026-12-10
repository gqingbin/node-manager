using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using NodeManager.Importers;
using NodeManager2;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

var parsed = SubscriptionParser.ParseV2RayNText("socks://user:pass@127.0.0.1:1080#test-node");
Require(parsed.Nodes.Count == 1 && Convert.ToString(parsed.Nodes[0]["type"]) == "socks", "share-link parsing failed");
var subscriptionPortProbe = new TcpListener(IPAddress.Loopback, 0);
subscriptionPortProbe.Start();
var subscriptionPort = ((IPEndPoint)subscriptionPortProbe.LocalEndpoint).Port;
subscriptionPortProbe.Stop();
using (var httpServer = new HttpListener())
{
    var baseAddress = $"http://127.0.0.1:{subscriptionPort}/";
    httpServer.Prefixes.Add(baseAddress);
    httpServer.Start();
    var responseTask = Task.Run(async () =>
    {
        var context = await httpServer.GetContextAsync();
        var bytes = Encoding.UTF8.GetBytes("socks://user:pass@127.0.0.1:1080#http-node");
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    });
    var progressEvents = new List<string>();
    var subscriptionService = new SubscriptionService();
    var downloaded = await subscriptionService.FetchAsync(new Uri(baseAddress), new InlineProgress<SubscriptionDownloadProgress>(value => progressEvents.Add(value.Message)));
    await responseTask;
    Require(downloaded.Nodes.Count == 1 && progressEvents.Any(value => value.Contains("连接")), "HTTP subscription fetch/progress failed");
}

using (var probeListener = new TcpListener(IPAddress.Loopback, 0))
{
    probeListener.Start();
    var probePort = ((IPEndPoint)probeListener.LocalEndpoint).Port;
    var accepted = probeListener.AcceptTcpClientAsync();
    var probe = await new NodeProbeService().ProbeTcpAsync("local-test", "127.0.0.1", probePort);
    using var acceptedClient = await accepted;
    Require(probe.Status == "可达" && probe.Milliseconds is not null, "TCP node probe failed against local listener");
}

using (var connectionsJson = JsonDocument.Parse("""
    {"connections":[{"metadata":{"inbound":"fixed-port-38081","network":"tcp","sourceIP":"127.0.0.1","sourcePort":55000,"host":"example.test","destinationPort":443},"chains":["node-1","proxy"],"upload":1234,"download":5678}]}
    """))
{
    var rows = CoreController.ParseConnections(connectionsJson.RootElement);
    Require(rows.Count == 1 && rows[0].Source == "127.0.0.1:55000" && rows[0].Destination == "example.test:443" && rows[0].UploadBytes == 1234 && rows[0].Route == "node-1 → proxy" && rows[0].InboundTag == "fixed-port-38081", "connection detail parsing failed");
    var bound = ExitIpService.MatchPort(rows[0], [new FixedPortRecord { Port = 38081, NodeTag = "node-1" }]);
    Require(bound?.Port == 38081, "connection inbound was not matched to its fixed proxy port");
}
await ExitIpTests.RunAsync(Require);
Require(ExitIpService.ValidatePublicIp("8.8.8.8") == "8.8.8.8", "public IPv4 validation failed");
Require(ExitIpService.ValidatePublicIp("2606:4700:4700::1111") == "2606:4700:4700::1111", "public IPv6 validation failed");
var privateIpRejected = false;
try { ExitIpService.ValidatePublicIp("192.168.1.8"); } catch (InvalidDataException) { privateIpRejected = true; }
Require(privateIpRejected, "private address was accepted as public egress IP");
Require(LogSanitizer.Sanitize("\u001b[31m错误\u001b[0m\u0001") == "错误", "ANSI/color control characters were not sanitized");

var formatter = new CoreLogFormatter();
var fixedPorts = new[] { new FixedPortRecord { Port = 38083, NodeTag = "美国圣何塞 [高速专线]" } };
formatter.SetPorts(fixedPorts);
formatter.Format("+0800 2026-12-05 06:52:26 INFO [3363140033 0ms] inbound/mixed[fixed-port-38083]: inbound connection to muse.ai:443");
const string timeoutLine = "+0800 2026-12-05 06:52:26 ERROR [3363140033 5.3s] connection: open connection to muse.ai:443 using outbound/vless[美国圣何塞 [高速专线]]: dial tcp 134.195.101.187:443: i/o timeout";
Require(formatter.Format(timeoutLine).StartsWith("[代理请求超时 · 固定端口 38083 · 节点 美国圣何塞 [高速专线] · 目标 muse.ai:443]"), "Connection timeout missing exact context");
formatter.SetPorts(fixedPorts);
Require(formatter.Format(timeoutLine).StartsWith("[代理请求超时 · 固定端口未匹配 · 目标 muse.ai:443]"), "Old or guessed port shown for unmatched log");
Require(formatter.Format("FATAL decode config: token=example").StartsWith("[核心错误]") && !formatter.Format("FATAL decode config: token=example").Contains("example"), "Config failure classification or redaction failed");
Require(ExitIpService.MatchPort(new ActiveConnection("tcp", "", "muse.ai:443", fixedPorts[0].NodeTag, 0, 0), fixedPorts) is null, "Connection matched by node name without an inbound tag");

var root = Path.Combine(Path.GetTempPath(), "NodeManager2-Smoke-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var store = new NodePoolStore(root);
    var sub1 = new SubscriptionRecord { Id = "sub-one", Name = "first", Url = "https://example.invalid/one" };
    var sub2 = new SubscriptionRecord { Id = "sub-two", Name = "second", Url = "https://example.invalid/two" };
    store.State.Subscriptions.AddRange([sub1, sub2]);
    ImportBatch Batch(string tag, string host) => new()
    {
        Nodes = [new Dictionary<string, object> { ["type"] = "socks", ["tag"] = tag, ["server"] = host, ["server_port"] = 1080 }]
    };
    store.Merge(Batch("same-name", "127.0.0.1"), sub1.Id);
    store.Merge(Batch("same-name", "127.0.0.2"), sub2.Id);
    Require(store.State.Nodes.Count == 2, "same tag from another subscription overwrote a node");
    var firstTag = store.State.Nodes[0].Tag;
    var port = new TcpListener(IPAddress.Loopback, 0);
    port.Start();
    var portNumber = ((IPEndPoint)port.LocalEndpoint).Port;
    port.Stop();
    store.AddFixedPort(new FixedPortRecord { Name = "smoke", Port = portNumber, NodeTag = firstTag });
    store.Merge(Batch("same-name", "127.0.0.3"), sub1.Id);
    Require(store.State.FixedPorts[0].NodeTag == firstTag, "subscription update changed a fixed-port assignment");

    var database = File.ReadAllText(Path.Combine(root, "node-pool.dat"));
    Require(database.StartsWith("NMP2:", StringComparison.Ordinal), "database is not DPAPI protected");
    Require(!database.Contains("127.0.0.3", StringComparison.Ordinal), "database exposed node credentials in plaintext");
    var reloaded = new NodePoolStore(root);
    Require(reloaded.State.Nodes.Count == 2 && reloaded.State.FixedPorts.Single().NodeTag == firstTag, "encrypted state did not round-trip");

    var legacyDir = Path.Combine(root, "legacy", "data");
    var migratedDir = Path.Combine(root, "migrated");
    Directory.CreateDirectory(legacyDir);
    var legacyState = new NodePoolState { Subscriptions = [new SubscriptionRecord { Name = "legacy", Url = "https://example.invalid/token" }] };
    var legacyPath = Path.Combine(legacyDir, "node-pool.json");
    await File.WriteAllTextAsync(legacyPath, System.Text.Json.JsonSerializer.Serialize(legacyState));
    var migrated = new NodePoolStore(migratedDir, legacyDir);
    Require(!File.Exists(legacyPath), "plaintext legacy database was not removed after migration");
    Require(File.ReadAllText(Path.Combine(migratedDir, "node-pool.dat")).StartsWith("NMP2:", StringComparison.Ordinal), "legacy database migration did not encrypt data");

    var deleteStore = new NodePoolStore(Path.Combine(root, "delete-test"));
    var deleteSub = new SubscriptionRecord { Id = "delete-sub", Name = "delete-test", Url = "https://example.invalid/delete" };
    deleteStore.State.Subscriptions.Add(deleteSub);
    deleteStore.Merge(Batch("delete-node", "127.0.0.9"), deleteSub.Id);
    var deletePortProbe = new TcpListener(IPAddress.Loopback, 0);
    deletePortProbe.Start();
    var deletePortNumber = ((IPEndPoint)deletePortProbe.LocalEndpoint).Port;
    deletePortProbe.Stop();
    deleteStore.AddFixedPort(new FixedPortRecord { Name = "bound", Port = deletePortNumber, NodeTag = "delete-node" });
    var deleteBlocked = false;
    try { deleteStore.RemoveSubscription(deleteSub.Id); } catch (InvalidOperationException) { deleteBlocked = true; }
    Require(deleteBlocked && deleteStore.State.Nodes.Count == 1 && deleteStore.State.Subscriptions.Count == 1, "subscription delete should protect nodes bound to a fixed port");
    deleteStore.RemoveFixedPort(deleteStore.State.FixedPorts.Single().Id);
    deleteStore.RemoveSubscription(deleteSub.Id);
    Require(deleteStore.State.Nodes.Count == 0 && deleteStore.State.Subscriptions.Count == 0, "manual subscription delete did not remove its unbound nodes");

    var singleDeleteRoot = Path.Combine(root, "single-delete-test");
    var singleDelete = new NodePoolStore(singleDeleteRoot);
    singleDelete.State.Subscriptions.Add(new SubscriptionRecord { Id = "single-sub", Name = "single" });
    singleDelete.Merge(Batch("keep-before", "127.0.0.1"));
    singleDelete.Merge(Batch("delete-middle", "127.0.0.2"), "single-sub");
    singleDelete.Merge(Batch("keep-after", "127.0.0.3"));
    var originalNodes = singleDelete.State.Nodes.ToArray();
    using (var lockedDatabase = new FileStream(Path.Combine(singleDeleteRoot, "node-pool.dat"), FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        var saveFailed = false;
        try { singleDelete.RemoveNode("delete-middle"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { saveFailed = true; }
        Require(saveFailed && singleDelete.State.Nodes.SequenceEqual(originalNodes), "failed node deletion did not restore original objects and order");
    }
    Require(new NodePoolStore(singleDeleteRoot).State.Nodes.Count == 3, "failed node deletion changed the persisted database");
    singleDelete.AddFixedPort(new FixedPortRecord { Name = "disabled-binding", Port = 38129, NodeTag = "DELETE-MIDDLE", Enabled = false });
    var nodeDeleteBlocked = false;
    try { singleDelete.RemoveNode("delete-middle"); } catch (InvalidOperationException) { nodeDeleteBlocked = true; }
    Require(nodeDeleteBlocked && singleDelete.State.Nodes.SequenceEqual(originalNodes), "node deletion bypassed a disabled case-insensitive binding");
    singleDelete.RemoveFixedPort(singleDelete.State.FixedPorts.Single().Id);
    singleDelete.RemoveNode("DELETE-MIDDLE");
    var singleReloaded = new NodePoolStore(singleDeleteRoot);
    Require(singleReloaded.State.Nodes.Select(node => node.Tag).SequenceEqual(new[] { "keep-before", "keep-after" }) && singleReloaded.State.Subscriptions.Count == 1,
        "single-node deletion did not preserve its subscription, other nodes, order or persistence");
    singleDelete.RemoveNode("does-not-exist");
    singleDelete.RemoveNode("keep-before");
    Require(new NodePoolStore(singleDeleteRoot).State.Nodes.Single().Tag == "keep-after", "local node deletion failed");
    singleDelete.Merge(Batch("delete-middle", "127.0.0.2"), "single-sub");
    Require(singleDelete.State.Nodes.Count == 2, "subscription update did not restore a node still present at its source");

    var apiPortListener = new TcpListener(IPAddress.Loopback, 0);
    apiPortListener.Start();
    var apiPort = ((IPEndPoint)apiPortListener.LocalEndpoint).Port;
    apiPortListener.Stop();
    const string apiSecret = "smoke-test-secret";
    var config = SingBoxConfigBuilder.Build(reloaded.State, apiPort, apiSecret);
    var configPath = Path.Combine(root, "runtime.json");
    await File.WriteAllTextAsync(configPath, config.ToJsonString());
    var core = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "core", "sing-box.exe"));
    if (!File.Exists(core)) core = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "core", "sing-box.exe"));
    Require(File.Exists(core), "sing-box binary not found for smoke test");
    var checkStart = new ProcessStartInfo(core) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
    checkStart.ArgumentList.Add("check"); checkStart.ArgumentList.Add("-c"); checkStart.ArgumentList.Add(configPath);
    using var check = Process.Start(checkStart)!;
    var stdout = await check.StandardOutput.ReadToEndAsync();
    var stderr = await check.StandardError.ReadToEndAsync();
    await check.WaitForExitAsync();
    Require(check.ExitCode == 0, $"sing-box config check failed: {stdout}{stderr}");

    var runStart = new ProcessStartInfo(core) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
    runStart.ArgumentList.Add("run"); runStart.ArgumentList.Add("-c"); runStart.ArgumentList.Add(configPath);
    using var coreProcess = Process.Start(runStart)!;
    coreProcess.OutputDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine(e.Data); };
    coreProcess.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine(e.Data); };
    coreProcess.BeginOutputReadLine(); coreProcess.BeginErrorReadLine();
    try
    {
        using var api = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{apiPort}/"), Timeout = TimeSpan.FromSeconds(2) };
        api.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiSecret);
        HttpResponseMessage? connectionsResponse = null;
        for (var attempt = 0; attempt < 12; attempt++)
        {
            try { connectionsResponse = await api.GetAsync("connections"); if (connectionsResponse.IsSuccessStatusCode) break; }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            if (coreProcess.HasExited) throw new InvalidOperationException($"sing-box exited with code {coreProcess.ExitCode} before its API became ready");
            await Task.Delay(250);
        }
        if (connectionsResponse?.IsSuccessStatusCode != true) throw new InvalidOperationException("sing-box authenticated connections API did not start");
        using (connectionsResponse)
        using (var json = await JsonDocument.ParseAsync(await connectionsResponse.Content.ReadAsStreamAsync()))
            Require(json.RootElement.TryGetProperty("connections", out var connections) && connections.ValueKind == JsonValueKind.Array, "connections API response shape changed");
        using var trafficRequest = new HttpRequestMessage(HttpMethod.Get, "traffic");
        using var trafficTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        using var trafficResponse = await api.SendAsync(trafficRequest, HttpCompletionOption.ResponseHeadersRead, trafficTimeout.Token);
        Require(trafficResponse.IsSuccessStatusCode, "sing-box traffic API did not respond");
        await using var trafficStream = await trafficResponse.Content.ReadAsStreamAsync(trafficTimeout.Token);
        using var trafficReader = new StreamReader(trafficStream);
        var trafficLine = await trafficReader.ReadLineAsync(trafficTimeout.Token);
        Require(trafficLine is not null && JsonDocument.Parse(trafficLine).RootElement.TryGetProperty("down", out _), "traffic API did not provide a down counter");
    }
    finally
    {
        if (!coreProcess.HasExited) { coreProcess.Kill(true); await coreProcess.WaitForExitAsync(); }
    }
    using (var activeCore = new CoreController(Path.GetDirectoryName(Path.GetDirectoryName(core))!, Path.Combine(root, "reload")))
    {
        async Task<bool> ListensAsync()
        {
            using var client = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await client.ConnectAsync(IPAddress.Loopback, portNumber, timeout.Token); return true; }
            catch (SocketException) { return false; }
            catch (OperationCanceledException) { return false; }
        }
        await activeCore.StartAsync(reloaded.State);
        Require(await ListensAsync(), "Original fixed port not listening");
        reloaded.SetSubscriptionEnabled(sub1.Id, false);
        await activeCore.ApplyAsync(reloaded.State);
        Require(!await ListensAsync(), "Disabling subscription left its fixed port listening");
        reloaded.SetSubscriptionEnabled(sub1.Id, true);
        await activeCore.ApplyAsync(reloaded.State);
        Require(await ListensAsync() && reloaded.State.FixedPorts.Single().NodeTag == firstTag, "Re-enabling did not restore the original listener and binding");
    }
    Console.WriteLine("PASS subscription download/progress, fixed-port listener suspend and restore, exact connection/log context, egress-IP validation, guarded deletion, DPAPI persistence and sing-box statistics APIs");
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch { }
}

sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
