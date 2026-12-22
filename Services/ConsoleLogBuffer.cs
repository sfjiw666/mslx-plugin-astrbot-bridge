using System.Collections.Concurrent;

namespace MSLX.Plugin.AstrBotBridge.Services;

/// <summary>
/// 按实例缓存最近的控制台日志行（带递增序号），供创世神命令执行后增量读取输出，
/// 避免宿主日志环形缓冲区写满后无法通过行数差获取新日志。
/// </summary>
public class ConsoleLogBuffer
{
    private const int MaxLinesPerInstance = 400;

    private sealed class InstanceState
    {
        public readonly object Sync = new();
        public readonly Queue<(long Seq, string Line)> Lines = new();
        public long Seq;
    }

    private readonly ConcurrentDictionary<uint, InstanceState> _states = new();

    public void Append(uint instanceId, string? line)
    {
        if (string.IsNullOrEmpty(line)) return;
        var state = _states.GetOrAdd(instanceId, _ => new InstanceState());
        lock (state.Sync)
        {
            state.Seq++;
            state.Lines.Enqueue((state.Seq, line));
            while (state.Lines.Count > MaxLinesPerInstance) state.Lines.Dequeue();
        }
    }

    public long GetLatestSeq(uint instanceId)
    {
        if (!_states.TryGetValue(instanceId, out var state)) return 0;
        lock (state.Sync) return state.Seq;
    }

    public List<string> GetSince(uint instanceId, long sinceSeq)
    {
        if (!_states.TryGetValue(instanceId, out var state)) return new List<string>();
        lock (state.Sync)
        {
            return state.Lines.Where(x => x.Seq > sinceSeq).Select(x => x.Line).ToList();
        }
    }
}
