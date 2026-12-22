using System.IO.Pipes;
using System.Security.Cryptography;

namespace EasyTierExt.Contracts.Ipc;

/// <summary>
/// 插件命令行 <c>--pipe</c> 参数与 .NET 管道名之间的换算。
/// 宿主在所有平台都传 <c>\\.\pipe\&lt;name&gt;</c>（兼容旧插件）；
/// .NET 在 Linux / macOS 上把同名 NamedPipe 映射为临时目录下的 Unix Domain Socket，双方只需使用相同的短名称。
/// </summary>
public static class PipeEndpoint
{
    public const string WindowsPipePrefix = @"\\.\pipe\";

    /// <summary>宿主管道名的固定前缀（其后为宿主 PID；Linux / macOS 上再加随机后缀）。</summary>
    public const string HostPipeNamePrefix = "easytier_ext_ipc_";

    /// <summary>Linux / macOS 上宿主管道名随机后缀的十六进制位数（48 位随机数）。</summary>
    public const int UnixPipeNameRandomHexLength = 12;

    /// <summary>
    /// 插件连接宿主管道时应使用的选项。
    /// Windows 与 1.x 相同（<see cref="PipeOptions.Asynchronous"/>）；
    /// Linux / macOS 上再加 <see cref="PipeOptions.CurrentUserOnly"/>：.NET 用 getpeereid 校验监听套接字的进程属于当前用户，
    /// 其他本机用户抢先占用套接字路径时连接会失败，令牌不会发给对方。
    /// </summary>
    public static PipeOptions ClientOptions => OperatingSystem.IsWindows()
        ? PipeOptions.Asynchronous
        : PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    /// <summary>按 <see cref="ClientOptions"/> 创建连接宿主的管道客户端（尚未连接）。</summary>
    public static NamedPipeClientStream CreateClient(string pipeName) =>
        new(".", pipeName, PipeDirection.InOut, ClientOptions);

    /// <summary>
    /// 宿主默认管道名。Windows 与 1.x 相同（<c>easytier_ext_ipc_&lt;PID&gt;</c>）；
    /// Linux / macOS 上套接字位于临时目录（Linux 通常是所有人可写的 /tmp），名称再加随机后缀，
    /// 其他本机用户无法按 PID 预先占用该路径。
    /// </summary>
    public static string CreateHostPipeName(int processId, bool isWindows)
    {
        var name = HostPipeNamePrefix + processId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (isWindows)
        {
            return name;
        }
        var random = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(UnixPipeNameRandomHexLength / 2));
        return $"{name}_{random}";
    }

    /// <summary>宿主传给插件的 <c>--pipe</c> 参数值。</summary>
    public static string ToArgument(string pipeName) => WindowsPipePrefix + pipeName;

    /// <summary>
    /// 把 <c>--pipe</c> 参数还原为可传给 <see cref="System.IO.Pipes.NamedPipeClientStream"/> 的短名称；
    /// 同时接受 <c>\\.\pipe\x</c>、<c>//./pipe/x</c> 与裸名称。
    /// </summary>
    public static string NormalizeName(string pipeArgument)
    {
        ArgumentNullException.ThrowIfNull(pipeArgument);
        var arg = pipeArgument.Trim();
        if (arg.StartsWith(WindowsPipePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return arg[WindowsPipePrefix.Length..];
        }
        const string slashPrefix = "//./pipe/";
        if (arg.StartsWith(slashPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return arg[slashPrefix.Length..];
        }
        return arg;
    }
}
