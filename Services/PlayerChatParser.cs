using System.Text.RegularExpressions;

namespace MSLX.Plugin.AstrBotBridge.Services;

/// <summary>
/// 从 Minecraft 服务端控制台日志中解析玩家聊天消息。
/// 只识别标准聊天格式 "&lt;玩家昵称&gt; 消息"（可带时间戳/线程/级别等日志前缀），
/// 解析前仅移除 ANSI 控制序列与日志前缀，玩家昵称与消息内容保持原文，不做裁剪或改写。
/// </summary>
public static class PlayerChatParser
{
    // 终端 ANSI 转义序列（CSI / OSC）
    private static readonly Regex AnsiRegex = new(
        @"\x1B(?:\[[0-9;?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\))",
        RegexOptions.Compiled);

    // 聊天正文：<玩家昵称> 消息；只消费 ">" 后最多一个半角空格，消息其余部分（含首尾空格）原样保留
    private static readonly Regex ChatRegex = new(
        @"^<(?<player>[^<>\r\n]+)> ?(?<message>.*)$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    public static bool TryParse(string? logLine, out string player, out string message)
    {
        player = "";
        message = "";
        if (string.IsNullOrWhiteSpace(logLine)) return false;
        // 快速预检：聊天行必然包含 '<'，避免对大量普通日志做正则处理
        if (logLine.IndexOf('<') < 0) return false;

        string line = logLine.TrimEnd('\r');
        line = AnsiRegex.Replace(line, "");

        // 去掉日志前缀与开头的 [Not Secure] 等标记
        string rest = StripBracketPrefixes(line).TrimStart(' ', '\t');
        if (!rest.StartsWith('<'))
        {
            // 兼容不以方括号开头的日志格式（例如 "2026-12-21 12:00:00 INFO [Server thread]: <Steve> hi"）
            int colon = rest.LastIndexOf(": <", StringComparison.Ordinal);
            if (colon < 0) return false;
            rest = rest[(colon + 2)..].TrimStart(' ', '\t');
        }

        var match = ChatRegex.Match(rest);
        if (!match.Success) return false;

        string p = match.Groups["player"].Value;
        string m = match.Groups["message"].Value;
        if (string.IsNullOrWhiteSpace(p)) return false;
        if (m.Length == 0) return false;

        player = p;
        message = m;
        return true;
    }

    /// <summary>
    /// 移除行首连续的 [..]、(..)、冒号与空白前缀段。
    /// 一旦遇到非前缀字符即停止，不会触碰聊天正文。
    /// </summary>
    private static string StripBracketPrefixes(string line)
    {
        int i = 0;
        int len = line.Length;
        while (true)
        {
            int start = i;
            while (i < len && (line[i] == ' ' || line[i] == '\t')) i++;
            if (i >= len) return line[i..];

            char c = line[i];
            if (c == '[')
            {
                int close = line.IndexOf(']', i + 1);
                if (close < 0) { i = start; break; }
                i = close + 1;
                continue;
            }
            if (c == '(')
            {
                int close = line.IndexOf(')', i + 1);
                if (close < 0) { i = start; break; }
                i = close + 1;
                continue;
            }
            if (c == ':')
            {
                i++;
                continue;
            }
            i = start;
            break;
        }
        return line[i..];
    }
}
