using System.Text;
using MSLX.SDK.IServices;
using Newtonsoft.Json.Linq;

namespace MSLX.Plugin.AstrBotBridge.Services;

/// <summary>隧道内单个代理（连接）的公开信息，字段与 MSLX 隧道管理页一致。</summary>
public sealed class TunnelProxyInfo
{
    public string ProxyName { get; init; } = "";
    public string Type { get; init; } = "";
    public string LocalAddress { get; init; } = "";
    public string RemoteAddressMain { get; init; } = "";
    public string RemoteAddressBackup { get; init; } = "";

    /// <summary>是否为 P2P（xtcp）联机隧道：remoteAddressMain 表示房间密钥而非可拨号地址。</summary>
    public bool IsP2P => Type.Contains("xtcp", StringComparison.OrdinalIgnoreCase);
}

/// <summary>隧道管理中的单个隧道信息。</summary>
public sealed class TunnelInfo
{
    public int Id { get; init; }
    public string Name { get; init; } = "";
    public string Service { get; init; } = "";
    public string ConfigType { get; init; } = "";
    public List<string> Tags { get; init; } = new();
    public bool Running { get; init; }
    public List<TunnelProxyInfo> Proxies { get; init; } = new();
    public string? ParseMessage { get; init; }
}

/// <summary>绑定到某个实例的隧道信息及推导出的公网地址。</summary>
public sealed record ServerTunnelInfo(List<object> Tunnels, List<object> Addresses, List<string> PublicAddresses);

/// <summary>
/// 读取 MSLX 隧道管理（FRP）信息：隧道列表、运行状态与 frpc 配置解析出的连接地址。
/// 解析逻辑与宿主 FrpController.GetFrpInfo 保持一致，确保与「隧道管理」页面显示相同。
/// 插件不引入 TOML 第三方库（避免依赖合并与宿主类型冲突），内置轻量解析器只提取用到的字段。
/// </summary>
public class TunnelService
{
    private readonly IFrpProcessService _frp;

    public TunnelService(IFrpProcessService frp)
    {
        _frp = frp;
    }

    // ==================== 读取隧道 ====================

    public List<TunnelInfo> GetTunnels()
    {
        var result = new List<TunnelInfo>();
        try
        {
            var list = SDK.MSLX.Config.Frp.ReadFrpList();
            foreach (var item in list)
            {
                if (item is JObject obj) result.Add(BuildTunnelInfo(obj));
            }
        }
        catch (Exception ex)
        {
            SDK.MSLX.Logger.Warn($"[AstrBotBridge] 读取隧道列表失败: {ex.Message}");
        }
        return result;
    }

    public TunnelInfo? GetTunnel(int id)
    {
        try
        {
            var meta = SDK.MSLX.Config.Frp.GetFrpConfig(id);
            return meta == null ? null : BuildTunnelInfo(meta);
        }
        catch (Exception ex)
        {
            SDK.MSLX.Logger.Warn($"[AstrBotBridge] 读取隧道 {id} 失败: {ex.Message}");
            return null;
        }
    }

    private TunnelInfo BuildTunnelInfo(JObject meta)
    {
        int id = meta["ID"]?.Value<int>() ?? 0;
        bool running = false;
        try { running = _frp.IsFrpRunning(id); } catch { /* 进程服务异常时按未运行处理 */ }

        string configType = meta["ConfigType"]?.ToString() ?? "";
        var (proxies, parseMessage) = ParseProxies(id, configType);
        return new TunnelInfo
        {
            Id = id,
            Name = meta["Name"]?.ToString() ?? "",
            Service = meta["Service"]?.ToString() ?? "",
            ConfigType = configType,
            Tags = ParseTags(meta["Tags"]),
            Running = running,
            Proxies = proxies,
            ParseMessage = parseMessage
        };
    }

    private static List<string> ParseTags(JToken? rawTags) => rawTags switch
    {
        JArray arr => arr.Select(t => t.ToString()).ToList(),
        JValue val when val.Value is string str => str
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
        _ => new List<string>()
    };

    // ==================== 解析 frpc.toml ====================

