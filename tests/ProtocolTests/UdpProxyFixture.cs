using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using NodeManager2;

internal sealed class UdpProxyFixture : IAsyncDisposable
{
    private readonly string _runtime = Path.Combine(Path.GetTempPath(), "hy2-fixture-" + Guid.NewGuid().ToString("N"));
    private Process? _process;
    public int Port { get; }
    private readonly string _pem;

    public UdpProxyFixture(X509Certificate2 certificate)
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        Port = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        _pem = certificate.ExportCertificatePem();
        Directory.CreateDirectory(_runtime);
        using var key = certificate.GetRSAPrivateKey() ?? throw new InvalidOperationException("Fixture certificate has no key.");
        File.WriteAllText(Path.Combine(_runtime, "cert.pem"), _pem);
        File.WriteAllText(Path.Combine(_runtime, "key.pem"), key.ExportPkcs8PrivateKeyPem());
    }

    public async Task StartAsync(string home)
    {
        var config = new JsonObject
        {
            ["log"] = new JsonObject { ["level"] = "error" },
            ["inbounds"] = new JsonArray(new JsonObject
            {
                ["type"] = "hysteria2", ["tag"] = "local-hy2", ["listen"] = "127.0.0.1", ["listen_port"] = Port,
                ["users"] = new JsonArray(new JsonObject { ["name"] = "fixture", ["password"] = "fixture-password" }),
                ["tls"] = new JsonObject { ["enabled"] = true, ["certificate_path"] = "cert.pem", ["key_path"] = "key.pem" }
            }),
            ["outbounds"] = new JsonArray(new JsonObject { ["type"] = "direct", ["tag"] = "local-direct" })
        };
        await File.WriteAllTextAsync(Path.Combine(_runtime, "runtime.json"), config.ToJsonString());
        var start = new ProcessStartInfo(Path.Combine(home, "core", "sing-box.exe"))
        {
            WorkingDirectory = _runtime, CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("run"); start.ArgumentList.Add("-c"); start.ArgumentList.Add("runtime.json");
        _process = Process.Start(start) ?? throw new InvalidOperationException("Fixture core did not launch.");
        _process.OutputDataReceived += (_, _) => { };
        _process.ErrorDataReceived += (_, args) => { if (args.Data is not null) Console.Error.WriteLine(args.Data); };
        _process.BeginOutputReadLine(); _process.BeginErrorReadLine();
        await Task.Delay(700);
        if (_process.HasExited) throw new InvalidOperationException("Hysteria2 fixture exited: " + _process.ExitCode);
    }

    public NodeRecord Node(string tag, bool wrongPassword = false) => new()
    {
        Tag = tag, SourceTag = tag, Type = "hysteria2",
        Config = new JsonObject
        {
            ["type"] = "hysteria2", ["tag"] = tag, ["server"] = "127.0.0.1", ["server_port"] = Port,
            ["password"] = wrongPassword ? "wrong-fixture-password" : "fixture-password",
            ["tls"] = new JsonObject { ["enabled"] = true, ["server_name"] = "127.0.0.1", ["certificate"] = new JsonArray(_pem) }
        }
    };

    public async ValueTask DisposeAsync()
    {
        if (_process is not null)
        {
            if (!_process.HasExited) { _process.Kill(true); await _process.WaitForExitAsync(); }
            _process.Dispose();
        }
        if (Directory.Exists(_runtime)) Directory.Delete(_runtime, true);
    }
}
