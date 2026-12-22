using System.Runtime.InteropServices;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.PluginKit.Setup;

/// <summary>显卡厂商（按 PCI vendor ID）。</summary>
public enum GpuVendor
{
    Unknown,
    Intel,
    Amd,
    Nvidia
}

/// <summary>检查结果：缺少的组件、需要加入的用户组，以及不能自动处理、只能提示的项。</summary>
public sealed record DependencyCheck(
    IReadOnlyList<SystemDependency> Missing,
    IReadOnlyList<string> AddToGroups,
    IReadOnlyList<string> Notes)
{
    public static readonly DependencyCheck None = new([], [], []);

    /// <summary>有可以一键处理的项（安装组件或加入用户组）。</summary>
    public bool HasFixable => Missing.Count > 0 || AddToGroups.Count > 0;

    /// <summary>一行说明，例如“缺少 ffmpeg、Intel 显卡 VA-API 驱动”。</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (Missing.Count > 0) parts.Add(Tr("缺少 ", "Missing ") + string.Join(Tr("、", ", "), Missing.Select(SystemDependencyPlanner.DisplayName)));
        if (AddToGroups.Count > 0) parts.Add(Tr("当前用户无权使用显卡硬件编解码", "The current user can't use GPU hardware encoding/decoding"));
        return string.Join(Tr("；", "; "), parts);
    }
}

/// <summary>读取系统状态的入口（测试时替换）。</summary>
public sealed class SystemView
{
    public Func<string, bool> FileExists { get; init; } = File.Exists;
    public Func<string, string?> ReadText { get; init; } = path =>
    {
        try { return File.ReadAllText(path); } catch { return null; }
    };
    public Func<string, string, IReadOnlyList<string>> ListFiles { get; init; } = (dir, pattern) =>
    {
        try { return Directory.Exists(dir) ? Directory.GetFiles(dir, pattern) : []; } catch { return []; }
    };
    /// <summary>当前用户能否以读写方式打开该设备文件（/dev/dri/renderD*）。</summary>
    public Func<string, bool> CanOpenReadWrite { get; init; } = path =>
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            return true;
        }
        catch
        {
            return false;
        }
    };
    public Func<string, bool> CanLoadLibrary { get; init; } = name => BundledNative.CanLoadLibrary(name);

    public static readonly SystemView Real = new();
}

/// <summary>
/// 检查插件在 Linux / macOS 上缺少的系统组件（纯逻辑，系统状态经 <see cref="SystemView"/> 读取）。
/// 结果交给 <see cref="SystemDependencyInstaller.PlanForCurrentPlatform"/> 生成一键安装计划。
/// </summary>
public static class SystemDependencyProbe
{
    /// <summary>VA-API 驱动所在目录（Debian/Ubuntu 按架构分目录，Fedora/openSUSE 为 lib64，Arch 为 lib）。</summary>
    public static readonly IReadOnlyList<string> DriDirectories =
    [
        "/usr/lib/x86_64-linux-gnu/dri",
        "/usr/lib/aarch64-linux-gnu/dri",
        "/usr/lib64/dri",
        "/usr/lib/dri",
        "/usr/local/lib/dri"
    ];

    public static GpuVendor VendorFromPciId(string? id) => id?.Trim().ToLowerInvariant() switch
    {
        "0x8086" => GpuVendor.Intel,
        "0x1002" => GpuVendor.Amd,
        "0x10de" => GpuVendor.Nvidia,
        _ => GpuVendor.Unknown
    };

    /// <summary>/dev/dri 下的渲染节点。</summary>
    public static IReadOnlyList<string> RenderNodes(SystemView view) =>
        [.. view.ListFiles("/dev/dri", "renderD*").Order(StringComparer.Ordinal)];

    /// <summary>各渲染节点对应的显卡厂商（/sys/class/drm/renderD*/device/vendor）。</summary>
    public static IReadOnlyList<GpuVendor> LinuxGpuVendors(SystemView view) =>
        [.. RenderNodes(view)
            .Select(node => VendorFromPciId(view.ReadText($"/sys/class/drm/{Path.GetFileName(node)}/device/vendor")))
            .Where(v => v != GpuVendor.Unknown)
            .Distinct()];

