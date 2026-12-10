using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NodeManager.Importers;

namespace NodeManager2;

internal sealed class SubscriptionRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "订阅源";
    public string Url { get; set; } = "";
    public DateTimeOffset? LastUpdated { get; set; }
    public bool Enabled { get; set; } = true;
    public string TestUrl { get; set; } = "https://www.gstatic.com/generate_204";
    public string LastError { get; set; } = "";
}

internal sealed class NodeRecord
{
    public string Tag { get; set; } = "";
    public string SourceTag { get; set; } = "";
    public string Type { get; set; } = "";
    public string SubscriptionId { get; set; } = "";
    public bool Missing { get; set; }
    public int? SortOrder { get; set; }
    public JsonObject Config { get; set; } = new();
}

internal sealed class FixedPortRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "固定出口";
    public int Port { get; set; } = 38081;
    public string NodeTag { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

internal sealed class NodePoolState
{
    public int SchemaVersion { get; set; } = 1;
    public List<SubscriptionRecord> Subscriptions { get; set; } = new();
    public List<NodeRecord> Nodes { get; set; } = new();
    public List<FixedPortRecord> FixedPorts { get; set; } = new();
}

internal sealed class NodePoolStore
{
    private const string EncryptedHeader = "NMP2:";
    private readonly string _path;
    private readonly string? _legacyPath;
    private readonly JsonSerializerOptions _json = new() { WriteIndented = true };
    public NodePoolState State { get; private set; } = new();

    public NodePoolStore(string userDataDirectory, string? legacyDataDirectory = null)
    {
        Directory.CreateDirectory(userDataDirectory);
        _path = Path.Combine(userDataDirectory, "node-pool.dat");
        _legacyPath = legacyDataDirectory is null ? null : Path.Combine(legacyDataDirectory, "node-pool.json");
        Load();
    }

    private void Load()
    {
        if (!File.Exists(_path) && _legacyPath is not null && File.Exists(_legacyPath))
        {
            var legacy = JsonSerializer.Deserialize<NodePoolState>(File.ReadAllText(_legacyPath), _json);
            if (legacy is not null && legacy.SchemaVersion == 1)
            {
                State = legacy;
                Save();
                File.Delete(_legacyPath);
            }
            return;
        }
        if (!File.Exists(_path)) return;
        var contents = File.ReadAllText(_path, Encoding.UTF8);
        string json;
        if (contents.StartsWith(EncryptedHeader, StringComparison.Ordinal))
        {
            try { json = Encoding.UTF8.GetString(UserDataProtector.Unprotect(Convert.FromBase64String(contents[EncryptedHeader.Length..]))); }
            catch (Exception ex) { throw new InvalidDataException("本地节点库无法由当前 Windows 用户解密。请使用创建该数据的 Windows 帐户。", ex); }
        }
        else
        {
            json = contents;
        }

        var state = JsonSerializer.Deserialize<NodePoolState>(json, _json);
        if (state is null || state.SchemaVersion != 1) throw new InvalidDataException("本地节点库格式无效或版本不受支持，文件未被覆盖。");
        state.Subscriptions ??= new();
        state.Nodes ??= new();
        state.FixedPorts ??= new();
        State = state;
        Validate(State);
        if (!contents.StartsWith(EncryptedHeader, StringComparison.Ordinal)) Save();
    }

    public void Save()
    {
        Validate(State);
        var json = JsonSerializer.Serialize(State, _json);
        var protectedBytes = UserDataProtector.Protect(Encoding.UTF8.GetBytes(json));
        var contents = EncryptedHeader + Convert.ToBase64String(protectedBytes);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, contents, Encoding.UTF8);
        File.Move(temp, _path, true);
    }

    public SubscriptionRecord GetOrAddSubscription(string name, Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("http" or "https")) throw new InvalidDataException("订阅地址必须是 HTTP 或 HTTPS。");
        var existing = State.Subscriptions.FirstOrDefault(source => source.Url == url.AbsoluteUri);
        if (existing is not null) return existing;
        name = string.IsNullOrWhiteSpace(name) ? url.Host : name.Trim();
        if (name.Length > 120) throw new InvalidDataException("订阅名称最多 120 个字符。");
        var source = new SubscriptionRecord { Name = name, Url = url.AbsoluteUri };
        State.Subscriptions.Add(source);
        try { Save(); } catch { State.Subscriptions.Remove(source); throw; }
        return source;
    }

    public (int Added, int Updated) Merge(ImportBatch batch, string subscriptionId = "", DateTimeOffset? updatedAt = null)
    {
        if (batch.Nodes.Count == 0) throw new InvalidDataException("订阅未包含可导入的节点，旧节点库保持不变。");
        if (batch.DuplicateTags || batch.Nodes.GroupBy(node => Convert.ToString(node.GetValueOrDefault("tag"))?.Trim(), StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new InvalidDataException("同一订阅包含重复节点名称，无法保证固定出口不被替换；本次更新取消，请在订阅中使用唯一节点名称。");
        var before = JsonSerializer.Serialize(State, _json);
        try
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int added = 0, updated = 0;
            foreach (var item in batch.Nodes)
            {
                var tag = Convert.ToString(item.GetValueOrDefault("tag"))?.Trim() ?? "";
                var type = Convert.ToString(item.GetValueOrDefault("type"))?.Trim() ?? "";
                if (tag.Length == 0 || type.Length == 0) continue;
                var existing = State.Nodes.FirstOrDefault(node => node.SubscriptionId == subscriptionId &&
                    string.Equals(node.SourceTag.Length == 0 ? node.Tag : node.SourceTag, tag, StringComparison.OrdinalIgnoreCase));
                var storedTag = existing?.Tag ?? MakeUniqueTag(tag);
                seen.Add(storedTag);
                var config = JsonNode.Parse(JsonSerializer.Serialize(item))?.AsObject() ?? throw new InvalidDataException("节点配置为空。");
                config["tag"] = storedTag;
                if (existing is null)
                {
                    var nextOrder = State.Nodes.Where(node => node.SubscriptionId == subscriptionId)
                        .Select(node => node.SortOrder ?? State.Nodes.IndexOf(node)).DefaultIfEmpty(-1).Max() + 1;
                    State.Nodes.Add(new NodeRecord { Tag = storedTag, SourceTag = tag, Type = type, SubscriptionId = subscriptionId, SortOrder = nextOrder, Config = config });
                    added++;
                }
                else
                {
                    existing.Type = type;
                    existing.Config = config;
                    existing.Missing = false;
                    updated++;
                }
            }
            if (seen.Count == 0) throw new InvalidDataException("没有有效节点，旧节点库保持不变。");
            if (subscriptionId.Length > 0)
                foreach (var node in State.Nodes.Where(node => node.SubscriptionId == subscriptionId && !seen.Contains(node.Tag))) node.Missing = true;
            // 归一化本订阅的排序域为 0..n-1。nextOrder 混用了全局物理索引与 SortOrder，
            // 多次导入会让数值域漂移，与 ReorderNodes 建立的不变量不一致。
            var ordered = State.Nodes.Where(node => node.SubscriptionId == subscriptionId)
                .OrderBy(node => node.SortOrder ?? State.Nodes.IndexOf(node)).ToList();
            for (var index = 0; index < ordered.Count; index++) ordered[index].SortOrder = index;
            if (updatedAt is not null)
            {
                var source = State.Subscriptions.First(record => record.Id == subscriptionId);
                source.LastUpdated = updatedAt;
                source.LastError = "";
            }
            Save();
            return (added, updated);
        }
        catch
        {
            State = JsonSerializer.Deserialize<NodePoolState>(before, _json) ?? throw new InvalidDataException("恢复节点库失败。");
            throw;
        }
    }

    private string MakeUniqueTag(string sourceTag)
    {
        if (!State.Nodes.Any(x => string.Equals(x.Tag, sourceTag, StringComparison.OrdinalIgnoreCase))) return sourceTag;
        var index = 2;
        string candidate;
        do { candidate = $"{sourceTag} [{index++}]"; }
        while (State.Nodes.Any(x => string.Equals(x.Tag, candidate, StringComparison.OrdinalIgnoreCase)));
        return candidate;
    }

    public void ReorderNodes(string subscriptionId, IReadOnlyList<string> orderedTags)
    {
        ArgumentNullException.ThrowIfNull(orderedTags);
        var nodes = State.Nodes.Where(node => node.SubscriptionId == subscriptionId)
            .OrderBy(node => node.SortOrder ?? State.Nodes.IndexOf(node)).ToList();
        if (nodes.Count != orderedTags.Count || orderedTags.Distinct(StringComparer.OrdinalIgnoreCase).Count() != orderedTags.Count ||
            !nodes.Select(node => node.Tag).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(orderedTags))
            throw new InvalidDataException("排序列表与当前订阅节点不一致。");
        var snapshot = nodes.ToDictionary(node => node, node => node.SortOrder);
        try
        {
            for (var index = 0; index < orderedTags.Count; index++)
                nodes.First(node => string.Equals(node.Tag, orderedTags[index], StringComparison.OrdinalIgnoreCase)).SortOrder = index;
            Save();
        }
        catch
        {
            foreach (var (node, order) in snapshot) node.SortOrder = order;
            throw;
        }
    }

    public void RemoveNode(string tag)
    {
        var index = State.Nodes.FindIndex(node => string.Equals(node.Tag, tag, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return;
        var node = State.Nodes[index];
        var assigned = State.FixedPorts.Where(port => string.Equals(port.NodeTag, node.Tag, StringComparison.OrdinalIgnoreCase)).ToList();
        if (assigned.Count > 0)
            throw new InvalidOperationException("该节点仍绑定到固定出口，请先删除这些出口或改绑其他节点：" + string.Join("、", assigned.Select(port => $"{port.Name} ({port.Port})")));

        State.Nodes.RemoveAt(index);
        try { Save(); }
        catch { State.Nodes.Insert(index, node); throw; }
    }

    public void RemoveSubscription(string id)
    {
        var subscription = State.Subscriptions.FirstOrDefault(x => x.Id == id);
        if (subscription is null) return;
        var nodes = State.Nodes.Where(x => x.SubscriptionId == id).ToList();
        var nodeTags = nodes.Select(x => x.Tag).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var assigned = State.FixedPorts.Where(x => nodeTags.Contains(x.NodeTag)).ToList();
        if (assigned.Count > 0)
            throw new InvalidOperationException("该订阅仍有节点绑定到固定出口，请先删除这些出口：" + string.Join("、", assigned.Select(x => $"{x.Name} ({x.Port})")));

        State.Subscriptions.Remove(subscription);
        State.Nodes.RemoveAll(x => x.SubscriptionId == id);
        try { Save(); }
        catch
        {
            State.Subscriptions.Add(subscription);
            State.Nodes.AddRange(nodes);
            throw;
        }
    }

    public void AddFixedPort(FixedPortRecord port)
    {
        if (port.Port is < 1024 or > 65535) throw new InvalidDataException("固定端口必须在 1024–65535 之间。");
        if (State.FixedPorts.Any(x => x.Port == port.Port)) throw new InvalidDataException("固定端口已被占用。");
        if (!State.Nodes.Any(x => string.Equals(x.Tag, port.NodeTag, StringComparison.OrdinalIgnoreCase) && IsNodeEnabled(State, x)))
            throw new InvalidDataException("所选节点不存在、已缺失或订阅已停用，请先启用并更新订阅。");
        State.FixedPorts.Add(port);
        try { Save(); }
        catch { State.FixedPorts.Remove(port); throw; }
    }

    public void RemoveFixedPort(string id)
    {
        var port = State.FixedPorts.FirstOrDefault(x => x.Id == id);
        if (port is null) return;
        State.FixedPorts.Remove(port);
        try { Save(); }
        catch { State.FixedPorts.Add(port); throw; }
    }

    public static bool IsNodeEnabled(NodePoolState state, NodeRecord node) => !node.Missing &&
        (node.SubscriptionId.Length == 0 || state.Subscriptions.Any(source => source.Id == node.SubscriptionId && source.Enabled));

    public static bool IsPortActive(NodePoolState state, FixedPortRecord port) => port.Enabled &&
        state.Nodes.Any(node => string.Equals(node.Tag, port.NodeTag, StringComparison.OrdinalIgnoreCase) && IsNodeEnabled(state, node));

    public void SetSubscriptionEnabled(string id, bool enabled)
    {
        var record = State.Subscriptions.FirstOrDefault(source => source.Id == id) ?? throw new InvalidDataException("订阅不存在。");
        var prior = record.Enabled;
        record.Enabled = enabled;
        try { Save(); } catch { record.Enabled = prior; throw; }
    }

    public void EditSubscription(string id, string name, string url, string testUrl)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 120) throw new InvalidDataException("名称须为 1–120 个字符。");
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
            throw new InvalidDataException("订阅地址必须是 HTTP 或 HTTPS。");
        if (!Uri.TryCreate(testUrl.Trim(), UriKind.Absolute, out var test) || test.Scheme != "https" || test.UserInfo.Length != 0)
            throw new InvalidDataException("测速地址须为不含用户名密码的 HTTPS 地址。");
        if (State.Subscriptions.Any(source => source.Id != id && source.Url == parsed.AbsoluteUri))
            throw new InvalidDataException("该订阅地址已存在，不能合并或覆盖另一个订阅。");
        var record = State.Subscriptions.FirstOrDefault(source => source.Id == id) ?? throw new InvalidDataException("订阅不存在。");
        var prior = (record.Name, record.Url, record.TestUrl);
        record.Name = name;
        record.Url = parsed.AbsoluteUri;
        record.TestUrl = test.AbsoluteUri;
        try { Save(); }
        catch { (record.Name, record.Url, record.TestUrl) = prior; throw; }
    }

    public static void Validate(NodePoolState state)
    {
        if (state.FixedPorts.GroupBy(x => x.Port).Any(x => x.Count() > 1)) throw new InvalidDataException("固定端口号重复。");
        if (state.Nodes.GroupBy(x => x.Tag, StringComparer.OrdinalIgnoreCase).Any(x => x.Count() > 1)) throw new InvalidDataException("节点名称重复；请在订阅中使用唯一节点名称。");
        foreach (var port in state.FixedPorts)
        {
            if (port.Port is < 1024 or > 65535) throw new InvalidDataException($"固定端口超出范围：{port.Port}");
            if (!state.Nodes.Any(x => string.Equals(x.Tag, port.NodeTag, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"固定端口 {port.Port} 绑定的节点不存在：{port.NodeTag}");
        }
    }
}
