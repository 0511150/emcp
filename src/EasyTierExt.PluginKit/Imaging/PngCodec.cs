using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using static EasyTierExt.Contracts.Localization.Lang;

namespace EasyTierExt.PluginKit.Imaging;

/// <summary>每像素 4 字节的通道顺序。</summary>
public enum PngPixelLayout
{
    Rgba,
    Bgra
}

/// <summary>
/// 纯托管 PNG 编解码（不依赖系统图像库），各插件共用：剪贴板图片与历史缩略图、屏幕共享的窗口缩略图与光标形状。
/// 解码支持 PNG 规范的全部颜色类型与位深（灰度 / RGB / 调色板 / 灰度 + Alpha / RGBA，1 ~ 16 位，tRNS 透明色，Adam7 隔行），
/// 编码输出 8 位 RGBA 或 RGB（非隔行，每行按最小绝对值和选择过滤器），输入可以是 RGBA 或 BGRA、带行距。
/// </summary>
public static class PngCodec
{
    /// <summary>逐行解码（缩略图）允许的最大像素数。</summary>
    public const long MaxPixels = 100_000_000;

    /// <summary>隔行图片需要整幅解码，单独限制像素数。</summary>
    public const long MaxInterlacedPixels = 16_000_000;

    private static readonly byte[] SignatureBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Adam7 的 7 遍：(起始 x, 起始 y, x 步长, y 步长)。</summary>
    private static readonly (int X, int Y, int DX, int DY)[] Adam7 =
    [
        (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)
    ];

    private delegate void RowHandler(int y, ReadOnlySpan<byte> rgba);

    /// <summary>是否以 PNG 文件签名开头。</summary>
    public static bool IsPng(ReadOnlySpan<byte> data) => data.Length >= 8 && data[..8].SequenceEqual(SignatureBytes);

    /// <summary>读取 PNG 的宽高（IHDR），格式不对时返回 (0, 0)。</summary>
    public static (int Width, int Height) ReadSize(ReadOnlySpan<byte> png)
    {
        if (png.Length < 24 || png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47) return (0, 0);
        return (BinaryPrimitives.ReadInt32BigEndian(png[16..]), BinaryPrimitives.ReadInt32BigEndian(png[20..]));
    }

    /// <summary>整幅解码为 8 位 RGBA（非预乘 Alpha，自上而下），像素数不超过 <see cref="MaxInterlacedPixels"/>。</summary>
    public static (byte[] Rgba, int Width, int Height) Decode(byte[] png) =>
        Decode(png, PngPixelLayout.Rgba, opaque: false, MaxInterlacedPixels);

    /// <summary>
    /// 整幅解码为每像素 4 字节的 <paramref name="layout"/>（紧凑行距，自上而下）。<paramref name="opaque"/> 为 true 时 Alpha 一律为 255（忽略透明度）。
    /// 像素数超过 <paramref name="maxPixels"/>（隔行图片另受 <see cref="MaxInterlacedPixels"/> 限制）、格式不支持或数据损坏时抛出异常。
    /// </summary>
    public static (byte[] Pixels, int Width, int Height) Decode(byte[] png, PngPixelLayout layout, bool opaque, long maxPixels)
    {
        ArgumentNullException.ThrowIfNull(png);
        var image = Parse(png);
        if ((long)image.Width * image.Height > maxPixels) throw new NotSupportedException(Tr("图片过大", "Image is too large"));
        var pixels = new byte[checked(image.Width * image.Height * 4)];
        int stride = image.Width * 4;
        bool swap = layout == PngPixelLayout.Bgra;
        DecodeRows(image, (y, row) =>
        {
            var dst = pixels.AsSpan(y * stride, stride);
            row.CopyTo(dst);
            if (!swap && !opaque) return;
            for (int i = 0; i < dst.Length; i += 4)
            {
                if (swap) (dst[i], dst[i + 2]) = (dst[i + 2], dst[i]);
                if (opaque) dst[i + 3] = 255;
            }
        });
        return (pixels, image.Width, image.Height);
    }

