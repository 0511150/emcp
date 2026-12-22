using System.Diagnostics;
using EasyTierExt.HostCore.Native;

namespace EasyTierExt.HostCore.Platform;

/// <summary>
/// 托管主程序启动的子进程（插件、配置检查等短命进程）：主程序退出时一并结束它们。
/// easytier-core 不在此列：核心以分离方式启动（见 Core.DetachedProcessLauncher），主程序退出后继续运行、由下次启动接管。
/// Windows 用 Job Object；Linux / macOS 见 <see cref="UnixChildProcessGuard"/>。
/// </summary>
public interface IChildProcessGuard : IDisposable
{
    void AssignProcess(Process process);
}

public static class ChildProcessGuard
{
    /// <summary>按当前平台创建。<paramref name="stateDirectory"/> 供 Unix 实现记录子进程 PID，便于崩溃后下次启动清理。</summary>
    public static IChildProcessGuard CreateForCurrentPlatform(string? stateDirectory = null)
    {
        if (OperatingSystem.IsWindows())
        {
            return new JobObjectManager();
        }
        return new UnixChildProcessGuard(stateDirectory);
    }
}
