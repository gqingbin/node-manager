using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NodeManager2;

internal sealed record ActiveConnection(string Network, string Source, string Destination, string Route, long UploadBytes, long DownloadBytes)
{
    public string InboundTag { get; init; } = "";
}

internal sealed class CoreController : IDisposable
{
    private readonly string _home;
    private readonly string _corePath;
    private readonly string _configPath;
    private readonly object _processSync = new();
    private Process? _process;
    private WindowsProcessJob? _job;
    private CancellationTokenSource? _statsCancellation;
    private HttpClient? _apiClient;
    private int _apiPort;
    private string _apiSecret = "";
    private long _downloadTotal;
    private long _uploadTotal;

    public bool IsRunning => _process is { HasExited: false };
    public long RunVersion { get; private set; }
    public event Action<string>? LogLine;
    public event Action<long, long, long, long>? TrafficUpdated;
    public event Action<int>? ConnectionCountUpdated;
    public event Action<IReadOnlyList<ActiveConnection>>? ConnectionsUpdated;

    public CoreController(string home, string userDataDirectory)
    {
        _home = home;
        _corePath = Path.Combine(home, "core", "sing-box.exe");
        Directory.CreateDirectory(userDataDirectory);
        _configPath = Path.Combine(userDataDirectory, "runtime.json");
        try { if (File.Exists(_configPath)) File.Delete(_configPath); } catch { }
    }

    public async Task StartAsync(NodePoolState state, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(_corePath)) throw new FileNotFoundException("便携目录中缺少 core\\sing-box.exe。", _corePath);
        if (IsRunning) return;
        RunVersion++;

