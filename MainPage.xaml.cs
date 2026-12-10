using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NodeManager.Importers;

namespace NodeManager2;

public sealed partial class MainPage : Page
{
    private readonly string _home = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    private readonly string _userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NodeManager", "dev-clean");
    private readonly NodePoolStore _store;
    private readonly SubscriptionService _subscriptions = new();
    private readonly CoreController _core;
    private readonly ExitIpService _exitIp = new();
    private readonly ExitIpMonitor _exitIpChecks;
    private readonly Dictionary<string, NodeProbeResult> _nodeProbeResults = new(StringComparer.OrdinalIgnoreCase);
    private Action? _refreshPortChecks;
    private readonly object _logSync = new();
    private readonly CoreLogFormatter _coreLogs = new();
    private readonly System.Collections.ObjectModel.ObservableCollection<ConnectionRow> _connectionRows = new();
    private IReadOnlyList<ActiveConnection> _lastConnections = Array.Empty<ActiveConnection>();
    private Action? _refreshLogPresentation;
    private bool _moduleBusy;
    private bool _coreOperationBusy;
    private const long MaxLogBytes = 5 * 1024 * 1024;
    private readonly string _logPath;
    private readonly Queue<long> _downloadSamples = new();
    private readonly Queue<long> _uploadSamples = new();
    private readonly Queue<DateTimeOffset> _trafficSampleTimes = new();
    private int _statsColumnCount = -1;
    private int _panelsColumnCount = -1;
    private bool _shutdown;

    public MainPage()
    {
        InitializeComponent();
        InitializeUiTransitions();
        ConnectionRows.ItemsSource = _connectionRows;
        _store = new NodePoolStore(_userData);
        _core = new CoreController(_home, _userData);
        _exitIpChecks = new ExitIpMonitor(MeasureExitIpAsync);
        InitializeUiPresentation();
        var logDir = Path.Combine(_userData, "logs");
        Directory.CreateDirectory(logDir);
        _logPath = Path.Combine(logDir, "node-manager.log");
        _coreLogs.SetPorts(_store.State.FixedPorts);
        _core.LogLine += line =>
        {
            AppendLog(_coreLogs.Format(line));
            DispatcherQueue.TryEnqueue(() => ObserveUiCoreState());
        };
        _core.TrafficUpdated += (down, up, totalDown, totalUp) =>
        {
            var version = Volatile.Read(ref _uiCoreDataVersion);
            QueueUiCoreData(version, () => AddTrafficSample(down, up, totalDown, totalUp));
        };
        _core.ConnectionCountUpdated += count =>
        {
            var version = Volatile.Read(ref _uiCoreDataVersion);
            QueueUiCoreData(version, () => ConnectionCountText.Text = count.ToString());
        };
        _core.ConnectionsUpdated += connections =>
        {
            var version = Volatile.Read(ref _uiCoreDataVersion);
            QueueUiCoreData(version, () => UpdateConnections(connections));
        };
        UpdateConnections(Array.Empty<ActiveConnection>());
        UpdateDashboard();
        Unloaded += (_, _) => Shutdown();
    }

    public void Shutdown()
    {
        if (_shutdown) return;
        _shutdown = true;
        _panelTestCancellation?.Cancel();
        _lifetime.Cancel();
        _exitIpChecks.SetRun(0);
        ProxyDelayService.StopOwnedTests();
        AppendLog("Window shutdown requested; stopping proxy core and releasing runtime resources.");
        _core.Dispose();
    }

    private Visibility TrafficHostVisibility(Visibility statusVisibility) =>
        statusVisibility == Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;

    private void AddTrafficSample(long download, long upload, long totalDownload, long totalUpload)
    {
        if (!_core.IsRunning) { ObserveUiCoreState(); return; }
        DownloadRateText.Text = $"{FormatBytes(download)}/s";
        UploadRateText.Text = $"{FormatBytes(upload)}/s";
        TrafficTotalText.Text = $"下载 {FormatBytes(totalDownload)}  ·  上传 {FormatBytes(totalUpload)}";
        TrafficChartStatus.Visibility = Visibility.Collapsed;
        _downloadSamples.Enqueue(download);
        _uploadSamples.Enqueue(upload);
        while (_downloadSamples.Count > 60) _downloadSamples.Dequeue();
        while (_uploadSamples.Count > 60) _uploadSamples.Dequeue();
        _trafficSampleTimes.Enqueue(DateTimeOffset.Now);
        while (_trafficSampleTimes.Count > 60) _trafficSampleTimes.Dequeue();
        RedrawTrafficChart();
    }

