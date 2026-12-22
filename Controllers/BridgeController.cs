using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MSLX.Plugin.AstrBotBridge.Services;
using MSLX.SDK;
using MSLX.SDK.IServices;
using MSLX.SDK.Models;
using Newtonsoft.Json;

namespace MSLX.Plugin.AstrBotBridge.Controllers;

/// <summary>
/// 面向 AstrBot 机器人的桥接 API。
/// 使用 [AllowAnonymous] 绕过宿主用户鉴权，由插件自建令牌（X-Bridge-Token）+ IP 白名单 + 限流进行防护。
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/plugin/mslx-plugin-astrbot-bridge/bridge")]
public class BridgeController : ControllerBase
{
    private readonly IInstanceLifecycleService _lifecycle;
    private readonly IInstanceConsoleService _console;
    private readonly BridgeState _state;
    private readonly TunnelService _tunnels;
    private readonly WorldEditService _worldedit;

    public BridgeController(IInstanceLifecycleService lifecycle, IInstanceConsoleService console, BridgeState state, TunnelService tunnels, WorldEditService worldedit)
    {
        _lifecycle = lifecycle;
        _console = console;
        _state = state;
        _tunnels = tunnels;
        _worldedit = worldedit;
    }

    // ==================== 基础 ====================

    /// <summary>健康检查 / 握手。</summary>
    [HttpGet("ping")]
    public IActionResult Ping()
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        return Json(new
        {
            plugin = MSLXPluginEntry.Instance.Id,
            pluginVersion = MSLXPluginEntry.Instance.Version,
            hostTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            serverTimezone = TimeZoneInfo.Local.Id,
            nodeMode = IsSlaveMode() ? "slave" : "master"
        });
    }

    /// <summary>宿主概览：实例总数、运行数等。</summary>
    [HttpGet("host")]
    public IActionResult Host()
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        var list = SDK.MSLX.Config.Servers.GetServerList();
        var running = new List<object>();
        int runningCount = 0, startingCount = 0;

        foreach (var s in list)
        {
            var (status, _) = _lifecycle.GetServerStatus((uint)s.ID);
            switch (status)
            {
                case 1: startingCount++; break;
                case 2:
                    runningCount++;
                    running.Add(new
                    {
                        id = s.ID,
                        name = s.Name,
                        uptimeSeconds = (long)_lifecycle.GetServerUptime((uint)s.ID).TotalSeconds,
                        onlinePlayers = _lifecycle.GetOnlinePlayers((uint)s.ID).Count
                    });
                    break;
            }
        }

        var tunnelList = _tunnels.GetTunnels();
        return Json(new
        {
            totalInstances = list.Count,
            runningInstances = runningCount,
            startingInstances = startingCount,
            totalTunnels = tunnelList.Count,
            runningTunnels = tunnelList.Count(t => t.Running),
            running = running,
            nodeMode = IsSlaveMode() ? "slave" : "master"
        });
    }

    // ==================== 隧道查询 ====================

    /// <summary>获取隧道管理中的全部 FRP 隧道（含运行状态与公网连接地址）。</summary>
    [HttpGet("tunnels")]
    public IActionResult GetTunnels()
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        var tunnels = _tunnels.GetTunnels();
        return Json(tunnels.Select(_tunnels.ToJson).ToList());
    }

    /// <summary>获取单个隧道详情（含代理与公网连接地址）。</summary>
    [HttpGet("tunnels/{id:long}")]
    public IActionResult GetTunnel(long id)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        if (id <= 0 || id > int.MaxValue) return JsonError(400, "隧道 ID 不合法");
        var tunnel = _tunnels.GetTunnel((int)id);
        if (tunnel == null) return JsonError(404, $"找不到 ID 为 {id} 的隧道");
        return Json(_tunnels.ToJson(tunnel));
    }

    /// <summary>拉取玩家聊天消息（AstrBot 轮询转发到对应群聊）。sinceId 之后的消息按升序返回。</summary>
    [HttpGet("chat")]
    public IActionResult GetChat([FromQuery] long sinceId = 0, [FromQuery] int limit = 200)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        limit = Math.Clamp(limit, 1, 500);
        var messages = _state.GetChatSince(sinceId, limit);

        var names = new Dictionary<uint, string>();
        try
        {
            foreach (var s in SDK.MSLX.Config.Servers.GetServerList())
                names[(uint)s.ID] = s.Name;
        }
        catch
        {
            // 仅用于补充实例名称，读取失败不影响消息转发
        }

        return Json(new
        {
            streamId = _state.ChatStreamId,
            currentId = _state.GetLatestChatId(),
            latestId = messages.Count > 0 ? messages[^1].Id : _state.GetLatestChatId(),
            messages = messages.Select(m => new
            {
                id = m.Id,
                time = m.Time,
                instanceId = m.InstanceId,
                instanceName = names.TryGetValue(m.InstanceId, out var name) ? name : "",
                player = m.Player,
                message = m.Message
            })
        });
    }

    /// <summary>将群聊消息发送到实例游戏内聊天（以 say 指令广播，固定格式 [群聊] 发送者: 内容）。</summary>
    [HttpPost("servers/{id:long}/chat")]
    public IActionResult SendChatToServer(long id, [FromBody] ChatMessageRequest? request)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        if (request == null || string.IsNullOrWhiteSpace(request.Message))
            return JsonError(400, "缺少 message 字段");

        var server = FindServer(id, out var err);
        if (server == null) return err!;
        var instanceId = (uint)server.ID;

        var (status, _) = _lifecycle.GetServerStatus(instanceId);
        if (status != 2) return JsonError(409, $"实例 [{server.Name}] 当前未在运行，无法发送聊天消息");

        if (!InGameChatCommand.TryBuildSayCommand(request.Sender, request.Message, out string command))
            return JsonError(400, "消息内容不能为空");

        bool sent = _console.SendCommand(instanceId, command, repeatCommandToLog: true);
        _state.RecordAudit("chat_to_server", instanceId, sent, auth.ClientIp, "bridge", command);
        if (!sent) return JsonError(400, "聊天消息发送失败（实例可能不支持标准输入）");

        return JsonMessage($"已将群聊消息发送到实例 [{server.Name}] 的游戏内聊天");
    }

    // ==================== 创世神（WorldEdit）建筑联动 ====================

    /// <summary>获取实例的创世神（WorldEdit）联动信息：运行状态、默认世界、插件检测。</summary>
    [HttpGet("servers/{id:long}/worldedit")]
    public IActionResult GetWorldEditInfo(long id)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        var server = FindServer(id, out var err);
        if (server == null) return err!;
        var (status, _) = _lifecycle.GetServerStatus((uint)server.ID);
        return Json(_worldedit.GetInfo(server, status == 2));
    }

    /// <summary>执行创世神（WorldEdit）命令序列（自动设置世界上下文并收集控制台输出）。</summary>
    [HttpPost("servers/{id:long}/worldedit/exec")]
    public async Task<IActionResult> WorldEditExec(long id, [FromBody] WorldEditExecRequest? request)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        if (request == null || request.Commands == null || request.Commands.Count == 0)
            return JsonError(400, "缺少 commands 字段");

        var server = FindServer(id, out var err);
        if (server == null) return err!;
        var instanceId = (uint)server.ID;
        var (status, _) = _lifecycle.GetServerStatus(instanceId);
        if (status != 2) return JsonError(409, $"实例 [{server.Name}] 当前未在运行，无法执行创世神操作");

        int delayMs = Math.Clamp(request.DelayMs ?? 100, 0, 2000);
        int waitMs = Math.Clamp(request.WaitMs ?? 400, 0, 5000);
        var result = await _worldedit.ExecuteAsync(server, request.World, request.Commands, delayMs, waitMs);

        string auditDetail = string.Join(" | ", request.Commands.Take(3));
        if (request.Commands.Count > 3) auditDetail += $" ...({request.Commands.Count})";
        _state.RecordAudit("worldedit_exec", instanceId, result.Ok, auth.ClientIp, "bridge", auditDetail);

        if (!result.Ok) return JsonError(400, result.Error);
        return Json(new
        {
            accepted = true,
            world = result.World,
            worldEditInstalled = WorldEditService.IsWorldEditInstalled(server),
            executed = result.Executed,
            logs = result.Logs
        });
    }

    // ==================== 事件流 ====================

    /// <summary>拉取实例生命周期事件（AstrBot 轮询用）。sinceId 之后的事件按升序返回。</summary>
    [HttpGet("events")]
    public IActionResult Events([FromQuery] long sinceId = 0)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        var events = _state.GetEventsSince(sinceId);
        return Json(new
        {
            latestId = events.Count > 0 ? events.Max(e => e.Id) : _state.GetLatestEventId(),
            events = events.Select(e => new { id = e.Id, time = e.Time, type = e.Type, instanceId = e.InstanceId, message = e.Message })
        });
    }

    // ==================== 实例查询 ====================

    /// <summary>获取全部实例列表（含运行状态摘要）。</summary>
    [HttpGet("servers")]
    public IActionResult GetServers()
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        var list = SDK.MSLX.Config.Servers.GetServerList();
        var tunnelCache = _tunnels.GetTunnels();
        var data = list.Select(s => BuildServerSummary(s, tunnelCache)).ToList();
        return Json(data);
    }

    /// <summary>获取单个实例详情（状态、玩家、EULA 等）。</summary>
    [HttpGet("servers/{id:long}")]
    public async Task<IActionResult> GetServer(long id)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        var server = FindServer(id, out var err);
        if (server == null) return err!;

        var instanceId = (uint)server.ID;
        var (status, desc) = _lifecycle.GetServerStatus(instanceId);
        bool running = status == 2;
        var tunnelInfo = _tunnels.BuildServerTunnels(server.BindFrpId, null, ReadServerPorts(server));

        return Json(new
        {
            id = server.ID,
            name = server.Name,
            base_dir = server.Base,
            core = server.Core,
            java = server.Java,
            args = server.Args,
            minMemoryMb = server.MinM,
            maxMemoryMb = server.MaxM,
            autoRestart = server.AutoRestart,
            runOnStartup = server.RunOnStartup,
            stopCommand = server.StopCommand,
            bindFrpId = server.BindFrpId,
            tunnels = tunnelInfo.Tunnels,
            addresses = tunnelInfo.Addresses,
            publicAddresses = tunnelInfo.PublicAddresses,
            status,
            statusText = desc,
            running,
            uptimeSeconds = running ? (long)_lifecycle.GetServerUptime(instanceId).TotalSeconds : 0,
            onlinePlayers = running ? _lifecycle.GetOnlinePlayers(instanceId).Count : 0,
            players = running ? _lifecycle.GetOnlinePlayers(instanceId) : new List<string>(),
            eulaAgreed = await Task.Run(() => ReadEulaAgreed(server.Base))
        });
    }

    /// <summary>在线玩家列表。</summary>
    [HttpGet("servers/{id:long}/players")]
    public IActionResult GetPlayers(long id)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        var server = FindServer(id, out var err);
        if (server == null) return err!;
        var instanceId = (uint)server.ID;

        var (status, _) = _lifecycle.GetServerStatus(instanceId);
        if (status != 2) return JsonError(409, $"实例 [{server.Name}] 当前未在运行，无法获取玩家列表");

        var players = _lifecycle.GetOnlinePlayers(instanceId);
        return Json(new
        {
            id = server.ID,
            name = server.Name,
            count = players.Count,
            players = players
        });
    }

    /// <summary>控制台日志尾部。</summary>
    [HttpGet("servers/{id:long}/logs")]
    public IActionResult GetLogs(long id, [FromQuery] int lines = 50)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        var server = FindServer(id, out var err);
        if (server == null) return err!;

        lines = Math.Clamp(lines, 1, 500);
        var logs = _console.GetLogs((uint)server.ID);
        var tail = logs.Skip(Math.Max(0, logs.Count - lines)).ToList();
        return Json(new { id = server.ID, name = server.Name, lines = tail.Count, logs = tail });
    }

    // ==================== 实例控制 ====================

    /// <summary>启动实例。</summary>
    [HttpPost("servers/{id:long}/start")]
    public async Task<IActionResult> Start(long id, [FromBody] ActionRequest? request)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        var server = FindServer(id, out var err);
        if (server == null) return err!;
        var instanceId = (uint)server.ID;

        if (_lifecycle.IsServerRunning(instanceId))
        {
            return JsonError(409, $"实例 [{server.Name}] 已经在运行中或正在启动");
        }

        var (success, message) = _lifecycle.StartServer(instanceId, isAutoRestart: false, skipEulaCheck: request?.SkipEula ?? false);
        _state.RecordAudit("start", instanceId, success, auth.ClientIp, "bridge", message);

        if (!success) return JsonError(400, message);

        int waitSeconds = Math.Clamp(request?.WaitSeconds ?? 0, 0, 180);
        if (waitSeconds > 0)
        {
            var waited = await WaitForStatusAsync(instanceId, expectedRunning: true, waitSeconds);
            if (waited) return JsonMessage($"实例 [{server.Name}] 已成功启动");
            return JsonMessage($"启动指令已下发，但 {waitSeconds}s 内未检测到完全就绪。可能正在加载中，或需先同意 EULA，可稍后查询状态");
        }

        return JsonMessage($"实例 [{server.Name}] 启动指令已下发");
    }

    /// <summary>优雅停止实例。</summary>
    [HttpPost("servers/{id:long}/stop")]
    public async Task<IActionResult> Stop(long id, [FromBody] ActionRequest? request)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        var server = FindServer(id, out var err);
        if (server == null) return err!;
        var instanceId = (uint)server.ID;

        var (status, _) = _lifecycle.GetServerStatus(instanceId);
        if (status == 0) return JsonError(409, $"实例 [{server.Name}] 当前未在运行");

        bool queued = _lifecycle.StopServer(instanceId);
        _state.RecordAudit("stop", instanceId, queued, auth.ClientIp, "bridge", queued ? "停止指令已下发" : "停止失败");
        if (!queued) return JsonError(400, $"实例 [{server.Name}] 停止指令下发失败");

        int waitSeconds = Math.Clamp(request?.WaitSeconds ?? 0, 0, 180);
        if (waitSeconds > 0)
        {
            bool stopped = await WaitForStatusAsync(instanceId, expectedRunning: false, waitSeconds);
            if (stopped) return JsonMessage($"实例 [{server.Name}] 已安全停止");
            return JsonMessage($"停止指令已下发，但 {waitSeconds}s 内尚未完全退出，请稍后查询状态");
        }

        return JsonMessage($"实例 [{server.Name}] 停止指令已下发");
    }

    /// <summary>强制终止实例进程。</summary>
    [HttpPost("servers/{id:long}/kill")]
    public IActionResult Kill(long id)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        var server = FindServer(id, out var err);
        if (server == null) return err!;
        var instanceId = (uint)server.ID;

        var (status, _) = _lifecycle.GetServerStatus(instanceId);
        if (status == 0) return JsonError(409, $"实例 [{server.Name}] 当前未在运行");

        bool killed = _lifecycle.ForceKillServer(instanceId);
        _state.RecordAudit("kill", instanceId, killed, auth.ClientIp, "bridge", killed ? "已强制终止" : "强制终止失败");
        if (!killed) return JsonError(400, $"实例 [{server.Name}] 强制终止失败");

        return JsonMessage($"实例 [{server.Name}] 已强制终止");
    }

    /// <summary>重启实例。</summary>
    [HttpPost("servers/{id:long}/restart")]
    public async Task<IActionResult> Restart(long id, [FromBody] ActionRequest? request)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        var server = FindServer(id, out var err);
        if (server == null) return err!;
        var instanceId = (uint)server.ID;

        var (status, _) = _lifecycle.GetServerStatus(instanceId);
        if (status == 0) return JsonError(409, $"实例 [{server.Name}] 当前未在运行，无法重启（可直接启动）");

        var (success, message) = await _lifecycle.RestartServer(instanceId);
        _state.RecordAudit("restart", instanceId, success, auth.ClientIp, "bridge", message);
        if (!success) return JsonError(400, message);

        int waitSeconds = Math.Clamp(request?.WaitSeconds ?? 0, 0, 180);
        if (waitSeconds > 0)
        {
            bool ready = await WaitForStatusAsync(instanceId, expectedRunning: true, waitSeconds);
            if (ready) return JsonMessage($"实例 [{server.Name}] 重启完成，已进入运行状态");
            return JsonMessage($"重启指令已下发，但 {waitSeconds}s 内未检测到完全就绪，请稍后查询状态");
        }

        return JsonMessage($"实例 [{server.Name}] 重启指令已下发");
    }

    /// <summary>向实例控制台发送指令。</summary>
    [HttpPost("servers/{id:long}/command")]
    public IActionResult SendCommand(long id, [FromBody] CommandRequest? request)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        if (request == null || string.IsNullOrWhiteSpace(request.Command))
            return JsonError(400, "缺少 command 字段");

        if (!_state.AllowConsoleCommand)
            return JsonError(403, "管理员已在桥接设置中禁用了控制台指令功能");

        var server = FindServer(id, out var err);
        if (server == null) return err!;
        var instanceId = (uint)server.ID;

        var (status, _) = _lifecycle.GetServerStatus(instanceId);
        if (status != 2) return JsonError(409, $"实例 [{server.Name}] 当前未在运行，无法发送指令");

        string command = request.Command.Trim();
        if (_state.IsCommandBlocked(command, out var pattern))
        {
            _state.RecordAudit("command_blocked", instanceId, false, auth.ClientIp, "bridge", $"命中屏蔽规则 [{pattern}]: {command}");
            return JsonError(403, $"指令命中管理员配置的屏蔽规则（{pattern}），已拒绝执行");
        }

        bool sent = _console.SendCommand(instanceId, command, repeatCommandToLog: true);
        _state.RecordAudit("command", instanceId, sent, auth.ClientIp, "bridge", command);

        if (!sent) return JsonError(400, "指令发送失败（实例可能不支持标准输入）");
        return JsonMessage($"指令已发送到实例 [{server.Name}]: {command}");
    }

    // ==================== 实例创建 / 删除 ====================

    /// <summary>创建新的服务器实例（仅注册配置与目录，不下载服务端）。</summary>
    [HttpPost("servers")]
    public async Task<IActionResult> CreateServer([FromBody] CreateServerRequest request)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        if (request == null || string.IsNullOrWhiteSpace(request.Name))
            return JsonError(400, "缺少实例名称 name");

        string safeName = SanitizeName(request.Name);
        uint newId = SDK.MSLX.Config.Servers.GenerateServerId();

        string baseDir = string.IsNullOrWhiteSpace(request.BaseDir)
            ? Path.Combine(SDK.MSLX.Config.GetAppDataPath(), "Instances", $"{newId}_{safeName}")
            : request.BaseDir.Trim();

        // 防路径穿越：确保最终路径仍然合法（base_dir 为宿主本地绝对路径，由管理员配置的调用方提供）
        try
        {
            var full = Path.GetFullPath(baseDir);
            baseDir = full;
        }
        catch (Exception)
        {
            return JsonError(400, "base_dir 不是合法路径");
        }

        try
        {
            if (!Directory.Exists(baseDir)) Directory.CreateDirectory(baseDir);
        }
        catch (Exception ex)
        {
            return JsonError(400, $"创建实例目录失败: {ex.Message}");
        }

        var info = new McServerInfo.ServerInfo
        {
            ID = (int)newId,
            Name = request.Name.Trim(),
            Base = baseDir,
            Java = string.IsNullOrWhiteSpace(request.JavaPath) ? "java" : request.JavaPath.Trim(),
            Core = string.IsNullOrWhiteSpace(request.CorePath) ? "server.jar" : request.CorePath.Trim(),
            MinM = request.MinMemoryMb,
            MaxM = request.MaxMemoryMb,
            Args = string.IsNullOrWhiteSpace(request.Args) ? null : request.Args.Trim(),
            StopCommand = string.IsNullOrWhiteSpace(request.StopCommand) ? "stop" : request.StopCommand.Trim()
        };

        bool created = SDK.MSLX.Config.Servers.CreateServer(info);
        _state.RecordAudit("create", newId, created, auth.ClientIp, "bridge", $"名称: {info.Name}, 目录: {baseDir}");
        if (!created) return JsonError(500, "实例注册失败（ServerList 写入未成功）");

        // 可选：预先签署 EULA（写入 eula.txt），避免首次启动卡协议
        if (request.AgreeEula)
        {
            await Task.Run(() =>
            {
                try
                {
                    System.IO.File.WriteAllText(Path.Combine(baseDir, "eula.txt"),
                        "#Accepted via AstrBot Bridge\neula=true\n");
                }
                catch (Exception ex)
                {
                    SDK.MSLX.Logger.Warn($"[AstrBotBridge] 写入 eula.txt 失败: {ex.Message}");
                }
            });
        }

        // 可选：立即启动
        if (request.AutoStart)
        {
            var (success, _) = _lifecycle.StartServer(newId, isAutoRestart: false, skipEulaCheck: request.AgreeEula);
            if (!success)
            {
                return Json(new { created = true, id = newId, name = info.Name, base_dir = baseDir, autoStart = "failed" },
                    message: "实例已创建，但启动指令下发失败");
            }
        }

        return Json(new
        {
            created = true,
            id = newId,
            name = info.Name,
            base_dir = baseDir,
            java = info.Java,
            core = info.Core,
            autoStart = request.AutoStart ? "dispatched" : "off"
        }, message: $"实例 [{info.Name}] 创建成功" + (request.AutoStart ? "，启动指令已下发" : "。请将服务端核心文件放入实例目录，或通过 MSLX 面板完善配置"));
    }

    /// <summary>删除实例（默认仅移除配置，deleteFiles=true 时连文件一起删除）。需管理员在面板中开启。</summary>
    [HttpDelete("servers/{id:long}")]
    public IActionResult DeleteServer(long id, [FromQuery] bool deleteFiles = false)
    {
        var auth = _state.AuthorizeBridgeRequest(HttpContext);
        if (auth.Code != BridgeState.AuthCode.Allowed) return AuthError(auth);

        if (!_state.AllowDeleteServer)
            return JsonError(403, "管理员未启用桥接删除实例功能（请在 MSLX 插件设置页开启）");

        var server = FindServer(id, out var err);
        if (server == null) return err!;
        var instanceId = (uint)server.ID;

        var (status, _) = _lifecycle.GetServerStatus(instanceId);
        if (status != 0) return JsonError(409, $"实例 [{server.Name}] 正在运行，请先停止再删除");

        bool deleted = SDK.MSLX.Config.Servers.DeleteServer(instanceId, deleteFiles);
        _state.RecordAudit("delete", instanceId, deleted, auth.ClientIp, "bridge", $"deleteFiles={deleteFiles}");
        if (!deleted) return JsonError(500, "删除实例失败");

        return JsonMessage($"实例 [{server.Name}] 已删除" + (deleteFiles ? "（含硬盘文件）" : "（保留硬盘文件）"));
    }

    // ==================== 私有工具 ====================

    private object BuildServerSummary(McServerInfo.ServerInfo s, List<TunnelInfo>? tunnelCache = null)
    {
        var instanceId = (uint)s.ID;
        var (status, desc) = _lifecycle.GetServerStatus(instanceId);
        bool running = status == 2;
        var tunnelInfo = _tunnels.BuildServerTunnels(s.BindFrpId, tunnelCache, ReadServerPorts(s));
        return new
        {
            id = s.ID,
            name = s.Name,
            core = s.Core,
            status,
            statusText = desc,
            running,
            uptimeSeconds = running ? (long)_lifecycle.GetServerUptime(instanceId).TotalSeconds : 0,
            onlinePlayers = running ? _lifecycle.GetOnlinePlayers(instanceId).Count : 0,
            bindFrpId = s.BindFrpId,
            publicAddresses = tunnelInfo.PublicAddresses
        };
    }

    private McServerInfo.ServerInfo? FindServer(long id, out IActionResult? error)
    {
        error = null;
        if (id <= 0)
        {
            error = JsonError(400, "实例 ID 不合法");
            return null;
        }

        var server = SDK.MSLX.Config.Servers.GetServer((uint)id);
        if (server == null)
        {
            error = JsonError(404, $"找不到 ID 为 {id} 的实例");
            return null;
        }
        return server;
    }

    private async Task<bool> WaitForStatusAsync(uint instanceId, bool expectedRunning, int timeoutSeconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1000);
            var (status, _) = _lifecycle.GetServerStatus(instanceId);
            if (expectedRunning && status == 2) return true;
            if (!expectedRunning && status == 0) return true;
        }
        return false;
    }

    /// <summary>读取实例用于匹配内网穿透隧道的本地端口（server.properties 的 server-port 等，兜底 25565）。</summary>
    private static List<int> ReadServerPorts(McServerInfo.ServerInfo s)
    {
        var ports = new List<int>();
        void Add(int p)
        {
            if (p > 0 && p <= 65535 && !ports.Contains(p)) ports.Add(p);
        }

        try
        {
            string relative = string.IsNullOrWhiteSpace(s.ServerPropertiesPath)
                ? "server.properties"
                : s.ServerPropertiesPath!;
            string propsPath = Path.IsPathRooted(relative) ? relative : Path.Combine(s.Base, relative);
            if (System.IO.File.Exists(propsPath))
            {
                foreach (string line in System.IO.File.ReadLines(propsPath))
                {
                    string t = line.Trim();
                    if (t.Length == 0 || t.StartsWith('#') || t.StartsWith('!')) continue;
                    int eq = t.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = t[..eq].Trim();
                    if (!key.Equals("server-port", StringComparison.OrdinalIgnoreCase)
                        && !key.Equals("query.port", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (int.TryParse(t[(eq + 1)..].Trim(), out int val)) Add(val);
                }
            }
        }
        catch
        {
            // 读取失败时继续走兜底逻辑
        }

        // Docker 实例：FRP 通常指向宿主机映射端口（-p host:container）
        try
        {
            bool isDocker = string.Equals(s.Java, "docker-java", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(s.Java, "docker-custom", StringComparison.OrdinalIgnoreCase);
            if (isDocker && !string.IsNullOrWhiteSpace(s.DockerPorts) && s.DockerPorts.Trim() != "0")
            {
                foreach (string mapping in s.DockerPorts.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    string m = mapping.Trim().Split('/')[0];
                    int colon = m.IndexOf(':');
                    string hostPart = colon > 0 ? m[..colon] : m;
                    if (int.TryParse(hostPart.Trim(), out int p)) Add(p);
                }
            }
        }
        catch
        {
            // 忽略 Docker 端口解析异常
        }

        if (ports.Count == 0) Add(25565);
        return ports;
    }

    private static bool ReadEulaAgreed(string baseDir)
    {
        try
        {
            var path = Path.Combine(baseDir, "eula.txt");
            if (!System.IO.File.Exists(path)) return false;
            foreach (var line in System.IO.File.ReadLines(path))
            {
                var t = line.Trim();
                if (t.StartsWith("eula", StringComparison.OrdinalIgnoreCase) && t.Contains("true", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch
        {
            // 读失败视为未同意，不影响主流程
        }
        return false;
    }

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder();
        foreach (var c in name.Trim())
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }
        var s = sb.ToString().Trim();
        return string.IsNullOrWhiteSpace(s) ? "instance" : s;
    }

    private static bool IsSlaveMode()
    {
        try
        {
            return bool.Parse(SDK.MSLX.Config.Main.ReadConfigKey("IsSlaveMode")?.ToString() ?? "false");
        }
        catch
        {
            return false;
        }
    }

    // ==================== 响应助手 ====================

    private IActionResult Json(object data, int code = 200, string message = "ok")
        => Ok(new { code, message, data });

    private IActionResult JsonMessage(string message)
        => Ok(new { code = 200, message, data = (object?)null });

    private IActionResult JsonError(int statusCode, string message)
        => StatusCode(statusCode, new { code = statusCode, message, data = (object?)null });

    private IActionResult AuthError(BridgeState.AuthResult auth)
        => JsonError(auth.HttpStatusCode, auth.Message);

    // ==================== 请求模型 ====================

    public sealed class ActionRequest
    {
        /// <summary>是否跳过 EULA 检查（仅启动时生效）。</summary>
        [JsonProperty("skip_eula")]
        public bool SkipEula { get; set; }

        /// <summary>等待操作完成的最长秒数（0 = 不等待）。上限 180。</summary>
        [JsonProperty("wait_seconds")]
        public int WaitSeconds { get; set; }
    }

    public sealed class CommandRequest
    {
        [JsonProperty("command")]
        public string Command { get; set; } = "";
    }

    public sealed class ChatMessageRequest
    {
        /// <summary>群聊发送者昵称（可选）。</summary>
        [JsonProperty("sender")]
        public string? Sender { get; set; }

        /// <summary>群聊消息内容。</summary>
        [JsonProperty("message")]
        public string Message { get; set; } = "";
    }

    public sealed class WorldEditExecRequest
    {
        /// <summary>要执行的 WorldEdit 命令列表（必须以 // 开头）。</summary>
        [JsonProperty("commands")]
        public List<string>? Commands { get; set; }

        /// <summary>世界名覆盖（可选，默认读取 server.properties 的 level-name）。</summary>
        [JsonProperty("world")]
        public string? World { get; set; }

        /// <summary>命令之间的间隔毫秒数（0-2000，默认 100）。</summary>
        [JsonProperty("delay_ms")]
        public int? DelayMs { get; set; }

        /// <summary>最后一条命令后等待并收集日志的毫秒数（0-5000，默认 400）。</summary>
        [JsonProperty("wait_ms")]
        public int? WaitMs { get; set; }
    }

    public sealed class CreateServerRequest
    {
        [JsonProperty("name")]
        public string Name { get; set; } = "";

        [JsonProperty("base_dir")]
        public string? BaseDir { get; set; }

        [JsonProperty("java_path")]
        public string? JavaPath { get; set; }

        [JsonProperty("core_path")]
        public string? CorePath { get; set; }

        [JsonProperty("min_memory_mb")]
        public int? MinMemoryMb { get; set; }

        [JsonProperty("max_memory_mb")]
        public int? MaxMemoryMb { get; set; }

        [JsonProperty("args")]
        public string? Args { get; set; }

        [JsonProperty("stop_command")]
        public string? StopCommand { get; set; }

        [JsonProperty("agree_eula")]
        public bool AgreeEula { get; set; }

        [JsonProperty("auto_start")]
        public bool AutoStart { get; set; }
    }
}
