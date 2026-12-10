using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Collections.ObjectModel;
using System.Text.Json;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

namespace NodeManager2;

public sealed partial class MainPage
{
    private readonly Dictionary<string, SubscriptionNodeItem> _panelRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandedSources = new();
    private readonly Dictionary<string, Button> _sourceTestButtons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ListView> _nodeLists = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _panelTestCancellation;
    private string? _testingSourceId;
    private string? _workingSourceId;
    private long _testGeneration;

    private void ShowSubscriptionPanel()
    {
        OverviewContent.Visibility = Visibility.Collapsed;
        SubscriptionPanel.Visibility = Visibility.Visible;
        PageTitle.Text = "节点池 · 订阅管理";
        RenderSubscriptionGroups();
    }

    private void PanelNotice(string message, bool error = false)
    {
        if (_shutdown) return;
        SubscriptionNotice.Title = error ? "操作失败" : "操作状态";
        SubscriptionNotice.Message = message;
        SubscriptionNotice.Severity = error ? InfoBarSeverity.Error : InfoBarSeverity.Informational;
        SubscriptionNotice.IsOpen = true;
    }

    private Button SourceButton(string label, string color, Func<Task> action)
    {
        var button = new Button { Content = label, Padding = new Thickness(12, 8, 12, 8), Style = (Style)Application.Current.Resources["NmCaptionButton"],
            HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brush("NmControlBg"), Foreground = Brush(color),
            BorderBrush = Brush(color), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6) };
        button.Click += async (_, _) =>
        {
            _uiSourceAction = label;
            try { await action(); }
            catch (OperationCanceledException) { PanelNotice("操作已取消。"); }
            catch (Exception ex) { LogException(label, ex); PanelNotice(UiFailure(label, "处理订阅源", ex), true); }
            finally { _uiSourceAction = "操作订阅"; }
        };
        return button;
    }

    private void RenderSubscriptionGroups()
    {
        if (_shutdown) return;
        SubscriptionGroups.Children.Clear();
        SubscriptionEmptyState.Visibility = Visibility.Collapsed;
        _panelRows.Clear();
        _sourceTestButtons.Clear();
        _nodeLists.Clear();
        if (_store.State.Subscriptions.Count == 0)
        {
            SubscriptionEmptyState.Visibility = Visibility.Visible;
        }
        var canChangeNodes = _workingSourceId is null && _testingSourceId is null && !_coreOperationBusy;
        foreach (var source in _store.State.Subscriptions)
        {
            var nodes = _store.State.Nodes.Select((node, index) => (node, index))
                .Where(item => item.node.SubscriptionId == source.Id)
                .OrderBy(item => item.node.SortOrder ?? item.index).Select(item => item.node).ToList();
            var busy = _workingSourceId == source.Id || _testingSourceId == source.Id;
            var card = new StackPanel { Spacing = 10 };
            var heading = new Grid { ColumnSpacing = 12 };
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            heading.Children.Add(new TextBlock { Text = source.Name, Style = (Style)Application.Current.Resources["NmSectionText"], FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = Brush("NmTextPrimary"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            var toggle = new ToggleSwitch { IsOn = source.Enabled, OnContent = "启用", OffContent = "停用", IsEnabled = !busy };
            Grid.SetColumn(toggle, 1);
            heading.Children.Add(toggle);
            toggle.Toggled += async (_, _) => await RunSourceActionAsync(source.Id, async () =>
            {
                _store.SetSubscriptionEnabled(source.Id, toggle.IsOn);
                await ApplyPoolChangeAsync();
                PanelNotice(source.Enabled ? $"已启用订阅源 {source.Name}，原固定出口绑定保持不变。" : $"已停用订阅源 {source.Name}。关联固定出口停止监听，不会换用其他节点。");
            });
            card.Children.Add(heading);
            var updated = source.LastUpdated?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—";
            var unsupportedCount = nodes.Count(node => node.Missing && IsUnsupportedNode(node));
            var notReturnedCount = nodes.Count(node => node.Missing && !IsUnsupportedNode(node));
            var summary = $"更新时间：{updated}  ·  {nodes.Count(node => !node.Missing)} 个可用节点" +
                (unsupportedCount > 0 ? $"  ·  暂不支持 {unsupportedCount} 个" : "") +
                (notReturnedCount > 0 ? $"  ·  订阅更新未返回 {notReturnedCount} 个" : "");
            card.Children.Add(new TextBlock { Text = summary, Foreground = Brush("NmAccentText"), Style = (Style)Application.Current.Resources["NmCaptionText"], TextWrapping = TextWrapping.Wrap });
            var actions = new Grid { ColumnSpacing = 7, RowSpacing = 7 };
            var updateButton = SourceButton(_workingSourceId == source.Id ? "更新订阅" : "更新订阅", "NmAccentText", () => RunSourceActionAsync(source.Id, () => RefreshPanelSourceAsync(source.Id)));
            var shareButton = SourceButton("分享", "NmSuccess", () => RunSourceActionAsync(source.Id, () => SharePanelSourceAsync(source.Id)));
            var editButton = SourceButton("编辑", "NmAccentText", () => RunSourceActionAsync(source.Id, () => EditPanelSourceAsync(source.Id)));
            var testButton = new Button { Content = "测速", Padding = new Thickness(12, 8, 12, 8), Style = (Style)Application.Current.Resources["NmCaptionButton"],
                HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brush("NmControlBg"), Foreground = Brush("NmCaution"),
                BorderBrush = Brush("NmCaution"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6) };
            testButton.Click += async (_, _) => await TestPanelSourceAsync(source.Id);
            _sourceTestButtons[source.Id] = testButton;
            ToolTipService.SetToolTip(testButton, "依次测试此订阅源中的可用节点；再点一次可停止。");
            var deleteButton = SourceButton("删除订阅", "NmCritical", () => RunSourceActionAsync(source.Id, () => DeletePanelSourceAsync(source.Id)));
            updateButton.IsEnabled = shareButton.IsEnabled = editButton.IsEnabled = deleteButton.IsEnabled = !busy;
            testButton.IsEnabled = !busy && source.Enabled && nodes.Any(node => !node.Missing);
            actions.Children.Add(updateButton); actions.Children.Add(shareButton); actions.Children.Add(editButton); actions.Children.Add(testButton); actions.Children.Add(deleteButton);
            ArrangeGrid(actions, 5);
            actions.SizeChanged += (_, args) =>
            {
                var columns = args.NewSize.Width < 480 ? 3 : 5;
                if (actions.ColumnDefinitions.Count != columns) ArrangeGrid(actions, columns);
            };
            card.Children.Add(actions);
            if (!string.IsNullOrWhiteSpace(source.LastError))
                card.Children.Add(new TextBlock { Text = UiSubscriptionError(source.LastError), TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["NmCaptionText"], Foreground = Brush("NmCritical") });
            card.Children.Add(new TextBlock { Text = "HTTPS 是加密网页请求。TCP 是面向连接的传输协议。", TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["NmSmallText"], Foreground = Brush("NmTextSecondary") });
            card.Children.Add(new TextBlock { Text = "节点状态说明：暂不支持表示保存的配置使用当前不支持的协议或传输（如 XHTTP）；订阅更新未返回表示节点没有出现在最新订阅中。两种状态均保留原固定出口绑定但暂停服务。", TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["NmSmallText"], Foreground = Brush("NmTextSecondary") });
            var list = CreateNodeList(source.Id, nodes, source.Enabled, canChangeNodes);
            var expander = new Expander { Header = $"节点列表（{nodes.Count}）", Content = list, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, IsExpanded = _expandedSources.Contains(source.Id) };
            expander.Expanding += (_, _) => _expandedSources.Add(source.Id);
            expander.Collapsed += (_, _) => _expandedSources.Remove(source.Id);
            card.Children.Add(expander);
            SubscriptionGroups.Children.Add(new Border { Child = card, Padding = new Thickness(16), CornerRadius = new CornerRadius(8),
                Background = Brush("NmCardBg"), BorderBrush = Brush(source.Enabled ? "NmAccent" : "NmCardStroke"), BorderThickness = new Thickness(1) });
        }
        var ungrouped = _store.State.Nodes.Select((node, index) => (node, index)).Where(item => item.node.SubscriptionId.Length == 0)
            .OrderBy(item => item.node.SortOrder ?? item.index).Select(item => item.node).ToList();
        if (ungrouped.Count > 0)
        {
            var list = CreateNodeList("", ungrouped, true, canChangeNodes);
            SubscriptionGroups.Children.Add(new Expander { Header = $"本地导入（{ungrouped.Count}）", IsExpanded = true,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = list });
        }
    }

    private ListView CreateNodeList(string groupId, IReadOnlyList<NodeRecord> nodes, bool enabled, bool canDelete)
    {
        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.None,
            MaxHeight = 420,
            CanDragItems = canDelete,
            CanReorderItems = canDelete,
            ItemTemplate = (DataTemplate)Resources["SubscriptionNodeTemplate"],
            ItemContainerStyle = (Style)Resources["SubscriptionNodeContainer"]
        };
        var items = new ObservableCollection<SubscriptionNodeItem>();
        foreach (var node in nodes)
        {
            var item = new SubscriptionNodeItem(node, FormatNodeProbe(node.Tag), enabled, NodePortDescription(node.Tag), items.Count,
                canTest: _testingSourceId is null && _workingSourceId is null && !_coreOperationBusy, canDelete);
            _panelRows[node.Tag] = item;
            items.Add(item);
        }
        var restoring = false;
        _nodeLists[groupId] = list;
        var persistedOrder = items.Select(item => item.NodeTag).ToArray();
        list.DragItemsStarting += (_, args) => args.Data.RequestedOperation = DataPackageOperation.Move;
        items.CollectionChanged += (_, args) =>
        {
            if (restoring || args.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Move) return;
            var requestedOrder = items.Select(item => item.NodeTag).ToArray();
            try
            {
                _store.ReorderNodes(groupId, requestedOrder);
                persistedOrder = requestedOrder;
            }
            catch (Exception ex)
            {
                LogException("保存节点排序失败", ex);
                PanelNotice("节点顺序未能保存，已恢复原顺序。", true);
                restoring = true;
                try
                {
                    for (var index = 0; index < persistedOrder.Length; index++)
                    {
                        var current = items.IndexOf(items.First(item => string.Equals(item.NodeTag, persistedOrder[index], StringComparison.OrdinalIgnoreCase)));
                        if (current != index) items.Move(current, index);
                    }
                }
                finally { restoring = false; }
            }
            for (var index = 0; index < items.Count; index++) items[index].SetAlternateRow(index % 2 == 1);
        };
        list.ItemsSource = items;
        return list;
    }

    private void UpdatePanelTestControls(bool testing, string? sourceId)
    {
        foreach (var (id, button) in _sourceTestButtons)
        {
            button.Content = testing && id == sourceId ? "停止测速" : "测速";
            button.IsEnabled = testing && id == sourceId || (!testing && _workingSourceId is null && !_coreOperationBusy &&
                _store.State.Subscriptions.FirstOrDefault(source => source.Id == id) is { Enabled: true } &&
                _store.State.Nodes.Any(node => node.SubscriptionId == id && !node.Missing));
        }
        foreach (var (id, list) in _nodeLists)
        {
            var canReorder = !testing && _workingSourceId is null && !_coreOperationBusy && (id.Length == 0 || _store.State.Subscriptions.Any(source => source.Id == id && source.Enabled));
            list.CanDragItems = canReorder;
            list.CanReorderItems = canReorder;
        }
        foreach (var row in _panelRows.Values)
        {
            var node = row.Node;
            var sourceEnabled = node.SubscriptionId.Length == 0 ||
                _store.State.Subscriptions.Any(source => source.Id == node.SubscriptionId && source.Enabled);
            row.CanTest = !testing && _workingSourceId is null && !_coreOperationBusy && sourceEnabled && !node.Missing;
        }
    }

    private async Task RunSourceActionAsync(string id, Func<Task> action)
    {
        if (_shutdown || _coreOperationBusy || _moduleBusy || _workingSourceId is not null || _testingSourceId == id)
        {
            PanelNotice("订阅源操作尚未完成。请完成或取消当前操作后重试。");
            RenderSubscriptionGroups();
            return;
        }
        _moduleBusy = true;
        _workingSourceId = id;
        RenderSubscriptionGroups();
        try { await action(); }
        catch (OperationCanceledException) { PanelNotice("操作已取消，原配置保留。"); }
        catch (Exception ex) { LogException("订阅面板操作失败", ex); PanelNotice(UiFailure(_uiSourceAction, "处理订阅源", ex), true); }
        finally
        {
            _workingSourceId = null;
            _moduleBusy = false;
            if (!_shutdown) { UpdateDashboard(); RenderSubscriptionGroups(); }
        }
    }

    private async Task ApplyPoolChangeAsync()
    {
        _exitIpChecks.SetRun(0);
        if (_core.IsRunning)
        {
            BeginUiCoreRestart();
            try
            {
                _core.Stop();
                PrepareCoreLogContext();
                UiCoreRestartStarting();
                await _core.StartAsync(_store.State, _lifetime.Token);
            }
            finally { EndUiCoreRestart(); }
        }
        UpdateDashboard();
    }

    private void PrepareCoreLogContext() => _coreLogs.SetPorts(_store.State.FixedPorts.Where(port => NodePoolStore.IsPortActive(_store.State, port)));

    private async Task RefreshPanelSourceAsync(string id)
    {
        var source = _store.State.Subscriptions.First(record => record.Id == id);
        var updated = await ImportSubscriptionAsync(source.Name, new Uri(source.Url));
        var current = _store.State.Subscriptions.First(record => record.Id == id);
        PanelNotice(current.Name + "：" + (updated ? "节点库已保存，固定绑定保留。代理核心状态请查看监控总览。" : current.LastError.Length == 0 ? "操作已取消，节点库保留。" : UiSubscriptionError(current.LastError)), !updated && current.LastError.Length > 0);
    }

    private async Task EditPanelSourceAsync(string id)
    {
        var source = _store.State.Subscriptions.First(record => record.Id == id);
        var name = new TextBox { Header = "订阅源名称", Text = source.Name, MaxLength = 120 };
        var url = new TextBox { Header = "订阅地址（可能包含凭据）", Text = source.Url };
        var test = new TextBox { Header = "测速地址", Text = source.TestUrl };
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(name); body.Children.Add(url); body.Children.Add(test);
        body.Children.Add(new TextBlock { Text = "测速地址使用 HTTPS 加密网页请求。", TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock { Text = "保存不自动下载，订阅源标识和固定出口绑定不变。修改地址后请更新订阅。", TextWrapping = TextWrapping.Wrap });
        var dialog = new ContentDialog { Title = "编辑订阅源", Content = body, PrimaryButtonText = "保存", CloseButtonText = "取消", XamlRoot = XamlRoot };
        if (await ShowContentDialogAsync(dialog) != ContentDialogResult.Primary || _shutdown) return;
        _store.EditSubscription(id, name.Text, url.Text, test.Text);
        foreach (var node in _store.State.Nodes.Where(node => node.SubscriptionId == id)) _nodeProbeResults.Remove(node.Tag);
        PanelNotice("订阅源设置已保存。请在对应订阅源中更新订阅。");
    }

    private async Task DeletePanelSourceAsync(string id)
    {
        var source = _store.State.Subscriptions.First(record => record.Id == id);
        var dialog = new ContentDialog { Title = "删除订阅", Content = $"删除订阅源“{source.Name}”及其节点？节点仍被固定出口引用时无法删除。请先在固定出口中解除绑定。",
            PrimaryButtonText = "删除订阅", CloseButtonText = "取消", XamlRoot = XamlRoot };
        if (await ShowContentDialogAsync(dialog) != ContentDialogResult.Primary || _shutdown) return;
        _store.RemoveSubscription(id);
        await ApplyPoolChangeAsync();
        _expandedSources.Remove(id);
        PanelNotice($"已删除订阅源 {source.Name}。");
    }

    private async Task SharePanelSourceAsync(string id)
    {
        var source = _store.State.Subscriptions.First(record => record.Id == id);
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(new TextBlock { Text = "订阅地址及节点配置含访问凭据。仅分享给信任的人，本机端口和绑定不变。", TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBox { Text = source.Url, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Header = "订阅地址" });
        var dialog = new ContentDialog { Title = "分享订阅源", Content = body, PrimaryButtonText = "复制订阅地址", SecondaryButtonText = "导出节点配置", CloseButtonText = "取消", XamlRoot = XamlRoot };
        var result = await ShowContentDialogAsync(dialog);
        if (_shutdown) return;
        if (result == ContentDialogResult.Primary)
        {
            var package = new DataPackage(); package.SetText(source.Url); Clipboard.SetContent(package);
            PanelNotice("订阅地址已复制，包含访问凭据。请谨慎分享。");
        }
        else if (result == ContentDialogResult.Secondary)
        {
            var picker = new FileSavePicker { SuggestedFileName = "subscription-nodes", SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeChoices.Add("节点配置", new List<string> { ".json" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindow.WindowHandle);
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;
            var nodes = _store.State.Nodes.Where(node => node.SubscriptionId == id && !node.Missing).Select(node => node.Config.DeepClone()).ToArray();
            var json = JsonSerializer.Serialize(new { outbounds = nodes }, new JsonSerializerOptions { WriteIndented = true });
            await Windows.Storage.FileIO.WriteTextAsync(file, json, Windows.Storage.Streams.UnicodeEncoding.Utf8);
            PanelNotice("节点配置已导出，包含节点凭据。不包含账号或固定出口设置。");
        }
    }

    private async Task TestPanelSourceAsync(string id, IReadOnlyList<NodeRecord>? selectedNodes = null)
    {
        if (_testingSourceId == id) { _panelTestCancellation?.Cancel(); return; }
        if (_shutdown || _moduleBusy || _coreOperationBusy || _testingSourceId is not null || _workingSourceId is not null) { PanelNotice("另一项操作尚未完成。请完成或取消后重试。"); return; }
        var source = _store.State.Subscriptions.FirstOrDefault(record => record.Id == id);
        if (source is { Enabled: false }) { PanelNotice("无法测速：订阅源已停用。请先启用订阅源。"); return; }
        var nodes = selectedNodes ?? _store.State.Nodes.Where(node => node.SubscriptionId == id && !node.Missing).ToList();
        if (nodes.Count == 0) { PanelNotice("无法测速：没有可测试的节点。请先添加或更新订阅。"); return; }
        _testingSourceId = id;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _panelTestCancellation = cancellation;
        var completed = 0;
        var passed = 0;
        var generation = ++_testGeneration;
        try
        {
            var url = new Uri(source?.TestUrl ?? ProxyDelayService.DefaultUrl.AbsoluteUri);
            UpdatePanelTestControls(true, id);
            PanelNotice($"正在测速 0/{nodes.Count}。停止测速可取消，结果不改变固定出口绑定。");
            var progress = new Progress<NodeProbeResult>(result =>
            {
                if (_shutdown || generation != _testGeneration) return;
                _nodeProbeResults[result.NodeTag] = result;
                if (_panelRows.TryGetValue(result.NodeTag, out var row)) row.LatencyText = FormatNodeProbe(result.NodeTag);
                completed++;
                if (result.Milliseconds is not null) passed++;
                AppendLog($"代理协议测速：节点 '{result.NodeTag}'，状态 {result.Status}，{result.Detail}");
                if (completed == nodes.Count || completed % 4 == 0)
                    PanelNotice($"测速进度 {completed}/{nodes.Count}，成功 {passed}。其余未成功，不改变绑定。");
            });
            var delayService = new ProxyDelayService(_home);
            delayService.LogLine += AppendLog;
            var results = await delayService.TestAsync(nodes, url, progress, cancellation.Token);
            foreach (var result in results) _nodeProbeResults[result.NodeTag] = result;
            PanelNotice($"测速完成：成功 {results.Count(result => result.Milliseconds is not null)}/{results.Count}。未成功的节点不显示延迟数值。");
        }
        catch (OperationCanceledException) { PanelNotice("测速已取消。已完成的结果及所有固定绑定保留。"); }
        catch (Exception ex) { LogException("代理协议测速失败", ex); PanelNotice(UiFailure("测速", "请求测试地址", ex), true); }
        finally
        {
            _testGeneration++;
            _testingSourceId = null;
            _panelTestCancellation = null;
            UpdatePanelTestControls(false, null);
        }
    }

    private static bool IsUnsupportedNode(NodeRecord node) => SubscriptionNodeItem.IsUnsupported(node);

    private string NodePortDescription(string tag) => string.Join(", ", _store.State.FixedPorts
        .Where(port => string.Equals(port.NodeTag, tag, StringComparison.OrdinalIgnoreCase)).Select(port => port.Port));

    private async void NodeDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || _shutdown) return;
        if (_testingSourceId is not null)
        {
            PanelNotice("请先停止测速，再删除节点。");
            return;
        }
        var node = _store.State.Nodes.FirstOrDefault(record => string.Equals(record.Tag, tag, StringComparison.OrdinalIgnoreCase));
        if (node is null) return;
        _uiSourceAction = "删除节点";
        try { await RunSourceActionAsync(node.SubscriptionId, () => DeletePanelNodeAsync(tag)); }
        finally { _uiSourceAction = "操作订阅"; }
    }

    private async Task DeletePanelNodeAsync(string tag)
    {
        var node = _store.State.Nodes.FirstOrDefault(record => string.Equals(record.Tag, tag, StringComparison.OrdinalIgnoreCase));
        if (node is null) return;
        var ports = _store.State.FixedPorts.Where(port => string.Equals(port.NodeTag, node.Tag, StringComparison.OrdinalIgnoreCase)).ToList();
        if (ports.Count > 0)
        {
            var boundDialog = new ContentDialog
            {
                Title = "无法删除已绑定节点",
                Content = $"节点“{node.Tag}”仍被以下固定出口引用：\n{string.Join("\n", ports.Select(port => $"• {port.Name}（端口 {port.Port}）"))}\n\n请先在固定出口页面删除这些出口，或改绑其他节点后再删除。",
                CloseButtonText = "知道了", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot
            };
            await ShowContentDialogAsync(boundDialog);
            return;
        }
        var message = $"删除节点“{node.Tag}”？此操作只删除该节点，保留订阅源和其他节点。";
        if (node.SubscriptionId.Length > 0) message += "\n下次更新订阅时，源中仍存在的节点会重新导入。";
        var dialog = new ContentDialog { Title = "删除节点", Content = message, PrimaryButtonText = "删除节点",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = XamlRoot };
        if (await ShowContentDialogAsync(dialog) != ContentDialogResult.Primary || _shutdown) return;
        _store.RemoveNode(tag);
        _nodeProbeResults.Remove(tag);
        try
        {
            await ApplyPoolChangeAsync();
            PanelNotice($"已删除节点 {node.Tag}。");
        }
        catch (Exception ex)
        {
            LogException("删除节点后应用配置失败", ex);
            PanelNotice($"节点 {node.Tag} 已删除并保存，但代理核心未能重新启动。请到监控总览重试启动。", true);
        }
    }

    private async void NodeDelay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || _shutdown) return;
        var node = _store.State.Nodes.FirstOrDefault(record => string.Equals(record.Tag, tag, StringComparison.OrdinalIgnoreCase));
        if (node is null) return;
        if (node.Missing)
        {
            PanelNotice(IsUnsupportedNode(node) ? $"节点“{node.Tag}”暂不支持该协议或传输，无法测速。" : $"节点“{node.Tag}”未出现在最近一次订阅更新中，无法测速。", true);
            return;
        }
        await TestPanelSourceAsync(node.SubscriptionId, new[] { node });
    }

    private async void AddSubscription_Click(object sender, RoutedEventArgs e)
    {
        if (_moduleBusy || _shutdown) return;
        _moduleBusy = true;
        try { await ShowSubscriptionsAsync(); }
        catch (Exception ex) { LogException("添加订阅失败", ex); PanelNotice(UiFailure("添加订阅", "导入订阅源", ex), true); }
        finally { _moduleBusy = false; RenderSubscriptionGroups(); UpdateDashboard(); }
    }
}
