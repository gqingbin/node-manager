using System.Net;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace NodeManager2;

// UI-only wording and state observation. Never changes core operations or stored errors.
public sealed partial class MainPage
{
    private enum UiCoreState { NotStarted, Starting, Running, Stopping, Stopped, Abnormal }
    private UiCoreState _uiCoreState = UiCoreState.NotStarted;
    private UiCoreState? _uiCoreOperation;
    private bool _uiCoreWasRunning;
    private bool _uiCoreRestarting;
    private long _uiCoreDataVersion;
    private string _uiSourceAction = "操作订阅";

    private void InitializeUiPresentation()
    {
        StartButton.RegisterPropertyChangedCallback(Control.IsEnabledProperty, (_, _) =>
        {
            if (!StartButton.IsEnabled)
            {
                // Module-level disabling must not be interpreted as a core operation.
                if (_coreOperationBusy)
                {
                    Interlocked.Increment(ref _uiCoreDataVersion);
                    _uiCoreOperation = _core.IsRunning ? UiCoreState.Stopping : UiCoreState.Starting;
                    _uiCoreState = _uiCoreOperation.Value;
                }
            }
            else if (_uiCoreOperation is not null)
            {
                _uiCoreState = _core.IsRunning ? UiCoreState.Running
                    : _uiCoreOperation == UiCoreState.Stopping ? UiCoreState.Stopped : UiCoreState.Abnormal;
                _uiCoreOperation = null;
            }
            ObserveUiCoreState();
        });
    }

    private string UiCoreStateText => _uiCoreState switch
    {
        UiCoreState.Starting => "启动中",
        UiCoreState.Running => "运行中",
        UiCoreState.Stopping => "停止中",
        UiCoreState.Stopped => "已停止",
        UiCoreState.Abnormal => "异常",
        _ => "未启动"
    };

    private string UiCoreAction => _uiCoreOperation == UiCoreState.Stopping ? "停止核心" : "启动核心";

    private void BeginUiCoreRestart()
    {
        Interlocked.Increment(ref _uiCoreDataVersion);
        _uiCoreRestarting = true;
        _uiCoreOperation = UiCoreState.Stopping;
        ObserveUiCoreState();
    }

    private void UiCoreRestartStarting()
    {
        _uiCoreOperation = UiCoreState.Starting;
        ObserveUiCoreState();
    }

    private void EndUiCoreRestart()
    {
        _uiCoreRestarting = false;
        _uiCoreOperation = null;
        _uiCoreState = _core.IsRunning ? UiCoreState.Running : UiCoreState.Abnormal;
        ObserveUiCoreState();
    }

    private string UiCoreFailure(Exception error)
    {
        var action = UiCoreAction;
        _uiCoreOperation = null;
        _uiCoreState = UiCoreState.Abnormal;
        RenderUiCoreState();
        return UiFailure(action, "启动或停止代理核心", error);
    }

    private void ObserveUiCoreState()
    {
        if (_shutdown) return;
        if (_uiCoreOperation is not null && (_coreOperationBusy || _uiCoreRestarting))
            _uiCoreState = _uiCoreOperation.Value;
        else if (_core.IsRunning)
            _uiCoreState = UiCoreState.Running;
        else if (_uiCoreWasRunning && _uiCoreState == UiCoreState.Running)
        {
            Interlocked.Increment(ref _uiCoreDataVersion);
            _uiCoreState = UiCoreState.Abnormal;
        }
        var running = _core.IsRunning;
        _exitIpChecks.SetRun(running ? _core.RunVersion : 0);
        if (_uiCoreWasRunning && !running) _refreshPortChecks?.Invoke();
        _uiCoreWasRunning = running;
        RenderUiCoreState();
    }

    private void RenderUiCoreState()
    {
        CoreStateText.Text = UiCoreStateText;
        var color = _uiCoreState == UiCoreState.Running ? "NmSuccess"
            : _uiCoreState == UiCoreState.Abnormal ? "NmCritical" : "NmCaution";
        CoreStatusDot.Fill = Brush(color);
        CoreStateText.Foreground = Brush(color);
        StartButton.Content = _core.IsRunning ? "停止核心" : "启动核心";
        if (!_core.IsRunning)
        {
            _lastConnections = Array.Empty<ActiveConnection>();
            _connectionRows.Clear();
            ConnectionEmptyState.Visibility = Visibility.Visible;
            ConnectionRemainderText.Visibility = Visibility.Collapsed;
            ConnectionCountText.Text = "—";
            DownloadRateText.Text = UploadRateText.Text = "—";
            _downloadSamples.Clear();
            _uploadSamples.Clear();
            _trafficSampleTimes.Clear();
            DownloadLine.Data = UploadLine.Data = DownloadArea.Data = null;
            TrafficTimeStart.Text = TrafficTimeMiddle.Text = TrafficTimeEnd.Text = "—";
            TrafficChartStatus.Text = "启动核心后显示真实流量曲线";
            TrafficChartStatus.Visibility = Visibility.Visible;
            ConnectionSummaryText.Text = UiCoreStateText;
            TrafficTotalText.Text = UiCoreStateText;
        }
        _refreshLogPresentation?.Invoke();
    }

