using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>
/// Значки, которые программа сама поставила своему окну. Программа может менять их на ходу (например, под тему),
/// а в файле программы значок остаётся прежним. Если значок окна заметно отличается от обычного, показываем его.
/// </summary>
internal static class WindowIcons
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO { public int fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr AskIcon(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, uint step, IntPtr brush, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);

    /// <summary>Насколько в среднем (из 255) должны отличаться рисунки, чтобы считать значок другим.
    /// Один и тот же значок в разных размерах даёт до 9, смена цвета фона — от 15.</summary>
    private const double Threshold = 12;
    private const int Sample = 16;

    private sealed class Reading
    {
        public string Key = "";
        public bool Failed;          // прочитать не вышло: оставить как было
        public ulong Hash;           // 0 — своего значка нет, показывать обычный
        public byte[]? Pixels;
        public int Width, Height;
    }

    private static readonly Dictionary<string, (ulong hash, ImageSource image)> Shown = new(); // только поток интерфейса
    private static readonly Dictionary<string, (ulong raw, bool differs)> Judged = new();      // только фоновый проход
    private static DispatcherTimer? _timer;
    private static bool _busy;

    public static event Action? Changed;

    public static ImageSource? For(string key) => Shown.TryGetValue(key, out var icon) ? icon.image : null;
    public static ulong Stamp(string key) => Shown.TryGetValue(key, out var icon) ? icon.hash : 0;

    public static void Start()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _timer.Tick += async (_, _) => await PassAsync();
        _timer.Start();
    }

    private static async Task PassAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            // У папок Проводника свои значки, у программ из Магазина значок окна другого вида: их не трогаем.
            List<WinInfo> windows = WindowTracker.Snapshot().GroupBy(w => w.Key).Select(g => g.First())
                .Where(w => !w.Aumid.Contains('!') && !w.ExePath.EndsWith(@"\explorer.exe", StringComparison.OrdinalIgnoreCase)).ToList();
            List<Reading> readings = await Task.Run(() => windows.Select(Read).ToList());

            bool changed = false;
            var alive = windows.Select(w => w.Key).ToHashSet();
            foreach (string gone in Shown.Keys.Where(k => !alive.Contains(k)).ToList()) { Shown.Remove(gone); changed = true; }
            foreach (Reading r in readings)
            {
                if (r.Failed || Stamp(r.Key) == r.Hash) continue;
                if (r.Hash == 0 || r.Pixels == null) Shown.Remove(r.Key);
                else
                {
                    var bitmap = new WriteableBitmap(r.Width, r.Height);
                    using (Stream stream = bitmap.PixelBuffer.AsStream()) stream.Write(r.Pixels, 0, r.Pixels.Length);
                    bitmap.Invalidate();
                    Shown[r.Key] = (r.Hash, bitmap);
                }
                changed = true;
                Log.Write("Значок окна: " + System.IO.Path.GetFileName(r.Key) + (r.Hash == 0 ? " — обычный" : $" — свой, {r.Width}×{r.Height}"));
            }
            if (changed) Changed?.Invoke();
        }
        catch (Exception ex) { Log.Write("Значки окон: " + ex.Message); }
        finally { _busy = false; }
    }

    private static Reading Read(WinInfo window)
    {
        var reading = new Reading { Key = window.Key };
        try
        {
            // WM_GETICON, большой значок; зависшее окно не ждём.
            if (AskIcon(window.Hwnd, 0x007F, new IntPtr(1), IntPtr.Zero, 0x0002 /* SMTO_ABORTIFHUNG */, 150, out IntPtr icon) == IntPtr.Zero) { reading.Failed = true; return reading; }
            if (icon == IntPtr.Zero) return reading;
            var (pixels, w, h) = Render(icon);
            if (pixels == null) { reading.Failed = true; return reading; }

            ulong hash = 14695981039346656037;
            foreach (byte b in pixels) hash = (hash ^ b) * 1099511628211;
            if (hash == 0) hash = 1;
            if (!Judged.TryGetValue(window.Key, out var judged) || judged.raw != hash)
            {
                judged = (hash, Differs(window, pixels, w, h));
                Judged[window.Key] = judged;
            }
            if (!judged.differs) return reading;
            reading.Hash = hash; reading.Pixels = pixels; reading.Width = w; reading.Height = h;
        }
        catch (Exception ex) { reading.Failed = true; Log.Write("Значок окна " + window.Key + ": " + ex.Message); }
        return reading;
    }

    /// <summary>Отличается ли значок окна от обычного. Сравниваем и с крупным, и с таким же по размеру: мелкие варианты часто нарисованы иначе.</summary>
    private static bool Differs(WinInfo window, byte[] pixels, int w, int h)
    {
        string source = window.Aumid.Length > 0 ? @"shell:AppsFolder\" + window.Aumid : window.ExePath;
        byte[]? own = ShellIcons.Fit((pixels, w, h), Sample).Item1;
        if (own == null) return false;
        bool any = false;
        foreach (int size in new[] { 256, w })
        {
            byte[]? usual = ShellIcons.Fit(ShellIcons.Pixels(source, size), Sample).Item1;
            if (usual == null || usual.Length != own.Length) continue;
            any = true;
            long sum = 0;
            for (int i = 0; i < own.Length; i++) sum += Math.Abs(own[i] - usual[i]);
            if ((double)sum / own.Length < Threshold) return false;
        }
        return any || w >= 32; // обычного значка нет вовсе — свой лучше пустого места
    }

    /// <summary>Рисует значок в растр его собственного размера. Описатель чужой и может исчезнуть, поэтому копируем сразу.</summary>
    private static (byte[]?, int, int) Render(IntPtr icon)
    {
        if (!GetIconInfo(icon, out ICONINFO info)) return (null, 0, 0);
        int w = 0, h = 0;
        try
        {
            if (info.hbmColor != IntPtr.Zero && GetObject(info.hbmColor, Marshal.SizeOf<BITMAP>(), out BITMAP color) != 0) { w = color.bmWidth; h = Math.Abs(color.bmHeight); }
        }
        finally
        {
            if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor);
            if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask);
        }
        if (w < 16 || h < 16 || w > 512 || h > 512) return (null, 0, 0);

        IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return (null, 0, 0);
        var header = new BITMAPINFOHEADER { biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        IntPtr bitmap = CreateDIBSection(dc, ref header, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (bitmap == IntPtr.Zero) { DeleteDC(dc); return (null, 0, 0); }
        IntPtr old = SelectObject(dc, bitmap);
        try
        {
            if (!DrawIconEx(dc, 0, 0, icon, w, h, 0, IntPtr.Zero, 0x3 /* DI_NORMAL */)) return (null, 0, 0);
            var pixels = new byte[w * h * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            bool alpha = false, colored = false;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i + 3] != 0) alpha = true;
                if ((pixels[i] | pixels[i + 1] | pixels[i + 2]) != 0) colored = true;
            }
            if (!alpha && !colored) return (null, 0, 0);
            // У старых значков нет прозрачности: непрозрачно всё, что нарисовано.
            if (!alpha)
                for (int i = 0; i < pixels.Length; i += 4)
                    if ((pixels[i] | pixels[i + 1] | pixels[i + 2]) != 0) pixels[i + 3] = 255;
            return (pixels, w, h);
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }
}
