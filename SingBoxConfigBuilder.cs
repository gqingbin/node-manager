using System.Text.Json.Nodes;

namespace NodeManager2;

internal static class SingBoxConfigBuilder
{
    public static JsonObject Build(NodePoolState state, int? apiPort = null, string? apiSecret = null)
    {
        NodePoolStore.Validate(state);
        var config = new JsonObject
        {
            ["log"] = new JsonObject { ["level"] = "info", ["timestamp"] = true },
            ["inbounds"] = new JsonArray(),
            ["outbounds"] = new JsonArray(),
            ["route"] = new JsonObject { ["rules"] = new JsonArray(), ["final"] = "direct" }
        };
        var inboundArray = (JsonArray)config["inbounds"]!;
        var outboundArray = (JsonArray)config["outbounds"]!;
        var rules = (JsonArray)config["route"]!["rules"]!;

        outboundArray.Add(new JsonObject { ["type"] = "direct", ["tag"] = "direct" });
        foreach (var node in state.Nodes.Where(node => NodePoolStore.IsNodeEnabled(state, node)))
        {
            var copy = node.Config.DeepClone().AsObject();
            copy["tag"] = node.Tag;
            outboundArray.Add(copy);
        }

        foreach (var port in state.FixedPorts.Where(port => NodePoolStore.IsPortActive(state, port)))
        {
            var inboundTag = "fixed-port-" + port.Port;
            inboundArray.Add(new JsonObject
            {
                ["type"] = "mixed",
                ["tag"] = inboundTag,
                ["listen"] = "127.0.0.1",
                ["listen_port"] = port.Port
            });
            rules.Add(new JsonObject
            {
                ["inbound"] = inboundTag,
                ["outbound"] = port.NodeTag
            });
        }
        rules.Add(new JsonObject { ["action"] = "reject", ["no_drop"] = true });
        if (apiPort is int apiPortValue && !string.IsNullOrWhiteSpace(apiSecret))
        {
            config["experimental"] = new JsonObject
            {
                ["clash_api"] = new JsonObject
                {
                    ["external_controller"] = $"127.0.0.1:{apiPortValue}",
                    ["secret"] = apiSecret
                }
            };
        }
        return config;
    }
}
