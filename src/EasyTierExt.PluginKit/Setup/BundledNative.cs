using System.Runtime.InteropServices;
using EasyTierExt.Contracts.Models;

namespace EasyTierExt.PluginKit.Setup;

/// <summary>
/// 随插件包分发的原生工具（<c>native/bin</c>）与动态库（<c>native/lib</c>）定位器。
/// <para>
/// 工具优先使用插件自带版本（避免依赖宿主机 PATH 或手动安装），找不到时再回退系统；
/// 动态库优先加载系统版本（避免与宿主图形栈冲突），系统缺少时再从 <c>native/lib</c> 加载。
/// </para>
/// </summary>
public static class BundledNative
{
    /// <summary>
    /// 插件根目录：通过宿主共享运行时（<c>--run-plugin</c>）启动时 <see cref="AppContext.BaseDirectory"/> 指向主程序目录，
    /// 因此优先取 <see cref="PluginRuntimes.HostPluginDllEnvVar"/> 所在目录，独立启动时回退 <see cref="AppContext.BaseDirectory"/>。
    /// </summary>
    public static string PluginBaseDirectory
    {
        get
        {
            var pluginDll = Environment.GetEnvironmentVariable(PluginRuntimes.HostPluginDllEnvVar);
            if (!string.IsNullOrWhiteSpace(pluginDll) && Path.GetDirectoryName(pluginDll) is { Length: > 0 } dir)
            {
                return dir;
            }
            return AppContext.BaseDirectory;
        }
    }

    public static string BinDirectory => Path.Combine(PluginBaseDirectory, "native", "bin");

    public static string LibDirectory => Path.Combine(PluginBaseDirectory, "native", "lib");

    /// <summary>在插件目录的 <c>native/bin</c> 中查找随包分发的可执行工具；找不到返回 null。</summary>
    public static string? FindTool(string toolName, string? baseDirectory = null, Func<string, bool>? isUsable = null)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return null;
        string root = string.IsNullOrWhiteSpace(baseDirectory) ? PluginBaseDirectory : baseDirectory;
        if (string.IsNullOrWhiteSpace(root)) return null;

        var check = isUsable ?? IsExecutableFile;
        string candidate = Path.Combine(root, "native", "bin", toolName);
        if (SafeCheck(check, candidate)) return candidate;
        return null;
    }

    /// <summary>
    /// 尝试加载动态库：先按常规名称从系统加载，失败后再尝试插件目录下的 <c>native/lib/&lt;libraryName&gt;</c>。
    /// </summary>
    public static bool TryLoadLibrary(string libraryName, out IntPtr handle, string? baseDirectory = null)
    {
        handle = IntPtr.Zero;
        if (string.IsNullOrWhiteSpace(libraryName)) return false;
        if (NativeLibrary.TryLoad(libraryName, out handle)) return true;

        string root = string.IsNullOrWhiteSpace(baseDirectory) ? PluginBaseDirectory : baseDirectory;
        if (string.IsNullOrWhiteSpace(root)) return false;

        string bundled = Path.Combine(root, "native", "lib", libraryName);
        if (File.Exists(bundled) && NativeLibrary.TryLoad(bundled, out handle)) return true;
        return false;
    }

    /// <summary>能否加载动态库（系统或插件自带 <c>native/lib</c>）。</summary>
    public static bool CanLoadLibrary(string libraryName, string? baseDirectory = null)
    {
        if (!TryLoadLibrary(libraryName, out var handle, baseDirectory)) return false;
        NativeLibrary.Free(handle);
        return true;
    }

    public static bool IsExecutableFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            if (OperatingSystem.IsWindows()) return true;
            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool SafeCheck(Func<string, bool> check, string path)
    {
        try { return check(path); }
        catch { return false; }
    }
}
