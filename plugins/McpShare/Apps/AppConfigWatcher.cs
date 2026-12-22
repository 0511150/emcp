namespace McpShare.Apps;

/// <summary>监视各应用配置文件的变化（含原子写入产生的重命名），按应用去抖后回调。</summary>
public sealed class AppConfigWatcher : IDisposable
{
    private sealed class Slot(string id, string dir, string file)
    {
        public string Id { get; } = id;
        public string Dir { get; } = dir;
        public string File { get; } = file;
        public FileSystemWatcher? Watcher { get; set; }
        public Timer? Debounce { get; set; }
    }

    private readonly Action<string> _changed;
    private readonly TimeSpan _debounce;
    private readonly List<Slot> _slots = [];
    private readonly Timer _recheck;
    private readonly object _gate = new();
    private bool _disposed;

    public AppConfigWatcher(IEnumerable<IAppAdapter> adapters, Action<string> changed, TimeSpan? debounce = null)
    {
        _changed = changed;
        _debounce = debounce ?? TimeSpan.FromMilliseconds(400);
        foreach (var a in adapters)
        {
            var dir = Path.GetDirectoryName(a.ConfigPath);
            if (!string.IsNullOrEmpty(dir)) _slots.Add(new Slot(a.Id, dir, Path.GetFileName(a.ConfigPath)));
        }
        _recheck = new Timer(_ => Arm(), null, Timeout.Infinite, Timeout.Infinite);
        Arm();
        _recheck.Change(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    /// <summary>为目录已存在而尚未监视的应用建立监视。</summary>
    private void Arm()
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var slot in _slots)
            {
                if (slot.Watcher != null || !Directory.Exists(slot.Dir)) continue;
                try
                {
                    var w = new FileSystemWatcher(slot.Dir, slot.File)
                    {
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                        IncludeSubdirectories = false
                    };
                    w.Changed += (_, _) => Trigger(slot);
                    w.Created += (_, _) => Trigger(slot);
                    w.Deleted += (_, _) => Trigger(slot);
                    w.Renamed += (_, e) =>
                    {
                        if (string.Equals(e.Name, slot.File, StringComparison.OrdinalIgnoreCase) || string.Equals(e.OldName, slot.File, StringComparison.OrdinalIgnoreCase)) Trigger(slot);
                    };
                    w.Error += (_, _) => Disarm(slot, w);
                    w.EnableRaisingEvents = true;
                    slot.Watcher = w;
                }
                catch (Exception) { /* 无法监视（权限、句柄不足等）：下次再试 */ }
            }
        }
    }

    private void Disarm(Slot slot, FileSystemWatcher w)
    {
        lock (_gate)
        {
            if (slot.Watcher != w) return;
            slot.Watcher = null;
        }
        try { w.Dispose(); } catch (Exception) { }
    }

    private void Trigger(Slot slot)
    {
        lock (_gate)
        {
            if (_disposed) return;
            slot.Debounce ??= new Timer(_ => Fire(slot), null, Timeout.Infinite, Timeout.Infinite);
            slot.Debounce.Change(_debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void Fire(Slot slot)
    {
        if (_disposed) return;
        try { _changed(slot.Id); } catch (Exception) { /* 回调的错误不应影响监视 */ }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _recheck.Dispose();
            foreach (var s in _slots)
            {
                try { s.Watcher?.Dispose(); } catch (Exception) { }
                s.Debounce?.Dispose();
                s.Watcher = null;
            }
        }
    }
}
