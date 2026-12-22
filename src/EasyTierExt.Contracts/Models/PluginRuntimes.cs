namespace EasyTierExt.Contracts.Models;

/// <summary>
/// 插件运行方式约定：主程序内置的共享 .NET 运行时启动参数与环境变量。
/// </summary>
public static class PluginRuntimes
{
    /// <summary>框架依赖的 .NET 插件：由主程序以 <see cref="RunPluginArg"/> 复用自身 .NET 运行时在独立子进程中启动。</summary>
    public const string HostDotnet = "host-dotnet";

    /// <summary>主程序以共享运行时启动插件时传入的第一个命令行参数。</summary>
    public const string RunPluginArg = "--run-plugin";

    /// <summary>
    /// 主程序以共享运行时启动插件时写入的环境变量（值为插件入口 <c>.dll</c> 的完整路径），
    /// 供插件在需要启动自身子进程（如 MCP stdio 桥、提权助手）时拼出完整命令行。
    /// </summary>
    public const string HostPluginDllEnvVar = "EASYTIER_HOST_PLUGIN_DLL";

    /// <summary>判断插件是否应通过主程序共享 .NET 运行时启动（声明 <c>runtime: "host-dotnet"</c> 或入口为 <c>.dll</c>）。</summary>
    public static bool UsesHostDotnet(string? runtime, string? entry) =>
        string.Equals(runtime?.Trim(), HostDotnet, StringComparison.OrdinalIgnoreCase) ||
        (!string.IsNullOrWhiteSpace(entry) && entry.Trim().EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
}