    private void TrafficCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RedrawTrafficChart();

    private void RedrawTrafficChart()
    {
        if (TrafficCanvas.ActualWidth <= 1 || TrafficCanvas.ActualHeight <= 1) return;
        var downloadPoints = CreatePoints(_downloadSamples);
        DownloadLine.Data = CreateTrafficPath(downloadPoints);
        UploadLine.Data = CreateTrafficPath(CreatePoints(_uploadSamples));
        DownloadArea.Data = CreateTrafficPath(downloadPoints, fillArea: true);
        var times = _trafficSampleTimes.ToArray();
        TrafficTimeStart.Text = times.Length == 0 ? "—" : times[0].ToString("HH:mm:ss");
        TrafficTimeMiddle.Text = times.Length == 0 ? "—" : times[times.Length / 2].ToString("HH:mm:ss");
        TrafficTimeEnd.Text = times.Length == 0 ? "—" : times[^1].ToString("HH:mm:ss");
    }

    private Microsoft.UI.Xaml.Media.PathGeometry CreateTrafficPath(Microsoft.UI.Xaml.Media.PointCollection points, bool fillArea = false)
    {
        var geometry = new Microsoft.UI.Xaml.Media.PathGeometry();
        if (points.Count == 0) return geometry;
        var figure = new Microsoft.UI.Xaml.Media.PathFigure { StartPoint = points[0], IsClosed = fillArea };
        foreach (var point in points.Skip(1)) figure.Segments.Add(new Microsoft.UI.Xaml.Media.LineSegment { Point = point });
        if (fillArea)
        {
            figure.Segments.Add(new Microsoft.UI.Xaml.Media.LineSegment { Point = new Windows.Foundation.Point(points[^1].X, TrafficCanvas.ActualHeight) });
            figure.Segments.Add(new Microsoft.UI.Xaml.Media.LineSegment { Point = new Windows.Foundation.Point(points[0].X, TrafficCanvas.ActualHeight) });
        }
        geometry.Figures.Add(figure);
        return geometry;
    }

    private Microsoft.UI.Xaml.Media.PointCollection CreatePoints(IEnumerable<long> samples)
    {
        var values = samples.ToArray();
        var points = new Microsoft.UI.Xaml.Media.PointCollection();
        if (values.Length == 0) return points;
        var peak = Math.Max(1, values.Max());
        var width = TrafficCanvas.ActualWidth;
        var height = TrafficCanvas.ActualHeight;
        for (var i = 0; i < values.Length; i++)
        {
            var x = values.Length == 1 ? width : width * i / (values.Length - 1);
            var y = height - 8 - (height - 16) * values[i] / peak;
            points.Add(new Windows.Foundation.Point(x, y));
        }
        return points;
    }

