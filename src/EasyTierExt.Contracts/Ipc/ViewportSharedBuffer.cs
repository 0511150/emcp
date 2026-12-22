using System.Buffers;
using System.IO.MemoryMappedFiles;
using Microsoft.Win32.SafeHandles;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.Contracts.Ipc;

/// <summary>
/// viewport 的 shared_memory 模式：插件（写端）与宿主（读端）通过同一个文件交换 BGRA 帧。
/// <para>
/// 三个槽位轮流写入，每个槽位带 seqlock：写端先把槽位 seq 置为 -1，写像素与尺寸，最后写入新 seq；
/// 读端拷贝前后各读一次 seq，两次一致且等于通知里的 seq 才算有效帧，否则丢弃（被下一帧覆盖或正在写）。
/// </para>
/// <para>
/// 写端映射文件写入；读端（宿主）不映射插件可控的文件，而是持有文件句柄按偏移读取（pread）：
/// 插件截断文件时读端只会读到短数据并丢弃该帧，不会像访问已截断的映射那样触发 SIGBUS 让整个宿主崩溃。
/// </para>
/// 文件布局（小端）：
/// <code>
///   0  uint32 magic 'ETVP'        4  int32 version (1)
///   8  int32  slotCount (3)       12 int32 reserved
///  16  int64  slotCapacity        24 int64 latestSeq
///  32  slot header × slotCount, 每个 32 字节：int64 seq, int32 width, int32 height, int32 stride, int32 format(0=BGRA8), int64 reserved
///  4096 起：slot[i] 像素区 = HeaderSize + i × slotCapacity
/// </code>
/// </summary>
public sealed unsafe class ViewportSharedBuffer : IDisposable
{
    public const uint Magic = 0x50565445; // "ETVP"
    public const int FormatVersion = 1;
    public const int SlotCount = 3;
    public const int HeaderSize = 4096;
    public const int FormatBgra8 = 0;

    /// <summary>单个槽位最大字节数（8K × 8K BGRA），防止异常文件让宿主映射过大内存。</summary>
    public const long MaxSlotCapacity = 8192L * 8192 * 4;

    private const int SlotHeaderOffset = 32;
    private const int SlotHeaderSize = 32;
    private const int LatestSeqOffset = 24;

    /// <summary>读端行距与目标不同时，每次读入临时缓冲区的最大字节数。</summary>
    private const int ReadChunkBytes = 4 * 1024 * 1024;

    // 写端：文件映射
    private readonly MemoryMappedFile? _mmf;
    private readonly MemoryMappedViewAccessor? _view;
    private byte* _base;

    // 读端：只读文件句柄
    private readonly SafeFileHandle? _readHandle;

    private int _nextSlot;
    private long _seq;
    private volatile bool _disposed;

    public string Path { get; }
    public long SlotCapacity { get; }
    public bool IsWriter => _mmf is not null;

    private ViewportSharedBuffer(string path, MemoryMappedFile mmf, MemoryMappedViewAccessor view, long slotCapacity)
    {
        Path = path;
        _mmf = mmf;
        _view = view;
        SlotCapacity = slotCapacity;
        byte* ptr = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        _base = ptr + _view.PointerOffset;
    }

    private ViewportSharedBuffer(string path, SafeFileHandle readHandle, long slotCapacity)
    {
        Path = path;
        _readHandle = readHandle;
        SlotCapacity = slotCapacity;
    }

    /// <summary>默认放置目录：Linux 优先 /dev/shm（内存文件系统），其余平台为临时目录。</summary>
    public static string GetDefaultDirectory()
    {
        if (OperatingSystem.IsLinux() && Directory.Exists("/dev/shm"))
        {
            return "/dev/shm";
        }
        return System.IO.Path.GetTempPath();
    }

