using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using MSLX.SDK;
using Newtonsoft.Json.Linq;

namespace MSLX.Plugin.AstrBotBridge.Services;

/// <summary>
/// 桥接全局状态：插件配置读写（带短 TTL 缓存）、令牌管理、IP 白名单、
/// 速率限制、操作审计日志与实例生命周期事件流。
/// </summary>
public class BridgeState
{
    private const string KeyBridgeToken = "BridgeToken";
    private const string KeyAllowIps = "AllowIps";
    private const string KeyEnableAudit = "EnableAuditLog";
    private const string KeyMaxAuditEntries = "MaxAuditEntries";
    private const string KeyRateLimitPerMinute = "RateLimitPerMinute";
    private const string KeyAllowDeleteServer = "AllowDeleteServer";
    private const string KeyAllowConsoleCommand = "AllowConsoleCommand";
    private const string KeyBlockedCommandPatterns = "BlockedCommandPatterns";

    private const int ConfigCacheTtlMs = 3000;

    private readonly object _configLock = new();
    private JObject? _configCache;
    private long _configCacheStamp;

    // ---- 审计日志 ----
    private readonly ConcurrentQueue<BridgeAuditEntry> _auditQueue = new();

    // ---- 事件流（供 AstrBot 轮询） ----
    private readonly ConcurrentQueue<BridgeEventEntry> _eventQueue = new();
    private long _eventSeq;

    // ---- 玩家聊天流（供 AstrBot 轮询转发到群聊） ----
    private readonly ConcurrentQueue<BridgeChatEntry> _chatQueue = new();
    private long _chatSeq;

    /// <summary>本次插件进程的聊天流标识；桥接/宿主重启后会变化，客户端据此重置游标。</summary>
    public string ChatStreamId { get; } = Guid.NewGuid().ToString("N");

    // ---- 速率限制（每 IP 固定窗口） ----
    private sealed class RateWindow
    {
        public long WindowStartMs;
        public int Count;
    }

    private readonly ConcurrentDictionary<string, RateWindow> _rateWindows = new();
    private long _lastRateCleanupMs;

    // ==================== 配置 ====================

    private JObject ConfigSnapshot()
    {
        long now = Environment.TickCount64;
        var cached = _configCache;
        if (cached != null && now - _configCacheStamp < ConfigCacheTtlMs)
        {
            return cached;
        }

        lock (_configLock)
        {
            now = Environment.TickCount64;
            if (_configCache != null && now - _configCacheStamp < ConfigCacheTtlMs)
            {
                return _configCache;
            }

            var fresh = MSLXPluginEntry.Instance.Config().ReadConfig() ?? new JObject();
            _configCache = fresh;
            _configCacheStamp = now;
            return fresh;
        }
    }

    private void InvalidateConfigCache()
    {
        lock (_configLock)
        {
            _configCache = null;
            _configCacheStamp = 0;
        }
    }

    public string GetConfigString(string key, string defaultValue)
    {
        var v = ConfigSnapshot()[key];
        return v?.Type == JTokenType.String ? v.Value<string>()! : (v?.ToString() ?? defaultValue);
    }

    public bool GetConfigBool(string key, bool defaultValue)
    {
        var v = ConfigSnapshot()[key];
        return v?.Type == JTokenType.Boolean ? v.Value<bool>() : defaultValue;
    }

    public int GetConfigInt(string key, int defaultValue)
    {
        var v = ConfigSnapshot()[key];
        return v?.Type == JTokenType.Integer ? v.Value<int>() : defaultValue;
    }

