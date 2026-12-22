using System.Diagnostics;
using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.PluginKit.Setup;

/// <summary>插件在 Linux / macOS 上依赖的系统组件（按需自动安装，见 <see cref="SystemDependencyInstaller"/>）。</summary>
public enum SystemDependency
{
    /// <summary>ffmpeg（屏幕共享的采集与硬件编解码）。</summary>
    Ffmpeg,

    /// <summary>Intel 显卡的 VA-API 驱动（iHD）。</summary>
    VaapiIntel,

    /// <summary>Intel 老显卡（Broadwell 之前）的 VA-API 驱动（i965）。</summary>
    VaapiIntelLegacy,

    /// <summary>AMD 显卡的 VA-API 驱动（Mesa）。</summary>
    VaapiAmd,

    /// <summary>X11 XFIXES 扩展库（远端光标、剪贴板变化监听）。</summary>
    LibXfixes,

    /// <summary>X11 XTest 扩展库（被远控、共享鼠标注入键鼠）。</summary>
    LibXtst,

    /// <summary>X11 XInput2 扩展库（共享鼠标采集输入）。</summary>
    LibXi,

    /// <summary>X11 RandR 扩展库（共享鼠标读取显示器布局）。</summary>
    LibXrandr,

    /// <summary>X11 剪贴板工具 xclip。</summary>
    Xclip,

    /// <summary>Wayland 剪贴板工具 wl-clipboard（wl-copy / wl-paste）。</summary>
    WlClipboard
}

/// <summary>Linux 发行版的包管理器。</summary>
public enum LinuxPackageManager
{
    None,
    Apt,
    Dnf,
    Zypper,
    Pacman
}

/// <summary>一次安装计划：要装的系统包、给用户看的说明，以及不能自动处理的项。</summary>
/// <param name="Command">要执行的命令（第一个元素为程序）；没有可自动安装的项时为空。</param>
/// <param name="NeedsAdmin">命令需要管理员权限（Linux 经 pkexec 授权；macOS 的 Homebrew 不需要）。</param>
/// <param name="Manual">不能自动处理的项的说明（如 Fedora 的 ffmpeg 需要先启用 RPM Fusion、macOS 没有 Homebrew）。</param>
public sealed record InstallPlan(
    IReadOnlyList<string> Packages,
    IReadOnlyList<string> Command,
    bool NeedsAdmin,
    string Summary,
    IReadOnlyList<string> Manual)
{
    public bool CanRun => Command.Count > 0;
}

/// <summary>安装结果：成功与否与给用户看的说明（含需要重新登录等后续步骤）。</summary>
public sealed record InstallResult(bool Success, string Message);

