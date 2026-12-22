using EasyTierExt.Contracts.Models;

namespace EasyTierExt.PluginKit;

/// <summary>
/// 解析插件启动自身子进程（如 MCP stdio 桥、提权助手）所需的命令与前置参数：
/// 通过主程序共享运行时启动时返回 <c>(EasyTierClient, ["--run-plugin", pluginDll, "--"])</c>，
/// 独立可执行文件启动时返回 <c>(Environment.ProcessPath, [])</c>。
/// </summary>
public static class PluginSelfLaunch
{
    public static (string Executable, List<string> PrefixArgs) Resolve(string fallbackExecutable)
    {
        var processPath = Environment.ProcessPath;
        var pluginDll = Environment.GetEnvironmentVariable(PluginRuntimes.HostPluginDllEnvVar);
        if (!string.IsNullOrWhiteSpace(pluginDll) && !string.IsNullOrWhiteSpace(processPath))
        {
            return (processPath, [PluginRuntimes.RunPluginArg, pluginDll, "--"]);
        }
        return (string.IsNullOrWhiteSpace(processPath) ? fallbackExecutable : processPath, []);
    }

    /// <summary>按 Windows CommandLineToArgvW 规则转义单个参数（仅在双引号或闭合引号前加倍反斜杠，不破坏含空格路径中的目录分隔符）。</summary>
    public static string QuoteArgument(string arg)
    {
        if (arg.Length == 0) return "\"\"";
        if (!arg.Any(c => char.IsWhiteSpace(c) || c == '"')) return arg;
        var sb = new System.Text.StringBuilder(arg.Length + 4);
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }
}
