using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;
using MSLX.Plugin.AstrBotBridge.Services;
using MSLX.SDK;
using MSLX.SDK.Interfaces;
using MSLX.SDK.Models.Plugins;

[assembly: ApplicationPart("MSLX.Plugin.AstrBotBridge")]

namespace MSLX.Plugin.AstrBotBridge;

public class MSLXPluginEntry : IPlugin
{
    public static MSLXPluginEntry Instance { get; private set; } = null!;

    /// <summary>
    /// 宿主构建完成的全局依赖注入容器（OnPluginInitialize 时注入）。
    /// </summary>
    public static IServiceProvider Services { get; private set; } = null!;

    public string Id => "mslx-plugin-astrbot-bridge";
    public string Name => "AstrBot 联动桥接";
    public string Description =>
        "为 AstrBot 机器人提供安全的远程控制桥接 API：在聊天中用自然语言即可启动/停止/重启服务器、查询状态与玩家、" +
        "读取隧道管理信息与服务器公网地址、创建实例、发送控制台指令、联动创世神（WorldEdit/FAWE）帮助管理员造建筑，" +
        "并可在实例生命周期事件、玩家聊天与群聊之间双向同步消息。";
    public string Version => "1.4.0";
    public string Icon => "icon.png";
    public string MinSDKVersion => "1.7.6";
    public string Developer => "sfjiw";
    public string AuthorUrl => "http://mcsp.odn.cc/";
    public string PluginUrl => "https://github.com/sfjiw666/mslx-plugin-astrbot-bridge";
    public PluginMultiNodeSupport SupportsMultiNode => PluginMultiNodeSupport.Supported;

    public void OnPluginInitialize(IServiceProvider serviceProvider)
    {
        Instance = this;
        Services = serviceProvider;

        // 初始化专属数据目录
        string dataDir = this.Config().GetDataPath();
        if (!Directory.Exists(dataDir)) Directory.CreateDirectory(dataDir);
    }

    public void OnLoad()
    {
        var state = Services.GetRequiredService<BridgeState>();

        // 首次加载时生成桥接令牌（懒加载亦可，这里提前生成便于面板展示）
        state.EnsureToken();

        // 监听实例生命周期事件 -> 记录到桥接事件流，供 AstrBot 轮询拉取并推送聊天
        SDK.MSLX.Events.OnServerStarted += HandleServerStarted;
        SDK.MSLX.Events.OnServerStopped += HandleServerStopped;
        SDK.MSLX.Events.OnServerCrashed += HandleServerCrashed;
        // 监听实例控制台日志 -> 解析玩家聊天并写入聊天流，供 AstrBot 轮询转发到群聊
        SDK.MSLX.Events.OnServerLogReceived += HandleServerLogReceived;

        SDK.MSLX.Logger.Info($"[AstrBotBridge] 插件已加载，桥接 API 前缀: /api/plugin/{Id}/bridge");
    }

    public void OnUnload()
    {
        SDK.MSLX.Events.OnServerStarted -= HandleServerStarted;
        SDK.MSLX.Events.OnServerStopped -= HandleServerStopped;
        SDK.MSLX.Events.OnServerCrashed -= HandleServerCrashed;
        SDK.MSLX.Events.OnServerLogReceived -= HandleServerLogReceived;
        SDK.MSLX.Logger.Info("[AstrBotBridge] 插件已安全卸载。");
    }

    public void OnRegisterServices(IServiceCollection services)
    {
        services.AddSingleton<BridgeState>();
        services.AddSingleton<TunnelService>();
        services.AddSingleton<ConsoleLogBuffer>();
        services.AddSingleton<WorldEditService>();
    }

    // ============ 事件处理（宿主主线程同步调用，一切耗时逻辑丢入 Task.Run） ============

    private void HandleServerStarted(object? sender, MSLX.SDK.Events.ServerStartedEventArgs e)
    {
        Task.Run(() =>
        {
            try
            {
                var state = Services.GetRequiredService<BridgeState>();
                state.AppendEvent("server_started", e.InstanceId,
                    $"实例 [{e.ServerInfo?.Name ?? e.InstanceId.ToString()}] 已启动 (PID: {e.ProcessId})");
            }
            catch (Exception ex)
            {
                SDK.MSLX.Logger.Error($"[AstrBotBridge] 记录启动事件失败: {ex.Message}");
            }
        });
    }

    private void HandleServerStopped(object? sender, MSLX.SDK.Events.ServerStoppedEventArgs e)
    {
        Task.Run(() =>
        {
            try
            {
                var state = Services.GetRequiredService<BridgeState>();
                state.AppendEvent("server_stopped", e.InstanceId,
                    $"实例 [{e.ServerInfo?.Name ?? e.InstanceId.ToString()}] 已停止 (退出码: {e.ExitCode}, 运行时长: {(int)e.Uptime.TotalSeconds}s)");
            }
            catch (Exception ex)
            {
                SDK.MSLX.Logger.Error($"[AstrBotBridge] 记录停止事件失败: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// 控制台日志事件：同步快速解析玩家聊天并入队，保证同一实例内消息顺序不乱。
    /// </summary>
    private void HandleServerLogReceived(object? sender, MSLX.SDK.Events.ServerLogEventArgs e)
    {
        try
        {
            // 缓存最近控制台日志，供创世神命令执行后增量读取反馈
            Services.GetRequiredService<ConsoleLogBuffer>().Append(e.InstanceId, e.LogLine);

            if (!PlayerChatParser.TryParse(e.LogLine, out var player, out var message)) return;
            var state = Services.GetRequiredService<BridgeState>();
            state.AppendChat(e.InstanceId, player, message, e.Timestamp);
        }
        catch (Exception ex)
        {
            SDK.MSLX.Logger.Warn($"[AstrBotBridge] 处理控制台日志事件失败: {ex.Message}");
        }
    }

    private void HandleServerCrashed(object? sender, MSLX.SDK.Events.ServerCrashedEventArgs e)
    {
        Task.Run(() =>
        {
            try
            {
                var state = Services.GetRequiredService<BridgeState>();
                state.AppendEvent("server_crashed", e.InstanceId,
                    $"实例 [{e.ServerInfo?.Name ?? e.InstanceId.ToString()}] 发生崩溃！退出码: {e.ExitCode} {e.CrashMessage}");
            }
            catch (Exception ex)
            {
                SDK.MSLX.Logger.Error($"[AstrBotBridge] 记录崩溃事件失败: {ex.Message}");
            }
        });
    }
}