    public List<string> GetConfigList(string key)
    {
        var v = ConfigSnapshot()[key];
        if (v is JArray arr)
        {
            return arr.Select(t => t.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        }
        // 兼容逗号分隔字符串
        var s = v?.ToString();
        if (string.IsNullOrWhiteSpace(s)) return new List<string>();
        return s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
    }

    public void WriteConfigValues(IEnumerable<(string Key, JToken Value)> values)
    {
        lock (_configLock)
        {
            var config = MSLXPluginEntry.Instance.Config().ReadConfig() ?? new JObject();
            foreach (var (key, value) in values)
            {
                config[key] = value;
            }
            MSLXPluginEntry.Instance.Config().WriteConfig(config);
            _configCache = config;
            _configCacheStamp = Environment.TickCount64;
        }
    }

    // ==================== 令牌 ====================

    /// <summary>确保已生成桥接令牌；不存在则生成 256bit Base64Url 随机串。</summary>
    public string EnsureToken()
    {
        var token = GetConfigString(KeyBridgeToken, "");
        if (!string.IsNullOrWhiteSpace(token)) return token;

        token = GenerateToken();
        WriteConfigValues(new List<(string, JToken)> { (KeyBridgeToken, token) });
        SDK.MSLX.Logger.Info("[AstrBotBridge] 已生成新的桥接令牌，请前往插件设置页查看。");
        return token;
    }

    public string RegenerateToken()
    {
        var token = GenerateToken();
        WriteConfigValues(new List<(string, JToken)> { (KeyBridgeToken, token) });
        SDK.MSLX.Logger.Warn("[AstrBotBridge] 桥接令牌已被管理员重置，旧令牌立即失效。");
        return token;
    }

    private static string GenerateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>恒定时间字符串比较，防时序侧信道。</summary>
    private static bool FixedTimeEquals(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    // ==================== 鉴权 ====================

    public enum AuthCode
    {
        Allowed,
        IpForbidden,
        RateLimited,
        BadToken,
        NotConfigured
    }

    public sealed record AuthResult(AuthCode Code, string ClientIp, string Message)
    {
        public int HttpStatusCode => Code switch
        {
            AuthCode.Allowed => 200,
            AuthCode.IpForbidden => 403,
            AuthCode.RateLimited => 429,
            AuthCode.NotConfigured => 503,
            _ => 401
        };
    }

    public AuthResult AuthorizeBridgeRequest(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        // 1. IP 白名单（为空表示不限制）
        var allowIps = GetConfigList(KeyAllowIps);
        if (allowIps.Count > 0 && !allowIps.Contains(ip))
        {
            return new AuthResult(AuthCode.IpForbidden, ip, "来源 IP 不在桥接白名单内");
        }

        // 2. 速率限制
        int limit = GetConfigInt(KeyRateLimitPerMinute, 60);
        if (limit > 0 && !TryPassRateLimit(ip, limit))
        {
            RecordAudit("bridge_rate_limited", null, false, ip, "bridge", $"超过每分钟 {limit} 次限制");
            return new AuthResult(AuthCode.RateLimited, ip, "请求过于频繁，请稍后再试");
        }

        // 3. 令牌校验（Header 优先，兼容 Query）
        var request = context.Request;
        string? token = request.Headers["X-Bridge-Token"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(token))
        {
            token = request.Query["bridge_token"].FirstOrDefault();
        }

        var expected = GetConfigString(KeyBridgeToken, "");
        if (string.IsNullOrWhiteSpace(expected))
        {
            return new AuthResult(AuthCode.NotConfigured, ip, "桥接令牌尚未生成");
        }

        if (string.IsNullOrWhiteSpace(token) || !FixedTimeEquals(token, expected))
        {
            RecordAudit("bridge_auth_failed", null, false, ip, "bridge", "令牌校验失败");
            return new AuthResult(AuthCode.BadToken, ip, "桥接令牌无效");
        }

        return new AuthResult(AuthCode.Allowed, ip, "ok");
    }

    private bool TryPassRateLimit(string ip, int limitPerMinute)
    {
        long nowMs = Environment.TickCount64;

        // 周期性清理过期窗口，防止字典膨胀
        if (nowMs - _lastRateCleanupMs > 300_000)
        {
            _lastRateCleanupMs = nowMs;
            foreach (var kv in _rateWindows)
            {
                if (nowMs - kv.Value.WindowStartMs > 120_000)
                {
                    _rateWindows.TryRemove(kv.Key, out _);
                }
            }
        }

        var window = _rateWindows.GetOrAdd(ip, _ => new RateWindow());
        lock (window)
        {
            if (nowMs - window.WindowStartMs >= 60_000)
            {
                window.WindowStartMs = nowMs;
                window.Count = 0;
            }
            window.Count++;
            return window.Count <= limitPerMinute;
        }
    }

    // ==================== 控制台指令防护 ====================

    /// <summary>检查控制台指令是否命中屏蔽模式（子串匹配，大小写不敏感）。</summary>
    public bool IsCommandBlocked(string command, out string matchedPattern)
    {
        matchedPattern = "";
        var patterns = GetConfigList(KeyBlockedCommandPatterns);
        foreach (var p in patterns)
        {
            if (command.Contains(p, StringComparison.OrdinalIgnoreCase))
            {
                matchedPattern = p;
                return true;
            }
        }
        return false;
    }

    public bool AllowConsoleCommand => GetConfigBool(KeyAllowConsoleCommand, true);
    public bool AllowDeleteServer => GetConfigBool(KeyAllowDeleteServer, false);
    public bool EnableAudit => GetConfigBool(KeyEnableAudit, true);
    public int MaxAuditEntries => Math.Clamp(GetConfigInt(KeyMaxAuditEntries, 200), 10, 5000);

    // ==================== 审计日志 ====================

    public void RecordAudit(string action, uint? instanceId, bool success, string sourceIp, string via, string detail)
    {
        if (!EnableAudit && via == "bridge") return; // 关闭审计时仅记录面板与系统级条目

        var entry = new BridgeAuditEntry(
            Time: DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Action: action,
            InstanceId: instanceId?.ToString() ?? "",
            Success: success,
            SourceIp: sourceIp,
            Via: via,
            Detail: detail);

        _auditQueue.Enqueue(entry);
        while (_auditQueue.Count > MaxAuditEntries && _auditQueue.TryDequeue(out _)) { }
    }

    public List<BridgeAuditEntry> GetAuditSnapshot(int limit)
    {
        var all = _auditQueue.ToList();
        if (limit <= 0 || limit >= all.Count) return all;
        return all.Skip(all.Count - limit).ToList();
    }

    public void ClearAudit()
    {
        _auditQueue.Clear();
    }

    // ==================== 事件流 ====================

    public void AppendEvent(string type, uint instanceId, string message)
    {
        long id = Interlocked.Increment(ref _eventSeq);
        var entry = new BridgeEventEntry(
            Id: id,
            Time: DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Type: type,
            InstanceId: instanceId.ToString(),
            Message: message);
        _eventQueue.Enqueue(entry);

        // 事件流最多保留 500 条，防止内存无限增长
        while (_eventQueue.Count > 500 && _eventQueue.TryDequeue(out _)) { }

        RecordAudit("event_" + type, instanceId, true, "system", "event", message);
    }

    /// <summary>拉取自 sinceId 之后的事件（用于 AstrBot 轮询）。</summary>
    public List<BridgeEventEntry> GetEventsSince(long sinceId)
    {
        return _eventQueue.Where(e => e.Id > sinceId).ToList();
    }

    public long GetLatestEventId()
    {
        return _eventQueue.LastOrDefault()?.Id ?? 0;
    }

    // ==================== 玩家聊天流 ====================

    public void AppendChat(uint instanceId, string player, string message, DateTime? time = null)
    {
        long id = Interlocked.Increment(ref _chatSeq);
        var entry = new BridgeChatEntry(
            Id: id,
            Time: (time ?? DateTime.Now).ToString("yyyy-MM-dd HH:mm:ss"),
            InstanceId: instanceId,
            Player: player,
            Message: message);
        _chatQueue.Enqueue(entry);

        // 聊天流最多保留 1000 条，防止内存无限增长
        while (_chatQueue.Count > 1000 && _chatQueue.TryDequeue(out _)) { }
    }

    /// <summary>拉取自 sinceId 之后的玩家聊天（升序，最多返回 limit 条）。</summary>
    public List<BridgeChatEntry> GetChatSince(long sinceId, int limit = 200)
    {
        return _chatQueue.Where(e => e.Id > sinceId).Take(limit).ToList();
    }

    public long GetLatestChatId()
    {
        return _chatQueue.LastOrDefault()?.Id ?? _chatSeq;
    }
}

// ==================== 数据模型 ====================

public sealed record BridgeAuditEntry(
    string Time,
    string Action,
    string InstanceId,
    bool Success,
    string SourceIp,
    string Via,
    string Detail);

public sealed record BridgeEventEntry(
    long Id,
    string Time,
    string Type,
    string InstanceId,
    string Message);

public sealed record BridgeChatEntry(
    long Id,
    string Time,
    uint InstanceId,
    string Player,
    string Message);