/// <summary>
/// 生成安装计划（纯函数，便于测试）。包名只来自本类的固定表，不拼接外部输入。
/// Linux：apt / dnf / zypper / pacman，经 pkexec 一次授权执行；把当前用户加入 render / video 组也在同一次授权里完成。
/// macOS：Homebrew（brew install，不需要管理员）。
/// </summary>
public static class SystemDependencyPlanner
{
    /// <summary>各包管理器下的包名；没有对应包（无法自动安装）时为 null。</summary>
    public static IReadOnlyList<string>? LinuxPackagesFor(SystemDependency dep, LinuxPackageManager pm) => (pm, dep) switch
    {
        (LinuxPackageManager.Apt, SystemDependency.Ffmpeg) => ["ffmpeg"],
        (LinuxPackageManager.Apt, SystemDependency.VaapiIntel) => ["intel-media-va-driver"],
        (LinuxPackageManager.Apt, SystemDependency.VaapiIntelLegacy) => ["i965-va-driver"],
        (LinuxPackageManager.Apt, SystemDependency.VaapiAmd) => ["mesa-va-drivers"],
        (LinuxPackageManager.Apt, SystemDependency.LibXfixes) => ["libxfixes3"],
        (LinuxPackageManager.Apt, SystemDependency.LibXtst) => ["libxtst6"],
        (LinuxPackageManager.Apt, SystemDependency.LibXi) => ["libxi6"],
        (LinuxPackageManager.Apt, SystemDependency.LibXrandr) => ["libxrandr2"],
        (LinuxPackageManager.Apt, SystemDependency.Xclip) => ["xclip"],
        (LinuxPackageManager.Apt, SystemDependency.WlClipboard) => ["wl-clipboard"],

        // Fedora 官方源只有阉割版 ffmpeg-free（没有 H.265/H.264 硬件编码），完整版需要 RPM Fusion：不自动安装
        (LinuxPackageManager.Dnf, SystemDependency.Ffmpeg) => null,
        (LinuxPackageManager.Dnf, SystemDependency.VaapiIntel) => ["intel-media-driver"],
        (LinuxPackageManager.Dnf, SystemDependency.VaapiIntelLegacy) => ["libva-intel-driver"],
        (LinuxPackageManager.Dnf, SystemDependency.VaapiAmd) => ["mesa-va-drivers"],
        (LinuxPackageManager.Dnf, SystemDependency.LibXfixes) => ["libXfixes"],
        (LinuxPackageManager.Dnf, SystemDependency.LibXtst) => ["libXtst"],
        (LinuxPackageManager.Dnf, SystemDependency.LibXi) => ["libXi"],
        (LinuxPackageManager.Dnf, SystemDependency.LibXrandr) => ["libXrandr"],
        (LinuxPackageManager.Dnf, SystemDependency.Xclip) => ["xclip"],
        (LinuxPackageManager.Dnf, SystemDependency.WlClipboard) => ["wl-clipboard"],

        (LinuxPackageManager.Zypper, SystemDependency.Ffmpeg) => ["ffmpeg"],
        (LinuxPackageManager.Zypper, SystemDependency.VaapiIntel) => ["intel-media-driver"],
        (LinuxPackageManager.Zypper, SystemDependency.VaapiIntelLegacy) => ["libva-intel-driver"],
        (LinuxPackageManager.Zypper, SystemDependency.VaapiAmd) => ["libva-mesa-driver"],
        (LinuxPackageManager.Zypper, SystemDependency.LibXfixes) => ["libXfixes3"],
        (LinuxPackageManager.Zypper, SystemDependency.LibXtst) => ["libXtst6"],
        (LinuxPackageManager.Zypper, SystemDependency.LibXi) => ["libXi6"],
        (LinuxPackageManager.Zypper, SystemDependency.LibXrandr) => ["libXrandr2"],
        (LinuxPackageManager.Zypper, SystemDependency.Xclip) => ["xclip"],
        (LinuxPackageManager.Zypper, SystemDependency.WlClipboard) => ["wl-clipboard"],

        (LinuxPackageManager.Pacman, SystemDependency.Ffmpeg) => ["ffmpeg"],
        (LinuxPackageManager.Pacman, SystemDependency.VaapiIntel) => ["intel-media-driver"],
        (LinuxPackageManager.Pacman, SystemDependency.VaapiIntelLegacy) => ["libva-intel-driver"],
        (LinuxPackageManager.Pacman, SystemDependency.VaapiAmd) => ["libva-mesa-driver"],
        (LinuxPackageManager.Pacman, SystemDependency.LibXfixes) => ["libxfixes"],
        (LinuxPackageManager.Pacman, SystemDependency.LibXtst) => ["libxtst"],
        (LinuxPackageManager.Pacman, SystemDependency.LibXi) => ["libxi"],
        (LinuxPackageManager.Pacman, SystemDependency.LibXrandr) => ["libxrandr"],
        (LinuxPackageManager.Pacman, SystemDependency.Xclip) => ["xclip"],
        (LinuxPackageManager.Pacman, SystemDependency.WlClipboard) => ["wl-clipboard"],
        _ => null
    };

