using System.Text.RegularExpressions;
using McpShare.Mcp;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Cli;

/// <summary>本机检测到的命令行工具。</summary>
public sealed record CliInfo(string Name, string DisplayName, string Path, string Version, string Description, bool Custom);

/// <summary>
/// 设备级命令行工具：内置常见工具清单，按 PATH 与已知安装目录查找，运行版本参数取版本号；另加用户自定义的可执行文件。
/// </summary>
public static partial class CliCatalog
{
    /// <summary>内置清单：名称、显示名、可执行文件名、版本参数、说明。</summary>
    public sealed record KnownCli(string Name, string DisplayName, string[] Executables, string[] VersionArgs, string Description);

    public static IReadOnlyList<KnownCli> Known =>
    [
        new("cf", "Cloudflare CLI", ["cf"], ["--version"], Tr("Cloudflare 官方命令行（cf）：DNS、Zones、Workers、D1、KV、R2 等", "Official Cloudflare CLI (cf): DNS, Zones, Workers, D1, KV, R2 and more")),
        new("wrangler", "Wrangler", ["wrangler"], ["--version"], Tr("Cloudflare Workers 开发与部署工具", "Cloudflare Workers development and deployment tool")),
        new("gh", "GitHub CLI", ["gh"], ["--version"], Tr("GitHub 命令行：仓库、PR、Issue、Actions", "GitHub CLI: repos, PRs, issues, Actions")),
        new("git", "Git", ["git"], ["--version"], Tr("Git 版本控制", "Git version control")),
        new("docker", "Docker", ["docker"], ["--version"], Tr("Docker 容器", "Docker containers")),
        new("kubectl", "kubectl", ["kubectl"], ["version", "--client"], Tr("Kubernetes 命令行", "Kubernetes CLI")),
        new("az", "Azure CLI", ["az"], ["version"], Tr("Azure 命令行", "Azure CLI")),
        new("aws", "AWS CLI", ["aws"], ["--version"], Tr("AWS 命令行", "AWS CLI")),
        new("gcloud", "Google Cloud CLI", ["gcloud"], ["--version"], Tr("Google Cloud 命令行", "Google Cloud CLI")),
        new("terraform", "Terraform", ["terraform"], ["version"], Tr("基础设施即代码", "Infrastructure as code")),
        new("node", "Node.js", ["node"], ["--version"], Tr("Node.js 运行时", "Node.js runtime")),
        new("python", "Python", ["python3", "python"], ["--version"], Tr("Python 解释器", "Python interpreter")),
        new("dotnet", ".NET CLI", ["dotnet"], ["--version"], Tr(".NET SDK 命令行", ".NET SDK CLI")),
        new("ffmpeg", "FFmpeg", ["ffmpeg"], ["-version"], Tr("音视频处理", "Audio and video processing")),
        new("unity-hub", "Unity Hub", [], [], Tr("Unity Hub 命令行（--headless：安装编辑器、模块，列出项目）", "Unity Hub CLI (--headless: install editors and modules, list projects)")),
        new("unity", "Unity Editor", [], [], Tr("Unity 编辑器命令行（-batchmode -quit -projectPath … -executeMethod …）", "Unity Editor command line (-batchmode -quit -projectPath … -executeMethod …)"))
    ];

