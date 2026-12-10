using System.Net;
using System.Text;
using System.Text.Json;
using NodeManager.Importers;

namespace NodeManager2;

internal sealed record SubscriptionDownloadProgress(string Message);

internal sealed class SubscriptionService
{
    private const int MaxResponseBytes = 20 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(25);
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<ImportBatch> FetchAsync(Uri uri, IProgress<SubscriptionDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            throw new InvalidDataException("订阅地址只允许 HTTP 或 HTTPS。");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        var waitingForHeaders = true;
        try
        {
            progress?.Report(new("正在连接订阅服务器…"));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("NodeManager/2.0");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            waitingForHeaders = false;
            if ((int)response.StatusCode is >= 300 and < 400)
                throw new InvalidDataException("订阅服务器要求跳转。为避免凭据泄漏，暂不自动跟随重定向。");
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length > MaxResponseBytes)
                throw new InvalidDataException("订阅响应超过 20 MB，已取消下载。");

            var expected = response.Content.Headers.ContentLength;
            progress?.Report(new(expected is long expectedBytes ? $"已连接，正在下载 {FormatSize(expectedBytes)}…" : "已连接，正在下载订阅内容…"));
            await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[32 * 1024];
            int read;
            while ((read = await source.ReadAsync(chunk, timeout.Token)) > 0)
            {
                if (buffer.Length + read > MaxResponseBytes)
                    throw new InvalidDataException("订阅响应超过 20 MB，已取消下载。");
                await buffer.WriteAsync(chunk.AsMemory(0, read), timeout.Token);
                progress?.Report(new(expected is long totalBytes
                    ? $"正在下载 {FormatSize(buffer.Length)} / {FormatSize(totalBytes)}…"
                    : $"正在下载 {FormatSize(buffer.Length)}…"));
            }

            var text = Encoding.UTF8.GetString(buffer.ToArray()).TrimStart('\uFEFF', '\r', '\n', ' ', '\t');
            progress?.Report(new("下载完成，正在解析节点…"));
            return await Task.Run(() => ParseResponse(text), timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var phase = waitingForHeaders ? "连接或等待订阅服务器响应" : "下载订阅内容";
            throw new TimeoutException($"{phase}超过 25 秒，已超时。请检查网络或订阅服务器后重试。");
        }
    }

    private static ImportBatch ParseResponse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("订阅响应为空，原节点库保持不变。");
        if (text.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase) || text.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("服务器返回网页而非订阅节点，可能需要登录或订阅已过期。");
        if (System.Text.RegularExpressions.Regex.IsMatch(text, @"(?m)^\s*(proxies|proxy-groups)\s*:"))
        {
            var clash = ClashSubscriptionParser.Parse(text);
            clash.Source = clash.Skipped > 0
                ? $"HTTP 订阅（Clash YAML，跳过 {clash.Skipped} 个节点）"
                : "HTTP 订阅（Clash YAML）";
            return clash;
        }
        var batch = text.StartsWith("{") ? SubscriptionParser.ParseSingBoxText(text, filterGroups: true) : SubscriptionParser.ParseV2RayNText(text);
        batch.Source = text.StartsWith("{") ? "HTTP 订阅（sing-box JSON）" : "HTTP 订阅（分享链接文本）";
        return batch;
    }

    private static string FormatSize(long bytes) => bytes >= 1024 * 1024
        ? $"{bytes / 1024d / 1024d:0.##} MB"
        : $"{bytes / 1024d:0.##} KB";
}
