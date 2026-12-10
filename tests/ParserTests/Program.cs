using System.Collections;
using System.Text;
using System.Text.Json;
using NodeManager.Importers;

var assertions = 0;
void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); assertions++; }
string B64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=');
Dictionary<string, object> One(string link, string type)
{
    var batch = SubscriptionParser.ParseV2RayNText(link);
    Require(batch.Nodes.Count == 1 && (string)batch.Nodes[0]["type"] == type, "Failed protocol: " + type);
    return batch.Nodes[0];
}
void Invalid(string link)
{
    try { SubscriptionParser.ParseV2RayNText(link); }
    catch (InvalidDataException) { assertions++; return; }
    throw new InvalidOperationException("Invalid fixture was accepted: " + link);
}
try
{
    const string uuid = "11111111-2222-3333-4444-555555555555";
    var socks = One("socks://user:pa%2Bss@127.0.0.1:1080#本地", "socks");
    Require((string)socks["password"] == "pa+ss", "Password plus was changed into a space.");
    One("socks5://[::1]:1080#IPv6", "socks");
    One("socks://" + B64("user:pass@127.0.0.1:1080") + "#legacy", "socks");
    One("http://u:p@127.0.0.1:8080#HTTP", "http");
    var https = One("https://u:p@example.invalid:8443?sni=example.invalid#HTTPS", "http");
    Require(https.ContainsKey("tls"), "HTTPS proxy lost TLS.");
    var vmessJson = JsonSerializer.Serialize(new { v = "2", ps = "VMess", add = "example.invalid", port = 443, id = uuid, aid = 0, scy = "auto", net = "ws", type = "none", path = "/socket", host = "edge.invalid", tls = "tls", sni = "example.invalid" });
    var vmess = One("vmess://" + B64(vmessJson), "vmess");
    Require(((Dictionary<string, object>)vmess["transport"])["path"].Equals("/socket"), "VMess WebSocket path lost.");
    var vless = One($"vless://{uuid}@example.invalid:443?security=tls&type=ws&path=%2Fws&host=edge.invalid#VLESS", "vless");
    Require(((Dictionary<string, object>)vless["transport"])["path"].Equals("/ws"), "VLESS path decode failed.");
    var reality = One($"vless://{uuid}@example.invalid:443?security=reality&pbk={B64(new string('x', 32)).Replace('+', '-').Replace('/', '_')}&sid=ab12#Reality", "vless");
    Require(((Dictionary<string, object>)reality["tls"]).ContainsKey("reality"), "Reality options lost.");
    One("trojan://pass@example.invalid:443?sni=example.invalid#Trojan", "trojan");
    One("ss://" + B64("aes-128-gcm:fixture-password") + "@example.invalid:8388#SS", "shadowsocks");
    One("ss://" + B64("aes-128-gcm:fixture-password@example.invalid:8388") + "#legacy", "shadowsocks");
    var hy = One("hysteria://example.invalid:443?auth=fixture&upmbps=10&downmbps=50&obfs=fixture-obfs#Hysteria", "hysteria");
    Require(hy["obfs"] is string && hy["auth_str"].Equals("fixture"), "Hysteria v1 options incorrectly mapped to v2.");
    var hy2 = One("hysteria2://user:pa%2Bss@example.invalid?obfs=salamander&obfs-password=ob%2541fs&sni=example.invalid#Hy2", "hysteria2");
    Require(hy2["server_port"].Equals(443) && hy2["password"].Equals("user:pa+ss"), "Hy2 default port or auth decode failed.");
    Require(((Dictionary<string, object>)hy2["obfs"])["password"].Equals("ob%41fs"), "Obfuscation password decoded twice.");
    One("hy2://fixture@example.invalid:443#Hy2-alias", "hysteria2");
    One($"tuic://{uuid}:fixture@example.invalid:443#TUIC", "tuic");
    One("anytls://fixture@example.invalid:443#AnyTLS", "anytls");
    var wrapped = B64("socks://127.0.0.1:1080#A\nsocks://127.0.0.1:1081#B");
    wrapped = string.Join("\n", Enumerable.Range(0, (wrapped.Length + 19) / 20).Select(index => wrapped.Substring(index * 20, Math.Min(20, wrapped.Length - index * 20))));
    Require(SubscriptionParser.ParseV2RayNText(wrapped).Nodes.Count == 2, "Wrapped Base64 subscription failed.");
    var duplicates = SubscriptionParser.ParseV2RayNText("socks://127.0.0.1:1080#same\nsocks://127.0.0.1:1081#same");
    Require(duplicates.DuplicateTags && duplicates.Nodes.Count == 2, "Ambiguous original tags not flagged for fixed-port safety.");
    var mixed = SubscriptionParser.ParseV2RayNText("socks://127.0.0.1:1080#good\nvless://bad@example.invalid:443#invalid\nhttps://example.invalid/sub?token=fixture");
    Require(mixed.Nodes.Count == 1 && mixed.Skipped == 2, "Invalid links and subscription URLs not distinguished.");
    foreach (var link in new[] { "", "socks://127.0.0.1:0#bad", "socks://127.0.0.1:99999#bad", "vmess://invalid", "vless://bad@example.invalid:443", $"vless://{uuid}@example.invalid:443?type=xhttp", "trojan://@example.invalid:443", "ss://" + B64("unsupported:pass") + "@example.invalid:8388", "hy2://fixture@example.invalid:443?obfs=bad", "hy2://fixture@example.invalid:443?mport=443-444", "hysteria://example.invalid:443?upmbps=0&downmbps=10", "https://example.invalid/sub?token=fixture", "proxies:\n  - name: YAML", "socks://u:pa%ZZss@127.0.0.1:1080" }) Invalid(link);
    try { SubscriptionParser.ParseSingBoxText(null, true); throw new InvalidOperationException("Null JSON accepted."); } catch (InvalidDataException) { assertions++; }
    var batchJson = SubscriptionParser.ParseSingBoxText("""
        {"outbounds":[{"type":"selector","tag":"group"},{"type":"direct","tag":"direct"},{"type":"socks","tag":"fixture","server":"127.0.0.1","server_port":1080,"optional":null,"large":123456789012345678901234567890},null,{"type":5,"tag":"invalid"}]}
        """, true);
    Require(batchJson.Nodes.Count == 1 && batchJson.Skipped == 4, "JSON group/malformed filtering failed.");
    using var preserved = JsonDocument.Parse(JsonSerializer.Serialize(batchJson.Nodes[0]));
    Require(preserved.RootElement.GetProperty("optional").ValueKind == JsonValueKind.Null, "JSON null did not round-trip.");
    Require(preserved.RootElement.GetProperty("large").GetRawText() == "123456789012345678901234567890", "Large JSON number lost precision.");
    Require(SubscriptionParser.ParseSingBoxText("{\"nodes\":[{\"type\":\"socks\",\"tag\":\"fixture\"}]}", true).Nodes.Count == 1, "nodes-array variant rejected.");
    // Clash YAML fixture: protocol mapping and TLS regressions.
    var clashText = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "clash-shapes.yaml"));
    var clash = ClashSubscriptionParser.Parse(clashText);
    Require(clash.Nodes.Count == 4 && clash.Skipped == 1, "Clash fixture count: expected 4 imported / 1 skipped (xhttp).");
    Dictionary<string, object> ClashNode(string tag) => clash.Nodes.Single(n => (string)n["tag"] == tag);
    List<string> Alpn(Dictionary<string, object> n) => (List<string>)((Dictionary<string, object>)n["tls"])["alpn"];

    var clashWs = ClashNode("vless-ws");
    Require(Alpn(clashWs).SequenceEqual(new[] { "http/1.1" }), "Clash ws node must force alpn=[http/1.1].");
    Require(((Dictionary<string, object>)clashWs["transport"])["headers"] is Dictionary<string, object> wsHeaders
        && (string)wsHeaders["Host"] == "node.example.com", "Clash ws node lost ws-opts.headers.Host.");

    var clashHy2 = ClashNode("hy2-ports-obfs");
    Require(Alpn(clashHy2).SequenceEqual(new[] { "h3" }), "Clash hy2 node alpn must stay [h3].");
    Require(!((Dictionary<string, object>)clashHy2["tls"]).ContainsKey("utls"), "Clash hy2 must NOT carry tls.utls (QUIC has no uTLS).");
    Require(((List<string>)clashHy2["server_ports"]).SequenceEqual(new[] { "20000:20300" }), "Clash hy2 ports must map to server_ports 20000:20300.");
    Require((string)((Dictionary<string, object>)clashHy2["obfs"])["type"] == "salamander", "Clash hy2 obfs type lost.");

    var clashReality = ClashNode("reality-tcp");
    Require(!((Dictionary<string, object>)clashReality["tls"]).ContainsKey("alpn"), "Clash reality node must not write alpn.");
    Require(((Dictionary<string, object>)clashReality["tls"]).ContainsKey("utls"), "Clash reality node must keep tls.utls (TCP TLS伪装有效).");
    Console.WriteLine($"PASS ParserTests: {assertions} assertions; virtual links only; warnings treated as errors; YAML and unsupported transport options explicitly rejected");
}
catch (Exception error) { Console.Error.WriteLine("FAIL " + error); Environment.ExitCode = 1; }
