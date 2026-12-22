namespace EasyTierExt.PluginKit;

/// <summary>执行可以失败的后台操作（通常是发给宿主的界面更新：宿主已断开或正在退出时忽略错误）。</summary>
public static class Quietly
{
    public static async Task RunAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        try { await action().ConfigureAwait(false); } catch { /* 宿主已断开或正在退出 */ }
    }

    /// <summary>不等待地执行 <paramref name="action"/>，异常同样忽略。</summary>
    public static void Fire(Func<Task> action) => _ = RunAsync(action);
}