    public static string DisplayName(SystemDependency dep) => dep switch
    {
        SystemDependency.Ffmpeg => "ffmpeg",
        SystemDependency.VaapiIntel => Tr("Intel 显卡 VA-API 驱动", "Intel GPU VA-API driver"),
        SystemDependency.VaapiIntelLegacy => Tr("Intel 老显卡 VA-API 驱动", "Intel legacy GPU VA-API driver"),
        SystemDependency.VaapiAmd => Tr("AMD 显卡 VA-API 驱动", "AMD GPU VA-API driver"),
        SystemDependency.LibXfixes => "libXfixes",
        SystemDependency.LibXtst => "libXtst",
        SystemDependency.LibXi => "libXi",
        SystemDependency.LibXrandr => "libXrandr",
        SystemDependency.Xclip => "xclip",
        SystemDependency.WlClipboard => "wl-clipboard",
        _ => dep.ToString()
    };

    /// <summary>
    /// Linux 安装计划。<paramref name="addToGroups"/> 为需要把 <paramref name="userName"/> 加入的组（如 render、video：访问 /dev/dri/renderD*）。
    /// 全部步骤放进一个 <c>pkexec sh -c</c>，只授权一次。
    /// </summary>
    public static InstallPlan PlanLinux(
        IEnumerable<SystemDependency> missing,
        LinuxPackageManager pm,
        IReadOnlyCollection<string> addToGroups,
        string? userName)
    {
        var deps = missing.Distinct().ToList();
        var packages = new List<string>();
        var manual = new List<string>();
        foreach (var dep in deps)
        {
            if (pm != LinuxPackageManager.None && LinuxPackagesFor(dep, pm) is { } pkgs)
            {
                foreach (var p in pkgs)
                {
                    if (!packages.Contains(p)) packages.Add(p);
                }
            }
            else if (pm == LinuxPackageManager.Dnf && dep == SystemDependency.Ffmpeg)
            {
                manual.Add(Tr("Fedora 官方源的 ffmpeg-free 不含硬件编码，请先启用 RPM Fusion，再执行 sudo dnf install ffmpeg --allowerasing。",
                    "ffmpeg-free from the official Fedora repos has no hardware encoding. Enable RPM Fusion first, then run sudo dnf install ffmpeg --allowerasing."));
            }
            else
            {
                manual.Add(Tr($"{DisplayName(dep)}：未识别本机的包管理器，请用发行版的软件管理器安装。",
                    $"{DisplayName(dep)}: no known package manager found on this device. Install it with your distribution's software manager."));
            }
        }

        var steps = new List<string>();
        if (packages.Count > 0)
        {
            string list = string.Join(' ', packages);
            steps.Add(pm switch
            {
                LinuxPackageManager.Apt => $"DEBIAN_FRONTEND=noninteractive apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y {list}",
                LinuxPackageManager.Dnf => $"dnf install -y {list}",
                LinuxPackageManager.Zypper => $"zypper --non-interactive install {list}",
                LinuxPackageManager.Pacman => $"pacman -S --noconfirm --needed {list}",
                _ => string.Empty
            });
        }
        bool validUser = userName is { Length: > 0 } u && IsSafeName(u);
        var groups = addToGroups.Where(IsSafeName).Distinct().ToList();
        if (groups.Count > 0 && validUser)
        {
            // 只加入本机已存在的组
            foreach (var g in groups)
            {
                steps.Add($"(getent group {g} >/dev/null && usermod -aG {g} {userName} || true)");
            }
        }
        steps.RemoveAll(string.IsNullOrEmpty);

        var summary = new StringBuilder();
        if (packages.Count > 0) summary.Append(Tr("安装 ", "Install ")).Append(string.Join(Tr("、", ", "), packages));
        if (groups.Count > 0 && validUser)
        {
            if (summary.Length > 0) summary.Append(Tr("；", "; "));
            summary.Append(Tr($"把当前用户加入 {string.Join("、", groups)} 组（重新登录后生效）",
                $"add the current user to the {string.Join(", ", groups)} group{(groups.Count == 1 ? "" : "s")} (takes effect after you log in again)"));
        }

        IReadOnlyList<string> command = steps.Count == 0 ? [] : ["pkexec", "sh", "-c", string.Join(" && ", steps)];
        return new InstallPlan(packages, command, NeedsAdmin: command.Count > 0, summary.ToString(), manual);
    }

