using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using NodeManager2;

internal sealed class LocalServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentBag<Task> _connections = new();
    private readonly Func<TcpClient, CancellationToken, Task> _handler;
    private readonly Task _loop;
    public int Port { get; }

    public LocalServer(Func<TcpClient, CancellationToken, Task> handler)
    {
        _handler = handler;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _connections.Add(HandleAsync(client));
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) when (_stop.IsCancellationRequested) { }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try { await _handler(client, _stop.Token); }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (SocketException) { }
            catch (AuthenticationException error) { Console.Error.WriteLine("Fixture TLS: " + error); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        await _loop;
        await Task.WhenAll(_connections);
        _stop.Dispose();
    }

    public static async Task<string> ReadHeadersAsync(Stream stream, CancellationToken token)
    {
        var bytes = new List<byte>();
        var buffer = new byte[1];
        while (bytes.Count < 16384)
        {
            if (await stream.ReadAsync(buffer, token) == 0) throw new IOException("Closed fixture connection.");
            bytes.Add(buffer[0]);
            if (bytes.Count >= 4 && bytes.TakeLast(4).SequenceEqual(new byte[] { 13, 10, 13, 10 }))
                return Encoding.ASCII.GetString(bytes.ToArray());
        }
        throw new IOException("Fixture headers too large.");
    }
}

internal sealed class HttpsTarget : IAsyncDisposable
{
    public X509Certificate2 Certificate { get; }
    public ConcurrentQueue<string> Requests { get; } = new();
    private readonly LocalServer _server;
    public Uri Url => new($"https://127.0.0.1:{_server.Port}/generate_204?token=fixture-secret&name=a%2Fb");

    public HttpsTarget()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=ProtocolTests", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign, true));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        Certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
        _server = new LocalServer(async (client, token) =>
        {
            using var tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = Certificate }, token);
            var headers = await LocalServer.ReadHeadersAsync(tls, token);
            Requests.Enqueue(headers.Split("\r\n")[0]);
            if (headers.StartsWith("HEAD /hang", StringComparison.Ordinal))
                await Task.Delay(Timeout.Infinite, token);
            else
            {
                await Task.Delay(180, token);
                await tls.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"), token);
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        Certificate.Dispose();
    }
}

internal sealed class HttpProxyFixture : IAsyncDisposable
{
    private readonly LocalServer _server;
    private int _active;
    private int _maximum;
    public int Port => _server.Port;
    public int MaximumConcurrency => _maximum;
    public ConcurrentQueue<string> Requests { get; } = new();
    public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public HttpProxyFixture(string mode)
    {
        _server = new LocalServer(async (client, token) =>
        {
            var active = Interlocked.Increment(ref _active);
            int previous;
            do { previous = _maximum; } while (active > previous && Interlocked.CompareExchange(ref _maximum, active, previous) != previous);
            try
            {
                var incoming = client.GetStream();
                var headers = await LocalServer.ReadHeadersAsync(incoming, token);
                Requests.Enqueue(headers.Split("\r\n")[0]);
                FirstRequest.TrySetResult();
                if (mode == "hang")
                {
                    // Wait for disconnect so cancelled probe cores do not occupy the fixture.
                    var buffer = new byte[1];
                    while (await incoming.ReadAsync(buffer, token) != 0) { }
                    return;
                }
                await Task.Delay(220, token);
                if (mode == "reject")
                {
                    await incoming.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n"), token);
                    return;
                }
                var destination = headers.Split(' ')[1].Split(':');
                using var upstream = new TcpClient();
                await upstream.ConnectAsync(destination[0], int.Parse(destination[1]), token);
                await incoming.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"), token);
                var outgoing = upstream.GetStream();
                var upload = incoming.CopyToAsync(outgoing, token);
                var download = outgoing.CopyToAsync(incoming, token);
                await Task.WhenAny(upload, download);
                client.Close();
                upstream.Close();
                try { await Task.WhenAll(upload, download); } catch (IOException) { }
            }
            finally { Interlocked.Decrement(ref _active); }
        });
    }

    public NodeRecord Node(string tag) => new()
    {
        Tag = tag, SourceTag = tag, Type = "http", SubscriptionId = "disabled-fixture",
        Config = new JsonObject { ["type"] = "http", ["server"] = "127.0.0.1", ["server_port"] = Port }
    };

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}

internal sealed class OwnedCore : IAsyncDisposable
{
    private readonly string _runtime = Path.Combine(Path.GetTempPath(), "protocol-tests-core-" + Guid.NewGuid().ToString("N"));
    public CoreController Controller { get; }
    private Process? _process;
    public int ProcessId => _process!.Id;

    public OwnedCore(string home) => Controller = new CoreController(home, _runtime);

    public async Task StartAsync(string home, IReadOnlyList<NodeRecord> nodes, string pem)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var testNodes = nodes.Select(node => new NodeRecord { Tag = node.Tag, SourceTag = node.SourceTag, Type = node.Type, Config = node.Config.DeepClone().AsObject() }).ToList();
        var config = SingBoxConfigBuilder.Build(new NodePoolState { Nodes = testNodes }, port, secret);
        config["certificate"] = new JsonObject { ["store"] = "none", ["certificate"] = new JsonArray(pem) };
        await File.WriteAllTextAsync(Path.Combine(_runtime, "runtime.json"), config.ToJsonString());
        var start = new ProcessStartInfo(Path.Combine(home, "core", "sing-box.exe"))
        {
            WorkingDirectory = _runtime, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("run");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(Path.Combine(_runtime, "runtime.json"));
        _process = Process.Start(start) ?? throw new Exception("Fixture core did not start.");
        _process.OutputDataReceived += (_, _) => { };
        _process.ErrorDataReceived += (_, _) => { };
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        SetField(Controller, "_process", _process);
        var api = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(7)
        };
        api.DefaultRequestHeaders.Authorization = new("Bearer", secret);
        SetField(Controller, "_apiClient", api);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            if (_process.HasExited) throw new Exception("Fixture core exited.");
            try
            {
                using var response = await api.GetAsync("version", timeout.Token);
                if (response.IsSuccessStatusCode) break;
            }
            catch (HttpRequestException) { }
            await Task.Delay(100, timeout.Token);
        }
    }

    public static void SetField(object instance, string name, object value) =>
        instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);

    public ValueTask DisposeAsync()
    {
        Controller.Dispose();
        if (Directory.Exists(_runtime)) Directory.Delete(_runtime, true);
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeApiHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
}

internal sealed class StalledStream : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return 0;
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