    private static (List<TunnelProxyInfo> Proxies, string? ParseMessage) ParseProxies(int id, string configType)
    {
        var proxies = new List<TunnelProxyInfo>();
        if (!string.Equals(configType, "toml", StringComparison.OrdinalIgnoreCase))
            return (proxies, "非 TOML 格式，无法解析连接地址");

        string configPath = Path.Combine(
            SDK.MSLX.Config.GetAppConfigPath(), "Frpc", id.ToString(), $"frpc.{configType.ToLowerInvariant()}");
        if (!System.IO.File.Exists(configPath))
            return (proxies, "配置文件丢失");

        try
        {
            string tomlContent = System.IO.File.ReadAllText(configPath);
            var doc = MiniToml.Parse(tomlContent);

            string serverAddr = "未知";
            if (doc.Root.TryGetValue("serverAddr", out var serverAddrVal))
                serverAddr = serverAddrVal;

            // MSLFrp 特有的域名字段与 IP 字段
            string? remoteDomain = null;
            string? remoteIp = null;
            if (doc.Tables.TryGetValue("metadatas", out var metaTable))
            {
                if (metaTable.TryGetValue("mslFrpRemoteDomain", out var domainVal)) remoteDomain = domainVal;
                if (metaTable.TryGetValue("mslFrpRemoteIp", out var ipVal)) remoteIp = ipVal;
            }

            if (doc.Arrays.TryGetValue("proxies", out var proxyList))
            {
                foreach (var proxyItem in proxyList)
                {
                    string name = GetValue(proxyItem, "name", "Unknown");
                    string type = GetValue(proxyItem, "type", "Unknown");
                    string localIp = GetValue(proxyItem, "localIP", "127.0.0.1");
                    string localPort = GetValue(proxyItem, "localPort", "?");
                    string remotePort = GetValue(proxyItem, "remotePort", "?");

                    // 联机类型隧道特化处理：与宿主 FrpController 一致，xtcp 的地址字段表示房间密钥
                    if (type == "xtcp")
                        serverAddr = GetValue(proxyItem, "secretKey", "Unknown");

                    string mainHost = !string.IsNullOrEmpty(remoteDomain) ? remoteDomain! : serverAddr;
                    string backupHost = !string.IsNullOrEmpty(remoteIp) ? remoteIp! : serverAddr;

                    proxies.Add(new TunnelProxyInfo
                    {
                        ProxyName = name,
                        Type = type,
                        LocalAddress = $"{localIp}:{localPort}",
                        RemoteAddressMain = type != "xtcp" ? $"{mainHost}:{remotePort}" : mainHost,
                        RemoteAddressBackup = type != "xtcp" ? $"{backupHost}:{remotePort}" : serverAddr
                    });
                }
            }

            // 获取 visitors 列表（联机房间的访客）
            if (doc.Arrays.TryGetValue("visitors", out var visitorList))
            {
                foreach (var visitorItem in visitorList)
                {
                    string name = GetValue(visitorItem, "serverName", "Unknown");
                    string type = GetValue(visitorItem, "type", "xtcp");
                    string localIp = GetValue(visitorItem, "bindAddr", "127.0.0.1");
                    string localPort = GetValue(visitorItem, "bindPort", "?");
                    serverAddr = GetValue(visitorItem, "secretKey", "Unknown");

                    string mainHost = !string.IsNullOrEmpty(remoteDomain) ? remoteDomain! : serverAddr;

                    proxies.Add(new TunnelProxyInfo
                    {
                        ProxyName = name,
                        Type = $"{type} - Visitors",
                        LocalAddress = $"{localIp}:{localPort}",
                        RemoteAddressMain = mainHost,
                        RemoteAddressBackup = serverAddr
                    });
                }
            }
        }
        catch (Exception ex)
        {
            return (proxies, $"配置文件解析失败: {ex.Message}");
        }

        return (proxies, null);
    }

