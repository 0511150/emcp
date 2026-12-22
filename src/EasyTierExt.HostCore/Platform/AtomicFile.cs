using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.HostCore.Platform;

/// <summary>
/// 原子写文件：先写同目录下的临时文件，再改名覆盖目标（POSIX rename 原子替换），
/// 进程崩溃或断电时目标文件要么是旧内容、要么是完整的新内容。
/// </summary>
public static class AtomicFile
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// 写入 UTF-8（无 BOM）文本。<paramref name="unixMode"/> 仅在 Linux / macOS 上生效，
    /// 临时文件创建时即带该权限，内容不会以更宽的权限短暂暴露。
    /// </summary>
    public static void WriteAllText(string path, string contents, UnixFileMode? unixMode = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(contents);
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath) ?? throw new ArgumentException(Tr($"无效的文件路径：{path}", $"Invalid file path: {path}"), nameof(path));
        Directory.CreateDirectory(dir);

        var tempPath = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (unixMode is { } mode && !OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = mode;
            }
            using (var fs = new FileStream(tempPath, options))
            {
                var bytes = Utf8NoBom.GetBytes(contents);
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            if (unixMode is { } finalMode && !OperatingSystem.IsWindows())
            {
                // UnixCreateMode 受 umask 影响，显式设置一次保证最终权限准确
                File.SetUnixFileMode(tempPath, finalMode);
            }
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); } catch { }
            throw;
        }
    }
}
