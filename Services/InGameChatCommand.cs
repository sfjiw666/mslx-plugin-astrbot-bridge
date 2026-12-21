using System.Text;

namespace MSLX.Plugin.AstrBotBridge.Services;

/// <summary>
/// 将群聊消息转换为发送到 Minecraft 服务端的 say 控制台指令。
/// 仅生成固定格式的 "say [群聊] 发送者: 内容"，并清除换行/控制字符，防止控制台指令注入。
/// </summary>
public static class InGameChatCommand
{
    public static bool TryBuildSayCommand(string? sender, string? message, out string command)
    {
        command = "";
        if (string.IsNullOrWhiteSpace(message)) return false;

        string cleanMessage = Sanitize(message!);
        if (string.IsNullOrWhiteSpace(cleanMessage)) return false;

        string cleanSender = Sanitize(sender ?? "").Trim();
        string text = string.IsNullOrEmpty(cleanSender)
            ? $"[群聊] {cleanMessage}"
            : $"[群聊] {cleanSender}: {cleanMessage}";

        command = "say " + text;
        return true;
    }

    /// <summary>换行/制表符替换为空格（CRLF 视为一个换行），其余控制字符移除；普通字符（含中文、符号、首尾空格）原样保留。</summary>
    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                sb.Append(' ');
            }
            else if (c == '\n' || c == '\t') sb.Append(' ');
            else if (char.IsControl(c)) continue;
            else sb.Append(c);
        }
        return sb.ToString();
    }
}
