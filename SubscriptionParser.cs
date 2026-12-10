using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace NodeManager.Importers
{
    internal sealed class ImportBatch
    {
        // Detached JsonElement values preserve JSON nulls and numeric precision.
        public List<Dictionary<string, object>> Nodes = new List<Dictionary<string, object>>();
        public bool DuplicateTags;
        public int Skipped;
        public string Source = "";
        public string Version = "";
    }

    internal static class SubscriptionParser
    {
        static readonly HashSet<string> NonProxy = new HashSet<string>(new[] { "direct", "block", "reject", "dns", "selector", "urltest", "loadbalance", "fallback", "url-test", "dns-out", "loopback" }, StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> SsMethods = new HashSet<string>(new[] { "none", "aes-128-gcm", "aes-192-gcm", "aes-256-gcm", "chacha20-ietf-poly1305", "xchacha20-ietf-poly1305", "2022-blake3-aes-128-gcm", "2022-blake3-aes-256-gcm", "2022-blake3-chacha20-poly1305", "aes-128-ctr", "aes-192-ctr", "aes-256-ctr", "aes-128-cfb", "aes-192-cfb", "aes-256-cfb", "rc4-md5", "chacha20-ietf", "xchacha20" }, StringComparer.Ordinal);
        static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        static object ConvertElement(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    var map = new Dictionary<string, object>();
                    foreach (var property in value.EnumerateObject()) map[property.Name] = ConvertElement(property.Value);
                    return map;
                case JsonValueKind.Array:
                    var list = new ArrayList();
                    foreach (var item in value.EnumerateArray()) list.Add(ConvertElement(item));
                    return list;
                case JsonValueKind.String: return value.GetString() ?? throw new InvalidDataException("JSON 字符串无效。");
                case JsonValueKind.Number:
                    if (value.TryGetInt64(out var integer)) return integer;
                    // Do not round large integers/decimals through double during migration.
                    return value.Clone();
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                case JsonValueKind.Null: return value.Clone();
                default: throw new InvalidDataException("JSON 值无效。");
            }
        }

        public static ImportBatch ParseSingBoxText(string? text, bool filterGroups)
        {
            if (String.IsNullOrWhiteSpace(text)) throw new InvalidDataException("文件内容为空。");
            try
            {
                using var document = JsonDocument.Parse(text.TrimStart('\uFEFF'), new JsonDocumentOptions { MaxDepth = 128 });
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("JSON 根对象无效。");
                if (!root.TryGetProperty("outbounds", out var list) && !root.TryGetProperty("nodes", out list))
                    throw new InvalidDataException("缺少有效的 outbounds/nodes 数组。");
                if (list.ValueKind != JsonValueKind.Array) throw new InvalidDataException("缺少有效的 outbounds/nodes 数组。");
                var batch = new ImportBatch();
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object ||
                        !item.TryGetProperty("type", out var typeValue) || typeValue.ValueKind != JsonValueKind.String ||
                        !item.TryGetProperty("tag", out var tagValue) || tagValue.ValueKind != JsonValueKind.String)
                    { batch.Skipped++; continue; }
                    var type = typeValue.GetString();
                    var tag = tagValue.GetString();
                    if (String.IsNullOrWhiteSpace(type) || String.IsNullOrWhiteSpace(tag) || (filterGroups && NonProxy.Contains(type)))
                    { batch.Skipped++; continue; }
                    if (ConvertElement(item) is Dictionary<string, object> copy)
                    {
                        copy.Remove("provider");
                        batch.Nodes.Add(copy);
                    }
                }
                return batch;
            }
            catch (JsonException ex) { throw new InvalidDataException("JSON 格式无效。", ex); }
        }

        public static ImportBatch ParseV2RayNText(string? text)
        {
            if (String.IsNullOrWhiteSpace(text)) throw new InvalidDataException("文件内容为空。");
            var batch = new ImportBatch { Source = "v2rayN 分享链接 / 订阅导出文本" };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string rawLine in ExpandLines(text))
            {
                string line = rawLine.Trim().TrimStart('\uFEFF');
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith("//", StringComparison.Ordinal)) continue;
                try
                {
                    var node = ParseShareLink(line);
                    if (node == null) { batch.Skipped++; continue; }
                    if (node["tag"] is not string tag) throw new InvalidDataException("节点标签无效。");
                    string unique = tag;
                    int suffix = 2;
                    if (seen.Contains(tag)) batch.DuplicateTags = true;
                    while (!seen.Add(unique)) unique = tag + " [" + (suffix++).ToString(CultureInfo.InvariantCulture) + "]";
                    node["tag"] = unique;
                    batch.Nodes.Add(node);
                }
                catch (Exception ex) when (ex is InvalidDataException || ex is FormatException || ex is ArgumentException || ex is JsonException)
                { batch.Skipped++; }
            }
            if (batch.Nodes.Count == 0) throw new InvalidDataException("没有识别到可导入的分享链接。此入口用于分享链接与 Base64 文本；Clash YAML 请用订阅导入。当前支持 VMess、VLESS、Trojan、Shadowsocks、SOCKS、HTTP(S)、Hysteria、Hysteria2、TUIC 和 AnyTLS 单节点链接；订阅 URL 不会被程序联网获取。");
            return batch;
        }

        static string[] ExpandLines(string text)
        {
            text = text.Trim().TrimStart('\uFEFF');
            var first = text.Replace("\r", "").Split('\n');
            // Base64 subscriptions are sometimes wrapped at 76 columns.
            if (!text.Contains("://", StringComparison.Ordinal))
            {
                var decoded = TryBase64(String.Concat(first.Select(x => x.Trim())));
                if (decoded != null && decoded.Contains("://", StringComparison.Ordinal)) return decoded.Replace("\r", "").Split('\n');
            }
            return first;
        }

        static Dictionary<string, object>? ParseShareLink(string line)
        {
            _ = Decode(line);
            int sep = line.IndexOf("://", StringComparison.Ordinal);
            if (sep < 1) return null;
            string scheme = line.Substring(0, sep).ToLowerInvariant();
            string body = line.Substring(sep + 3);
            if (scheme == "vmess" && !body.Contains('@')) return ParseVmess(body);
            if (scheme == "ss") return ParseShadowsocks(body);
            if (scheme != "vmess" && scheme != "vless" && scheme != "trojan" && scheme != "hy2" && scheme != "hysteria2" && scheme != "tuic" && scheme != "anytls" && scheme != "socks" && scheme != "socks5" && scheme != "http" && scheme != "https" && scheme != "hysteria") return null;
            if ((scheme == "socks" || scheme == "socks5") && !body.Contains('@'))
            {
                int hash = body.IndexOf('#');
                string payload = hash < 0 ? body : body.Substring(0, hash);
                var legacy = TryBase64(payload);
                if (legacy != null && legacy.Contains('@')) line = scheme + "://" + legacy + (hash < 0 ? "" : body.Substring(hash));
            }
            var uri = new Uri(line, UriKind.Absolute);
            var q = Query(uri.Query);
            string tag = Decode(uri.Fragment.TrimStart('#'), true);
            switch (scheme)
            {
                case "vmess": return ParseVmessUri(uri, q, tag);
                case "vless": return ParseVless(uri, q, tag);
                case "trojan": return ParseTrojan(uri, q, tag);
                case "hy2": case "hysteria2": return ParseHysteria2(uri, q, tag);
                case "tuic": return ParseTuic(uri, q, tag);
                case "anytls": return ParseAnyTls(uri, q, tag);
                case "socks": case "socks5": return ParseSocks(uri, q, tag, false);
                case "http": case "https": return ParseSocks(uri, q, tag, true);
                case "hysteria": return ParseHysteria(uri, q, tag);
                default: return null;
            }
        }

        static Dictionary<string, object> ParseVmess(string body)
        {
            string decoded = TryBase64(body) ?? throw new InvalidDataException("VMess base64 无效。");
            using var document = JsonDocument.Parse(decoded, new JsonDocumentOptions { MaxDepth = 128 });
            var d = document.RootElement;
            if (d.ValueKind != JsonValueKind.Object) throw new InvalidDataException("VMess JSON 无效。");
            string net = Get(d, "net").ToLowerInvariant();
            string header = Get(d, "type");
            CheckTransportOptions(net, header, "");
            var node = BaseNode("vmess", Get(d, "ps"), Get(d, "add"), Port(Get(d, "port")),
                "uuid", Uuid(Get(d, "id")), "alter_id", Integer(Get(d, "aid", "0"), 0, Int32.MaxValue), "security", VmessSecurity(Get(d, "scy", "auto")));
            AddTransport(node, net, Get(d, "path"), Get(d, "host"), Get(d, "path"));
            string tls = Get(d, "tls").ToLowerInvariant();
            if (tls == "tls") node["tls"] = Tls(Get(d, "sni", Get(d, "host")), Flag(Get(d, "insecure")), Get(d, "fp"), alpn: Get(d, "alpn"));
            else if (tls.Length > 0 && tls != "none") throw new InvalidDataException("不支持此 VMess TLS 模式。");
            return node;
        }

        static Dictionary<string, object> ParseVmessUri(Uri u, Dictionary<string, string> q, string tag)
        {
            var node = BaseNode("vmess", tag, Host(u), Port(u), "uuid", Uuid(Decode(u.UserInfo)), "alter_id", 0, "security", VmessSecurity(Q(q, "encryption", "auto")));
            AddLinkTls(node, q, "none");
            AddLinkTransport(node, q);
            return node;
        }

        static Dictionary<string, object> ParseVless(Uri u, Dictionary<string, string> q, string tag)
        {
            if (!Q(q, "encryption", "none").Equals("none", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("sing-box 不支持此 VLESS encryption。");
            var node = BaseNode("vless", tag, Host(u), Port(u), "uuid", Uuid(Decode(u.UserInfo)), "packet_encoding", "xudp");
            string flow = Q(q, "flow");
            if (flow.Length > 0)
            {
                if (flow != "xtls-rprx-vision") throw new InvalidDataException("不支持此 VLESS flow。");
                node["flow"] = flow;
            }
            AddLinkTls(node, q, "none");
            AddLinkTransport(node, q);
            return node;
        }

        static Dictionary<string, object> ParseTrojan(Uri u, Dictionary<string, string> q, string tag)
        {
            var node = BaseNode("trojan", tag, Host(u), Port(u), "password", Required(Decode(u.UserInfo)));
            AddLinkTls(node, q, "tls");
            AddLinkTransport(node, q);
            return node;
        }

        static Dictionary<string, object> ParseShadowsocks(string body)
        {
            string tag = "";
            int hash = body.IndexOf('#');
            if (hash >= 0) { tag = Decode(body.Substring(hash + 1), true); body = body.Substring(0, hash); }
            string userInfo, serverPart;
            int at = body.LastIndexOf('@');
            bool encoded;
            if (at < 0)
            {
                string legacy = TryBase64(body) ?? throw new InvalidDataException("Shadowsocks base64 无效。");
                at = legacy.LastIndexOf('@');
                if (at < 1) throw new InvalidDataException("Shadowsocks 链接格式无效。");
                userInfo = legacy.Substring(0, at); serverPart = legacy.Substring(at + 1); encoded = true;
            }
            else
            {
                userInfo = Decode(body.Substring(0, at)); serverPart = body.Substring(at + 1); encoded = !userInfo.Contains(':');
                if (encoded) userInfo = TryBase64(userInfo) ?? throw new InvalidDataException("Shadowsocks userinfo 无效。");
            }
            int colon = userInfo.IndexOf(':');
            if (colon < 1) throw new InvalidDataException("Shadowsocks 加密方式或密码缺失。");
            var server = new Uri("ss://" + serverPart, UriKind.Absolute);
            if (server.UserInfo.Length > 0 || (server.AbsolutePath.Length > 0 && server.AbsolutePath != "/")) throw new InvalidDataException("Shadowsocks 地址无效。");
            string method = userInfo.Substring(0, colon);
            string password = userInfo.Substring(colon + 1);
            if (!SsMethods.Contains(method)) throw new InvalidDataException("sing-box 不支持此 Shadowsocks 加密方式。");
            if (encoded && method.StartsWith("2022-", StringComparison.Ordinal)) throw new InvalidDataException("SIP022 userinfo 必须使用明文百分号编码。");
            if (method != "none") Required(password);
            if (method.StartsWith("2022-", StringComparison.Ordinal))
            {
                int length = method == "2022-blake3-aes-128-gcm" ? 16 : 32;
                foreach (string key in password.Split(':')) if (Base64Bytes(key).Length != length) throw new InvalidDataException("Shadowsocks 2022 密钥长度无效。");
            }
            var node = BaseNode("shadowsocks", tag, Host(server), Port(server), "method", method, "password", password);
            string plugin = Q(Query(server.Query), "plugin");
            if (plugin.Length > 0)
            {
                int semicolon = plugin.IndexOf(';');
                string name = semicolon < 0 ? plugin : plugin.Substring(0, semicolon);
                if (name == "simple-obfs") name = "obfs-local";
                if (name != "obfs-local" && name != "v2ray-plugin") throw new InvalidDataException("sing-box 不支持此 Shadowsocks 插件。");
                node["plugin"] = name;
                node["plugin_opts"] = semicolon < 0 ? "" : plugin.Substring(semicolon + 1);
            }
            return node;
        }

        static Dictionary<string, object> ParseHysteria2(Uri u, Dictionary<string, string> q, string tag)
        {
            var node = BaseNode("hysteria2", tag, Host(u), Port(u, 443), "password", Decode(u.UserInfo));
            node["tls"] = QuicTls(q);
            string obfs = Q(q, "obfs");
            if (obfs.Length > 0)
            {
                if (obfs != "salamander" && obfs != "gecko") throw new InvalidDataException("不支持此 Hysteria2 obfs。");
                node["obfs"] = D("type", obfs, "password", Required(Q(q, "obfs-password", Q(q, "obfs_password"))));
            }
            if (Q(q, "mport").Length > 0) throw new InvalidDataException("暂不支持多端口分享链接。");
            return node;
        }

        static Dictionary<string, object> ParseTuic(Uri u, Dictionary<string, string> q, string tag)
        {
            string user = Decode(u.UserInfo);
            int colon = user.IndexOf(':');
            string id = colon < 0 ? user : user.Substring(0, colon);
            string password = colon < 0 ? Q(q, "password") : user.Substring(colon + 1);
            string congestion = Q(q, "congestion_control", "bbr"), relay = Q(q, "udp_relay_mode", "native");
            if (congestion != "bbr" && congestion != "cubic" && congestion != "new_reno") throw new InvalidDataException("TUIC 拥塞控制无效。");
            if (relay != "native" && relay != "quic") throw new InvalidDataException("TUIC UDP 模式无效。");
            return BaseNode("tuic", tag, Host(u), Port(u), "uuid", Uuid(id), "password", Required(password), "congestion_control", congestion, "udp_relay_mode", relay, "tls", QuicTls(q));
        }

        static Dictionary<string, object> ParseAnyTls(Uri u, Dictionary<string, string> q, string tag)
        {
            return BaseNode("anytls", tag, Host(u), Port(u), "password", Required(Decode(u.UserInfo)), "tls", Tls(Q(q, "sni", Q(q, "peer")), Insecure(q), Q(q, "fp"), alpn: Q(q, "alpn")));
        }

        static Dictionary<string, object> ParseHysteria(Uri u, Dictionary<string, string> q, string tag)
        {
            if (Q(q, "protocol", "udp") != "udp") throw new InvalidDataException("sing-box 不支持此 Hysteria 协议。");
            // Hysteria 1 auth lives in the query in its official URI scheme.
            var node = BaseNode("hysteria", tag, Host(u), Port(u), "auth_str", Q(q, "auth", Decode(u.UserInfo)),
                "up_mbps", Integer(Q(q, "upmbps", Q(q, "up")), 1, Int32.MaxValue),
                "down_mbps", Integer(Q(q, "downmbps", Q(q, "down")), 1, Int32.MaxValue));
            if (Q(q, "obfs").Length > 0) node["obfs"] = Q(q, "obfs"); // v1 XPlus is a string, NOT a v2 salamander object.
            node["tls"] = QuicTls(q);
            if (Q(q, "mport").Length > 0) throw new InvalidDataException("暂不支持多端口分享链接。");
            return node;
        }

        static Dictionary<string, object> ParseSocks(Uri u, Dictionary<string, string> q, string tag, bool http)
        {
            if (u.AbsolutePath.Length > 0 && u.AbsolutePath != "/") throw new InvalidDataException("仅支持代理端点，不导入 HTTP 订阅 URL。");
        if (http && q.Keys.Any(key => key is not ("sni" or "insecure" or "allowInsecure" or "skip-cert-verify" or "fp" or "alpn")))
                throw new InvalidDataException("HTTP 链接包含订阅或未知参数，不作为代理端点导入。");
            var node = BaseNode(http ? "http" : "socks", tag, Host(u), Port(u));
            string user = Decode(u.UserInfo);
            if (!http && user.Length > 0 && !user.Contains(':')) user = TryBase64(user) ?? user;
            int colon = user.IndexOf(':');
            if (colon >= 0) { node["username"] = user.Substring(0, colon); node["password"] = user.Substring(colon + 1); }
            else if (user.Length > 0) node["username"] = user;
            if (!http) node["version"] = "5";
            if (http && u.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) node["tls"] = Tls(Q(q, "sni"), Insecure(q), Q(q, "fp"), alpn: Q(q, "alpn"));
            return node;
        }

        static void AddLinkTls(Dictionary<string, object> node, Dictionary<string, string> q, string fallback)
        {
            string security = Q(q, "security", fallback).ToLowerInvariant();
            if (security == "none" || security.Length == 0) return;
            if (security != "tls" && security != "reality") throw new InvalidDataException("不支持此 TLS 模式。");
            node["tls"] = Tls(Q(q, "sni", Q(q, "serverName", Q(q, "peer"))), Insecure(q), Q(q, "fp", security == "reality" ? "chrome" : ""),
                security == "reality" ? Required(Q(q, "pbk")) : null, security == "reality" ? Q(q, "sid") : null, Q(q, "alpn"));
        }

        static void AddLinkTransport(Dictionary<string, object> node, Dictionary<string, string> q)
        {
            string type = Q(q, "type").ToLowerInvariant();
            CheckTransportOptions(type, Q(q, "headerType"), Q(q, "mode"));
            if (type == "grpc" && Q(q, "authority").Length > 0) throw new InvalidDataException("暂不支持 gRPC authority。");
            AddTransport(node, type, Q(q, "path"), Q(q, "host"), Q(q, "serviceName", Q(q, "service_name")));
        }

        static void CheckTransportOptions(string type, string header, string mode)
        {
            if ((type.Length == 0 || type == "tcp" || type == "raw") && header.Length > 0 && header != "none") throw new InvalidDataException("不支持 TCP HTTP 伪装。");
            if (type == "grpc" && (header == "multi" || mode == "multi")) throw new InvalidDataException("不支持 gRPC multi 模式。");
        }

        static void AddTransport(Dictionary<string, object> node, string type, string path, string host, string service)
        {
            type = type.ToLowerInvariant();
            switch (type)
            {
                case "": case "tcp": case "raw": case "none": return;
                case "ws":
                    var headers = new Dictionary<string, object>();
                    if (!String.IsNullOrWhiteSpace(host)) headers["Host"] = host;
                    node["transport"] = D("type", "ws", "path", path.Length == 0 ? "/" : path, "headers", headers);
                    return;
                case "grpc": node["transport"] = D("type", "grpc", "service_name", service); return;
                case "httpupgrade": node["transport"] = D("type", "httpupgrade", "path", path.Length == 0 ? "/" : path, "host", host); return;
                case "h2": case "http": node["transport"] = D("type", "http", "host", host.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), "path", path.Length == 0 ? "/" : path); return;
                default: throw new InvalidDataException("sing-box 不支持此分享链接传输格式。");
            }
        }

        static Dictionary<string, object> QuicTls(Dictionary<string, string> q)
        {
            // uTLS impersonation is TCP-only, not the QUIC certificate fingerprint.
            var tls = Tls(Q(q, "sni", Q(q, "peer")), Insecure(q), "", alpn: Q(q, "alpn"));
            if (Q(q, "pinSHA256").Length > 0) throw new InvalidDataException("暂不支持证书整证 SHA256 pin（不可误映射为公钥 SHA256）。");
            if (Q(q, "ech").Length > 0) tls["ech"] = D("enabled", true, "config", new[] { Q(q, "ech") });
            return tls;
        }

        static Dictionary<string, object> Tls(string sni, bool insecure, string fingerprint, string? publicKey = null, string? shortId = null, string alpn = "")
        {
            var tls = D("enabled", true, "insecure", insecure);
            if (!String.IsNullOrWhiteSpace(sni)) tls["server_name"] = sni;
            if (!String.IsNullOrWhiteSpace(fingerprint)) tls["utls"] = D("enabled", true, "fingerprint", fingerprint);
            if (publicKey != null)
            {
                if (Base64Bytes(publicKey).Length != 32) throw new InvalidDataException("Reality 公钥长度无效。");
                string sid = shortId ?? "";
                if (sid.Length > 16 || sid.Length % 2 != 0 || sid.Any(c => !Uri.IsHexDigit(c))) throw new InvalidDataException("Reality short_id 无效。");
                tls["reality"] = D("enabled", true, "public_key", publicKey, "short_id", sid);
            }
            if (alpn.Length > 0) tls["alpn"] = alpn.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return tls;
        }

        static Dictionary<string, object> BaseNode(string type, string tag, string server, int port, params object[] args)
        {
            server = Required(server).Trim('[', ']');
            if (Uri.CheckHostName(server) == UriHostNameType.Unknown) throw new InvalidDataException("服务器地址无效。");
            if (port < 1 || port > 65535) throw new InvalidDataException("服务器端口无效。");
            if (String.IsNullOrWhiteSpace(tag)) tag = (server.Contains(':') ? "[" + server + "]" : server) + ":" + port.ToString(CultureInfo.InvariantCulture);
            var d = D("type", type, "tag", tag, "server", server, "server_port", port);
            foreach (var pair in D(args)) d[pair.Key] = pair.Value;
            return d;
        }

        static string Host(Uri u) => u.IdnHost.Trim('[', ']');
        static int Port(Uri u, int fallback = -1) => u.Port == -1 ? Port(fallback.ToString(CultureInfo.InvariantCulture)) : Port(u.Port.ToString(CultureInfo.InvariantCulture));
        static int Port(string s) => Integer(s, 1, 65535);
        static int Integer(string s, int minimum, int maximum)
        {
            if (!Int32.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < minimum || n > maximum) throw new InvalidDataException("数值参数缺失或无效。");
            return n;
        }
        static string Required(string s) => !String.IsNullOrWhiteSpace(s) ? s : throw new InvalidDataException("必需参数缺失。");
        static string Uuid(string s) => Guid.TryParse(s, out var id) ? id.ToString("D") : throw new InvalidDataException("UUID 缺失或无效。");
        static string VmessSecurity(string s)
        {
            s = s.ToLowerInvariant();
            if (s == "auto" || s == "none" || s == "zero" || s == "aes-128-gcm" || s == "chacha20-poly1305") return s;
            throw new InvalidDataException("VMess security 无效。");
        }
        static bool Flag(string s) => s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase);
        static bool Insecure(Dictionary<string, string> q) => Flag(Q(q, "insecure")) || Flag(Q(q, "allowInsecure")) || Flag(Q(q, "skip-cert-verify"));

        static Dictionary<string, string> Query(string query)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string pair in query.TrimStart('?').Split('&'))
            {
                if (pair.Length == 0) continue;
                int i = pair.IndexOf('=');
                d[Decode(i < 0 ? pair : pair.Substring(0, i), true)] = Decode(i < 0 ? "" : pair.Substring(i + 1), true);
            }
            return d;
        }
        static string Q(Dictionary<string, string> q, string key, string fallback = "") => q.TryGetValue(key, out var value) ? value : fallback;
        static string Get(JsonElement d, string key, string fallback = "")
        {
            if (!d.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return fallback;
            if (v.ValueKind == JsonValueKind.String) return v.GetString() is string s && s.Length > 0 ? s : fallback;
            if (v.ValueKind == JsonValueKind.Number && (key == "port" || key == "aid")) return v.GetRawText();
            throw new InvalidDataException("VMess 参数类型无效。");
        }
        static string Decode(string s, bool form = false)
        {
            for (int i = 0; i < s.Length; i++)
                if (s[i] == '%' && (i + 2 >= s.Length || !Uri.IsHexDigit(s[i + 1]) || !Uri.IsHexDigit(s[i + 2]))) throw new InvalidDataException("百分号编码无效。");
            // '+' is literal in userinfo/passwords. Only query/tag use form decoding.
            return Uri.UnescapeDataString(form ? s.Replace("+", "%20") : s);
        }
        static byte[] Base64Bytes(string s)
        {
            string v = Decode(s).Trim().Replace('-', '+').Replace('_', '/');
            if (v.Length % 4 == 1) throw new FormatException("Base64 长度无效。");
            return Convert.FromBase64String(v.PadRight(v.Length + (4 - v.Length % 4) % 4, '='));
        }
        static string? TryBase64(string s)
        {
            try { return StrictUtf8.GetString(Base64Bytes(s)); }
            catch (Exception ex) when (ex is FormatException || ex is ArgumentException || ex is InvalidDataException) { return null; }
        }
        static Dictionary<string, object> D(params object[] pairs)
        {
            if (pairs.Length % 2 != 0) throw new ArgumentException("键值参数数量无效。", nameof(pairs));
            var d = new Dictionary<string, object>();
            for (int i = 0; i < pairs.Length; i += 2)
            {
                if (pairs[i] is not string key || key.Length == 0 || pairs[i + 1] is not object value) throw new ArgumentException("键值参数无效。", nameof(pairs));
                d[key] = value;
            }
            return d;
        }
    }
}