    /// <summary>macOS 安装计划：只支持 Homebrew（<paramref name="brewPath"/> 为 null 时没有 Homebrew，不能自动安装）。</summary>
    public static InstallPlan PlanMac(IEnumerable<SystemDependency> missing, string? brewPath)
    {
        var deps = missing.Distinct().ToList();
        var manual = new List<string>();
        var packages = new List<string>();
        foreach (var dep in deps)
        {
            if (dep == SystemDependency.Ffmpeg) packages.Add("ffmpeg");
            else manual.Add(Tr($"{DisplayName(dep)}：macOS 不需要安装。", $"{DisplayName(dep)}: not needed on macOS."));
        }
        if (packages.Count > 0 && brewPath is null)
        {
            manual.Add(Tr("未找到 Homebrew：请先按 https://brew.sh 的说明安装 Homebrew，再回到这里一键安装 ffmpeg（或执行 brew install ffmpeg）。",
                "Homebrew not found. Install Homebrew as described at https://brew.sh, then come back here to install ffmpeg in one click (or run brew install ffmpeg)."));
            return new InstallPlan(packages, [], false, string.Empty, manual);
        }
        IReadOnlyList<string> command = packages.Count == 0 ? [] : [brewPath!, "install", .. packages];
        return new InstallPlan(packages, command, false, packages.Count == 0 ? string.Empty : Tr($"用 Homebrew 安装 {string.Join("、", packages)}", $"Install {string.Join(", ", packages)} with Homebrew"), manual);
    }

    /// <summary>用户名 / 组名只允许常见的安全字符（用于拼进 shell 命令）。</summary>
    public static bool IsSafeName(string name) =>
        name.Length is > 0 and <= 32 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') && !name.StartsWith('-');
}

/// <summary>执行安装计划（Linux 经 pkexec 授权一次；macOS 经 Homebrew）。</summary>
public static class SystemDependencyInstaller
{
    private static readonly string[] SearchDirs = ["/usr/local/sbin", "/usr/local/bin", "/usr/sbin", "/usr/bin", "/sbin", "/bin", "/opt/homebrew/bin"];

