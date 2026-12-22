using System.Text;

namespace EasyTierExt.HostCore.Core;

/// <summary>
/// 持续读取核心日志文件新增的行（类似 <c>tail -F</c>）：
/// <list type="bullet">
/// <item>打开的文件句柄一直保留（共享读写删除），文件被改名后仍读完旧文件；路径上出现另一个文件（连续两次长度对不上且旧文件不再增长）时改读新文件。</item>
/// <item>文件变短（被截断）时从头读。</item>
/// <item>按 UTF-8 逐行解码，去掉行尾 \r，跳过空行；不完整的最后一行等到换行（或 <see cref="StopAsync"/> 收尾）时再输出。</item>
/// </list>
/// 回调串行执行（在调用 <see cref="Poll"/> 的线程上，后台轮询时在线程池上）。
/// </summary>
public sealed class CoreLogTail : IAsyncDisposable
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(300);
    private const int MaxPendingBytes = 64 * 1024;
    private const int ReadChunk = 64 * 1024;

    private readonly string _path;
    private readonly Action<string> _onLine;
    private readonly TimeSpan _interval;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly List<byte> _pending = [];
    private FileStream? _stream;
    private long _position;
    private bool _startAtEnd;
    private int _mismatchPolls;
    private long _lengthAtMismatch = -1;
    private Task? _loop;
    private bool _stopped;

    /// <param name="startAtEnd">为 true 时第一次打开文件后从末尾开始（接管已运行的核心）；否则从头读。</param>
    public CoreLogTail(string path, Action<string> onLine, bool startAtEnd = false, TimeSpan? interval = null)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        _onLine = onLine ?? throw new ArgumentNullException(nameof(onLine));
        _startAtEnd = startAtEnd;
        _interval = interval ?? DefaultInterval;
    }

    public string Path => _path;

    /// <summary>开始后台轮询。</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_loop is not null || _stopped)
            {
                return;
            }
            _loop = Task.Run(LoopAsync);
        }
    }

    /// <summary>读取目前已写入的新内容并回调完整的行。</summary>
    public void Poll()
    {
        lock (_lock)
        {
            if (_stopped)
            {
                return;
            }
            PollLocked();
        }
    }

    /// <summary>停止轮询；<paramref name="drain"/> 为 true 时先读完已写入的内容（包括没有换行结尾的最后一行）。之后不再回调。</summary>
    public async Task StopAsync(bool drain)
    {
        _cts.Cancel();
        var loop = _loop;
        if (loop is not null)
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        lock (_lock)
        {
            if (_stopped)
            {
                return;
            }
            if (drain)
            {
                PollLocked();
                FlushPartialLocked();
            }
            _stopped = true;
            _stream?.Dispose();
            _stream = null;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync(drain: false).ConfigureAwait(false);

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            Poll();
            try
            {
                await Task.Delay(_interval, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void PollLocked()
    {
        try
        {
            if (_stream is null && !TryOpen())
            {
                return;
            }
            bool grew = ReadAvailable();
            CheckReplaced(grew);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // 读取失败：下次重新打开
            _stream?.Dispose();
            _stream = null;
        }
    }

    private bool TryOpen()
    {
        try
        {
            _stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        _position = _startAtEnd ? _stream.Length : 0;
        _startAtEnd = false;
        _mismatchPolls = 0;
        _lengthAtMismatch = -1;
        return true;
    }

    /// <summary>读取新增内容；返回文件是否有新内容。</summary>
    private bool ReadAvailable()
    {
        var stream = _stream!;
        long length = stream.Length;
        if (length < _position)
        {
            // 被截断：从头读，丢弃不完整的行
            _position = 0;
            _pending.Clear();
        }
        if (length == _position)
        {
            return false;
        }
        stream.Seek(_position, SeekOrigin.Begin);
        var buffer = new byte[ReadChunk];
        while (_position < length)
        {
            int n = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, length - _position));
            if (n <= 0)
            {
                break;
            }
            _position += n;
            Append(buffer.AsSpan(0, n));
        }
        return true;
    }

    /// <summary>
    /// 路径上是否已换成另一个文件（日志轮换：旧文件改名为 .1 后新建）。没有 inode 可比，按长度判断：
    /// 旧句柄不再增长、而路径上的文件长度连续两次与它不同（或路径上的文件变短）时，认为换了文件。
    /// </summary>
    private void CheckReplaced(bool grew)
    {
        long current;
        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists)
            {
                // 已被改名或删除：继续读旧句柄，等新文件出现
                _mismatchPolls = 0;
                return;
            }
            current = info.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        long ours = _stream!.Length;
        if (current == ours || grew)
        {
            _mismatchPolls = 0;
            _lengthAtMismatch = -1;
            return;
        }
        if (_lengthAtMismatch != ours)
        {
            _lengthAtMismatch = ours;
            _mismatchPolls = 1;
            return;
        }
        if (++_mismatchPolls < 2)
        {
            return;
        }
        // 读完旧文件，改读新文件（从头读）
        FlushPartialLocked();
        _stream.Dispose();
        _stream = null;
        _startAtEnd = false;
        if (TryOpen())
        {
            ReadAvailable();
        }
    }

    private void Append(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            if (b == (byte)'\n')
            {
                EmitPending();
                continue;
            }
            _pending.Add(b);
            if (_pending.Count >= MaxPendingBytes)
            {
                EmitPending();
            }
        }
    }

    private void FlushPartialLocked()
    {
        if (_pending.Count > 0)
        {
            EmitPending();
        }
    }

    private void EmitPending()
    {
        var line = Encoding.UTF8.GetString(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_pending)).TrimEnd('\r');
        _pending.Clear();
        if (line.Length == 0)
        {
            return;
        }
        try
        {
            _onLine(line);
        }
        catch
        {
        }
    }

    /// <summary>
    /// 读取文件最后 <paramref name="maxLines"/> 行（最多读末尾 <paramref name="maxBytes"/> 字节，丢弃开头不完整的一行与空行）。
    /// 文件不存在或读取失败时返回空列表。
    /// </summary>
    public static IReadOnlyList<string> ReadLastLines(string path, int maxLines, int maxBytes = 128 * 1024)
    {
        if (maxLines <= 0)
        {
            return [];
        }
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = fs.Length;
            long start = Math.Max(0, length - maxBytes);
            fs.Seek(start, SeekOrigin.Begin);
            var bytes = new byte[length - start];
            int read = 0;
            while (read < bytes.Length)
            {
                int n = fs.Read(bytes, read, bytes.Length - read);
                if (n <= 0)
                {
                    break;
                }
                read += n;
            }
            var text = Encoding.UTF8.GetString(bytes, 0, read);
            var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            if (start > 0 && lines.Count > 0)
            {
                lines.RemoveAt(0);
            }
            return [.. lines.Where(l => l.Length > 0).TakeLast(maxLines)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
