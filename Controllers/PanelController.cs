using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MSLX.Plugin.AstrBotBridge.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MSLX.Plugin.AstrBotBridge.Controllers;

/// <summary>
/// 面向 MSLX WebPanel 管理员的插件设置 API。走宿主标准 x-user-token 鉴权，仅 admin 角色。
/// </summary>
[ApiController]
[Authorize(Roles = "admin")]
[Route("api/plugin/mslx-plugin-astrbot-bridge/panel")]
public class PanelController : ControllerBase
{
    private readonly BridgeState _state;

    public PanelController(BridgeState state)
    {
        _state = state;
    }

    /// <summary>读取桥接配置（令牌整体返回给管理员）。</summary>
    [HttpGet("config")]
    public IActionResult GetConfig()
    {
        var token = _state.EnsureToken();
        return Ok(new { code = 200, message = "ok", data = BuildConfigPayload(token) });
    }

    /// <summary>更新桥接配置。</summary>
    [HttpPost("config")]
    public IActionResult UpdateConfig([FromBody] ConfigUpdateRequest request)
    {
        if (request == null) return BadRequest(new { code = 400, message = "请求体不能为空", data = (object?)null });

        var values = new List<(string Key, JToken Value)>();

        if (request.AllowIps != null)
        {
            values.Add(("AllowIps",
                new JArray(request.AllowIps.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()))));
        }
        if (request.EnableAuditLog.HasValue)
            values.Add(("EnableAuditLog", request.EnableAuditLog.Value));
        if (request.MaxAuditEntries.HasValue)
            values.Add(("MaxAuditEntries", Math.Clamp(request.MaxAuditEntries.Value, 10, 5000)));
        if (request.RateLimitPerMinute.HasValue)
            values.Add(("RateLimitPerMinute", Math.Clamp(request.RateLimitPerMinute.Value, 0, 6000)));
        if (request.AllowDeleteServer.HasValue)
            values.Add(("AllowDeleteServer", request.AllowDeleteServer.Value));
        if (request.AllowConsoleCommand.HasValue)
            values.Add(("AllowConsoleCommand", request.AllowConsoleCommand.Value));
        if (request.BlockedCommandPatterns != null)
        {
            values.Add(("BlockedCommandPatterns",
                new JArray(request.BlockedCommandPatterns.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()))));
        }

        if (values.Count > 0) _state.WriteConfigValues(values);

        _state.RecordAudit("panel_update_config", null, true,
            HttpContext.Connection.RemoteIpAddress?.ToString() ?? "", "panel", "更新桥接配置");

        return Ok(new
        {
            code = 200,
            message = "配置已保存",
            data = BuildConfigPayload(_state.EnsureToken())
        });
    }

    /// <summary>重置桥接令牌（旧令牌立即失效）。</summary>
    [HttpPost("token/regenerate")]
    public IActionResult RegenerateToken()
    {
        var token = _state.RegenerateToken();
        _state.RecordAudit("panel_regenerate_token", null, true,
            HttpContext.Connection.RemoteIpAddress?.ToString() ?? "", "panel", "重置桥接令牌");

        return Ok(new { code = 200, message = "令牌已重置", data = BuildConfigPayload(token) });
    }

    /// <summary>审计日志查询。</summary>
    [HttpGet("audit")]
    public IActionResult GetAudit([FromQuery] int limit = 100)
    {
        limit = Math.Clamp(limit, 1, 1000);
        var entries = _state.GetAuditSnapshot(limit);
        return Ok(new
        {
            code = 200,
            message = "ok",
            data = entries.Select(e => new
            {
                time = e.Time,
                action = e.Action,
                instanceId = e.InstanceId,
                success = e.Success,
                sourceIp = e.SourceIp,
                via = e.Via,
                detail = e.Detail
            })
        });
    }

    /// <summary>清空审计日志。</summary>
    [HttpDelete("audit")]
    public IActionResult ClearAudit()
    {
        _state.ClearAudit();
        _state.RecordAudit("panel_clear_audit", null, true,
            HttpContext.Connection.RemoteIpAddress?.ToString() ?? "", "panel", "清空审计日志");
        return Ok(new { code = 200, message = "审计日志已清空", data = (object?)null });
    }

    private object BuildConfigPayload(string token)
    {
        return new
        {
            token,
            bridgeEndpoint = "/api/plugin/mslx-plugin-astrbot-bridge/bridge",
            allowIps = _state.GetConfigList("AllowIps"),
            enableAuditLog = _state.GetConfigBool("EnableAuditLog", true),
            maxAuditEntries = _state.GetConfigInt("MaxAuditEntries", 200),
            rateLimitPerMinute = _state.GetConfigInt("RateLimitPerMinute", 60),
            allowDeleteServer = _state.GetConfigBool("AllowDeleteServer", false),
            allowConsoleCommand = _state.GetConfigBool("AllowConsoleCommand", true),
            blockedCommandPatterns = _state.GetConfigList("BlockedCommandPatterns"),
            pluginVersion = MSLXPluginEntry.Instance.Version
        };
    }

    public sealed class ConfigUpdateRequest
    {
        [JsonProperty("allow_ips")]
        public List<string>? AllowIps { get; set; }

        [JsonProperty("enable_audit_log")]
        public bool? EnableAuditLog { get; set; }

        [JsonProperty("max_audit_entries")]
        public int? MaxAuditEntries { get; set; }

        [JsonProperty("rate_limit_per_minute")]
        public int? RateLimitPerMinute { get; set; }

        [JsonProperty("allow_delete_server")]
        public bool? AllowDeleteServer { get; set; }

        [JsonProperty("allow_console_command")]
        public bool? AllowConsoleCommand { get; set; }

        [JsonProperty("blocked_command_patterns")]
        public List<string>? BlockedCommandPatterns { get; set; }
    }
}