    /// <summary>检测全部工具（每个版本命令最多等 8 秒，并行执行）。</summary>
    public static async Task<List<CliInfo>> DetectAsync(IEnumerable<string> customPaths, CancellationToken ct)
    {
        var tasks = new List<Task<CliInfo?>>();
        foreach (var k in Known)
        {
            if (k.Name == "unity")
            {
                foreach (var (editor, version) in FindUnityEditors())
                {
                    tasks.Add(Task.FromResult<CliInfo?>(new CliInfo("unity-" + SafeName(version), $"Unity {version}", editor, version, k.Description, false)));
                }
                continue;
            }
            if (k.Name == "unity-hub")
            {
                if (FindUnityHub() is { } hub) tasks.Add(Task.FromResult<CliInfo?>(new CliInfo(k.Name, k.DisplayName, hub, string.Empty, k.Description, false)));
                continue;
            }
            var path = k.Executables.Select(e => ProcessLauncher.Resolve(e)).FirstOrDefault(p => p is not null);
            if (path is null) continue;
            if (OperatingSystem.IsWindows() && path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) && k.Name == "python")
            {
                continue; // 应用商店的 python 占位程序
            }
            tasks.Add(ProbeAsync(k.Name, k.DisplayName, path, k.VersionArgs, k.Description, false, ct));
        }
        foreach (var custom in customPaths.Distinct())
        {
            var path = ProcessLauncher.Resolve(custom) ?? custom;
            var name = SafeName(System.IO.Path.GetFileNameWithoutExtension(path));
            tasks.Add(ProbeAsync(name, name, path, ["--version"], Tr("自定义命令行工具", "Custom command-line tool"), true, ct));
        }
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.OfType<CliInfo>().GroupBy(c => c.Name).Select(g => g.First()).ToList();
    }

    private static async Task<CliInfo?> ProbeAsync(string name, string display, string path, string[] versionArgs, string description, bool custom, CancellationToken ct)
    {
        if (!File.Exists(path)) return custom ? new CliInfo(name, display, path, Tr("找不到文件", "File not found"), description, true) : null;
        string version = string.Empty;
        if (versionArgs.Length > 0)
        {
            try
            {
                var r = await CliRunner.RunAsync(path, versionArgs, null, null, TimeSpan.FromSeconds(8), null, ct).ConfigureAwait(false);
                version = ExtractVersion(r.Stdout.Length > 0 ? r.Stdout : r.Stderr);
            }
            catch
            {
            }
        }
        return new CliInfo(name, display, path, version, description, custom);
    }

    /// <summary>从版本输出中取第一个版本号（如 <c>wrangler 3.80.0</c> → 3.80.0）；没有时取第一行（截断）。</summary>
    public static string ExtractVersion(string output)
    {
        var m = VersionRegex().Match(output);
        if (m.Success) return m.Value.TrimStart('v');
        var first = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? string.Empty;
        return first.Length > 40 ? first[..40] : first;
    }

    [GeneratedRegex(@"v?\d+\.\d+(\.\d+)?([.\-+][0-9A-Za-z.\-]+)?")]
    private static partial Regex VersionRegex();

    public static string SafeName(string name)
    {
        var id = Model.ServiceIds.FromName(name);
        return id.Length == 0 ? "cli" : id;
    }

    /// <summary>Unity Hub 安装的编辑器（版本号来自目录名）。</summary>
    public static IEnumerable<(string Path, string Version)> FindUnityEditors()
    {
        var roots = new List<string>();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            foreach (var pf in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            {
                if (pf.Length > 0) roots.Add(System.IO.Path.Combine(pf, "Unity", "Hub", "Editor"));
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            roots.Add("/Applications/Unity/Hub/Editor");
        }
        else
        {
            roots.Add(System.IO.Path.Combine(home, "Unity", "Hub", "Editor"));
        }
        foreach (var root in roots.Where(Directory.Exists))
        {
            IEnumerable<string> dirs;
            try { dirs = Directory.GetDirectories(root); } catch { continue; }
            foreach (var dir in dirs.OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
            {
                string exe = OperatingSystem.IsWindows() ? System.IO.Path.Combine(dir, "Editor", "Unity.exe")
                    : OperatingSystem.IsMacOS() ? System.IO.Path.Combine(dir, "Unity.app", "Contents", "MacOS", "Unity")
                    : System.IO.Path.Combine(dir, "Editor", "Unity");
                if (File.Exists(exe)) yield return (exe, System.IO.Path.GetFileName(dir));
            }
        }
    }

    public static string? FindUnityHub()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? [System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Unity Hub", "Unity Hub.exe")]
            : OperatingSystem.IsMacOS()
                ? ["/Applications/Unity Hub.app/Contents/MacOS/Unity Hub"]
                : ["/usr/bin/unityhub", "/opt/unityhub/unityhub"];
        return candidates.FirstOrDefault(File.Exists);
    }
}
