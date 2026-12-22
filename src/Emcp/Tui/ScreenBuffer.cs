using System.Runtime.InteropServices;
using System.Text;

namespace Emcp.Tui;

/// <summary>ANSI 颜色样式。</summary>
public readonly record struct CellStyle(string AnsiPrefix)
{
    public static readonly CellStyle Default = new("\x1b[0m");
    public static readonly CellStyle Dim = new("\x1b[0;90m");
    public static readonly CellStyle Bold = new("\x1b[0;1m");
    public static readonly CellStyle Cyan = new("\x1b[0;36m");
    public static readonly CellStyle BoldCyan = new("\x1b[0;1;36m");
    public static readonly CellStyle Green = new("\x1b[0;32m");
    public static readonly CellStyle BoldGreen = new("\x1b[0;1;32m");
    public static readonly CellStyle Yellow = new("\x1b[0;33m");
    public static readonly CellStyle BoldYellow = new("\x1b[0;1;33m");
    public static readonly CellStyle Red = new("\x1b[0;31m");
    public static readonly CellStyle BoldRed = new("\x1b[0;1;31m");
    public static readonly CellStyle Magenta = new("\x1b[0;35m");
    public static readonly CellStyle HeaderBar = new("\x1b[0;1;97;44m");
    public static readonly CellStyle TabActive = new("\x1b[0;1;30;46m");
    public static readonly CellStyle TabInactive = new("\x1b[0;37;100m");
    public static readonly CellStyle SelectedRow = new("\x1b[0;1;97;44m");
    public static readonly CellStyle FooterBar = new("\x1b[0;30;47m");
    public static readonly CellStyle ModalBg = new("\x1b[0;97;40m");
    public static readonly CellStyle ModalBorder = new("\x1b[0;1;36;40m");
    public static readonly CellStyle ModalSelected = new("\x1b[0;1;30;46m");
    public static readonly CellStyle ModalInput = new("\x1b[0;97;100m");
    public static readonly CellStyle ModalInputPlaceholder = new("\x1b[0;37;100m");
}

/// <summary>
/// 轻量双缓冲 ANSI 终端画布：支持 CJK 全角宽度计算、边框绘制、裁剪与无闪烁全屏输出。
/// </summary>
public sealed class ScreenBuffer
{
    private struct Cell
    {
        public string Glyph;
        public string Style;
        public bool Continuation;
    }

    private readonly Cell[,] _cells;
    public int Width { get; }
    public int Height { get; }

    public ScreenBuffer(int width, int height)
    {
        Width = Math.Max(20, width);
        Height = Math.Max(8, height);
        _cells = new Cell[Height, Width];
        Clear();
    }