    /// <summary>在 PATH 与常用目录中查找可执行文件（GUI 程序可能不继承 shell 的 PATH，所以额外查常用目录）。</summary>
    public static string? FindExecutable(string name)
    {
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(d => d.StartsWith('/'));
        foreach (var dir in pathDirs.Concat(SearchDirs))
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>本机的包管理器（按 apt、dnf、zypper、pacman 的顺序找第一个存在的）。</summary>
    public static LinuxPackageManager DetectLinuxPackageManager(Func<string, string?>? find = null)
    {
        find ??= FindExecutable;
        if (find("apt-get") is not null) return LinuxPackageManager.Apt;
        if (find("dnf") is not null) return LinuxPackageManager.Dnf;
        if (find("zypper") is not null) return LinuxPackageManager.Zypper;
        if (find("pacman") is not null) return LinuxPackageManager.Pacman;
        return LinuxPackageManager.None;
    }

    public static string? FindBrew() =>
        new[] { "/opt/homebrew/bin/brew", "/usr/local/bin/brew" }.FirstOrDefault(File.Exists);

    /// <summary>当前平台的安装计划；Windows 上返回空计划。</summary>
    public static InstallPlan PlanForCurrentPlatform(IEnumerable<SystemDependency> missing, IReadOnlyCollection<string>? addToGroups = null)
    {
        if (OperatingSystem.IsLinux())
        {
            return SystemDependencyPlanner.PlanLinux(missing, DetectLinuxPackageManager(), addToGroups ?? [], Environment.UserName);
        }
        if (OperatingSystem.IsMacOS())
        {
            return SystemDependencyPlanner.PlanMac(missing, FindBrew());
        }
        return new InstallPlan([], [], false, string.Empty, []);
    }

    /// <summary>
    /// 执行计划（安装可能需要几分钟）。<paramref name="onOutput"/> 收到命令输出的每一行（可用于显示进度）。
    /// Linux 没有 pkexec 时不执行并说明原因；用户在授权窗口取消时返回失败。
    /// </summary>
    public static async Task<InstallResult> RunAsync(InstallPlan plan, Action<string>? onOutput = null, CancellationToken ct = default)
    {
        if (!plan.CanRun)
        {
            return new InstallResult(false, plan.Manual.Count > 0 ? string.Join("\n", plan.Manual) : Tr("没有需要自动安装的组件。", "Nothing needs to be installed automatically."));
        }
        var exe = plan.Command[0];
        if (exe == "pkexec")
        {
            exe = FindExecutable("pkexec") ?? string.Empty;
            if (exe.Length == 0)
            {
                return new InstallResult(false, Tr("未找到 pkexec（polkit），无法自动安装。请在终端用 sudo 安装：", "pkexec (polkit) not found, so automatic install isn't possible. Install with sudo in a terminal: ") + string.Join(" ", plan.Packages));
            }
        }

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        foreach (var a in plan.Command.Skip(1)) psi.ArgumentList.Add(a);
        // Homebrew 不要自动更新全部软件、不要询问
        psi.Environment["HOMEBREW_NO_AUTO_UPDATE"] = "1";
        psi.Environment["HOMEBREW_NO_INSTALL_CLEANUP"] = "1";
        psi.Environment["NONINTERACTIVE"] = "1";

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return new InstallResult(false, Tr("无法启动安装程序。", "Can't start the installer."));
            proc.StandardInput.Close();
            var tail = new Queue<string>();
            void Line(string? l)
            {
                if (string.IsNullOrWhiteSpace(l)) return;
                lock (tail)
                {
                    tail.Enqueue(l);
                    while (tail.Count > 8) tail.Dequeue();
                }
                onOutput?.Invoke(l);
            }
            proc.OutputDataReceived += (_, e) => Line(e.Data);
            proc.ErrorDataReceived += (_, e) => Line(e.Data);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            try
            {
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* 已退出或无权结束（pkexec 下的 root 进程） */ }
                throw;
            }

            // pkexec：126 = 用户取消授权，127 = 未授权
            if (exe.EndsWith("pkexec", StringComparison.Ordinal) && proc.ExitCode is 126 or 127)
            {
                return new InstallResult(false, Tr("已取消授权，没有安装。", "Authorization was canceled. Nothing was installed."));
            }
            if (proc.ExitCode != 0)
            {
                string detail;
                lock (tail) detail = string.Join("\n", tail);
                return new InstallResult(false, Tr($"安装失败（退出码 {proc.ExitCode}）：\n{detail}", $"Install failed (exit code {proc.ExitCode}):\n{detail}"));
            }
            bool relogin = plan.Summary.Contains("重新登录", StringComparison.Ordinal) || plan.Summary.Contains("log in again", StringComparison.Ordinal);
            string done = Tr("安装完成。", "Installed.") + (relogin ? Tr("加入用户组需要注销并重新登录后生效。", " Joining the user group takes effect after you log out and log in again.") : string.Empty);
            return new InstallResult(true, plan.Manual.Count > 0 ? done + Tr("\n另外：", "\nAlso: ") + string.Join("\n", plan.Manual) : done);
        }
        catch (OperationCanceledException)
        {
            return new InstallResult(false, Tr("安装已取消。", "Install canceled."));
        }
        catch (Exception ex)
        {
            return new InstallResult(false, Tr($"无法运行安装程序：{ex.Message}", $"Can't run the installer: {ex.Message}"));
        }
    }
}