    /// <summary>
    /// 插件端创建（或替换）帧文件，容量按最大帧尺寸计算。
    /// Linux / macOS 上先删除同名旧文件再以独占方式新建（创建时即为 0600，不跟随符号链接）：
    /// 旧文件不会被截断，宿主仍持有的旧句柄继续指向旧内容。默认目录（如 /dev/shm）所有人可写，文件名应带随机部分。
    /// </summary>
    public static ViewportSharedBuffer CreateWriter(string path, int maxWidth, int maxHeight)
    {
        if (maxWidth <= 0 || maxHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWidth), Tr("帧尺寸必须为正数。", "Frame size must be positive."));
        }
        long slotCapacity = AlignUp((long)maxWidth * maxHeight * 4, 4096);
        if (slotCapacity > MaxSlotCapacity)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWidth), Tr("帧尺寸超出共享内存上限。", "Frame size exceeds the shared memory limit."));
        }
        long total = HeaderSize + slotCapacity * SlotCount;

        var fs = OpenWriterFile(path);
        try
        {
            fs.SetLength(total);
            var mmf = MemoryMappedFile.CreateFromFile(fs, null, total, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
            var view = mmf.CreateViewAccessor(0, total, MemoryMappedFileAccess.ReadWrite);
            var buffer = new ViewportSharedBuffer(path, mmf, view, slotCapacity);
            buffer.InitializeHeader();
            return buffer;
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    private static FileStream OpenWriterFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        }
        // 删除只解除目录项（对符号链接删除的是链接本身）；随后 O_CREAT|O_EXCL 新建，路径已被他人抢占时失败而不是写入别人的文件
        File.Delete(path);
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.ReadWrite | FileShare.Delete,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
    }

    /// <summary>宿主端以只读方式打开插件登记的帧文件，并校验文件头。之后按偏移读取，不映射文件。</summary>
    public static ViewportSharedBuffer OpenReader(string path)
    {
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            long length = RandomAccess.GetLength(handle);
            if (length < HeaderSize)
            {
                throw new InvalidDataException(Tr("viewport 共享内存文件过小。", "The viewport shared memory file is too small."));
            }
            Span<byte> header = stackalloc byte[24];
            if (!ReadExactly(handle, header, 0))
            {
                throw new InvalidDataException(Tr("viewport 共享内存文件过小。", "The viewport shared memory file is too small."));
            }
            uint magic = BitConverter.ToUInt32(header[..4]);
            int version = BitConverter.ToInt32(header[4..8]);
            int slots = BitConverter.ToInt32(header[8..12]);
            long slotCapacity = BitConverter.ToInt64(header[16..24]);
            if (magic != Magic || version != FormatVersion || slots != SlotCount)
            {
                throw new InvalidDataException(Tr("viewport 共享内存文件格式不匹配。", "The viewport shared memory file format doesn't match."));
            }
            if (slotCapacity <= 0 || slotCapacity > MaxSlotCapacity || length < HeaderSize + slotCapacity * SlotCount)
            {
                throw new InvalidDataException(Tr("viewport 共享内存文件容量无效。", "The viewport shared memory file has an invalid capacity."));
            }
            return new ViewportSharedBuffer(path, handle, slotCapacity);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>写端：写入一帧 BGRA 像素，返回所用槽位与序号（随后通过 ui.viewportFrame 通知宿主）。</summary>
    public (int Slot, long Seq) WriteFrame(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        ThrowIfDisposed();
        if (!IsWriter)
        {
            throw new InvalidOperationException(Tr("只读的 viewport 共享内存不能写入。", "Read-only viewport shared memory can't be written."));
        }
        ValidateGeometry(width, height, stride, SlotCapacity);
        long bytes = (long)stride * height;
        if (bgra.Length < bytes)
        {
            throw new ArgumentException(Tr("像素数据长度小于 stride × height。", "Pixel data is shorter than stride × height."), nameof(bgra));
        }

        int slot = _nextSlot;
        _nextSlot = (_nextSlot + 1) % SlotCount;
        long seq = ++_seq;

        byte* header = SlotHeader(slot);
        Volatile.Write(ref *(long*)header, -1);
        Thread.MemoryBarrier();

        fixed (byte* src = bgra)
        {
            Buffer.MemoryCopy(src, SlotData(slot), SlotCapacity, bytes);
        }
        *(int*)(header + 8) = width;
        *(int*)(header + 12) = height;
        *(int*)(header + 16) = stride;
        *(int*)(header + 20) = FormatBgra8;
        Thread.MemoryBarrier();
        Volatile.Write(ref *(long*)header, seq);
        Volatile.Write(ref *(long*)(_base + LatestSeqOffset), seq);
        return (slot, seq);
    }

    /// <summary>
    /// 读端：把通知里 (slot, seq) 对应的帧拷贝到 <paramref name="destination"/>（按 <paramref name="destinationStride"/> 逐行）。
    /// 帧已被覆盖、尺寸不合法或文件已被截断时返回 false。
    /// </summary>
    public bool TryReadFrame(int slot, long expectedSeq, Span<byte> destination, int destinationStride, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (_disposed || slot < 0 || slot >= SlotCount || expectedSeq <= 0)
        {
            return false;
        }
        if (!TryReadSlotGeometry(slot, expectedSeq, out int w, out int h, out int stride, out int format))
        {
            return false;
        }
        if (format != FormatBgra8)
        {
            return false;
        }
        int rowBytes = w * 4;
        if (destinationStride < rowBytes || destination.Length < (long)destinationStride * (h - 1) + rowBytes)
        {
            return false;
        }

        bool copied = IsWriter
            ? CopyFromMapping(slot, w, h, stride, destination, destinationStride)
            : CopyFromFile(slot, w, h, stride, destination, destinationStride);
        if (!copied)
        {
            return false;
        }

        Thread.MemoryBarrier();
        if (!TryReadSlotSeq(slot, out long after) || after != expectedSeq)
        {
            return false;
        }
        width = w;
        height = h;
        return true;
    }

    /// <summary>读端：查看槽位当前帧的尺寸（不拷贝），用于提前分配目标位图。</summary>
    public bool TryPeekFrameSize(int slot, long expectedSeq, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (_disposed || slot < 0 || slot >= SlotCount)
        {
            return false;
        }
        if (!TryReadSlotGeometry(slot, expectedSeq, out int w, out int h, out _, out _))
        {
            return false;
        }
        width = w;
        height = h;
        return true;
    }

    public long LatestSeq
    {
        get
        {
            if (_disposed)
            {
                return 0;
            }
            if (IsWriter)
            {
                return Volatile.Read(ref *(long*)(_base + LatestSeqOffset));
            }
            Span<byte> buffer = stackalloc byte[8];
            return TryReadFile(buffer, LatestSeqOffset) ? BitConverter.ToInt64(buffer) : 0;
        }
    }

    public static bool IsGeometryValid(int width, int height, int stride, long slotCapacity) =>
        width > 0 && height > 0 && stride >= width * 4L && (long)stride * height <= slotCapacity;

    private static void ValidateGeometry(int width, int height, int stride, long slotCapacity)
    {
        if (!IsGeometryValid(width, height, stride, slotCapacity))
        {
            throw new ArgumentOutOfRangeException(nameof(width), Tr($"帧尺寸 {width}x{height} (stride {stride}) 超出共享内存槽位容量 {slotCapacity}。", $"Frame size {width}x{height} (stride {stride}) exceeds the shared memory slot capacity {slotCapacity}."));
        }
    }

    /// <summary>先读槽位 seq（须等于 <paramref name="expectedSeq"/>），再读尺寸并按槽位容量校验。</summary>
    private bool TryReadSlotGeometry(int slot, long expectedSeq, out int width, out int height, out int stride, out int format)
    {
        width = height = stride = format = 0;
        if (!TryReadSlotSeq(slot, out long before) || before != expectedSeq)
        {
            return false;
        }
        Thread.MemoryBarrier();
        if (IsWriter)
        {
            byte* header = SlotHeader(slot);
            width = *(int*)(header + 8);
            height = *(int*)(header + 12);
            stride = *(int*)(header + 16);
            format = *(int*)(header + 20);
        }
        else
        {
            Span<byte> geometry = stackalloc byte[16];
            if (!TryReadFile(geometry, SlotHeaderOffset + (long)slot * SlotHeaderSize + 8))
            {
                return false;
            }
            width = BitConverter.ToInt32(geometry[..4]);
            height = BitConverter.ToInt32(geometry[4..8]);
            stride = BitConverter.ToInt32(geometry[8..12]);
            format = BitConverter.ToInt32(geometry[12..16]);
        }
        return IsGeometryValid(width, height, stride, SlotCapacity);
    }

    private bool TryReadSlotSeq(int slot, out long seq)
    {
        if (IsWriter)
        {
            seq = Volatile.Read(ref *(long*)SlotHeader(slot));
            return true;
        }
        Span<byte> buffer = stackalloc byte[8];
        if (!TryReadFile(buffer, SlotHeaderOffset + (long)slot * SlotHeaderSize))
        {
            seq = 0;
            return false;
        }
        seq = BitConverter.ToInt64(buffer);
        return true;
    }

    private bool CopyFromMapping(int slot, int w, int h, int stride, Span<byte> destination, int destinationStride)
    {
        int rowBytes = w * 4;
        byte* src = SlotData(slot);
        fixed (byte* dst = destination)
        {
            for (int y = 0; y < h; y++)
            {
                Buffer.MemoryCopy(src + (long)y * stride, dst + (long)y * destinationStride, rowBytes, rowBytes);
            }
        }
        return true;
    }

    /// <summary>读端按偏移拷贝像素：行距相同时一次读入目标，否则分块读入临时缓冲区再逐行拷贝。读到文件末尾（被截断）时返回 false。</summary>
    private bool CopyFromFile(int slot, int w, int h, int stride, Span<byte> destination, int destinationStride)
    {
        int rowBytes = w * 4;
        long dataOffset = HeaderSize + slot * SlotCapacity;
        if (stride == destinationStride || h == 1)
        {
            int total = (int)((long)stride * (h - 1) + rowBytes);
            return TryReadFile(destination[..total], dataOffset);
        }

        int chunkRows = Math.Max(1, (int)Math.Min(h, ReadChunkBytes / stride));
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)((long)stride * (chunkRows - 1) + rowBytes));
        try
        {
            for (int y = 0; y < h; y += chunkRows)
            {
                int rows = Math.Min(chunkRows, h - y);
                int length = (int)((long)stride * (rows - 1) + rowBytes);
                var chunk = buffer.AsSpan(0, length);
                if (!TryReadFile(chunk, dataOffset + (long)y * stride))
                {
                    return false;
                }
                for (int r = 0; r < rows; r++)
                {
                    chunk.Slice(r * stride, rowBytes).CopyTo(destination.Slice((y + r) * destinationStride, rowBytes));
                }
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private bool TryReadFile(Span<byte> buffer, long offset)
    {
        var handle = _readHandle;
        if (handle is null || _disposed)
        {
            return false;
        }
        try
        {
            return ReadExactly(handle, buffer, offset);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool ReadExactly(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        int done = 0;
        while (done < buffer.Length)
        {
            int n = RandomAccess.Read(handle, buffer[done..], offset + done);
            if (n <= 0)
            {
                return false;
            }
            done += n;
        }
        return true;
    }

    private void InitializeHeader()
    {
        new Span<byte>(_base, HeaderSize).Clear();
        *(uint*)_base = Magic;
        *(int*)(_base + 4) = FormatVersion;
        *(int*)(_base + 8) = SlotCount;
        *(long*)(_base + 16) = SlotCapacity;
        Volatile.Write(ref *(long*)(_base + LatestSeqOffset), 0);
    }

    private byte* SlotHeader(int slot) => _base + SlotHeaderOffset + slot * SlotHeaderSize;

    private byte* SlotData(int slot) => _base + HeaderSize + slot * SlotCapacity;

    private static long AlignUp(long value, long alignment) => (value + alignment - 1) / alignment * alignment;

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_base != null)
        {
            _view!.SafeMemoryMappedViewHandle.ReleasePointer();
            _base = null;
        }
        _view?.Dispose();
        _mmf?.Dispose();
        _readHandle?.Dispose();
    }
}