    public void Clear(CellStyle? style = null)
    {
        var s = (style ?? CellStyle.Default).AnsiPrefix;
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                _cells[y, x] = new Cell { Glyph = " ", Style = s, Continuation = false };
            }
        }
    }

    public void FillRect(int x, int y, int w, int h, CellStyle style, char fill = ' ')
    {
        var s = style.AnsiPrefix;
        var g = fill.ToString();
        int x1 = Math.Clamp(x, 0, Width);
        int x2 = Math.Clamp(x + w, 0, Width);
        int y1 = Math.Clamp(y, 0, Height);
        int y2 = Math.Clamp(y + h, 0, Height);
        for (int row = y1; row < y2; row++)
        {
            for (int col = x1; col < x2; col++)
            {
                _cells[row, col] = new Cell { Glyph = g, Style = s, Continuation = false };
            }
        }
    }

    public void DrawBox(int x, int y, int w, int h, CellStyle borderStyle, CellStyle fillStyle, string? title = null)
    {
        if (w < 2 || h < 2) return;
        FillRect(x, y, w, h, fillStyle);
        WriteRawChar(x, y, "┌", borderStyle);
        WriteRawChar(x + w - 1, y, "┐", borderStyle);
        WriteRawChar(x, y + h - 1, "└", borderStyle);
        WriteRawChar(x + w - 1, y + h - 1, "┘", borderStyle);
        for (int col = x + 1; col < x + w - 1; col++)
        {
            WriteRawChar(col, y, "─", borderStyle);
            WriteRawChar(col, y + h - 1, "─", borderStyle);
        }
        for (int row = y + 1; row < y + h - 1; row++)
        {
            WriteRawChar(x, row, "│", borderStyle);
            WriteRawChar(x + w - 1, row, "│", borderStyle);
        }
        if (!string.IsNullOrEmpty(title) && w > 6)
        {
            var label = " " + Truncate(title, w - 6) + " ";
            WriteText(x + 2, y, label, borderStyle, w - 4);
        }
    }

    public int WriteText(int x, int y, string text, CellStyle style, int maxWidth = int.MaxValue)
    {
        if (y < 0 || y >= Height || string.IsNullOrEmpty(text) || maxWidth <= 0) return 0;
        var s = style.AnsiPrefix;
        int col = x;
        int limit = Math.Min(Width, x + maxWidth);
        int written = 0;

        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is '\r' or '\n' or '\t')
            {
                if (rune.Value == '\t')
                {
                    int spaces = Math.Min(2, limit - col);
                    for (int i = 0; i < spaces; i++)
                    {
                        if (col >= 0 && col < Width)
                            _cells[y, col] = new Cell { Glyph = " ", Style = s, Continuation = false };
                        col++;
                        written++;
                    }
                }
                continue;
            }
            if (Rune.IsControl(rune)) continue;

            int rw = RuneWidth(rune);
            if (rw == 0) continue;
            if (col + rw > limit) break;

            if (col >= 0 && col < Width)
            {
                _cells[y, col] = new Cell { Glyph = rune.ToString(), Style = s, Continuation = false };
                if (rw == 2 && col + 1 < Width)
                {
                    _cells[y, col + 1] = new Cell { Glyph = "", Style = s, Continuation = true };
                }
            }
            col += rw;
            written += rw;
        }
        return written;
    }

    private void WriteRawChar(int x, int y, string glyph, CellStyle style)
    {
        if (x < 0 || x >= Width || y < 0 || y >= Height) return;
        _cells[y, x] = new Cell { Glyph = glyph, Style = style.AnsiPrefix, Continuation = false };
    }

    public string BuildAnsiFrame()
    {
        var sb = new StringBuilder(Width * Height * 2);
        sb.Append("\x1b[H");
        string? lastStyle = null;
        for (int y = 0; y < Height; y++)
        {
            if (y > 0) sb.Append("\r\n");
            for (int x = 0; x < Width; x++)
            {
                ref readonly var cell = ref _cells[y, x];
                if (cell.Continuation) continue;
                if (!string.Equals(lastStyle, cell.Style, StringComparison.Ordinal))
                {
                    sb.Append(cell.Style);
                    lastStyle = cell.Style;
                }
                sb.Append(cell.Glyph);
            }
        }
        sb.Append("\x1b[0m");
        return sb.ToString();
    }

    /// <summary>返回不含 ANSI 转义符的纯文本行（供单元测试断言渲染结果）。</summary>
    public string[] ToPlainLines()
    {
        var lines = new string[Height];
        var sb = new StringBuilder(Width);
        for (int y = 0; y < Height; y++)
        {
            sb.Clear();
            for (int x = 0; x < Width; x++)
            {
                if (_cells[y, x].Continuation) continue;
                sb.Append(_cells[y, x].Glyph);
            }
            lines[y] = sb.ToString();
        }
        return lines;
    }

    public static int DisplayWidth(string? s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        int w = 0;
        foreach (var r in s.EnumerateRunes()) w += RuneWidth(r);
        return w;
    }

    public static string Truncate(string? s, int maxWidth)
    {
        if (string.IsNullOrEmpty(s) || maxWidth <= 0) return string.Empty;
        if (DisplayWidth(s) <= maxWidth) return s;
        if (maxWidth <= 1) return "…";
        var sb = new StringBuilder();
        int used = 0;
        foreach (var r in s.EnumerateRunes())
        {
            int rw = RuneWidth(r);
            if (used + rw > maxWidth - 1) break;
            sb.Append(r);
            used += rw;
        }
        sb.Append('…');
        return sb.ToString();
    }

    public static int RuneWidth(Rune rune)
    {
        int v = rune.Value;
        if (v < 0x20 || (v >= 0x7F && v < 0xA0)) return 0;
        // East Asian Wide / Fullwidth + common CJK + Emoji blocks
        if (v is (>= 0x1100 and <= 0x115F)
            or (>= 0x2E80 and <= 0x303E)
            or (>= 0x3041 and <= 0x33FF)
            or (>= 0x3400 and <= 0x4DBF)
            or (>= 0x4E00 and <= 0xA4CF)
            or (>= 0xAC00 and <= 0xD7A3)
            or (>= 0xF900 and <= 0xFAFF)
            or (>= 0xFE10 and <= 0xFE6F)
            or (>= 0xFF00 and <= 0xFF60)
            or (>= 0xFFE0 and <= 0xFFE6)
            or (>= 0x1F300 and <= 0x1FAFF)
            or (>= 0x20000 and <= 0x2FFFD))
        {
            return 2;
        }
        return 1;
    }

    /// <summary>在 Windows 控制台启用 Virtual Terminal（ANSI 转义序列）支持。</summary>
    public static void EnableVirtualTerminal()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var handle = GetStdHandle(-11); // STD_OUTPUT_HANDLE
            if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return;
            if (GetConsoleMode(handle, out uint mode))
            {
                SetConsoleMode(handle, mode | 0x0004); // ENABLE_VIRTUAL_TERMINAL_PROCESSING
            }
        }
        catch
        {
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);
}
