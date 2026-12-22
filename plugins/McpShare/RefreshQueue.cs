namespace McpShare;

/// <summary>同一时间只执行一轮目录读取。并发请求合并为下一轮，全量优先。</summary>
internal sealed class RefreshQueue
{
    private readonly object _gate = new();
    private bool _running;
    private bool? _pending;

    public async Task RunAsync(bool onlyChanged, Func<bool, Task> refresh)
    {
        lock (_gate)
        {
            if (_running)
            {
                _pending = (_pending ?? true) && onlyChanged;
                return;
            }
            _running = true;
        }

        Exception? failure = null;
        while (true)
        {
            try { await refresh(onlyChanged); }
            catch (Exception ex) { failure ??= ex; }
            lock (_gate)
            {
                if (_pending is not { } next)
                {
                    _running = false;
                    break;
                }
                onlyChanged = next;
                _pending = null;
            }
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }
}