        _apiPort = FindFreeLoopbackPort();
        _apiSecret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        _downloadTotal = 0;
        _uploadTotal = 0;
        try
        {
            _job ??= new WindowsProcessJob();
            var config = SingBoxConfigBuilder.Build(state, _apiPort, _apiSecret);
            await File.WriteAllTextAsync(_configPath, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
            await ValidateAsync(cancellationToken);
            var start = new ProcessStartInfo(_corePath)
            {
                WorkingDirectory = _home,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            start.ArgumentList.Add("run");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(_configPath);
            lock (_processSync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _process = new Process { StartInfo = start, EnableRaisingEvents = true };
                _process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) LogLine?.Invoke(e.Data); };
                _process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) LogLine?.Invoke(e.Data); };
                if (!_process.Start()) throw new InvalidOperationException("代理核心启动失败。");
                (_job ?? throw new InvalidOperationException("核心启动已取消。")).Attach(_process);
                _process.BeginOutputReadLine();
                _process.BeginErrorReadLine();
            }
            _apiClient = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{_apiPort}/"),
                Timeout = Timeout.InfiniteTimeSpan
            };
            _apiClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiSecret);
            await WaitForApiAsync(cancellationToken);
            _statsCancellation = new CancellationTokenSource();
            _ = ReadTrafficAsync(_statsCancellation.Token);
            _ = PollConnectionsAsync(_statsCancellation.Token);
            LogLine?.Invoke("代理核心和本机统计接口已启动。");
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public async Task ApplyAsync(NodePoolState state, CancellationToken cancellationToken = default)
    {
        var wasRunning = IsRunning;
        Stop();
        if (wasRunning) await StartAsync(state, cancellationToken);
    }

    public async Task ValidateAsync(CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo(_corePath)
        {
            WorkingDirectory = _home,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        start.ArgumentList.Add("check");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(_configPath);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        cancellationToken.ThrowIfCancellationRequested();
        using var check = Process.Start(start) ?? throw new InvalidOperationException("无法启动 sing-box 配置检查。");
        _job ??= new WindowsProcessJob();
        _job.Attach(check);
        var stdout = ReadBoundedTextAsync(check.StandardOutput, 8192, timeout.Token);
        var stderr = ReadBoundedTextAsync(check.StandardError, 8192, timeout.Token);
        try
        {
            await check.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(stdout, stderr);
            if (check.ExitCode != 0)
                throw new InvalidDataException($"核心配置检查失败（退出码 {check.ExitCode}）：{LogSanitizer.Sanitize((await stderr) + (await stdout))}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("核心配置检查超过 10 秒。");
        }
        finally
        {
            if (!check.HasExited)
            {
                check.Kill(true);
                check.WaitForExit(5000);
            }
            try { await Task.WhenAll(stdout, stderr); } catch (OperationCanceledException) { }
        }
    }

    private static async Task<string> ReadBoundedTextAsync(StreamReader reader, int limit, CancellationToken token)
    {
        var output = new StringBuilder();
        var buffer = new char[2048];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
            if (output.Length < limit) output.Append(buffer, 0, Math.Min(count, limit - output.Length));
        return output.ToString();
    }

    private async Task WaitForApiAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            while (true)
            {
                if (_process!.HasExited)
                    throw new InvalidOperationException("代理核心启动后退出，退出码：" + _process.ExitCode);
                try
                {
                    using var response = await _apiClient!.GetAsync("version", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    if (response.IsSuccessStatusCode) return;
                }
                catch (HttpRequestException) { }
                await Task.Delay(100, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("本机核心接口启动超过 15 秒。");
        }
    }

    internal static void ValidateDelayUrl(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri || url.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(url.Host) || url.UserInfo.Length != 0)
            throw new ArgumentException("延迟测试需要不含用户名密码的绝对 HTTPS URL；当前核心会忽略 HTTP 目标。", nameof(url));
    }

    public async Task<long> TestDelayAsync(string nodeTag, Uri url, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(nodeTag)) throw new ArgumentException("测试节点名称不能为空。", nameof(nodeTag));
        ValidateDelayUrl(url);
        var client = _apiClient ?? throw new InvalidOperationException("代理核心的本机接口尚未启动。");
        const int coreTimeoutMilliseconds = 5000;
        const int maxResponseBytes = 4096;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        var path = $"proxies/{Uri.EscapeDataString(nodeTag)}/delay?url={Uri.EscapeDataString(url.AbsoluteUri)}&timeout={coreTimeoutMilliseconds}";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.Content.Headers.ContentLength is > maxResponseBytes)
                throw new InvalidDataException("本机延迟接口响应过大。");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[maxResponseBytes + 1];
            var count = 0;
            while (count < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(count), timeout.Token);
                if (read == 0) break;
                count += read;
            }
            if (count > maxResponseBytes) throw new InvalidDataException("本机延迟接口响应过大。");
            if (!response.IsSuccessStatusCode)
            {
                var error = LogSanitizer.Sanitize(Encoding.UTF8.GetString(buffer, 0, count));
                if (response.StatusCode is HttpStatusCode.GatewayTimeout or HttpStatusCode.RequestTimeout ||
                    error.Contains("timeout", StringComparison.OrdinalIgnoreCase) || error.Contains("deadline exceeded", StringComparison.OrdinalIgnoreCase))
                    throw new TimeoutException("代理 URL 延迟测试超过 5 秒：" + error);
                throw new InvalidOperationException($"代理 URL 延迟测试失败（本机接口 HTTP {(int)response.StatusCode}）：{error}");
            }
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count));
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("delay", out var delay) || delay.ValueKind != JsonValueKind.Number ||
                !delay.TryGetInt64(out var milliseconds) || milliseconds <= 0 || milliseconds > ushort.MaxValue)
                throw new InvalidDataException("本机延迟接口未返回有效的毫秒值。");
            return milliseconds;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("本机延迟接口未在 7 秒内完成响应。");
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("无法访问本机核心延迟接口。");
        }
        catch (IOException)
        {
            throw new InvalidOperationException("本机核心延迟接口响应中断。");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("本机延迟接口返回了无效 JSON。");
        }
    }

    private static int FindFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task ReadTrafficAsync(CancellationToken cancellationToken)
    {
        try
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "traffic");
            using var response = await _apiClient!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(stream);
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cancellationToken);
                if (line is null) break;
                using var json = JsonDocument.Parse(line);
                var root = json.RootElement;
                var download = ReadCounter(root, "down");
                var upload = ReadCounter(root, "up");
                if (download < 0 || upload < 0) continue;
                _downloadTotal += download;
                _uploadTotal += upload;
                TrafficUpdated?.Invoke(download, upload, _downloadTotal, _uploadTotal);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) { if (!cancellationToken.IsCancellationRequested) LogLine?.Invoke("流量统计暂不可用：" + ex.Message); }
    }

    private async Task PollConnectionsAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var response = await _apiClient!.GetAsync("connections", cancellationToken);
                response.EnsureSuccessStatusCode();
                using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
                var snapshots = ParseConnections(json.RootElement);
                cancellationToken.ThrowIfCancellationRequested();
                ConnectionCountUpdated?.Invoke(snapshots.Count);
                ConnectionsUpdated?.Invoke(snapshots);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception ex) { if (!cancellationToken.IsCancellationRequested) LogLine?.Invoke("连接统计暂不可用：" + ex.Message); }
            try { await Task.Delay(1000, cancellationToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    internal static IReadOnlyList<ActiveConnection> ParseConnections(JsonElement root)
    {
        var snapshots = new List<ActiveConnection>();
        if (!root.TryGetProperty("connections", out var list) || list.ValueKind != JsonValueKind.Array) return snapshots;
        foreach (var item in list.EnumerateArray())
        {
            var metadata = item.TryGetProperty("metadata", out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
            var network = GetString(metadata, "network");
            var source = JoinHostPort(GetString(metadata, "sourceIP"), GetString(metadata, "sourcePort"));
            var destination = JoinHostPort(FirstNonEmpty(GetString(metadata, "host"), GetString(metadata, "destinationIP")), GetString(metadata, "destinationPort"));
            var route = item.TryGetProperty("chains", out var chain) && chain.ValueKind == JsonValueKind.Array
                ? string.Join(" → ", chain.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)))
                : "";
            snapshots.Add(new ActiveConnection(network, source, destination, route, GetLong(item, "upload"), GetLong(item, "download"))
            {
                InboundTag = ParseInboundTag(metadata)
            });
        }
        return snapshots;
    }

    private static string ParseInboundTag(JsonElement metadata)
    {
        var legacyTag = GetString(metadata, "inbound").Trim();
        // sing-box 1.14 reports "<inbound type>/<inbound tag>" in metadata.type.
        var type = GetString(metadata, "type");
        var separator = type.IndexOf('/');
        var tag = separator > 0 ? type[(separator + 1)..].Trim() : "";
        if (tag.Length == 0) return legacyTag;
        return legacyTag.Length == 0 || string.Equals(tag, legacyTag, StringComparison.OrdinalIgnoreCase) ? tag : "";
    }

    private static string GetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.ToString(),
            _ => ""
        };
    }

    private static long GetLong(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var result) ? Math.Max(0, result) : 0;
    }

    private static string JoinHostPort(string host, string port) => string.IsNullOrWhiteSpace(port)
        ? host
        : host.Contains(':') && !host.StartsWith("[", StringComparison.Ordinal) ? $"[{host}]:{port}" : $"{host}:{port}";

    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "";

    private static long ReadCounter(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var value)) return -1;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) ? Math.Max(0, count) : -1;
    }

    public void Stop()
    {
        lock (_processSync) StopLocked();
    }

    private void StopLocked()
    {
        _statsCancellation?.Cancel();
        _statsCancellation?.Dispose();
        _statsCancellation = null;
        _apiClient?.Dispose();
        _apiClient = null;
        _apiSecret = "";
        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited) { _process.Kill(true); _process.WaitForExit(5000); }
            }
            catch { }
            _process.Dispose();
            _process = null;
        }
        _job?.Dispose();
        _job = null;
        try { if (File.Exists(_configPath)) File.Delete(_configPath); } catch { }
        ConnectionCountUpdated?.Invoke(0);
        ConnectionsUpdated?.Invoke(Array.Empty<ActiveConnection>());
    }

    public void Dispose() => Stop();
}
