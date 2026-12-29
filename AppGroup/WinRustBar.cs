#nullable enable
using System;
using System.Runtime.InteropServices;

namespace AppGroup;

/// <summary>
/// The WinRust bar ("topbar") draws the taskbar itself and keeps Explorer's Shell_TrayWnd hidden. Two things that hold
/// for Explorer's taskbar therefore do not describe what the user clicks:
///  - Explorer's bar still lists the pinned buttons in its (invisible) UI Automation tree, so looking a group up there
///    returns a button position that is not where the icon sits on screen;
///  - the AppBar state Explorer reports (edge, auto-hide) can differ from where WinRust actually placed the bar.
/// These helpers describe the bar that is really on screen, so the popup can sit next to it.
/// </summary>
internal static class WinRustBar {
    private const string BarClass = "topbar";
    private const long CacheMs = 400;

    private static readonly object Gate = new();
    private static NativeMethods.RECT _rect;
    private static bool _found;
    private static long _stamp;

    public static bool IsActive => TryGet(out _);

    /// <summary>Screen rectangle of the visible WinRust bar. False when WinRust is not hosting the taskbar.</summary>
    public static bool TryGet(out NativeMethods.RECT barRect) {
        long now = Environment.TickCount64;
        lock (Gate) {
            if (now - _stamp < CacheMs) { barRect = _rect; return _found; }
            _found = FindBar(out _rect);
            _stamp = now;
            barRect = _rect;
            return _found;
        }
    }

    public static bool Contains(NativeMethods.POINT p) {
        if (!TryGet(out NativeMethods.RECT r)) return false;
        return p.X >= r.left && p.X < r.right && p.Y >= r.top && p.Y < r.bottom;
    }

    /// <summary>
    /// True when one of WinRust's interactive flyouts (tray overflow, Alt-Tab, generic flyout) owns the foreground.
    /// Clicks on those surfaces do not reach the low-level mouse hook path the same way and the cursor stays on the
    /// bar, so the watchdog needs this explicit signal to dismiss a group popup. Tooltips and hover previews are
    /// deliberately excluded: they appear while merely hovering and must not close the popup.
    /// </summary>
    public static bool IsInteractiveFlyoutForeground() {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        var cls = new System.Text.StringBuilder(64);
        NativeMethods.GetClassName(fg, cls, 64);
        string c = cls.ToString();
        return c == "topbar_fly" || c == "topbar_trayfly" || c == "topbar_alttab";
    }

    // ───────────── which group's icon sits at a given x ─────────────

    private static readonly object SlotGate = new();
    private static (string name, int left, int right)[] _slots = Array.Empty<(string, int, int)>();
    private static long _slotStamp;
    private static DateTime _slotFileStamp = DateTime.MinValue;

    /// <summary>
    /// The group whose icon covers this screen x, according to the slot table the AppGroup integration in WinRust
    /// exports (%APPDATA%\topbar-taskband\appgroup-slots.txt: one "name|left|right" per line, thousandths of the bar
    /// width). False when the point is not on a group icon — bar background, a plain pinned app, or no table yet.
    /// </summary>
    public static bool TryGetSlotGroup(int x, out string group) {
        group = "";
        if (!TryGet(out NativeMethods.RECT bar)) return false;
        int w = bar.right - bar.left;
        if (w <= 0) return false;
        var slots = Slots();
        if (slots.Length == 0) return false;
        int permille = (int)Math.Round((x - bar.left) * 1000.0 / w);
        foreach (var s in slots) {
            if (permille >= s.left && permille <= s.right) { group = s.name; return true; }
        }
        return false;
    }

