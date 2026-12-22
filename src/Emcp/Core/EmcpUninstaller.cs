namespace Emcp.Core;

public sealed record UninstallResult(
    bool Ok,
    string? RemovedBinaryPath,
    string? RemovedDataDirectory,
    string Message);

/// <summary>
/// Safely uninstalls emcp without affecting existing EasyTier services or binaries.
/// Separates the program binary from user data (~/.emcp) and preserves user data by default.
/// </summary>
public static class EmcpUninstaller
{
    public static string? ResolveExecutablePath()
    {
        var procPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(procPath)) return null;
        var name = Path.GetFileNameWithoutExtension(procPath);
        if (string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase))
            return null;
        return procPath;
    }

    public static string ResolveDefaultDataDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".emcp");

    public static UninstallResult Uninstall(
        string? binaryPath,
        string dataDirectory,
        bool purgeData)
    {
        string? removedBinary = null;
        string? removedData = null;

        try
        {
            if (!string.IsNullOrWhiteSpace(binaryPath) && File.Exists(binaryPath))
            {
                File.Delete(binaryPath);
                removedBinary = binaryPath;
            }

            if (purgeData && !string.IsNullOrWhiteSpace(dataDirectory) && Directory.Exists(dataDirectory))
            {
                Directory.Delete(dataDirectory, recursive: true);
                removedData = dataDirectory;
            }

            if (removedBinary is null && removedData is null)
            {
                return new UninstallResult(
                    false,
                    null,
                    null,
                    EmcpLang.T(
                        "No installed emcp binary found to remove (running from source or already removed).",
                        "未找到可删除的 emcp 可执行文件（当前可能为源码运行模式或已卸载）。"));
            }

            var msg = purgeData
                ? EmcpLang.T(
                    $"Uninstalled emcp binary ({removedBinary ?? "none"}) and removed user data ({removedData ?? dataDirectory}). Existing EasyTier services were not modified.",
                    $"已卸载 emcp 程序（{removedBinary ?? "无"}）并清理用户数据（{removedData ?? dataDirectory}）。现有 EasyTier 服务未受影响。")
                : EmcpLang.T(
                    $"Uninstalled emcp binary ({removedBinary}). User data preserved at {dataDirectory}. Existing EasyTier services were not modified.",
                    $"已卸载 emcp 程序（{removedBinary}），用户配置与数据已保留在 {dataDirectory}。现有 EasyTier 服务未受影响。");

            return new UninstallResult(true, removedBinary, removedData, msg);
        }
        catch (Exception ex)
        {
            return new UninstallResult(
                false,
                removedBinary,
                removedData,
                EmcpLang.T($"Uninstall failed: {ex.Message}", $"卸载失败：{ex.Message}"));
        }
    }
}
