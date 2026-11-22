using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Aetherlink.Agent;

/// <summary>
///     game.screenshot: 截游戏窗口 (PrintWindow + PW_RENDERFULLCONTENT, DX11 窗口被挡住也能截, 最小化截不了).
///     返回 PNG 的 base64. 不依赖 System.Drawing, PNG 自己编码.
/// </summary>
public sealed partial class AgentHost
{
    private object Screenshot(JsonElement p)
    {
        var pid = p.Int("pid");
        if (pid == 0)
        {
            var aid = p.Long("accountId");
            pid = games.Values.Where(g => g.AccountId == aid).Select(g => g.Pid).FirstOrDefault();
        }
        if (pid == 0)
            throw new InvalidOperationException("这个账号在训练机上没有开着的游戏");

        var (png, w, h) = WindowShot.Capture(pid);
        return new { pid, width = w, height = h, png = Convert.ToBase64String(png) };
    }
}

internal static class WindowShot
{
    public static (byte[] Png, int Width, int Height) Capture(int pid)
    {
        using var proc = Process.GetProcessById(pid);
        var hwnd = proc.MainWindowHandle;
        if (hwnd == nint.Zero)
            throw new InvalidOperationException($"进程 {pid} 没有窗口");

        // 系统缩放 150% 时 agent 没开 DPI 感知会拿到逻辑尺寸, PrintWindow 却按物理尺寸画 → 只截到左上 2/3.
        // 截图这段临时切到 Per-Monitor V2 (-4).
        var oldDpi = SetThreadDpiAwarenessContext(-4);
        // 最小化的窗口不出画面: 不抢焦点地还原 (SW_SHOWNOACTIVATE), 等游戏画一帧, 截完再最小化回去
        var wasIconic = IsIconic(hwnd);
        try
        {
            if (wasIconic)
            {
                ShowWindow(hwnd, 4);
                Thread.Sleep(1200);
            }

            return CaptureWindow(hwnd);
        }
        finally
        {
            if (wasIconic)
                ShowWindow(hwnd, 7);
            if (oldDpi != 0)
                SetThreadDpiAwarenessContext(oldDpi);
        }
    }

    private static (byte[] Png, int Width, int Height) CaptureWindow(nint hwnd)
    {
        if (!GetClientRect(hwnd, out var rc) || rc.Right <= 0 || rc.Bottom <= 0)
            throw new InvalidOperationException("读不到窗口大小");

        int w = rc.Right, h = rc.Bottom;
        var winDc = GetDC(hwnd);
        var memDc = CreateCompatibleDC(winDc);
        var bmp   = CreateCompatibleBitmap(winDc, w, h);
        var old   = SelectObject(memDc, bmp);
        try
        {
            // 3 = PW_CLIENTONLY | PW_RENDERFULLCONTENT
            if (!PrintWindow(hwnd, memDc, 3))
                BitBlt(memDc, 0, 0, w, h, winDc, 0, 0, 0x00CC0020);

            var bi = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            var buf = new byte[w * h * 4];
            SelectObject(memDc, old);
            if (GetDIBits(memDc, bmp, 0, (uint)h, buf, ref bi, 0) == 0)
                throw new InvalidOperationException("GetDIBits 失败");
            return (EncodePng(buf, w, h), w, h);
        }
        finally
        {
            DeleteObject(bmp);
            DeleteDC(memDc);
            ReleaseDC(hwnd, winDc);
        }
    }

    /// <summary>BGRA (自上而下) → PNG RGB 8bit</summary>
    private static byte[] EncodePng(byte[] bgra, int w, int h)
    {
        var raw = new byte[(w * 3 + 1) * h];
        for (int y = 0, o = 0; y < h; y++)
        {
            raw[o++] = 0;
            var row = y * w * 4;
            for (var x = 0; x < w; x++, row += 4)
            {
                raw[o++] = bgra[row + 2];
                raw[o++] = bgra[row + 1];
                raw[o++] = bgra[row];
            }
        }

        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = 8;  // 位深
        ihdr[9] = 2;  // RGB
        Chunk(ms, "IHDR", ihdr);
        using (var z = new MemoryStream())
        {
            using (var zs = new ZLibStream(z, CompressionLevel.Fastest, true))
                zs.Write(raw);
            Chunk(ms, "IDAT", z.ToArray());
        }
        Chunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        var t = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        var crc = Crc(t, data);
        BinaryPrimitives.WriteUInt32BigEndian(len, crc);
        s.Write(len);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++)
            c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc(byte[] a, byte[] b)
    {
        var c = 0xFFFFFFFFu;
        foreach (var x in a) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
        foreach (var x in b) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll")] private static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hWnd, int cmd);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint ctx);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hWnd, nint hdc);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hWnd, nint hdc, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint hdc, nint bmp, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bi, uint usage);
}
