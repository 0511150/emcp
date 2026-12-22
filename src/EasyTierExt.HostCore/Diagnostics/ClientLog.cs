using System.Net;
using System.Net.Sockets;
using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Diagnostics;

/// <summary>
/// 主程序日志（数据目录下 logs/client.log，超过 1 MB 时转存为 client.log.1）：报错只在界面上通知一行精简版，完整内容（含异常堆栈）写在这里。
/// </summary>
public static class ClientLog
{
    private const long MaxBytes = 1024 * 1024;
    private static readonly object Lock = new();
    private static string? _path;

    public static string? FilePath => _path;

    public static void Init(string dataRoot)
    {
        try
        {
            var dir = Path.Combine(dataRoot, "logs");
            Directory.CreateDirectory(dir);
            _path = Path.Combine(dir, "client.log");
        }
        catch
        {
            _path = null;
        }
    }

    public static void Write(string message)
    {
        var path = _path;
        if (path is null) return;
        lock (Lock)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length > MaxBytes) File.Move(path, path + ".1", overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}", Encoding.UTF8);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 一行精简的报错（通知用）：常见的网络错误换成简短说明，其余取第一行，超过 <paramref name="maxChars"/> 个字截断。
    /// </summary>
    public static string Brief(string? detail, int maxChars = 60)
    {
        var line = (detail ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? string.Empty;
        line = line.TrimEnd('。', '.', '：', ':');
        return line.Length <= maxChars ? line : line[..maxChars] + "…";
    }

    /// <summary>异常的精简说明：HTTP 状态码、超时、网络不通等给出简短中文，其余取消息第一行。</summary>
    public static string Brief(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => Tr("文件不存在（404）", "File not found (404)"),
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } h => Tr($"请求被拒绝（{(int)h.StatusCode!}），可能是访问太频繁，请稍后再试", $"Request refused ({(int)h.StatusCode!}), possibly too many requests. Try again later"),
        HttpRequestException { StatusCode: { } code } => Tr($"服务器返回 {(int)code}", $"Server returned {(int)code}"),
        HttpRequestException { InnerException: SocketException } => Tr("网络连接失败", "Network connection failed"),
        HttpRequestException => Tr("网络请求失败", "Network request failed"),
        TaskCanceledException or TimeoutException => Tr("连接超时", "Connection timed out"),
        SocketException => Tr("网络连接失败", "Network connection failed"),
        UnauthorizedAccessException => Tr("没有写入权限", "No write permission"),
        _ => Brief(ex.Message)
    };
}