    private void QueueUiCoreData(long version, Action update)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (version == Volatile.Read(ref _uiCoreDataVersion) && _core.IsRunning && _uiCoreOperation is null)
                update();
        });
    }

    private static string UiSubscriptionError(string error) => UiFailure("更新订阅", "下载或解析订阅源", error);

    private static string UiFailure(string action, string stage, Exception error)
    {
        var known = UiKnownFailure(action, error.Message);
        if (known is not null) return known;
        if (error is UnauthorizedAccessException)
            return $"无法{action}：{stage}时没有访问权限。请检查文件权限后重试。";
        if (error is System.Net.Http.HttpRequestException http && http.StatusCode is HttpStatusCode status)
            return status switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => $"无法{action}：请求被拒绝，未通过访问验证。请检查地址和访问凭据后重试。",
                HttpStatusCode.NotFound => $"无法{action}：请求的地址不存在。请检查地址后重试。",
                _ => $"无法{action}：请求返回失败响应。请查看日志后重试。"
            };
        return UiFailure(action, stage, error.Message);
    }

    private static string UiFailure(string action, string stage, string error) =>
        UiKnownFailure(action, error) ?? $"无法{action}：{stage}时失败。请查看日志后重试。";

    // Only recognized reasons are translated. Unknown messages, names and stack traces
    // never pass through to notices; the original exception still goes to LogException.
    private static string? UiKnownFailure(string action, string error)
    {
        if (error.Contains("固定", StringComparison.Ordinal) &&
            (error.Contains("引用", StringComparison.Ordinal) || error.Contains("绑定", StringComparison.Ordinal)) &&
            (action == "删除订阅" || error.Contains("删除", StringComparison.Ordinal) || error.Contains("移除", StringComparison.Ordinal)))
        {
            var count = Regex.Match(error, @"(?:仍有|有)\s*(?<count>\d+)\s*个节点\s*(?:被\s*固定(?:出口|端口)\s*引用|绑定(?:到)?\s*固定(?:出口|端口))");
            return count.Success
                ? $"无法删除订阅：仍有 {count.Groups["count"].Value} 个节点绑定到固定出口。请先解除绑定。"
                : "无法删除订阅：订阅源中的节点仍被固定出口引用。请先解除绑定。";
        }
        if (error.Contains("配置校验失败", StringComparison.Ordinal) ||
            error.Contains("配置检查失败", StringComparison.Ordinal))
            return $"无法{action}：代理核心配置校验失败。请检查固定出口配置并查看日志后重试。";
        if (Regex.IsMatch(error, @"(?:未找到|找不到|缺少|缺失)[^。；\r\n]{0,20}(?:代理核心|sing-box)|(?:代理核心|sing-box)[^。；\r\n]{0,20}(?:不存在|缺失)"))
            return $"无法{action}：代理核心文件缺失。请完整解压程序后重试。";
        var httpStatus = Regex.Match(error, @"Response status code does not indicate success:\s*(?<status>\d{3})\b");
        if (httpStatus.Success)
            return httpStatus.Groups["status"].Value switch
            {
                "401" or "403" => $"无法{action}：请求被拒绝，未通过访问验证。请检查地址和访问凭据后重试。",
                "404" => $"无法{action}：请求的地址不存在。请检查地址后重试。",
                _ => $"无法{action}：请求返回失败响应。请查看日志后重试。"
            };
        if (Regex.IsMatch(error, @"(?:请求|下载|连接)超时|(?:连接或等待订阅服务器响应|下载订阅内容)超过\s*\d+\s*秒，已超时"))
            return $"无法{action}：请求未在限定时间内完成。请检查地址或稍后重试。";
        if (error.Contains("没有可启动的固定出口", StringComparison.Ordinal))
            return "无法启动核心：没有可启动的固定出口。请添加固定出口，或启用订阅源并确认节点未缺失。";
        if (error.Contains("没有可导入节点", StringComparison.Ordinal))
            return $"无法{action}：下载内容中没有可导入的节点。请检查订阅源内容后重试。";
        if (Regex.IsMatch(error, @"(?:本机)?端口\s*(?:\d+\s*)?已(?:被)?占用"))
        {
            var port = Regex.Match(error, @"(?:本机)?端口\s*(?<port>\d+)\s*已(?:被)?占用");
            var reason = port.Success ? $"本机端口 {port.Groups["port"].Value} 已被占用" : "本机端口已被占用";
            return $"无法{action}：{reason}。请更换端口后重试。";
        }
        if (error.Contains("端口", StringComparison.Ordinal) && error.Contains("重复", StringComparison.Ordinal))
            return $"无法{action}：本机端口重复。请更换端口后重试。";
        if (error.Contains("私网", StringComparison.Ordinal) || error.Contains("非公网 IP", StringComparison.Ordinal))
            return $"无法{action}：检测结果不是公网 IP。请检查固定出口绑定后重试。";
        if (error.Contains("节点不存在", StringComparison.Ordinal) || error.Contains("节点已缺失", StringComparison.Ordinal))
            return $"无法{action}：绑定的节点不存在或已缺失。请更新订阅或重新绑定节点。";
        if (error.Contains("订阅地址", StringComparison.Ordinal) &&
            (error.Contains("无效", StringComparison.Ordinal) || error.Contains("http://", StringComparison.Ordinal)))
            return $"无法{action}：订阅地址格式不正确。请使用以 http:// 或 https:// 开头的地址。";
        if (error.Contains("测速地址", StringComparison.Ordinal) &&
            (error.Contains("无效", StringComparison.Ordinal) || error.Contains("https://", StringComparison.Ordinal)))
            return $"无法{action}：测速地址格式不正确。请使用以 https:// 开头的地址。";
        if (error.Contains("地址", StringComparison.Ordinal) && error.Contains("已存在", StringComparison.Ordinal))
            return $"无法{action}：该订阅地址已存在。请在对应订阅源中更新订阅。";
        if (error.Contains("名称", StringComparison.Ordinal) && error.Contains("不能为空", StringComparison.Ordinal))
            return $"无法{action}：名称不能为空。请填写订阅源名称后重试。";
        return null;
    }
}