    /// <summary>生成不超过 maxWidth × maxHeight 的 PNG 缩略图（等比缩小、不放大，按面积平均）。</summary>
    public static byte[] CreateThumbnail(byte[] png, int maxWidth = 360, int maxHeight = 200)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (maxWidth <= 0 || maxHeight <= 0) throw new ArgumentOutOfRangeException(nameof(maxWidth));
        var image = Parse(png);
        int w = image.Width, h = image.Height;
        double scale = Math.Min(1.0, Math.Min(maxWidth / (double)w, maxHeight / (double)h));
        int tw = (int)Math.Max(1, Math.Round(w * scale));
        int th = (int)Math.Max(1, Math.Round(h * scale));

        var xmap = new int[w];
        for (int x = 0; x < w; x++) xmap[x] = (int)((long)x * tw / w);
        // 每个目标像素：Σ(R·A)、Σ(G·A)、Σ(B·A)、ΣA、像素数（按 Alpha 加权，透明像素的颜色不会把边缘染黑）
        var acc = new long[tw * 5];
        var output = new byte[tw * th * 4];
        int currentRow = 0;
        DecodeRows(image, (y, row) =>
        {
            int ty = (int)((long)y * th / h);
            if (ty != currentRow)
            {
                FlushThumbnailRow(acc, output, currentRow, tw);
                currentRow = ty;
            }
            for (int x = 0; x < w; x++)
            {
                int i = x * 4;
                long a = row[i + 3];
                int o = xmap[x] * 5;
                acc[o] += row[i] * a;
                acc[o + 1] += row[i + 1] * a;
                acc[o + 2] += row[i + 2] * a;
                acc[o + 3] += a;
                acc[o + 4]++;
            }
        });
        FlushThumbnailRow(acc, output, currentRow, tw);
        return Encode(output, tw, th);
    }

    /// <summary>生成缩略图并转为 base64。</summary>
    public static string ThumbnailBase64(byte[] png, int maxWidth = 360, int maxHeight = 200) =>
        Convert.ToBase64String(CreateThumbnail(png, maxWidth, maxHeight));

    /// <summary>把 8 位 RGBA（非预乘 Alpha，自上而下）编码为 PNG（每行在五种过滤器中择优，压缩级别 Optimal）。</summary>
    public static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height) =>
        Encode(rgba, width, height, checked(width * 4), PngPixelLayout.Rgba, includeAlpha: true);

    /// <summary>
    /// 编码每像素 4 字节（<paramref name="layout"/>）、行距为 <paramref name="stride"/> 的像素。
    /// <paramref name="includeAlpha"/> 为 false 时输出不透明 RGB（体积更小）；
    /// <paramref name="fastFilters"/> 为 true 时每行只在 None / Sub / Up 中择优（更快，适合频繁生成的缩略图与光标）。
    /// </summary>
    public static byte[] Encode(
        ReadOnlySpan<byte> pixels, int width, int height, int stride, PngPixelLayout layout, bool includeAlpha,
        CompressionLevel level = CompressionLevel.Optimal, bool fastFilters = false)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), Tr("图像尺寸必须为正数。", "Image size must be positive."));
        if (stride < width * 4 || pixels.Length < (long)stride * (height - 1) + width * 4L)
        {
            throw new ArgumentException(Tr("像素数据长度不足。", "Pixel data is too short."), nameof(pixels));
        }

        int channels = includeAlpha ? 4 : 3;
        int rowBytes = checked(width * channels);
        bool swap = layout == PngPixelLayout.Bgra;
        byte maxFilter = fastFilters ? (byte)2 : (byte)4;

        using var output = new MemoryStream();
        output.Write(SignatureBytes);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8;                              // 位深
        ihdr[9] = (byte)(includeAlpha ? 6 : 2);   // 颜色类型：6 = RGBA，2 = RGB
        WriteChunk(output, "IHDR", ihdr);

        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, level, leaveOpen: true))
        {
            var prev = new byte[rowBytes];
            var cur = new byte[rowBytes];
            var best = new byte[rowBytes];
            var trial = new byte[rowBytes];
            for (int y = 0; y < height; y++)
            {
                var src = pixels.Slice(y * stride, width * 4);
                for (int x = 0, o = 0; x < width; x++, o += channels)
                {
                    int s = x * 4;
                    cur[o] = src[swap ? s + 2 : s];
                    cur[o + 1] = src[s + 1];
                    cur[o + 2] = src[swap ? s : s + 2];
                    if (includeAlpha) cur[o + 3] = src[s + 3];
                }

                byte bestFilter = 0;
                long bestScore = long.MaxValue;
                for (byte filter = 0; filter <= maxFilter; filter++)
                {
                    long score = ApplyFilter(filter, cur, prev, trial, channels);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestFilter = filter;
                        trial.AsSpan().CopyTo(best);
                    }
                }
                z.WriteByte(bestFilter);
                z.Write(best);
                (prev, cur) = (cur, prev);
            }
        }
        WriteChunk(output, "IDAT", compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    // ---------------- 解析 ----------------

    private sealed class PngImage
    {
        public required byte[] Data { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public int BitDepth { get; init; }
        public int ColorType { get; init; }
        public bool Interlaced { get; init; }
        public byte[]? Palette { get; set; }
        public byte[]? PaletteAlpha { get; set; }
        public int[]? TransparentKey { get; set; }
        public List<(int Offset, int Length)> Idat { get; } = [];

        public int Channels => ColorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
    }

    private static PngImage Parse(byte[] png)
    {
        if (!IsPng(png)) throw new InvalidDataException(Tr("不是 PNG 图片", "Not a PNG image"));
        PngImage? image = null;
        int pos = SignatureBytes.Length;
        bool ended = false;
        while (pos + 12 <= png.Length && !ended)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            if (length < 0 || pos + 12L + length > png.Length) throw new InvalidDataException(Tr("PNG 数据块长度无效", "Invalid PNG chunk length"));
            string type = Encoding.ASCII.GetString(png, pos + 4, 4);
            var data = png.AsSpan(pos + 8, length);
            if (image is null && type != "IHDR") throw new InvalidDataException(Tr("PNG 缺少 IHDR", "PNG is missing IHDR"));

            switch (type)
            {
                case "IHDR":
                    if (image is not null || length < 13) throw new InvalidDataException(Tr("PNG IHDR 无效", "Invalid PNG IHDR"));
                    image = ParseHeader(png, data);
                    break;
                case "PLTE":
                    if (length % 3 != 0 || length == 0 || length > 256 * 3) throw new InvalidDataException(Tr("PNG 调色板无效", "Invalid PNG palette"));
                    image!.Palette = data.ToArray();
                    break;
                case "tRNS":
                    ParseTransparency(image!, data);
                    break;
                case "IDAT":
                    image!.Idat.Add((pos + 8, length));
                    break;
                case "IEND":
                    ended = true;
                    break;
                default:
                    // 首字母大写为关键数据块，不认识就无法正确解码；辅助数据块（gAMA、iCCP、pHYs 等）直接忽略
                    if (char.IsAsciiLetterUpper(type[0])) throw new NotSupportedException(Tr($"不支持的 PNG 数据块 {type}", $"Unsupported PNG chunk {type}"));
                    break;
            }
            pos += 12 + length;
        }

        if (image is null || image.Idat.Count == 0) throw new InvalidDataException(Tr("PNG 缺少图像数据", "PNG has no image data"));
        if (image.ColorType == 3 && image.Palette is null) throw new InvalidDataException(Tr("PNG 缺少调色板", "PNG is missing its palette"));
        return image;
    }

    private static PngImage ParseHeader(byte[] png, ReadOnlySpan<byte> data)
    {
        int width = BinaryPrimitives.ReadInt32BigEndian(data);
        int height = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
        int bitDepth = data[8], colorType = data[9], compression = data[10], filter = data[11], interlace = data[12];
        if (width <= 0 || height <= 0) throw new InvalidDataException(Tr("PNG 尺寸无效", "Invalid PNG size"));
        if (compression != 0 || filter != 0 || interlace > 1) throw new NotSupportedException(Tr("不支持的 PNG 压缩 / 过滤方式", "Unsupported PNG compression / filter method"));
        bool valid = colorType switch
        {
            0 => bitDepth is 1 or 2 or 4 or 8 or 16,
            2 or 4 or 6 => bitDepth is 8 or 16,
            3 => bitDepth is 1 or 2 or 4 or 8,
            _ => false
        };
        if (!valid) throw new InvalidDataException(Tr("PNG 颜色类型或位深无效", "Invalid PNG color type or bit depth"));
        long pixels = (long)width * height;
        if (pixels > MaxPixels || (interlace == 1 && pixels > MaxInterlacedPixels)) throw new NotSupportedException(Tr("图片过大", "Image is too large"));
        return new PngImage
        {
            Data = png,
            Width = width,
            Height = height,
            BitDepth = bitDepth,
            ColorType = colorType,
            Interlaced = interlace == 1
        };
    }

    private static void ParseTransparency(PngImage image, ReadOnlySpan<byte> data)
    {
        switch (image.ColorType)
        {
            case 0 when data.Length >= 2:
                image.TransparentKey = [BinaryPrimitives.ReadUInt16BigEndian(data)];
                break;
            case 2 when data.Length >= 6:
                image.TransparentKey =
                [
                    BinaryPrimitives.ReadUInt16BigEndian(data),
                    BinaryPrimitives.ReadUInt16BigEndian(data[2..]),
                    BinaryPrimitives.ReadUInt16BigEndian(data[4..])
                ];
                break;
            case 3:
                image.PaletteAlpha = data.ToArray();
                break;
        }
    }

    // ---------------- 解码 ----------------

    private static void DecodeRows(PngImage image, RowHandler onRow)
    {
        int total = 0;
        foreach (var (_, length) in image.Idat) total = checked(total + length);
        var joined = new byte[total];
        int offset = 0;
        foreach (var (start, length) in image.Idat)
        {
            Buffer.BlockCopy(image.Data, start, joined, offset, length);
            offset += length;
        }

        using var source = new MemoryStream(joined, writable: false);
        using var z = new ZLibStream(source, CompressionMode.Decompress);
        int bitsPerPixel = image.Channels * image.BitDepth;
        int bpp = Math.Max(1, bitsPerPixel / 8);
        int w = image.Width, h = image.Height;

        try
        {
            if (!image.Interlaced)
            {
                int rowBytes = RowBytes(w, bitsPerPixel);
                var prev = new byte[rowBytes];
                var cur = new byte[rowBytes];
                var rgba = new byte[w * 4];
                for (int y = 0; y < h; y++)
                {
                    int filter = z.ReadByte();
                    if (filter < 0) throw new EndOfStreamException();
                    z.ReadExactly(cur);
                    Unfilter(filter, cur, prev, bpp);
                    Expand(image, cur, w, rgba);
                    onRow(y, rgba);
                    (prev, cur) = (cur, prev);
                }
                return;
            }

            var full = new byte[w * h * 4];
            foreach (var (x0, y0, dx, dy) in Adam7)
            {
                int pw = (w - x0 + dx - 1) / dx;
                int ph = (h - y0 + dy - 1) / dy;
                if (pw <= 0 || ph <= 0) continue;
                int rowBytes = RowBytes(pw, bitsPerPixel);
                var prev = new byte[rowBytes];
                var cur = new byte[rowBytes];
                var rgba = new byte[pw * 4];
                for (int py = 0; py < ph; py++)
                {
                    int filter = z.ReadByte();
                    if (filter < 0) throw new EndOfStreamException();
                    z.ReadExactly(cur);
                    Unfilter(filter, cur, prev, bpp);
                    Expand(image, cur, pw, rgba);
                    int y = y0 + py * dy;
                    for (int i = 0; i < pw; i++)
                    {
                        int x = x0 + i * dx;
                        rgba.AsSpan(i * 4, 4).CopyTo(full.AsSpan((y * w + x) * 4, 4));
                    }
                    (prev, cur) = (cur, prev);
                }
            }
            for (int y = 0; y < h; y++) onRow(y, full.AsSpan(y * w * 4, w * 4));
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException(Tr("PNG 图像数据不完整", "PNG image data is incomplete"), ex);
        }
    }

    private static int RowBytes(int pixels, int bitsPerPixel) => (int)(((long)pixels * bitsPerPixel + 7) / 8);

    private static void Unfilter(int filter, Span<byte> cur, ReadOnlySpan<byte> prev, int bpp)
    {
        switch (filter)
        {
            case 0:
                break;
            case 1:
                for (int i = bpp; i < cur.Length; i++) cur[i] = (byte)(cur[i] + cur[i - bpp]);
                break;
            case 2:
                for (int i = 0; i < cur.Length; i++) cur[i] = (byte)(cur[i] + prev[i]);
                break;
            case 3:
                for (int i = 0; i < cur.Length; i++)
                {
                    int left = i >= bpp ? cur[i - bpp] : 0;
                    cur[i] = (byte)(cur[i] + ((left + prev[i]) >> 1));
                }
                break;
            case 4:
                for (int i = 0; i < cur.Length; i++)
                {
                    int left = i >= bpp ? cur[i - bpp] : 0;
                    int upLeft = i >= bpp ? prev[i - bpp] : 0;
                    cur[i] = (byte)(cur[i] + Paeth(left, prev[i], upLeft));
                }
                break;
            default:
                throw new InvalidDataException(Tr("PNG 过滤类型无效", "Invalid PNG filter type"));
        }
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    /// <summary>把一行原始样本转换为 8 位 RGBA。</summary>
    private static void Expand(PngImage image, ReadOnlySpan<byte> raw, int count, Span<byte> rgba)
    {
        int depth = image.BitDepth;
        var key = image.TransparentKey;
        switch (image.ColorType)
        {
            case 0:
                for (int i = 0; i < count; i++)
                {
                    int v = Sample(raw, i, depth);
                    byte g = To8(v, depth);
                    int o = i * 4;
                    rgba[o] = rgba[o + 1] = rgba[o + 2] = g;
                    rgba[o + 3] = key is not null && key[0] == v ? (byte)0 : (byte)255;
                }
                break;
            case 2:
                for (int i = 0; i < count; i++)
                {
                    int r = Sample(raw, i * 3, depth), g = Sample(raw, i * 3 + 1, depth), b = Sample(raw, i * 3 + 2, depth);
                    int o = i * 4;
                    rgba[o] = To8(r, depth);
                    rgba[o + 1] = To8(g, depth);
                    rgba[o + 2] = To8(b, depth);
                    rgba[o + 3] = key is not null && key[0] == r && key[1] == g && key[2] == b ? (byte)0 : (byte)255;
                }
                break;
            case 3:
            {
                var palette = image.Palette!;
                var alpha = image.PaletteAlpha;
                int entries = palette.Length / 3;
                for (int i = 0; i < count; i++)
                {
                    int index = Sample(raw, i, depth);
                    int o = i * 4;
                    if (index < entries)
                    {
                        rgba[o] = palette[index * 3];
                        rgba[o + 1] = palette[index * 3 + 1];
                        rgba[o + 2] = palette[index * 3 + 2];
                        rgba[o + 3] = alpha is not null && index < alpha.Length ? alpha[index] : (byte)255;
                    }
                    else
                    {
                        // 越界索引按不透明黑色处理（与常见解码器一致）
                        rgba[o] = rgba[o + 1] = rgba[o + 2] = 0;
                        rgba[o + 3] = 255;
                    }
                }
                break;
            }
            case 4:
                for (int i = 0; i < count; i++)
                {
                    byte g = To8(Sample(raw, i * 2, depth), depth);
                    int o = i * 4;
                    rgba[o] = rgba[o + 1] = rgba[o + 2] = g;
                    rgba[o + 3] = To8(Sample(raw, i * 2 + 1, depth), depth);
                }
                break;
            case 6:
                for (int i = 0; i < count; i++)
                {
                    int o = i * 4;
                    for (int c = 0; c < 4; c++) rgba[o + c] = To8(Sample(raw, i * 4 + c, depth), depth);
                }
                break;
        }
    }

    /// <summary>取第 index 个样本的原始值（高位在前）。</summary>
    private static int Sample(ReadOnlySpan<byte> raw, int index, int depth)
    {
        switch (depth)
        {
            case 8:
                return raw[index];
            case 16:
                return (raw[index * 2] << 8) | raw[index * 2 + 1];
            default:
            {
                int bit = index * depth;
                int shift = 8 - depth - (bit & 7);
                return (raw[bit >> 3] >> shift) & ((1 << depth) - 1);
            }
        }
    }

    private static byte To8(int value, int depth) => depth switch
    {
        16 => (byte)(value >> 8),
        8 => (byte)value,
        4 => (byte)(value * 17),
        2 => (byte)(value * 85),
        _ => (byte)(value * 255)
    };

    private static void FlushThumbnailRow(long[] acc, byte[] output, int row, int width)
    {
        int rowStart = row * width * 4;
        for (int tx = 0; tx < width; tx++)
        {
            int o = tx * 5;
            long count = acc[o + 4];
            if (count == 0) continue;
            long sumA = acc[o + 3];
            int p = rowStart + tx * 4;
            if (sumA > 0)
            {
                output[p] = (byte)((acc[o] + sumA / 2) / sumA);
                output[p + 1] = (byte)((acc[o + 1] + sumA / 2) / sumA);
                output[p + 2] = (byte)((acc[o + 2] + sumA / 2) / sumA);
            }
            output[p + 3] = (byte)((sumA + count / 2) / count);
        }
        Array.Clear(acc);
    }

    // ---------------- 编码 ----------------

    /// <summary>按过滤类型生成过滤后的行，返回各字节（视为有符号数）绝对值之和，用于选择过滤器。</summary>
    private static long ApplyFilter(byte filter, ReadOnlySpan<byte> cur, ReadOnlySpan<byte> prev, Span<byte> output, int bpp)
    {
        long score = 0;
        for (int i = 0; i < cur.Length; i++)
        {
            int left = i >= bpp ? cur[i - bpp] : 0;
            int up = prev[i];
            int upLeft = i >= bpp ? prev[i - bpp] : 0;
            int predictor = filter switch
            {
                0 => 0,
                1 => left,
                2 => up,
                3 => (left + up) >> 1,
                _ => Paeth(left, up, upLeft)
            };
            byte value = (byte)(cur[i] - predictor);
            output[i] = value;
            // 按有符号数取绝对值（不能用 Math.Abs(sbyte)：-128 会溢出）
            int signed = (sbyte)value;
            score += signed < 0 ? -signed : signed;
        }
        return score;
    }

    private static void WriteChunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        Encoding.ASCII.GetBytes(type, header[4..]);
        stream.Write(header);
        stream.Write(data);
        uint crc = Crc32.Finish(Crc32.Update(Crc32.Update(Crc32.Initial, header[4..]), data));
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }
}
