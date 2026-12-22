using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using MSLX.SDK.IServices;
using MSLX.SDK.Models;
using Newtonsoft.Json.Linq;

namespace MSLX.Plugin.AstrBotBridge.Services;

public sealed class WorldEditExecResult
{
    public bool Ok { get; init; }
    public string Error { get; init; } = "";
    public string World { get; init; } = "";
    public List<string> Executed { get; init; } = new();
    public List<string> Logs { get; init; } = new();
}

/// <summary>
/// 创世神（WorldEdit / FAWE）建筑联动服务：
/// 通过实例控制台执行受控的 WorldEdit 命令序列（自动设置 //world 世界上下文），
/// 并借助 ConsoleLogBuffer 收集命令执行后的控制台输出反馈给 AstrBot。
/// </summary>
public class WorldEditService
{
    private readonly IInstanceConsoleService _console;
    private readonly ConsoleLogBuffer _logBuffer;
    private readonly ConcurrentDictionary<uint, SemaphoreSlim> _locks = new();

    private static readonly Regex AnsiRegex = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);
    private static readonly Regex ColorCodeRegex = new(@"§[0-9a-fk-orx]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SafeWorldName = new(@"^[A-Za-z0-9_\-\.]+$", RegexOptions.Compiled);

    public WorldEditService(IInstanceConsoleService console, ConsoleLogBuffer logBuffer)
    {
        _console = console;
        _logBuffer = logBuffer;
    }

    // ==================== 实例信息 ====================

    public object GetInfo(McServerInfo.ServerInfo server, bool running) => new
    {
        id = server.ID,
        name = server.Name,
        running,
        world = GetWorldName(server),
        worldEditInstalled = IsWorldEditInstalled(server)
    };

    public static string ReadServerProperty(McServerInfo.ServerInfo server, string key, string defaultValue)
    {
        try
        {
            string relative = string.IsNullOrWhiteSpace(server.ServerPropertiesPath)
                ? "server.properties"
                : server.ServerPropertiesPath!;
            string propsPath = Path.IsPathRooted(relative) ? relative : Path.Combine(server.Base, relative);
            if (System.IO.File.Exists(propsPath))
            {
                foreach (string line in System.IO.File.ReadLines(propsPath))
                {
                    string t = line.Trim();
                    if (t.Length == 0 || t.StartsWith('#') || t.StartsWith('!')) continue;
                    int eq = t.IndexOf('=');
                    if (eq <= 0) continue;
                    if (t[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                        return t[(eq + 1)..].Trim();
                }
            }
        }
        catch
        {
            // 读取失败返回默认值
        }
        return defaultValue;
    }

    public static string GetWorldName(McServerInfo.ServerInfo server)
    {
        string world = ReadServerProperty(server, "level-name", "world");
        if (string.IsNullOrWhiteSpace(world) || !SafeWorldName.IsMatch(world)) return "world";
        return world;
    }

    /// <summary>在实例的 plugins/mods 目录粗略检测是否存在 WorldEdit / FAWE 插件文件。</summary>
    public static bool IsWorldEditInstalled(McServerInfo.ServerInfo server)
    {
        try
        {
            var roots = new List<string>();
            void AddRoot(string? relative)
            {
                if (string.IsNullOrWhiteSpace(relative)) return;
                string path = Path.IsPathRooted(relative) ? relative : Path.Combine(server.Base, relative);
                if (!roots.Contains(path, StringComparer.OrdinalIgnoreCase)) roots.Add(path);
            }
            AddRoot(server.PluginsPath);
            AddRoot(server.ModsPath);
            AddRoot("plugins");
            AddRoot("mods");

            foreach (string root in roots)
            {
                if (!Directory.Exists(root)) continue;
                foreach (string file in Directory.EnumerateFiles(root, "*.jar", SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileName(file).ToLowerInvariant();
                    if (name.Contains("worldedit") || name.Contains("fastasyncworldedit") || name.Contains("fawe"))
                        return true;
                }
            }
        }
        catch
        {
            // 检测失败不阻塞功能
        }
        return false;
    }

    // ==================== 命令校验与执行 ====================

    public static bool IsValidWorldEditCommand(string? command, out string normalized)
    {
        normalized = (command ?? "").Trim();
        if (normalized.Length < 3 || normalized.Length > 500) return false;
        if (!normalized.StartsWith("//", StringComparison.Ordinal)) return false;
        return !normalized.Any(char.IsControl);
    }

    public async Task<WorldEditExecResult> ExecuteAsync(
        McServerInfo.ServerInfo server,
        string? requestedWorld,
        IReadOnlyList<string>? commands,
        int delayMs,
        int waitMs,
        CancellationToken ct = default)
    {
        if (commands == null || commands.Count == 0)
            return Fail("缺少 commands 字段");
        if (commands.Count > 30)
            return Fail("单次最多执行 30 条创世神命令");

        string world = string.IsNullOrWhiteSpace(requestedWorld) ? GetWorldName(server) : requestedWorld!.Trim();
        if (!SafeWorldName.IsMatch(world))
            return Fail("世界名不合法（仅允许字母、数字、下划线、连字符、点号）");

        var normalized = new List<string> { $"//world {world}" };
        foreach (string raw in commands)
        {
            if (!IsValidWorldEditCommand(raw, out string cmd))
                return Fail($"命令不合法（必须以 // 开头且不能包含换行/控制字符）: {raw}");
            // 已有显式 //world 时跳过自动前置之外的用户 //world 命令，世界由请求参数控制
            if (cmd.StartsWith("//world ", StringComparison.OrdinalIgnoreCase)) continue;
            normalized.Add(cmd);
        }

        uint instanceId = (uint)server.ID;
        var gate = _locks.GetOrAdd(instanceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            long sinceSeq = _logBuffer.GetLatestSeq(instanceId);
            foreach (string cmd in normalized)
            {
                if (!_console.SendCommand(instanceId, cmd, repeatCommandToLog: true))
                    return Fail($"命令发送失败（实例可能未运行或不支持控制台输入）: {cmd}", world, normalized);
                if (delayMs > 0) await Task.Delay(delayMs, ct);
            }
            if (waitMs > 0) await Task.Delay(waitMs, ct);

            var lines = _logBuffer.GetSince(instanceId, sinceSeq);
            return new WorldEditExecResult
            {
                Ok = true,
                World = world,
                Executed = normalized,
                Logs = CleanLogs(lines)
            };
        }
        catch (OperationCanceledException)
        {
            return Fail("操作已取消", world, normalized);
        }
        finally
        {
            gate.Release();
        }
    }

    private static WorldEditExecResult Fail(string error, string world = "", List<string>? executed = null)
        => new() { Ok = false, Error = error, World = world, Executed = executed ?? new List<string>() };

    private static List<string> CleanLogs(IEnumerable<string> lines)
    {
        var result = new List<string>();
        foreach (string raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (raw.Contains("[MSLX-Daemon] 已发送命令", StringComparison.Ordinal)) continue;

            string line = AnsiRegex.Replace(raw, "");
            line = ColorCodeRegex.Replace(line, "").Trim();
            if (line.Length == 0) continue;
            if (line.Length > 300) line = line[..300] + "…";
            result.Add(line);
        }
        if (result.Count > 30) result = result.Skip(result.Count - 30).ToList();
        return result;
    }
}