    public static bool HasVaDriver(SystemView view, string driver) =>
        DriDirectories.Any(dir => view.FileExists($"{dir}/{driver}_drv_video.so"));

    /// <summary>
    /// 屏幕共享（Linux）：ffmpeg、按显卡厂商的 VA-API 驱动、渲染节点访问权限；X11 会话还需要 libXfixes（光标）与 libXtst（被远控）。
    /// NVIDIA 用官方驱动自带的 NVENC / NVDEC，只能提示。
    /// </summary>
    public static DependencyCheck ScreenShareLinux(SystemView view, bool ffmpegFound, bool isX11)
    {
        var missing = new List<SystemDependency>();
        var groups = new List<string>();
        var notes = new List<string>();
        if (!ffmpegFound) missing.Add(SystemDependency.Ffmpeg);

        var vendors = LinuxGpuVendors(view);
        if (vendors.Contains(GpuVendor.Intel) && !HasVaDriver(view, "iHD") && !HasVaDriver(view, "i965"))
        {
            // 新显卡用 iHD，Broadwell 之前的用 i965；两个都装，由 libva 自动选择
            missing.Add(SystemDependency.VaapiIntel);
            missing.Add(SystemDependency.VaapiIntelLegacy);
        }
        if (vendors.Contains(GpuVendor.Amd) && !HasVaDriver(view, "radeonsi"))
        {
            missing.Add(SystemDependency.VaapiAmd);
        }
        if (vendors.Contains(GpuVendor.Nvidia) && vendors.Count == 1 && !view.FileExists("/proc/driver/nvidia/version"))
        {
            notes.Add(Tr("NVIDIA 显卡需要官方驱动（含 NVENC / NVDEC），请用发行版的驱动管理器安装。", "NVIDIA GPUs need the official driver (with NVENC / NVDEC). Install it with your distribution's driver manager."));
        }

        var nodes = RenderNodes(view);
        if (nodes.Count > 0 && !nodes.Any(view.CanOpenReadWrite))
        {
            groups.Add("render");
            groups.Add("video");
        }

        if (isX11)
        {
            if (!view.CanLoadLibrary("libXfixes.so.3")) missing.Add(SystemDependency.LibXfixes);
            if (!view.CanLoadLibrary("libXtst.so.6")) missing.Add(SystemDependency.LibXtst);
        }
        return new DependencyCheck(missing, groups, notes);
    }

    /// <summary>共享鼠标（Linux X11）：XTest 注入、XInput2 采集、RandR 显示器布局、XFixes 隐藏光标。</summary>
    public static DependencyCheck MouseShareLinux(SystemView view)
    {
        var missing = new List<SystemDependency>();
        if (!view.CanLoadLibrary("libXtst.so.6")) missing.Add(SystemDependency.LibXtst);
        if (!view.CanLoadLibrary("libXi.so.6")) missing.Add(SystemDependency.LibXi);
        if (!view.CanLoadLibrary("libXrandr.so.2")) missing.Add(SystemDependency.LibXrandr);
        if (!view.CanLoadLibrary("libXfixes.so.3")) missing.Add(SystemDependency.LibXfixes);
        return new DependencyCheck(missing, [], []);
    }

    /// <summary>剪贴板共享（Linux）：Wayland 用 wl-clipboard，X11 用 xclip（已有 xsel 也可以）。</summary>
    public static DependencyCheck ClipboardLinux(bool isWayland, Func<string, string?> findExecutable)
    {
        if (isWayland)
        {
            return findExecutable("wl-copy") is null || findExecutable("wl-paste") is null
                ? new DependencyCheck([SystemDependency.WlClipboard], [], [])
                : DependencyCheck.None;
        }
        return findExecutable("xclip") is null && findExecutable("xsel") is null
            ? new DependencyCheck([SystemDependency.Xclip], [], [])
            : DependencyCheck.None;
    }

    /// <summary>屏幕共享（macOS）：只需要 ffmpeg（VideoToolbox 为系统自带）。</summary>
    public static DependencyCheck ScreenShareMac(bool ffmpegFound) =>
        ffmpegFound ? DependencyCheck.None : new DependencyCheck([SystemDependency.Ffmpeg], [], []);
}