    private static (string name, int left, int right)[] Slots() {
        long now = Environment.TickCount64;
        lock (SlotGate) {
            if (now - _slotStamp < 500) return _slots;
            _slotStamp = now;
            try {
                string path = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "topbar-taskband", "appgroup-slots.txt");
                if (!System.IO.File.Exists(path)) { _slots = Array.Empty<(string, int, int)>(); return _slots; }
                var stamp = System.IO.File.GetLastWriteTimeUtc(path);
                if (stamp == _slotFileStamp && _slots.Length > 0) return _slots;
                _slotFileStamp = stamp;
                var list = new System.Collections.Generic.List<(string, int, int)>();
                foreach (string raw in System.IO.File.ReadAllLines(path)) {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] parts = line.Split('|');
                    if (parts.Length < 3) continue;
                    if (int.TryParse(parts[1].Trim(), out int l) && int.TryParse(parts[2].Trim(), out int r))
                        list.Add((parts[0].Trim(), l, r));
                }
                _slots = list.ToArray();
                return _slots;
            }
            catch { _slots = Array.Empty<(string, int, int)>(); return _slots; }
        }
    }

    private static bool FindBar(out NativeMethods.RECT barRect) {
        barRect = default;
        IntPtr h = IntPtr.Zero;
        while ((h = NativeMethods.FindWindowEx(IntPtr.Zero, h, BarClass, null)) != IntPtr.Zero) {
            if (!NativeMethods.IsWindowVisible(h)) continue;
            if (!NativeMethods.GetWindowRect(h, out NativeMethods.RECT r)) continue;
            int w = r.right - r.left, ht = r.bottom - r.top;
            // the bar itself is a long, thin strip; WinRust's other windows use their own window classes
            if (w >= 200 && ht >= 16 && ht <= 300) { barRect = r; return true; }
            if (ht >= 200 && w >= 16 && w <= 300) { barRect = r; return true; }
        }
        return false;
    }

    public enum Edge { Top, Bottom, Left, Right }

    /// <summary>Which screen edge the bar is docked to.</summary>
    public static Edge EdgeOf(NativeMethods.RECT bar, NativeMethods.RECT monitor) {
        const int tolerance = 4;
        if (bar.bottom >= monitor.bottom - tolerance && bar.bottom - bar.top < monitor.bottom - monitor.top) return Edge.Bottom;
        if (bar.top <= monitor.top + tolerance) return Edge.Top;
        if (bar.left <= monitor.left + tolerance) return Edge.Left;
        if (bar.right >= monitor.right - tolerance) return Edge.Right;
        return Edge.Bottom;
    }

    // ───────────── the bar's own backing colour ─────────────

    private const long ColorCacheMs = 1500;
    private static Windows.UI.Color _color;
    private static bool _hasColor;
    private static long _colorStamp;

    /// <summary>
    /// The shade the bar paints behind its icons, as it appears on screen. WinRust draws its palette's background at the
    /// chosen bar opacity (a per-pixel-alpha layered window), so the final shade also depends on what is behind the bar.
    /// Reading the screen is the only way to get exactly the same colour (and it keeps working for a custom palette,
    /// a template, or "follow Windows"), which is what makes a popup next to it look like one piece with the taskbar.
    /// </summary>
    public static bool TryGetBarColor(out Windows.UI.Color color) {
        long now = Environment.TickCount64;
        lock (Gate) {
            if (now - _colorStamp >= ColorCacheMs) {
                _colorStamp = now;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                _hasColor = SampleBarColor(out _color);
                LastSampleMs = sw.ElapsedMilliseconds;
            }
            color = _color;
            return _hasColor;
        }
    }

    /// <summary>How long the most recent screen sampling took (diagnostics only).</summary>
    public static long LastSampleMs { get; private set; }

    /// <summary>Whether text has to be light on that colour.</summary>
    public static bool IsDark(Windows.UI.Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0 < 0.5;

    private static bool SampleBarColor(out Windows.UI.Color color) {
        color = default;
        if (!TryGet(out NativeMethods.RECT bar)) return false;
        int w = bar.right - bar.left, h = bar.bottom - bar.top;
        if (w < 40 || h < 16) return false;

        // One BitBlt into a memory bitmap, then read the pixels there. Calling GetPixel once per pixel straight on the
        // screen DC forces a GPU readback each time and took 12 s on this machine; a single blit takes milliseconds.
        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return false;
        IntPtr memDc = IntPtr.Zero, dib = IntPtr.Zero, oldBitmap = IntPtr.Zero;
        try {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return false;

            var info = new BITMAPINFO();
            info.bmiHeader.biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER));
            info.bmiHeader.biWidth = w;
            info.bmiHeader.biHeight = -h;      // top-down rows, so row 0 is the bar's first row
            info.bmiHeader.biPlanes = 1;
            info.bmiHeader.biBitCount = 32;
            info.bmiHeader.biCompression = 0;  // BI_RGB

            dib = CreateDIBSection(memDc, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return false;
            oldBitmap = SelectObject(memDc, dib);
            if (!BitBlt(memDc, 0, 0, w, h, screenDc, bar.left, bar.top, 0x00CC0020 /* SRCCOPY */)) return false;

            var red = new System.Collections.Generic.List<int>(w * 3);
            var green = new System.Collections.Generic.List<int>(w * 3);
            var blue = new System.Collections.Generic.List<int>(w * 3);
            int stride = w * 4;
            for (int i = 1; i <= 3; i++) {
                int rowOffset = (h * i / 4) * stride;
                for (int x = 4; x < w - 4; x += 2) {
                    int px = Marshal.ReadInt32(bits, rowOffset + x * 4);   // 0xAARRGGBB
                    blue.Add(px & 0xFF);
                    green.Add((px >> 8) & 0xFF);
                    red.Add((px >> 16) & 0xFF);
                }
            }
            if (red.Count < 16) return false;
            red.Sort(); green.Sort(); blue.Sort();
            int mid = red.Count / 2;
            color = Windows.UI.Color.FromArgb(255, (byte)red[mid], (byte)green[mid], (byte)blue[mid]);
            return true;
        }
        finally {
            if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO {
        public BITMAPINFOHEADER bmiHeader;
        public int bmiColors;
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO bmi, uint usage, out IntPtr bits,
        IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);
}