    private void StatsGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var columns = e.NewSize.Width >= 900 ? 4 : e.NewSize.Width >= 500 ? 2 : 1;
        if (columns == _statsColumnCount) return;
        _statsColumnCount = columns;
        ArrangeGrid(StatsGrid, columns);
    }

    private void PanelsGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var columns = e.NewSize.Width >= 900 ? 2 : 1;
        if (columns == _panelsColumnCount) return;
        _panelsColumnCount = columns;
        ArrangeGrid(PanelsGrid, columns, weighted: columns == 2);
    }

    private static void ArrangeGrid(Grid grid, int columns, bool weighted = false)
    {
        var children = grid.Children.ToArray();
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        for (var i = 0; i < columns; i++)
        {
            var width = weighted && i == 0 ? new GridLength(1.8, GridUnitType.Star) : new GridLength(1, GridUnitType.Star);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        }
        var rows = (children.Length + columns - 1) / columns;
        for (var i = 0; i < rows; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var i = 0; i < children.Length; i++)
        {
            if (children[i] is not FrameworkElement element) continue;
            Grid.SetColumn(element, i % columns);
            Grid.SetRow(element, i / columns);
        }
    }

    private void AppendLog(string line)
    {
        var safe = LogSanitizer.Sanitize(line);
        if (safe.Length > 4000) safe = safe[..4000];
        try
        {
            lock (_logSync)
            {
                if (File.Exists(_logPath) && new FileInfo(_logPath).Length > MaxLogBytes)
                {
                    var previous = _logPath + ".1";
                    if (File.Exists(previous)) File.Delete(previous);
                    File.Move(_logPath, previous);
                }
                File.AppendAllText(_logPath, $"{DateTimeOffset.Now:O} {safe}{Environment.NewLine}", new UTF8Encoding(false));
            }
        }
        catch { }
    }

    private void LogException(string context, Exception exception)
    {
        AppendLog($"{context}: {exception.GetType().Name}: {exception.Message}");
        for (var inner = exception.InnerException; inner is not null; inner = inner.InnerException)
            AppendLog($"  Caused by {inner.GetType().Name}: {inner.Message}");
        if (!string.IsNullOrWhiteSpace(exception.StackTrace)) AppendLog(exception.StackTrace);
        AppendLog($"  HRESULT=0x{exception.HResult:X8}");
    }

    private async Task<string> MeasureExitIpAsync(int port, CancellationToken token)
    {
        try
        {
            var address = await _exitIp.GetExitIpAsync(port, token);
            token.ThrowIfCancellationRequested();
            AppendLog($"固定端口 {port} 实测出口 IP：{address}。");
            return address;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            LogException($"固定端口 {port} 检测出口 IP 失败", ex);
            throw;
        }
    }

    private void UpdateConnections(IReadOnlyList<ActiveConnection> connections)
    {
        _lastConnections = connections;
        ObserveUiCoreState();
        _refreshPortChecks?.Invoke();
        ConnectionSummaryText.Text = !_core.IsRunning
            ? UiCoreStateText
            : connections.Count == 0 ? "暂无连接" : $"{connections.Count} 个连接";
        ConnectionRemainderText.Visibility = Visibility.Collapsed;
        if (!_core.IsRunning)
        {
            _connectionRows.Clear();
            ConnectionEmptyState.Visibility = Visibility.Visible;
            return;
        }
        if (connections.Count == 0)
        {
            _connectionRows.Clear();
            ConnectionEmptyState.Visibility = Visibility.Visible;
            return;
        }
        ConnectionEmptyState.Visibility = Visibility.Collapsed;
        var rows = new List<ConnectionRow>();
        var fixedPorts = _store.State.FixedPorts.Where(port => NodePoolStore.IsPortActive(_store.State, port)).ToList();
        foreach (var connection in connections.Take(20))
        {
            var connectionText = $"应用连接：{connection.Network}  {connection.Source} → {connection.Destination}";
            var detail = $"上传 {FormatBytes(connection.UploadBytes)}  ·  下载 {FormatBytes(connection.DownloadBytes)}";
            if (!string.IsNullOrWhiteSpace(connection.Route)) detail += "  ·  出站节点 " + connection.Route;

            var boundPort = ExitIpService.MatchPort(connection, fixedPorts);
            if (boundPort is not null) _ = _exitIpChecks.CheckAsync(boundPort);
            var egress = boundPort is null ? ExitIpService.DescribeUnmatched(connection) : _exitIpChecks.DescribeConnection(boundPort);
            rows.Add(new ConnectionRow(connectionText, detail, egress));
        }
        for (var index = 0; index < rows.Count; index++)
        {
            if (index >= _connectionRows.Count) _connectionRows.Add(rows[index]);
            else if (_connectionRows[index] != rows[index]) _connectionRows[index] = rows[index];
        }
        while (_connectionRows.Count > rows.Count) _connectionRows.RemoveAt(_connectionRows.Count - 1);
        if (connections.Count > 20)
        {
            ConnectionRemainderText.Text = $"另有 {connections.Count - 20} 条连接未显示。";
            ConnectionRemainderText.Visibility = Visibility.Visible;
        }
    }

    private static Microsoft.UI.Xaml.Media.SolidColorBrush Brush(string key) => ThemeBrushes.Get(key);


    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }

    private void RenderPortListeningRows(IReadOnlyCollection<FixedPortRecord> activePorts)
    {
        var ports = _store.State.FixedPorts;
        var empty = ports.Count == 0;
        var scroll = ports.Count > 3;
        PortSummaryText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        PortListeningScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        PortListeningCountText.Visibility = scroll ? Visibility.Visible : Visibility.Collapsed;
        PortListeningCountText.Text = scroll ? $"共 {ports.Count} 个固定出口" : "";
        PortListeningRows.Children.Clear();

        var style = (Style)Application.Current.Resources["NmSmallText"];
        var secondary = Brush("NmTextSecondary");
        TextBlock MakeText(string text) => new() { Text = text, Style = style, Foreground = secondary };
        foreach (var port in ports)
        {
            var row = new Grid { ColumnSpacing = 4, MinHeight = scroll ? 18 : 0 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var node = MakeText(port.NodeTag);
            node.TextTrimming = TextTrimming.CharacterEllipsis;
            node.MaxLines = 1;
            ToolTipService.SetToolTip(node, port.NodeTag);

            var status = MakeText("");
            status.HorizontalAlignment = HorizontalAlignment.Right;
            if (activePorts.Contains(port))
            {
                status.SetBinding(TextBlock.TextProperty, new Microsoft.UI.Xaml.Data.Binding
                {
                    Source = CoreStateText, Path = new PropertyPath(nameof(TextBlock.Text))
                });
                status.SetBinding(TextBlock.ForegroundProperty, new Microsoft.UI.Xaml.Data.Binding
                {
                    Source = CoreStateText, Path = new PropertyPath(nameof(TextBlock.Foreground))
                });
            }
            else
            {
                status.Text = "已暂停";
                status.Foreground = Brush("NmCaution");
            }

            Grid.SetColumn(node, 1);
            Grid.SetColumn(status, 3);
            row.Children.Add(MakeText($"127.0.0.1:{port.Port} ·"));
            row.Children.Add(node);
            row.Children.Add(status);
            PortListeningRows.Children.Add(row);
        }
    }

    private void UpdateDashboard()
    {
        var ports = _store.State.FixedPorts.Where(port => NodePoolStore.IsPortActive(_store.State, port)).ToList();
        NodeCountText.Text = _store.State.Nodes.Count(node => !node.Missing).ToString();
        PortCountText.Text = _store.State.FixedPorts.Count.ToString();
        AvailabilityText.Text = _store.State.Subscriptions.Count.ToString();
        if (!_core.IsRunning) ConnectionCountText.Text = "—";
        ObserveUiCoreState();
        RenderPortListeningRows(ports);
        EventSummaryText.Text = _store.State.Subscriptions.Count == 0
            ? "先添加订阅导入节点，再为节点分配固定出口。"
            : $"订阅源 {_store.State.Subscriptions.Count} 个 · 节点 {_store.State.Nodes.Count} 个 · 启用固定出口 {ports.Count} 个";
        if (!_core.IsRunning)
        {
            TrafficTotalText.Text = UiCoreStateText;
            DownloadRateText.Text = "—";
            UploadRateText.Text = "—";
            _downloadSamples.Clear();
            _uploadSamples.Clear();
            _trafficSampleTimes.Clear();
            DownloadLine.Data = null;
            UploadLine.Data = null;
            DownloadArea.Data = null;
            TrafficTimeStart.Text = TrafficTimeMiddle.Text = TrafficTimeEnd.Text = "—";
            TrafficChartStatus.Text = "启动核心后显示真实流量曲线";
            TrafficChartStatus.Visibility = Visibility.Visible;
        }
        else if (_downloadSamples.Count == 0)
        {
            TrafficChartStatus.Text = "等待代理核心流量数据";
            TrafficChartStatus.Visibility = Visibility.Visible;
        }
        StartButton.Content = _core.IsRunning ? "停止核心" : "启动核心";
    }

    private async void RootNav_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is NavigationViewItem item)
            await OpenModuleAsync(item.Tag?.ToString() ?? "overview");
    }

    private async Task OpenModuleAsync(string tag)
    {
        if (_shutdown || _moduleBusy || (_coreOperationBusy && tag is "ports" or "logs"))
        {
            return;
        }
        _moduleBusy = true;
        try
        {
            switch (tag)
            {
                case "nodes":
                case "subscriptions":
                    RootNav.SelectedItem = RootNav.MenuItems.OfType<NavigationViewItem>().First(item => Equals(item.Tag, tag == "subscriptions" ? "nodes" : tag));
                    ShowSubscriptionPanel();
                    break;
                case "ports": await ShowPortsAsync(); break;
                case "logs": await ShowLogsAsync(); break;
                default:
                    PageTitle.Text = "监控总览";
                    SubscriptionPanel.Visibility = Visibility.Collapsed;
                    OverviewContent.Visibility = Visibility.Visible;
                    UpdateDashboard();
                    break;
            }
        }
        catch (Exception ex)
        {
            LogException($"打开模块失败 ({tag})", ex);
            await ShowDialogAsync("页面操作失败", UiFailure("打开页面", "加载所选模块", ex), "确定");
        }
        finally { _moduleBusy = false; }
    }


    private string FormatNodeProbe(string nodeTag)
    {
        if (!_nodeProbeResults.TryGetValue(nodeTag, out var result)) return "未测试";
        return result.Milliseconds is long milliseconds ? milliseconds == 0 ? "<1 ms · HTTPS" : $"{milliseconds} ms · HTTPS" : result.Status;
    }



    private async Task ShowSubscriptionsAsync()
    {
        var name = new TextBox { Header = "订阅源名称（可选）", PlaceholderText = "例如：主要订阅源", MaxLength = 120 };
        var url = new TextBox { Header = "订阅地址", PlaceholderText = "https://…" };
        var validation = new TextBlock { Foreground = Brush("NmCritical"), TextWrapping = TextWrapping.Wrap };
        var addressHelp = new TextBlock { Text = "HTTP 是网页请求，HTTPS 是加密网页请求。", TextWrapping = TextWrapping.Wrap };
        var stack = new StackPanel { Spacing = 10, Children = { name, url, addressHelp, validation } };
        var dialog = new ContentDialog { Title = "添加订阅", Content = stack, PrimaryButtonText = "添加订阅", CloseButtonText = "取消", XamlRoot = XamlRoot };
        Uri? uri = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (!Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out uri) || uri.Scheme is not ("http" or "https"))
            {
                validation.Text = "无法添加订阅：地址格式不正确。请使用以 http:// 或 https:// 开头的地址。";
                args.Cancel = true;
            }
            else if (_store.State.Subscriptions.Any(source => source.Url == uri.AbsoluteUri))
            {
                validation.Text = "无法添加订阅：该地址已存在。请在对应订阅源中更新订阅。";
                args.Cancel = true;
            }
        };
        if (await ShowContentDialogAsync(dialog) == ContentDialogResult.Primary && uri is not null && !_shutdown)
            await ImportSubscriptionAsync(name.Text.Trim(), uri);
    }

    private async Task<bool> ImportSubscriptionAsync(string displayName, Uri uri)
    {
        var record = _store.GetOrAddSubscription(displayName, uri);
        var id = record.Id;
        while (!_shutdown)
        {
            ImportBatch batch;
            try
            {
                AppendLog($"获取订阅：{record.Name} ({uri.Host})");
                var fetched = await FetchWithProgressDialogAsync(uri);
                if (fetched is null || _shutdown) return false;
                batch = fetched;
                if (batch.Nodes.Count == 0)
                    throw new InvalidDataException($"已下载 {batch.Source}，但没有可导入节点；跳过 {batch.Skipped} 项。现有节点及绑定保持不变。");
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return false; }
            catch (Exception ex)
            {
                record = _store.State.Subscriptions.First(source => source.Id == id);
                record.LastError = LogSanitizer.Sanitize(ex.Message);
                _store.Save();
                LogException("订阅获取或解析失败", ex);
                if (_shutdown || !await ShowRetryDialogAsync(record.Name, record.LastError)) return false;
                continue;
            }
            (int Added, int Updated) result;
            try { result = _store.Merge(batch, id, DateTimeOffset.Now); }
            catch (Exception ex)
            {
                LogException("订阅节点写入失败", ex);
                if (!_shutdown) await ShowDialogAsync("订阅导入失败", UiFailure("导入订阅", "保存订阅源节点", ex) + "\n原有节点库和固定绑定保持不变。", "确定");
                return false;
            }
            foreach (var node in _store.State.Nodes.Where(node => node.SubscriptionId == id)) _nodeProbeResults.Remove(node.Tag);
            try { await ApplyPoolChangeAsync(); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return true; }
            catch (Exception ex)
            {
                LogException("订阅已保存，但核心应用失败", ex);
                UpdateDashboard();
                if (!_shutdown) await ShowDialogAsync("订阅已保存，代理核心未能启动", "节点库已更新，固定出口绑定保留。\n" + UiFailure("启动核心", "应用已保存的订阅配置", ex), "确定");
                return true;
            }
            AppendLog($"订阅已更新：新增 {result.Added}，更新 {result.Updated}，跳过 {batch.Skipped}；固定绑定保留。");
            if (!_shutdown) await ShowDialogAsync("订阅更新完成", $"新增 {result.Added} 个节点，更新 {result.Updated} 个，跳过 {batch.Skipped} 项。订阅中未返回或当前不支持的节点暂停服务，固定绑定保留。", "确定");
            return true;
        }
        return false;
    }

    private async Task<ImportBatch?> FetchWithProgressDialogAsync(Uri uri)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var status = new TextBlock { Text = "准备连接订阅服务器…", TextWrapping = TextWrapping.Wrap, MaxWidth = 420 };
        var body = new StackPanel { Spacing = 14, MinWidth = 360 };
        body.Children.Add(new ProgressRing { IsActive = true, Width = 28, Height = 28, HorizontalAlignment = HorizontalAlignment.Left });
        body.Children.Add(status);
        var dialog = new ContentDialog { Title = "正在更新订阅", Content = body, CloseButtonText = "取消下载", XamlRoot = XamlRoot };
        var progress = new Progress<SubscriptionDownloadProgress>(update => status.Text = update.Message);
        var fetchTask = _subscriptions.FetchAsync(uri, progress, cancellation.Token);
        var dialogTask = ShowContentDialogAsync(dialog);
        await Task.WhenAny(fetchTask, dialogTask);
        if (!fetchTask.IsCompleted)
        {
            cancellation.Cancel();
            try { await fetchTask; } catch (OperationCanceledException) { }
            return null;
        }
        dialog.Hide();
        await dialogTask;
        return await fetchTask;
    }

    private async Task<ContentDialogResult> ShowContentDialogAsync(ContentDialog dialog)
    {
        if (_shutdown) return ContentDialogResult.None;
        dialog.RequestedTheme = ActualTheme;
        void FollowDialogTheme(FrameworkElement sender, object args) => dialog.RequestedTheme = ActualTheme;
        ActualThemeChanged += FollowDialogTheme;
        dialog.Closed += (_, _) => ActualThemeChanged -= FollowDialogTheme;
        using var closing = _lifetime.Token.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
        var operation = dialog.ShowAsync();
        return await operation;
    }

    private async Task<bool> ShowRetryDialogAsync(string subscriptionName, string error)
    {
        var dialog = new ContentDialog
        {
            Title = "订阅更新失败",
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = subscriptionName, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                    new TextBlock { Text = UiSubscriptionError(error), TextWrapping = TextWrapping.Wrap, MaxWidth = 480 }
                }
            },
            PrimaryButtonText = "重试",
            CloseButtonText = "关闭",
            XamlRoot = XamlRoot
        };
        return await ShowContentDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private async Task ShowPortsAsync()
    {
        var stack = new StackPanel { Spacing = 10 };
        var name = new TextBox { Header = "固定出口名称", PlaceholderText = "例如：账号 A" };
        var port = new NumberBox { Header = "本机端口", Value = 38081, Minimum = 1024, Maximum = 65535, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        var nodePicker = new ComboBox { Header = "绑定节点（按订阅分组）", MinWidth = 0 };
        void AddNodeGroup(string title, IEnumerable<NodeRecord> nodes)
        {
            var choices = nodes.ToList();
            if (choices.Count == 0) return;
            nodePicker.Items.Add(new ComboBoxItem { Content = title, IsEnabled = false, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            foreach (var node in choices)
                nodePicker.Items.Add(new ComboBoxItem { Content = $"　{node.Tag} · {node.Type.ToUpperInvariant()} · {FormatNodeProbe(node.Tag)}", Tag = node });
        }
        foreach (var source in _store.State.Subscriptions)
            AddNodeGroup(source.Name, _store.State.Nodes.Where(node => node.SubscriptionId == source.Id && NodePoolStore.IsNodeEnabled(_store.State, node)));
        AddNodeGroup("本地导入", _store.State.Nodes.Where(node => node.SubscriptionId.Length == 0 && NodePoolStore.IsNodeEnabled(_store.State, node)));
        var firstNodeChoice = nodePicker.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag is NodeRecord);
        if (firstNodeChoice is not null) nodePicker.SelectedItem = firstNodeChoice;
        var existingPicker = new ComboBox { Header = "已配置固定出口", MinWidth = 0 };
        foreach (var item in _store.State.FixedPorts) existingPicker.Items.Add(new ComboBoxItem { Tag = item });
        if (existingPicker.Items.Count > 0) existingPicker.SelectedIndex = 0;
        var exitIpStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brush("NmTextSecondary") };
        var probeExitButton = new Button { Content = "测试出口 IP", Background = Brush("NmControlBg"), Foreground = Brush("NmTextPrimary"), Padding = new Thickness(12, 8, 12, 8), HorizontalAlignment = HorizontalAlignment.Left };
        var manualCheck = false;
        void RefreshChecks()
        {
            foreach (ComboBoxItem option in existingPicker.Items)
            {
                var binding = (FixedPortRecord)option.Tag;
                var active = NodePoolStore.IsPortActive(_store.State, binding);
                var status = !active ? "已暂停，绑定保留" : _core.IsRunning ? "运行中" : UiCoreStateText;
                var ip = active && _core.IsRunning ? _exitIpChecks.DescribeIp(binding) : "出口 IP 未实测";
                var text = $"127.0.0.1:{binding.Port} → {binding.NodeTag} · {status} · {ip}";
                if (!Equals(option.Content, text)) option.Content = text;
            }
            var selected = (existingPicker.SelectedItem as ComboBoxItem)?.Tag as FixedPortRecord;
            var activeSelection = selected is not null && NodePoolStore.IsPortActive(_store.State, selected);
            probeExitButton.IsEnabled = !manualCheck && !_shutdown && _core.IsRunning && activeSelection;
            exitIpStatus.Text = selected is null ? "请选择固定出口。" : !activeSelection ? "固定出口已暂停，绑定保留。"
                : !_core.IsRunning ? "请先启动核心，再测试出口 IP。" : $"端口 {selected.Port} · {_exitIpChecks.DescribeIp(selected)}";
        }
        existingPicker.SelectionChanged += (_, _) => RefreshChecks();
        probeExitButton.Click += async (_, _) =>
        {
            if (manualCheck || _shutdown || !_core.IsRunning || existingPicker.SelectedItem is not ComboBoxItem { Tag: FixedPortRecord selected } || !NodePoolStore.IsPortActive(_store.State, selected)) return;
            manualCheck = true;
            existingPicker.IsEnabled = false;
            try
            {
                var run = _core.RunVersion;
                var check = _exitIpChecks.CheckAsync(selected, refresh: true);
                RefreshChecks();
                await check;
                if (!_shutdown && _core.IsRunning && _core.RunVersion == run) UpdateConnections(_lastConnections);
            }
            catch (OperationCanceledException) { }
            finally
            {
                manualCheck = false;
                if (!_shutdown && _refreshPortChecks == RefreshChecks)
                {
                    existingPicker.IsEnabled = true;
                    RefreshChecks();
                }
            }
        };
        var help = new TextBlock { Text = "连接列表会自动检测出口 IP，也可在这里手动重试。只有经对应固定端口请求检测服务成功，才会显示 IP 和实测时间。", TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["NmSmallText"], Foreground = Brush("NmTextSecondary") };
        stack.Children.Add(name); stack.Children.Add(port); stack.Children.Add(nodePicker);
        stack.Children.Add(existingPicker); stack.Children.Add(probeExitButton); stack.Children.Add(exitIpStatus); stack.Children.Add(help);
        if (existingPicker.Items.Count == 0) stack.Children.Add(new TextBlock { Text = "尚未配置固定出口。", Foreground = Brush("NmTextSecondary") });
        var dialog = new ContentDialog { Title = "固定出口", Content = new ScrollViewer { Content = stack, MaxHeight = 560, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, PrimaryButtonText = "添加出口", SecondaryButtonText = "删除出口", CloseButtonText = "关闭", XamlRoot = XamlRoot };
        _refreshPortChecks = RefreshChecks;
        ContentDialogResult result;
        try
        {
            RefreshChecks();
            result = await ShowContentDialogAsync(dialog);
        }
        finally { _refreshPortChecks = null; }
        try
        {
            if (result == ContentDialogResult.Secondary)
            {
                if (existingPicker.SelectedItem is not ComboBoxItem { Tag: FixedPortRecord selectedPort }) return;
                _store.RemoveFixedPort(selectedPort.Id);
                await ApplyPoolChangeAsync();
                AppendLog($"Removed fixed local port {selectedPort.Port}.");
                return;
            }
            if (result != ContentDialogResult.Primary) return;
            if (nodePicker.SelectedItem is not ComboBoxItem { Tag: NodeRecord selectedNode })
            {
                await ShowDialogAsync("无法添加出口", "无法添加出口：未选择可绑定的节点。请先添加订阅并选择节点。", "确定");
                return;
            }
            var newPort = (int)port.Value;
            var newName = string.IsNullOrWhiteSpace(name.Text) ? "固定出口" : name.Text.Trim();
            _store.AddFixedPort(new FixedPortRecord { Name = newName, Port = newPort, NodeTag = selectedNode.Tag });
            await ApplyPoolChangeAsync();
            AppendLog($"Added fixed local port {newPort} -> {selectedNode.Tag}.");
            await ShowDialogAsync("固定出口已添加", $"127.0.0.1:{newPort} 固定绑定到 {selectedNode.Tag}。", "确定");
        }
        catch (Exception ex)
        {
            LogException("固定出口配置操作失败", ex);
            await ShowDialogAsync("无法修改固定出口", UiFailure("修改固定出口", "应用出口配置", ex), "确定");
        }
    }

    private async Task ShowLogsAsync()
    {
        var logText = new TextBlock { Text = ReadLogText(), FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap, Foreground = Brush("NmTextPrimary") };
        var logScroll = new ScrollViewer { Content = logText, MaxHeight = 560 };
        var emptyState = new EmptyStateView { Glyph = "\uE9D9", Title = "暂无运行日志", Description = "启动代理核心后，这里会实时输出", ActionText = "启动核心" };
        var content = new Grid();
        content.Children.Add(logScroll);
        content.Children.Add(emptyState);
        void RefreshLogPresentation()
        {
            var empty = logText.Text is "暂无日志。" or "当前日志及轮转备份已清空。";
            logScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            emptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            emptyState.IsActionEnabled = !_core.IsRunning && !_coreOperationBusy;
        }
        logText.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => RefreshLogPresentation());
        RefreshLogPresentation();
        var dialog = new ContentDialog
        {
            Title = "运行日志（最近 800 行）",
            Content = content,
            PrimaryButtonText = "清空日志",
            SecondaryButtonText = "刷新日志",
            CloseButtonText = "关闭",
            XamlRoot = XamlRoot
        };
        var startRequested = false;
        emptyState.ActionClick += (_, _) =>
        {
            if (_core.IsRunning || _coreOperationBusy) return;
            startRequested = true;
            dialog.Hide();
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            try { ClearLogFiles(); logText.Text = "当前日志及轮转备份已清空。"; }
            catch (Exception ex) { LogException("清空日志失败", ex); logText.Text = UiFailure("清空日志", "清理日志文件", ex); }
        };
        dialog.SecondaryButtonClick += (_, args) => { args.Cancel = true; logText.Text = ReadLogText(); };
        _refreshLogPresentation = RefreshLogPresentation;
        try { await ShowContentDialogAsync(dialog); }
        finally { _refreshLogPresentation = null; }
        if (startRequested) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!_core.IsRunning && !_coreOperationBusy) StartButton_Click(emptyState, new RoutedEventArgs());
        });
    }

    private string ReadLogText()
    {
        lock (_logSync)
        {
            var previousLog = File.Exists(_logPath + ".1") ? File.ReadLines(_logPath + ".1", Encoding.UTF8) : Enumerable.Empty<string>();
            var currentLog = File.Exists(_logPath) ? File.ReadLines(_logPath, Encoding.UTF8) : Enumerable.Empty<string>();
            var text = string.Join(Environment.NewLine, previousLog.Concat(currentLog).TakeLast(800).Select(LogSanitizer.Sanitize));
            return text.Length == 0 ? "暂无日志。" : text;
        }
    }

    private void ClearLogFiles()
    {
        lock (_logSync)
        {
            File.WriteAllText(_logPath, "", new UTF8Encoding(false));
            var previous = _logPath + ".1";
            if (File.Exists(previous)) File.Delete(previous);
        }
    }

    private async Task ShowDialogAsync(string title, object content, string closeText)
    {
        var dialog = new ContentDialog { Title = title, Content = content, CloseButtonText = closeText, XamlRoot = XamlRoot };
        await ShowContentDialogAsync(dialog);
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_coreOperationBusy || _moduleBusy || _workingSourceId is not null || _shutdown) return;
        _coreOperationBusy = true;
        StartButton.IsEnabled = false;
        try
        {
            _exitIpChecks.SetRun(0);
            if (_core.IsRunning) _core.Stop();
            else
            {
                if (!_store.State.FixedPorts.Any(port => NodePoolStore.IsPortActive(_store.State, port)))
                    throw new InvalidOperationException("没有可启动的固定出口。请新增出口，或启用对应订阅并确认节点未缺失。");
                PrepareCoreLogContext();
                await _core.StartAsync(_store.State, _lifetime.Token);
            }
            UpdateDashboard();
            AppendLog(_core.IsRunning ? "用户启动代理核心。" : "用户停止代理核心。");
        }
        catch (Exception ex)
        {
            LogException("代理核心启动/停止失败", ex);
            await ShowDialogAsync("无法操作代理核心", UiCoreFailure(ex), "确定");
        }
        finally
        {
            _coreOperationBusy = false;
            StartButton.IsEnabled = true;
            UpdateDashboard();
        }
    }

    private async void PortsButton_Click(object sender, RoutedEventArgs e) => await OpenModuleAsync("ports");
    private async void LogsButton_Click(object sender, RoutedEventArgs e) => await OpenModuleAsync("logs");
}
