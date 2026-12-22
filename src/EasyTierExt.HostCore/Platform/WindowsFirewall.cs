using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace EasyTierExt.HostCore.Platform;

/// <summary>
/// Windows 防火墙放行：easytier-core 与各插件第一次在网络上监听时，Windows 会弹出“允许访问”的防火墙提示，
/// 点“允许”还要管理员授权（每个新程序一次，看起来像每个插件都要 UAC）。主程序已以管理员运行，
/// 所以在启动这些程序之前由主程序直接添加入站放行规则（组“EasyTier with Extension”，所有网络类型），
/// 并删除之前点“取消”时系统为该程序自动添加的入站阻止规则。
/// 已处理过的程序路径记在数据目录 <c>config/firewall.json</c>，之后启动不再重复执行。
/// </summary>
public sealed class WindowsFirewall
{
    public const string RuleGroup = "EasyTier with Extension";

    private readonly string _stateFile;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Func<string, CancellationToken, Task<bool>> _runScript;
    private readonly Func<bool> _canModify;
    private HashSet<string>? _done;

    /// <param name="runScript">执行 PowerShell 脚本，返回是否成功（测试时替换）。</param>
    /// <param name="canModify">能否修改防火墙（默认：Windows 且以管理员运行；测试时替换）。</param>
    public WindowsFirewall(string appDataRoot, Func<string, CancellationToken, Task<bool>>? runScript = null, Func<bool>? canModify = null)
    {
        _stateFile = Path.Combine(appDataRoot, "config", "firewall.json");
        _runScript = runScript ?? RunPowerShellAsync;
        _canModify = canModify ?? (() => OperatingSystem.IsWindows() && IsElevated());
    }

    /// <summary>规则名：“EasyTier with Extension - 显示名”。</summary>
    public static string RuleName(string displayName) => $"{RuleGroup} - {displayName}";

    /// <summary>
    /// 确保这些程序已放行（没处理过的才执行，一次 PowerShell 处理全部）。失败不抛异常：最坏情况是仍会看到系统的防火墙提示。
    /// 只在 Windows 且以管理员运行时生效。
    /// </summary>
    public async Task EnsureAllowedAsync(IEnumerable<(string ProgramPath, string DisplayName)> programs, CancellationToken ct = default)
    {
        if (!_canModify()) return;
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _done ??= LoadState();
            var pending = programs
                .Where(p => !string.IsNullOrWhiteSpace(p.ProgramPath) && File.Exists(p.ProgramPath))
                .Select(p => (Path: Path.GetFullPath(p.ProgramPath), p.DisplayName))
                .Where(p => !_done.Contains(p.Path))
                .DistinctBy(p => p.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (pending.Count == 0) return;

            if (await _runScript(BuildScript(pending), ct).ConfigureAwait(false))
            {
                foreach (var p in pending) _done.Add(p.Path);
                SaveState(_done);
            }
        }
        catch
        {
            // 放行失败不影响启动
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// 生成 PowerShell 脚本（纯函数）：对每个程序删除它的入站阻止规则与同名旧规则，再添加放行规则。
    /// 路径与名称只作为单引号字符串字面量写入（单引号加倍转义）。
    /// </summary>
    public static string BuildScript(IEnumerable<(string Path, string DisplayName)> programs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine("$ok = $true");
        foreach (var (path, name) in programs)
        {
            string p = Quote(path);
            string n = Quote(RuleName(string.IsNullOrWhiteSpace(name) ? System.IO.Path.GetFileNameWithoutExtension(path) : name.Trim()));
            sb.AppendLine($"$p = {p}; $n = {n}");
            // 之前在系统提示里点“取消”留下的阻止规则（入站，按程序路径匹配）
            sb.AppendLine("Get-NetFirewallApplicationFilter -Program $p | Get-NetFirewallRule | Where-Object { $_.Direction -eq 'Inbound' -and $_.Action -eq 'Block' } | Remove-NetFirewallRule");
            sb.AppendLine("Get-NetFirewallRule -DisplayName $n | Remove-NetFirewallRule");
            sb.AppendLine($"New-NetFirewallRule -DisplayName $n -Group {Quote(RuleGroup)} -Direction Inbound -Action Allow -Program $p -Profile Any -Enabled True | Out-Null");
            sb.AppendLine("if (-not (Get-NetFirewallRule -DisplayName $n)) { $ok = $false }");
        }
        sb.AppendLine("if ($ok) { exit 0 } else { exit 1 }");
        return sb.ToString();
    }

    private static string Quote(string s) => "'" + s.Replace("'", "''") + "'";

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsElevated()
    {
        try
        {
            return Configuration.ElevatedLaunchService.IsElevated();
        }
        catch
        {
            return false;
        }
    }

    private HashSet<string> LoadState()
    {
        try
        {
            if (File.Exists(_stateFile) && JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_stateFile)) is { } list)
            {
                return new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch
        {
        }
        return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private void SaveState(HashSet<string> done)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_stateFile)!);
            File.WriteAllText(_stateFile, JsonSerializer.Serialize(done.Order(StringComparer.OrdinalIgnoreCase).ToList()));
        }
        catch
        {
        }
    }

    private static async Task<bool> RunPowerShellAsync(string script, CancellationToken ct)
    {
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var psi = new ProcessStartInfo(File.Exists(exe) ? exe : "powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
        {
            psi.ArgumentList.Add(a);
        }
        using var proc = Process.Start(psi);
        if (proc is null) return false;
        _ = proc.StandardOutput.ReadToEndAsync(ct);
        _ = proc.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(true); } catch { }
            return false;
        }
        return proc.ExitCode == 0;
    }
}
