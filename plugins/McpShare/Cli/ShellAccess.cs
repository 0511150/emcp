using System.Text.Json.Nodes;
using McpShare.Mcp;
using static EasyTierExt.Contracts.Localization.Lang;

namespace McpShare.Cli;

/// <summary>
/// 特殊项“Full Shell Access For CLI”：把本机的 shell 作为一个 MCP 工具 <c>shell</c> 共享（默认不开启）。
/// Windows 用 PowerShell（优先 pwsh），Linux / macOS 用 bash（没有时 sh）。可选管理员权限：
/// Linux / macOS 经 <c>sudo -n</c>（需要免密 sudo），Windows 经 UAC 确认后启动的管理员助手进程（<see cref="ElevatedShell"/>）。
/// </summary>
public static class ShellAccess
{
    public const string ServiceId = "shell";
    public const string DisplayName = "Full Shell Access";

    /// <summary>服务名与写进应用的条目名的来源（1.8.1 前的显示名）：保持不变，已写入各应用的条目和其他设备上的条目名不受改名影响。</summary>
    public const string EntryBaseName = "Full Shell Access For CLI";
    public const string ToolName = "shell";

    /// <summary>本机使用的 shell：可执行文件、命令前的固定参数与名称。</summary>
    public static (string Path, string[] Prefix, string Name) Resolve()
    {
        if (OperatingSystem.IsWindows())
        {
            if (ProcessLauncher.Resolve("pwsh") is { } pwsh) return (pwsh, ["-NoProfile", "-NonInteractive", "-Command"], "PowerShell 7");
            var ps = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            return (ps, ["-NoProfile", "-NonInteractive", "-Command"], "Windows PowerShell");
        }
        // 登录 shell（-l）读取用户的 PATH 等设置，与在终端里执行一致
        if (File.Exists("/bin/bash")) return ("/bin/bash", ["-lc"], "bash");
        return ("/bin/sh", ["-c"], "sh");
    }

    /// <summary>本进程已有管理员权限（root / 已提升）。</summary>
    public static bool IsPrivileged => Environment.IsPrivilegedProcess;

    public static string OsName => OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";

    public static JsonArray ToolDefinitions(CliTarget t)
    {
        var (_, _, shellName) = Resolve();
        string privilege = t.Admin ? Tr("管理员权限", "admin rights") : Tr("当前用户权限", "current user rights");
        return
        [
            new JsonObject
            {
                ["name"] = ToolName,
                ["title"] = Tr($"{t.DeviceName} 的 shell", $"Shell on {t.DeviceName}"),
                ["description"] = Tr($"在远端设备 {t.DeviceName}（{OsName}）上用 {shellName} 执行一条命令（{privilege}），支持管道、重定向与多条命令。" +
                                  (OperatingSystem.IsWindows() ? "使用 PowerShell 语法。" : "使用 bash 语法。") +
                                  "不能交互输入（需要输入的命令会等到超时）。返回退出码、标准输出与标准错误。",
                                  $"Runs one command with {shellName} on remote device {t.DeviceName} ({OsName}, {privilege}); pipes, redirection and multiple commands are supported. " +
                                  (OperatingSystem.IsWindows() ? "Use PowerShell syntax. " : "Use bash syntax. ") +
                                  "Interactive input is not possible (commands that wait for input run until the timeout). Returns the exit code, standard output and standard error."),
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["command"] = new JsonObject { ["type"] = "string", ["description"] = Tr("要执行的命令", "The command to run") },
                        ["cwd"] = new JsonObject { ["type"] = "string", ["description"] = Tr("工作目录（远端设备上的路径，可选，默认用户主目录）", "Working directory (a path on the remote device, optional, defaults to the user's home directory)") },
                        ["stdin"] = new JsonObject { ["type"] = "string", ["description"] = Tr("写入标准输入的文本（可选）", "Text to write to standard input (optional)") },
                        ["timeout_sec"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["description"] = Tr($"超时秒数（默认 {CliBackend.DefaultTimeoutSec}，0 表示不限时长直至退出）", $"Timeout in seconds (default {CliBackend.DefaultTimeoutSec}; 0 means no timeout)") }
                    },
                    ["required"] = new JsonArray("command")
                },
                ["annotations"] = new JsonObject { ["destructiveHint"] = true, ["openWorldHint"] = true }
            }
        ];
    }

    /// <summary>执行一条 shell 命令；管理员权限按平台提升（见类说明）。</summary>
    public static async Task<CliResult> RunAsync(bool admin, string command, string? cwd, string? stdin, TimeSpan timeout, ElevatedShell? elevated, CancellationToken ct)
    {
        var (path, prefix, _) = Resolve();
        var args = new List<string>(prefix) { command };
        cwd ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!admin || IsPrivileged) return await CliRunner.RunAsync(path, args, cwd, stdin, timeout, null, ct).ConfigureAwait(false);
        if (!OperatingSystem.IsWindows())
        {
            // -n：需要密码时直接失败（不会卡住等输入）
            return await CliRunner.RunAsync("sudo", ["-n", path, .. args], cwd, stdin, timeout, null, ct).ConfigureAwait(false);
        }
        if (elevated is not { Running: true })
        {
            return new CliResult(-1, string.Empty, Tr("管理员 shell 没有运行：请在共享设备上的 MCP 共享里点“启动管理员 shell”，并在系统提示（UAC）中确认。",
                "The admin shell isn't running. On the sharing device, click \"Start admin shell\" in MCP Share and confirm the system prompt (UAC)."), false, false, 0);
        }
        return await elevated.RunAsync(path, args, cwd, stdin, timeout, ct).ConfigureAwait(false);
    }
}
