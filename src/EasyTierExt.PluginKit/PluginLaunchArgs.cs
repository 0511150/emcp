using EasyTierExt.Contracts.Ipc;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.PluginKit;

/// <summary>
/// 宿主启动插件时传入的参数：<c>--pipe</c>、<c>--plugin-id</c>、<c>--token</c>、<c>--data-dir</c>。
/// 宿主总会传齐，缺省值只在单独调试运行时使用。
/// </summary>
public sealed record PluginLaunchArgs(string PipeName, string PluginId, string Token, string DataDirectory)
{
    /// <summary>未传 <c>--pipe</c> 时连接的管道。</summary>
    public const string DefaultPipeArgument = @"\\.\pipe\easytier_ext_ipc";

    /// <summary>解析命令行；<paramref name="defaultPluginId"/> 用于未传 <c>--plugin-id</c> 时（单独调试运行）。</summary>
    public static PluginLaunchArgs Parse(IReadOnlyList<string> args, string defaultPluginId)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultPluginId);
        var pluginId = GetArg(args, "--plugin-id") ?? defaultPluginId;
        return new PluginLaunchArgs(
            ResolvePipeName(GetArg(args, "--pipe")),
            pluginId,
            GetArg(args, "--token") ?? string.Empty,
            GetArg(args, "--data-dir") ?? GetDefaultDataDirectory(pluginId));
    }

    /// <summary>取命令行中 <paramref name="key"/> 后面的值；不存在或缺少值时返回 null。</summary>
    public static string? GetArg(IReadOnlyList<string> args, string key)
    {
        ArgumentNullException.ThrowIfNull(args);
        for (int i = 0; i < args.Count - 1; i++)
        {
            if (args[i] == key) return args[i + 1];
        }
        return null;
    }

    /// <summary>
    /// 把 <c>--pipe</c> 参数换算为 <see cref="System.IO.Pipes.NamedPipeClientStream"/> 使用的管道名。
    /// 宿主在所有平台都传 <c>\\.\pipe\&lt;name&gt;</c>；Linux / macOS 上 .NET 把同名管道映射为临时目录下的 Unix Domain Socket。
    /// </summary>
    public static string ResolvePipeName(string? pipeArgument) =>
        PipeEndpoint.NormalizeName(string.IsNullOrWhiteSpace(pipeArgument) ? DefaultPipeArgument : pipeArgument);

    /// <summary>当前平台下未传 <c>--data-dir</c> 时的插件数据目录（与宿主传入的目录相同，见 <see cref="AppDataPaths"/>）。</summary>
    public static string GetDefaultDataDirectory(string pluginId) =>
        AppDataPaths.PluginDataDirectory(AppDataPaths.GetDefaultRoot(), pluginId);
}
