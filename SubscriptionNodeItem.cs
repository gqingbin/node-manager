using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace NodeManager2;

public sealed class SubscriptionNodeItem : INotifyPropertyChanged
{
    internal NodeRecord Node { get; }
    public string NodeTag => Node.Tag;
    public string DisplayName => Node.Tag;
    public string Description { get; }
    public string DeleteLabel => "删除节点 " + DisplayName;
    public string ManualProbeLabel => "单节点测速 " + DisplayName + "：" + LatencyText;
    public bool CanDelete { get; }
    public bool IsAlternateRow { get; private set; }
    private string _latencyText;
    private bool _canTest;
    public string LatencyText { get => _latencyText; set { _latencyText = value; Changed(); Changed(nameof(ManualProbeLabel)); } }
    public bool CanTest { get => _canTest; set { _canTest = value; Changed(); } }
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetAlternateRow(bool value)
    {
        if (IsAlternateRow == value) return;
        IsAlternateRow = value;
        Changed(nameof(IsAlternateRow));
    }

    internal static bool IsUnsupported(NodeRecord node)
    {
        var type = node.Type.Trim();
        var transport = node.Config["transport"]?["type"]?.GetValue<string>() ?? "";
        var tag = node.Tag + " " + node.SourceTag;
        return type.Equals("ssr", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("shadowsocksr", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("snell", StringComparison.OrdinalIgnoreCase) ||
            type.Equals("wireguard", StringComparison.OrdinalIgnoreCase) ||
            transport.Equals("xhttp", StringComparison.OrdinalIgnoreCase) ||
            tag.Contains("xhttp", StringComparison.OrdinalIgnoreCase);
    }

    internal SubscriptionNodeItem(NodeRecord node, string latency, bool enabled, string ports, int index, bool canTest, bool canDelete)
    {
        Node = node;
        CanDelete = canDelete;
        IsAlternateRow = index % 2 == 1;
        _latencyText = node.Missing ? IsUnsupported(node) ? "暂不支持" : "订阅未返回" : latency;
        _canTest = canTest && enabled && !node.Missing;
        var unavailable = node.Missing
            ? IsUnsupported(node) ? " · 暂不支持该协议或传输，绑定保留但停止服务" : " · 更新后订阅中未找到，绑定保留但停止服务"
            : enabled ? "" : " · 订阅已停用";
        Description = node.Type.ToUpperInvariant() + (ports.Length == 0 ? " · 未绑定出口" : " · 固定出口 " + ports) + unavailable;
    }

    private void Changed([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