    private static string GetValue(Dictionary<string, string> table, string key, string defaultValue)
        => table.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value) ? value : defaultValue;

    /// <summary>
    /// 轻量 TOML 子集解析器：支持 [table]、[[array.of.tables]]、key = "str"/'str'/number/bool 与注释。
    /// 仅用于提取 frpc 配置中的少数字段，不追求完整 TOML 规范覆盖。
    /// </summary>
    private sealed class MiniToml
    {
        public Dictionary<string, string> Root { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, string>> Tables { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<Dictionary<string, string>>> Arrays { get; } = new(StringComparer.Ordinal);

        public static MiniToml Parse(string content)
        {
            var doc = new MiniToml();
            Dictionary<string, string> current = doc.Root;

            foreach (var rawLine in content.Split('\n'))
            {
                string line = StripComment(rawLine).Trim();
                if (line.Length == 0) continue;

                if (line.StartsWith("[[", StringComparison.Ordinal) && line.EndsWith("]]", StringComparison.Ordinal))
                {
                    string arrayName = line[2..^2].Trim();
                    if (!doc.Arrays.TryGetValue(arrayName, out var list))
                    {
                        list = new List<Dictionary<string, string>>();
                        doc.Arrays[arrayName] = list;
                    }
                    current = new Dictionary<string, string>(StringComparer.Ordinal);
                    list.Add(current);
                    continue;
                }

                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    string tableName = line[1..^1].Trim();
                    current = new Dictionary<string, string>(StringComparer.Ordinal);
                    doc.Tables[tableName] = current;
                    continue;
                }

                int eq = IndexOfUnquoted(line, '=');
                if (eq <= 0) continue;

                string key = UnquoteKey(line[..eq].Trim());
                string value = ParseValue(line[(eq + 1)..].Trim());
                current[key] = value;
            }

            return doc;
        }

        /// <summary>移除引号外部的 # 注释。</summary>
        private static string StripComment(string line)
        {
            bool inBasic = false, inLiteral = false, escaped = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (inBasic)
                {
                    if (escaped) { escaped = false; continue; }
                    if (c == '\\') { escaped = true; continue; }
                    if (c == '"') inBasic = false;
                }
                else if (inLiteral)
                {
                    if (c == '\'') inLiteral = false;
                }
                else if (c == '"') inBasic = true;
                else if (c == '\'') inLiteral = true;
                else if (c == '#') return line[..i];
            }
            return line;
        }

        private static int IndexOfUnquoted(string text, char target)
        {
            bool inBasic = false, inLiteral = false, escaped = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (inBasic)
                {
                    if (escaped) { escaped = false; continue; }
                    if (c == '\\') { escaped = true; continue; }
                    if (c == '"') inBasic = false;
                }
                else if (inLiteral)
                {
                    if (c == '\'') inLiteral = false;
                }
                else if (c == '"') inBasic = true;
                else if (c == '\'') inLiteral = true;
                else if (c == target) return i;
            }
            return -1;
        }

        private static string UnquoteKey(string key)
        {
            if (key.Length >= 2 && ((key[0] == '"' && key[^1] == '"') || (key[0] == '\'' && key[^1] == '\'')))
                return key[1..^1];
            return key;
        }

        private static string ParseValue(string value)
        {
            if (value.Length == 0) return "";
            if (value[0] == '"') return ParseBasicString(value);
            if (value[0] == '\'') return ParseLiteralString(value);
            // 数字、布尔或复合值：按原文返回（本场景只用到数字端口等）
            return value;
        }

        private static string ParseBasicString(string value)
        {
            var sb = new StringBuilder();
            for (int i = 1; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '"') break;
                if (c != '\\') { sb.Append(c); continue; }
                if (++i >= value.Length) break;
                char esc = value[i];
                switch (esc)
                {
                    case 'b': sb.Append('\b'); break;
                    case 't': sb.Append('\t'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'r': sb.Append('\r'); break;
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case 'u':
                        if (i + 4 < value.Length && TryParseHex(value.AsSpan(i + 1, 4), out int u1))
                        {
                            sb.Append((char)u1);
                            i += 4;
                        }
                        break;
                    case 'U':
                        if (i + 8 < value.Length && TryParseHex(value.AsSpan(i + 1, 8), out int u2))
                        {
                            sb.Append(char.ConvertFromUtf32(u2));
                            i += 8;
                        }
                        break;
                    default: sb.Append(esc); break;
                }
            }
            return sb.ToString();
        }

        private static string ParseLiteralString(string value)
        {
            int end = value.IndexOf('\'', 1);
            return end > 0 ? value[1..end] : value[1..];
        }

        private static bool TryParseHex(ReadOnlySpan<char> span, out int value)
        {
            value = 0;
            foreach (char c in span)
            {
                value <<= 4;
                if (c >= '0' && c <= '9') value |= c - '0';
                else if (c >= 'a' && c <= 'f') value |= c - 'a' + 10;
                else if (c >= 'A' && c <= 'F') value |= c - 'A' + 10;
                else return false;
            }
            return true;
        }
    }

    // ==================== 实例绑定地址推导 ====================

    public static List<int> ParseBoundTunnelIds(string? bindFrpId)
    {
        var ids = new List<int>();
        if (string.IsNullOrWhiteSpace(bindFrpId)) return ids;
        foreach (var part in bindFrpId.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, out int id) && id > 0 && !ids.Contains(id)) ids.Add(id);
        }
        return ids;
    }

    /// <summary>解析 frpc 本地映射地址（如 127.0.0.1:25565）中的端口。</summary>
    public static int? ExtractPort(string? localAddress)
    {
        if (string.IsNullOrWhiteSpace(localAddress)) return null;
        string s = localAddress.Trim();
        int idx = s.LastIndexOf(':');
        if (idx < 0 || idx == s.Length - 1) return null;
        string portText = s[(idx + 1)..].Trim();
        return int.TryParse(portText, out int port) && port > 0 && port <= 65535 ? port : null;
    }

    /// <summary>
    /// 汇总实例关联的内网穿透隧道与连接地址：
    /// 优先使用实例配置的 BindFrpId；若未绑定（或绑定隧道解析不到可用地址），
    /// 再按实例本地监听端口（server.properties 的 server-port 等）匹配隧道管理中的隧道。
    /// </summary>
    public ServerTunnelInfo BuildServerTunnels(
        string? bindFrpId,
        List<TunnelInfo>? tunnelCache = null,
        IReadOnlyCollection<int>? serverPorts = null)
    {
        var tunnelsJson = new List<object>();
        var addressesJson = new List<object>();
        var publicAddresses = new List<string>();
        var includedIds = new HashSet<int>();

        var allTunnels = tunnelCache ?? GetTunnels();
        var byId = new Dictionary<int, TunnelInfo>();
        foreach (var t in allTunnels) byId[t.Id] = t;

        void AppendTunnel(TunnelInfo t, string matchedBy)
        {
            if (!includedIds.Add(t.Id)) return;
            tunnelsJson.Add(ToJson(t, matchedBy));
            foreach (var p in t.Proxies)
            {
                addressesJson.Add(new
                {
                    tunnelId = t.Id,
                    tunnelName = t.Name,
                    tunnelRunning = t.Running,
                    matchedBy,
                    proxyName = p.ProxyName,
                    type = p.Type,
                    localAddress = p.LocalAddress,
                    remoteAddressMain = p.RemoteAddressMain,
                    remoteAddressBackup = p.RemoteAddressBackup,
                    isP2P = p.IsP2P
                });

                if (!p.IsP2P && IsUsableAddress(p.RemoteAddressMain) && !publicAddresses.Contains(p.RemoteAddressMain))
                    publicAddresses.Add(p.RemoteAddressMain);
            }
        }

        foreach (int id in ParseBoundTunnelIds(bindFrpId))
        {
            if (!byId.TryGetValue(id, out var t))
            {
                tunnelsJson.Add(new
                {
                    id,
                    name = "",
                    service = "",
                    configType = "",
                    tags = new List<string>(),
                    running = false,
                    matchedBy = "bind",
                    proxies = new List<object>(),
                    publicAddresses = new List<string>(),
                    parseMessage = "隧道管理中找不到该隧道配置"
                });
                continue;
            }
            AppendTunnel(t, "bind");
        }

        // 未绑定隧道（或绑定隧道没有解析出可用地址）时，按服务器本地端口自动匹配内网穿透隧道
        if (publicAddresses.Count == 0 && serverPorts != null && serverPorts.Count > 0)
        {
            foreach (var t in allTunnels)
            {
                if (includedIds.Contains(t.Id)) continue;
                bool portMatch = t.Proxies.Any(p =>
                    !p.IsP2P && ExtractPort(p.LocalAddress) is int port && serverPorts.Contains(port));
                if (portMatch) AppendTunnel(t, "port");
            }
        }

        return new ServerTunnelInfo(tunnelsJson, addressesJson, publicAddresses);
    }

    /// <summary>过滤配置缺失时产生的占位地址（如 "未知:?"、"Unknown:25565"）。</summary>
    public static bool IsUsableAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return false;
        string s = address.Trim();
        if (s.Contains("未知", StringComparison.Ordinal)) return false;
        if (s.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase)) return false;
        if (s.EndsWith(":?", StringComparison.Ordinal) || s.EndsWith(":-", StringComparison.Ordinal)) return false;
        return true;
    }

    // ==================== 对外 JSON 形状 ====================

    public object ToJson(TunnelInfo t) => ToJson(t, null);

    public object ToJson(TunnelInfo t, string? matchedBy) => new
    {
        id = t.Id,
        name = t.Name,
        service = t.Service,
        configType = t.ConfigType,
        tags = t.Tags,
        running = t.Running,
        matchedBy,
        proxies = t.Proxies.Select(ToProxyJson).ToList(),
        publicAddresses = t.Proxies
            .Where(p => !p.IsP2P && IsUsableAddress(p.RemoteAddressMain))
            .Select(p => p.RemoteAddressMain)
            .Distinct()
            .ToList(),
        parseMessage = t.ParseMessage
    };

    private static object ToProxyJson(TunnelProxyInfo p) => new
    {
        proxyName = p.ProxyName,
        type = p.Type,
        localAddress = p.LocalAddress,
        remoteAddressMain = p.RemoteAddressMain,
        remoteAddressBackup = p.RemoteAddressBackup,
        isP2P = p.IsP2P
    };
}
