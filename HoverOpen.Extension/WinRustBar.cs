#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace HoverOpen;

/// <summary>
/// WinRust's self drawn taskbar (window class "topbar") exposes no UI Automation children, so the
/// hover extension cannot ask for the icon under the cursor. WinRust publishes where every AppGroup
/// group icon sits in <c>topbar-taskband\appgroup-slots.txt</c> (group name plus its range as per
/// mille of the bar's client width), and the cursor is matched against that table. Older WinRust
/// builds write no table: then the first group pin is located by measuring the bar bitmap, which
/// only ever finds that one group.
/// </summary>
internal static class WinRustBar
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT { public int Left, Top, Right, Bottom; }

    private struct Blk { public int L, R, MaxDelta, HueBuckets; }

    private const int MinBarWidth = 800;
    private const int MinBlockWidth = 10;
    private const int ColourDelta = 60;      // channel spread (max-min) that marks a coloured icon
    private const int MinHueBuckets = 3;     // distinct hues a group icon (several app logos) has
    private const double StdThreshold = 6.0; // per column luminance stddev of an icon column

    // ---- window helpers ----
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindow(string? cls, string? win);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? win);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);

    // ---- GDI helpers ----
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, byte[] bits, ref BITMAPINFO bi, uint usage);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth; public int biHeight;
        public ushort biPlanes; public ushort biBitCount;
        public uint biCompression; public uint biSizeImage;
        public int biXPelsPerMeter; public int biYPelsPerMeter;
        public uint biClrUsed; public uint biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }

    private const uint SRCCOPY = 0x00CC0020;
    private const uint DIB_RGB_COLORS = 0;

    // ---- cache ----
    private static long _barStamp;
    private static bool _barOk;
    private static RECT _barRect;

    private static long _gridStamp;
    private static string _gridFor = "";
    private static Blk[] _grid = Array.Empty<Blk>();
    private static string _firstGroup = "";

    // ---- the slots WinRust publishes ----
    private static long _slotsStamp;
    private static (string Name, int L, int R)[] _slots = Array.Empty<(string Name, int L, int R)>();

    private static string SlotsPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"topbar-taskband\appgroup-slots.txt");

    /// <summary>Where each group icon sits: its group name and its range as per mille of the bar's client width.
    /// Re-read only when the file changed; empty when an older WinRust writes no table.</summary>
    private static (string Name, int L, int R)[] ReadSlots()
    {
        try
        {
            var path = SlotsPath();
            var fi = new FileInfo(path);
            if (!fi.Exists) { _slotsStamp = 0; return _slots = Array.Empty<(string Name, int L, int R)>(); }
            long stamp = fi.LastWriteTimeUtc.Ticks ^ (fi.Length << 20);
            if (stamp == _slotsStamp) return _slots;
            _slotsStamp = stamp;
            var list = new List<(string Name, int L, int R)>();
            foreach (var raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                var parts = line.Split('|');
                if (parts.Length != 3) continue;
                if (!int.TryParse(parts[1], out int l) || !int.TryParse(parts[2], out int r)) continue;
                if (r <= l) continue;
                list.Add((parts[0].Trim(), l, r));
            }
            return _slots = list.ToArray();
        }
        catch { _slotsStamp = 0; return _slots; }
    }

    internal static bool TryGetBarRect(out RECT r)
    {
        long now = Environment.TickCount64;
        if (now - _barStamp > 400) { _barStamp = now; _barOk = ProbeBar(out _barRect); }
        r = _barRect;
        return _barOk;
    }

    internal static bool IsActive() => TryGetBarRect(out _);

    internal static bool PointOnBar(System.Drawing.Point pt)
        => TryGetBarRect(out var r) && pt.X >= r.Left && pt.X < r.Right && pt.Y >= r.Top && pt.Y < r.Bottom;

    private static bool ProbeBar(out RECT rect)
    {
        rect = default;
        IntPtr h = FindWindow("topbar", null);
        while (h != IntPtr.Zero)
        {
            if (IsWindowVisible(h) && GetWindowRect(h, out var rr))
            {
                int w = rr.Right - rr.Left, hh = rr.Bottom - rr.Top;
                if (w > MinBarWidth && hh >= 24 && hh <= 200) { rect = rr; return true; }
            }
            h = FindWindowEx(IntPtr.Zero, h, "topbar", null);
        }
        return false;
    }

    /// <summary>Group name of the first pin in WinRust's pins.log, or null when it is not an AppGroup pin.</summary>
    internal static string? FirstPinGroup()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                    @"topbar-taskband\pins.log");
            if (!File.Exists(path)) return null;
            string? first = File.ReadLines(path).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));
            if (first == null) return null;
            int bar = first.IndexOf('|');
            string cmd = bar >= 0 ? first[(bar + 1)..] : first;
            if (cmd.IndexOf("appgroup.exe", StringComparison.OrdinalIgnoreCase) < 0) return null;
            int q1 = cmd.IndexOf('"');
            if (q1 < 0) return null;
            int q2 = cmd.IndexOf('"', q1 + 1);
            if (q2 < 0) return null;
            string name = cmd.Substring(q1 + 1, q2 - q1 - 1).Trim();
            return name.Length > 0 ? name : null;
        }
        catch { return null; }
    }

    /// <summary>Slot of the first AppGroup group icon on the bar, in screen coordinates: from WinRust's slot table
    /// when it is there, otherwise from the measured bitmap.</summary>
    internal static bool TryGetGroupBlock(out RECT block, out string group)
    {
        block = default; group = "";
        if (!TryGetBarRect(out var bar)) return false;
        var slots = ReadSlots();
        if (slots.Length > 0)
        {
            int w = bar.Right - bar.Left;
            var s = slots[0];
            group = s.Name;
            block = new RECT
            {
                Left = bar.Left + (int)((long)w * s.L / 1000),
                Top = bar.Top,
                Right = bar.Left + (int)((long)w * s.R / 1000),
                Bottom = bar.Bottom
            };
            return true;
        }
        return TryGetLegacyGroupBlock(out block, out group);
    }

    /// <summary>Rectangle of the first pinned (group) icon measured from the bar bitmap, in screen coordinates.
    /// Only used for a WinRust that writes no slot table.</summary>
    internal static bool TryGetLegacyGroupBlock(out RECT block, out string group)
    {
        block = default; group = "";
        if (!TryGetBarRect(out var b)) return false;
        string? g = FirstPinGroup();
        if (g == null) return false;
        long now = Environment.TickCount64;
        if (now - _gridStamp > 1500 || !string.Equals(_gridFor, g, StringComparison.Ordinal))
        {
            _gridStamp = now;
            _gridFor = g;
            _grid = Measure(b, out _firstGroup);
        }
        for (int i = 0; i < _grid.Length; i++)
        {
            var bk = _grid[i];
            if (bk.HueBuckets < MinHueBuckets || bk.R - bk.L < MinBlockWidth) continue;
            // Only a block that belongs to the evenly spaced row of bar buttons counts: the bar also
            // paints text (CPU / network readout) on the left, and that is colourful too.
            if (!InRow(i, out int rowStart, out int rowLen)) continue;
            // The coloured pixels only cover the glyph; the clickable slot is the whole pitch, so the
            // slot ends half way to each neighbour.
            int cx = (bk.L + bk.R) / 2;
            int left = (i - 1 >= rowStart) ? ((_grid[i - 1].L + _grid[i - 1].R) / 2 + cx) / 2 : cx - 40;
            int right = (i + 1 < rowStart + rowLen) ? (cx + (_grid[i + 1].L + _grid[i + 1].R) / 2) / 2 : cx + 40;
            group = g;
            block = new RECT { Left = b.Left + left, Top = b.Top, Right = b.Left + right, Bottom = b.Bottom };
            return true;
        }
        return false;
    }

    /// <summary>Diagnostic dump of the measured blocks: index@centre(hueBuckets,row).</summary>
    internal static string DumpGrid()
    {
        if (!TryGetBarRect(out var bar)) return "no bar";
        string? g = FirstPinGroup();
        if (g == null) return "no appgroup pin";
        if (Environment.TickCount64 - _gridStamp > 1500)
        {
            _gridStamp = Environment.TickCount64;
            _gridFor = g;
            _grid = Measure(bar, out _firstGroup);
        }
        var parts = new List<string>();
        for (int i = 0; i < _grid.Length; i++)
            parts.Add($"{i}@{(_grid[i].L + _grid[i].R) / 2}({_grid[i].HueBuckets}h{(InRow(i, out _, out _) ? ",row" : "")})");
        return string.Join(" ", parts);
    }

    /// <summary>"group:&lt;name&gt;" when the cursor is on that first pinned group icon, else null.</summary>
    internal static string? GroupAt(System.Drawing.Point pt)
    {
        if (!TryGetBarRect(out var bar)) return null;
        if (pt.Y < bar.Top || pt.Y >= bar.Bottom) return null;
        if (pt.X < bar.Left || pt.X >= bar.Right) return null;
        var slots = ReadSlots();
        if (slots.Length > 0)
        {
            int w = bar.Right - bar.Left;
            int permille = (int)((long)(pt.X - bar.Left) * 1000 / w);
            foreach (var s in slots)
                if (permille >= s.L && permille <= s.R) return "group:" + s.Name;
            return null;   // on the bar but not on a group icon
        }
        if (!TryGetLegacyGroupBlock(out var blk, out var name)) return null;
        if (pt.X < blk.Left || pt.X > blk.Right) return null;
        return "group:" + name;
    }

    private static Blk[] Measure(RECT bar, out string group)
    {
        group = "";
        int w = bar.Right - bar.Left, h = bar.Bottom - bar.Top;
        if (w <= 0 || h <= 0) return Array.Empty<Blk>();
        byte[]? px = Grab(bar, w, h, out int stride);
        if (px == null) return Array.Empty<Blk>();

        int y0 = (int)(h * 0.12), y1 = (int)(h * 0.88);
        if (y1 - y0 < 4) { y0 = 0; y1 = h; }

        var std = new double[w];
        for (int x = 0; x < w; x++)
        {
            double sum = 0, sum2 = 0; int n = 0;
            for (int y = y0; y < y1; y++)
            {
                int off = y * stride + x * 4;
                double lum = 0.114 * px[off] + 0.587 * px[off + 1] + 0.299 * px[off + 2];
                sum += lum; sum2 += lum * lum; n++;
            }
            double mean = sum / n;
            std[x] = Math.Sqrt(Math.Max(0, sum2 / n - mean * mean));
        }

        var blocks = new List<Blk>();
        bool inBlock = false; int start = 0, last = 0, gap = 0;
        for (int x = 0; x < w; x++)
        {
            if (std[x] >= StdThreshold)
            {
                if (!inBlock) { inBlock = true; start = x; }
                last = x; gap = 0;
            }
            else if (inBlock)
            {
                if (++gap > 6) { blocks.Add(new Blk { L = start, R = last }); inBlock = false; gap = 0; }
            }
        }
        if (inBlock) blocks.Add(new Blk { L = start, R = last });

        for (int i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            int maxDelta = 0;
            for (int x = b.L; x <= b.R; x++)
            {
                for (int y = y0; y < y1; y++)
                {
                    int off = y * stride + x * 4;
                    int bl = px[off], gr = px[off + 1], rd = px[off + 2];
                    int d = Math.Max(rd, Math.Max(gr, bl)) - Math.Min(rd, Math.Min(gr, bl));
                    if (d > maxDelta) maxDelta = d;
                }
            }
            b.MaxDelta = maxDelta;
            b.HueBuckets = CountHueBuckets(px, stride, b.L, b.R, y0, y1);
            blocks[i] = b;
        }
        return blocks.ToArray();
    }

    /// <summary>Distinct hue buckets among the saturated pixels of a block: a group icon is a 2x2 collage
    /// of several app logos, while the Start button is one blue shape and the search / task view glyphs
    /// carry no colour at all.</summary>
    private static int CountHueBuckets(byte[] px, int stride, int x0, int x1, int y0, int y1)
    {
        var seen = new bool[12];
        int buckets = 0;
        for (int x = x0; x <= x1; x++)
        {
            for (int y = y0; y < y1; y++)
            {
                int off = y * stride + x * 4;
                int bl = px[off], gr = px[off + 1], rd = px[off + 2];
                int mx = Math.Max(rd, Math.Max(gr, bl));
                int mn = Math.Min(rd, Math.Min(gr, bl));
                if (mx < 60) continue;
                double sat = (double)(mx - mn) / mx;
                if (sat < 0.30) continue;
                double hue;
                int d = mx - mn;
                if (d == 0) continue;
                if (mx == rd) hue = 60.0 * (((gr - bl) / (double)d) % 6);
                else if (mx == gr) hue = 60.0 * ((bl - rd) / (double)d + 2);
                else hue = 60.0 * ((rd - gr) / (double)d + 4);
                if (hue < 0) hue += 360;
                int idx = (int)(hue / 30) % 12;
                if (seen[idx]) continue;
                seen[idx] = true;
                buckets++;
            }
        }
        return buckets;
    }

    /// <summary>
    /// True when block <paramref name="i"/> sits in the evenly spaced row of bar buttons and returns
    /// that row. Text readouts only ever produce a handful of unrelated gaps, so a run of at least
    /// three equally spaced blocks is the button row.
    /// </summary>
    private static bool InRow(int i, out int rowStart, out int rowLen)
    {
        rowStart = 0; rowLen = 0;
        var n = _grid.Length;
        if (n < 3) return false;
        var cx = new int[n];
        for (int k = 0; k < n; k++) cx[k] = (_grid[k].L + _grid[k].R) / 2;

        var diffs = new List<int>();
        for (int k = 1; k < n; k++)
        {
            int d = cx[k] - cx[k - 1];
            if (d >= 70 && d <= 150) diffs.Add(d);
        }
        if (diffs.Count == 0) return false;
        diffs.Sort();
        int pitch = diffs[diffs.Count / 2];
        int slack = Math.Max(6, pitch / 7);

        int bestStart = 0, bestEnd = 0;
        int k2 = 0;
        while (k2 < n - 1)
        {
            int s = k2;
            while (k2 + 1 < n && Math.Abs(cx[k2 + 1] - cx[k2] - pitch) <= slack) k2++;
            if (k2 - s > bestEnd - bestStart) { bestStart = s; bestEnd = k2; }
            if (k2 == s) k2++;
        }
        if (bestEnd - bestStart + 1 < 3) return false;
        if (i < bestStart || i > bestEnd) return false;
        rowStart = bestStart;
        rowLen = bestEnd - bestStart + 1;
        return true;
    }

    private static byte[]? Grab(RECT bar, int w, int h, out int stride)
    {
        stride = w * 4;
        IntPtr screen = IntPtr.Zero, memDc = IntPtr.Zero, bmp = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) return null;
            memDc = CreateCompatibleDC(screen);
            bmp = CreateCompatibleBitmap(screen, w, h);
            if (memDc == IntPtr.Zero || bmp == IntPtr.Zero) return null;
            old = SelectObject(memDc, bmp);
            if (!BitBlt(memDc, 0, 0, w, h, screen, bar.Left, bar.Top, SRCCOPY)) return null;

            var bi = new BITMAPINFO();
            bi.bmiHeader.biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>();
            bi.bmiHeader.biWidth = w;
            bi.bmiHeader.biHeight = -h;           // top-down
            bi.bmiHeader.biPlanes = 1;
            bi.bmiHeader.biBitCount = 32;
            bi.bmiHeader.biCompression = 0;
            var buf = new byte[stride * h];
            if (GetDIBits(memDc, bmp, 0, (uint)h, buf, ref bi, DIB_RGB_COLORS) == 0) return null;
            return buf;
        }
        catch { return null; }
        finally
        {
            if (memDc != IntPtr.Zero && old != IntPtr.Zero) SelectObject(memDc, old);
            if (bmp != IntPtr.Zero) DeleteObject(bmp);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen);
        }
    }

    // ---- asking AppGroup directly -------------------------------------------------------------
    // The bar belongs to another process and does not answer UI Automation, so a synthetic click is the only
    // way to "press" its icon - and on WinRust an injected click is what keeps failing. AppGroup's popup
    // itself accepts the same message its taskbar shortcut sends ("<group>|x,y" over WM_COPYDATA), so the
    // extension states the intent instead of imitating the mouse.

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);

    private const uint WM_COPYDATA = 0x004A;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    /// <summary>dwData value that tells AppGroup "open this group, but nobody clicked anything".</summary>
    private const int HoverCopyDataKind = 101;

    /// <summary>Handle of AppGroup's popup window, or zero when it is not up (it is hidden, not destroyed).</summary>
    internal static IntPtr FindPopupWindow() => FindWindowW(null, "Popup Window");

    /// <summary>dwData value that tells AppGroup "the primary button went down on the bar at this point".</summary>
    private const int BarClickCopyDataKind = 102;

    /// <summary>
    /// topbar runs elevated, so AppGroup's low-level mouse hook and its GetAsyncKeyState polling cannot observe
    /// clicks on the bar. This extension owns its own polling thread, whose key-state reads are still valid:
    /// it reports each press on a bar surface so the host can dismiss/switch its popup. Best effort, no launch.
    /// </summary>
    internal static void NotifyBarClick(int x, int y)
    {
        IntPtr hwnd = FindPopupWindow();
        if (hwnd == IntPtr.Zero) return;
        string message = "bar|" + x + "," + y;
        var cds = new COPYDATASTRUCT
        {
            dwData = (IntPtr)BarClickCopyDataKind,
            cbData = (message.Length + 1) * 2,
            lpData = Marshal.StringToHGlobalUni(message)
        };
        try
        {
            IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf<COPYDATASTRUCT>());
            try
            {
                Marshal.StructureToPtr(cds, p, false);
                SendMessageTimeoutW(hwnd, WM_COPYDATA, IntPtr.Zero, p, SMTO_ABORTIFHUNG, 300, out _);
                AppendLog($"[bar-click] {x},{y}");
            }
            finally { Marshal.FreeHGlobal(p); }
        }
        catch { }
        finally { Marshal.FreeHGlobal(cds.lpData); }
    }


    /// <summary>Tells AppGroup's popup to open <paramref name="group"/> anchored at the given screen point.
    /// Returns false when the popup window cannot be reached, so the caller can fall back to a click.</summary>
    internal static bool OpenGroup(string group, int x, int y)
    {
        IntPtr hwnd = FindPopupWindow();
        if (hwnd == IntPtr.Zero) { FallbackLaunch(group, "no-popup-window"); return true; }
        string message = group + "|" + x + "," + y;
        var cds = new COPYDATASTRUCT
        {
            dwData = (IntPtr)HoverCopyDataKind,   // 101: "open, but not because a mouse button was pressed"
            cbData = (message.Length + 1) * 2,
            lpData = Marshal.StringToHGlobalUni(message)
        };
        try
        {
            IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf<COPYDATASTRUCT>());
            try
            {
                Marshal.StructureToPtr(cds, p, false);
                IntPtr sent = SendMessageTimeoutW(hwnd, WM_COPYDATA, IntPtr.Zero, p, SMTO_ABORTIFHUNG, 2000, out _);
                // 宿主窗口没有安装子类化时消息会被直接丢弃（返回 0 / 超时），此时走命令行这条稳定通道
                if (sent == IntPtr.Zero) { FallbackLaunch(group, "send-message-failed"); return true; }
                return true;
            }
            finally { Marshal.FreeHGlobal(p); }
        }
        finally { Marshal.FreeHGlobal(cds.lpData); }
    }

    /// <summary>通过 "AppGroup.exe &lt;group&gt;" 复用宿主已有的单实例转发通道打开分组。</summary>
    private static void FallbackLaunch(string group, string why)
    {
        try
        {
            string exe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? "";
            if (exe.Length == 0) return;
            var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add(group);
            System.Diagnostics.Process.Start(psi);
            AppendLog("[fallback] " + why + " -> " + Path.GetFileName(exe) + " " + group);
        }
        catch (Exception ex) { AppendLog("[fallback-ex] " + ex.Message); }
    }

    private static void AppendLog(string line)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"AppGroup\Extension\HoverOpen");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "hoverdiag.txt"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + line + "\r\n");
        }
        catch { }
    }

    /// <summary>"group:work" -> "work".</summary>
    internal static string? GroupNameOf(string path) =>
        path.StartsWith("group:", StringComparison.Ordinal) && path.Length > 6 ? path.Substring(6) : null;
}
