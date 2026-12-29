using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace SpaceDesk;

/// <summary>Один значок программы в области уведомлений.</summary>
internal sealed class TrayIcon
{
    public IntPtr Hwnd;
    public uint Uid, Callback, Version;
    public Guid Guid;
    public string Tip = "";
    public string Process = "";
    public bool Hidden;
    public byte[]? Pixels;   // BGRA, 32 × 32
    public string Title => Tip.Length > 0 ? Tip.Split('\n')[0].Trim() : Process;
}

/// <summary>
/// Собственный приёмник значков области уведомлений.
/// Программы отправляют значки окну класса Shell_TrayWnd, которое стоит выше остальных; оболочка создаёт такое окно,
/// запоминает значки и пересылает каждое сообщение настоящей панели задач, чтобы та оставалась в рабочем состоянии.
/// Переработано на основе ManagedShell, файл TrayService.cs (https://github.com/cairoshell/ManagedShell, лицензия Apache 2.0): код изменён —
/// свои структуры и хранение значков, пересылка с ограничением ожидания, таймер вместо перехвата событий. Текст лицензии — в THIRD-PARTY-LICENSES.txt.
/// </summary>
internal static class TrayHost
{
    private const int IconSize = 32;
    private const uint WM_COPYDATA = 0x004A, WM_ACTIVATEAPP = 0x001C, WM_COMMAND = 0x0111, WM_USER = 0x0400, WM_WINDOWPOSCHANGED = 0x0047;

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }

    // Структура в том виде, в каком её передаёт shell32: описатели 32-разрядные даже в 64-разрядной системе.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public uint hWnd, uID, uFlags, uCallbackMessage, hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public uint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLTRAYDATA { public int dwUnknown; public uint dwMessage; public NOTIFYICONDATA nid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONIDENTIFIER { public int dwMagic, dwMessage, cbSize, dwPadding; public uint hWnd, uID; public Guid guidItem; }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassW(ref WNDCLASS wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string? title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SendNotifyMessageW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint pid);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, uint step, IntPtr brush, uint flags);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);

    // Системные значки Windows (звук, сеть, питание, «Провести собрание»): у оболочки для них свои элементы в полосе.
    private static readonly HashSet<Guid> SystemIcons = new()
    {
        new Guid("7820ae73-23e3-4229-82c1-e41cb67d5b9c"), new Guid("7820ae74-23e3-4229-82c1-e41cb67d5b9c"),
        new Guid("7820ae75-23e3-4229-82c1-e41cb67d5b9c"), new Guid("7820ae83-23e3-4229-82c1-e41cb67d5b9c"),
    };

    private static WndProcDelegate? _proc; // ссылка, чтобы делегат не собрал сборщик мусора
    private static IntPtr _tray, _notify, _real;
    private static DispatcherTimer? _monitor;
    private static readonly List<TrayIcon> Icons = new();

    public static IntPtr Hwnd => _tray;
    public static bool Running => _tray != IntPtr.Zero;
    /// <summary>Место кнопки-стрелки на экране: программы спрашивают, где их значок, чтобы открыть своё окно рядом.</summary>
    public static Native.RECT Area;
    public static event Action? Changed;

    public static List<TrayIcon> Visible()
    {
        Icons.RemoveAll(i => !IsWindow(i.Hwnd));
        return Icons.Where(i => !i.Hidden && !SystemIcons.Contains(i.Guid)).ToList();
    }

    /// <summary>Настоящая панель задач Windows (не наше окно-приёмник).</summary>
    public static IntPtr RealTray()
    {
        IntPtr hwnd = Native.FindWindow("Shell_TrayWnd", null);
        while (hwnd != IntPtr.Zero && hwnd == _tray) hwnd = Native.FindWindowEx(IntPtr.Zero, hwnd, "Shell_TrayWnd", null);
        return hwnd;
    }

    public static void Start()
    {
        if (Running) return;
        try
        {
            IntPtr instance = GetModuleHandleW(null);
            _proc = WndProc;
            var trayClass = new WNDCLASS { style = 0x8, lpfnWndProc = _proc, hInstance = instance, lpszClassName = "Shell_TrayWnd" };
            ushort trayAtom = RegisterClassW(ref trayClass);
            int error = Marshal.GetLastWin32Error();
            var notifyClass = new WNDCLASS { style = 0x8, lpfnWndProc = _proc, hInstance = instance, lpszClassName = "TrayNotifyWnd" };
            RegisterClassW(ref notifyClass);

            int width = GetSystemMetrics(0);
            _real = RealTray();
            // WS_POPUP | WS_CLIPCHILDREN | WS_CLIPSIBLINGS; WS_EX_TOPMOST | WS_EX_TOOLWINDOW. Окно никогда не показывается.
            _tray = CreateWindowExW(0x8 | 0x80, "Shell_TrayWnd", "", 0x80000000 | 0x02000000 | 0x04000000, 0, 0, width, 30, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (_tray == IntPtr.Zero)
            {
                Log.Write($"Трей: окно-приёмник создать не удалось (класс {trayAtom}, ошибки {error} / {Marshal.GetLastWin32Error()})");
                return;
            }
            _notify = CreateWindowExW(0, "TrayNotifyWnd", null, 0x40000000 | 0x02000000 | 0x04000000, 0, 0, width, 30, _tray, IntPtr.Zero, instance, IntPtr.Zero);

            Raise();
            _monitor = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _monitor.Tick += (_, _) => { if (Native.FindWindow("Shell_TrayWnd", null) != _tray) Raise(); };
            _monitor.Start();

            // Программы по этому сообщению заново отправляют свои значки — теперь они придут к нам.
            Broadcast();
            Log.Write($"Трей: приёмник значков запущен, настоящая панель задач {(_real != IntPtr.Zero ? "найдена" : "не найдена")}");
        }
        catch (Exception ex) { Log.Write("Трей: " + ex); }
    }

    public static void Stop()
    {
        if (!Running) return;
        _monitor?.Stop();
        if (_notify != IntPtr.Zero) DestroyWindow(_notify);
        DestroyWindow(_tray);
        _tray = _notify = IntPtr.Zero;
        Broadcast(); // значки возвращаются на панель задач Windows
    }

    private static void Broadcast()
    {
        uint msg = RegisterWindowMessageW("TaskbarCreated");
        if (msg != 0) SendNotifyMessageW(new IntPtr(0xFFFF), msg, IntPtr.Zero, IntPtr.Zero);
    }

    public static IntPtr OwnTray => _tray;

    /// <summary>Опускает приёмник ниже настоящей панели задач. false — приёмника нет, уступать нечего.</summary>
    public static bool StepAside()
    {
        if (_tray == IntPtr.Zero) return false;
        IntPtr real = RealTray();
        if (real == IntPtr.Zero) return false;
        const uint Keep = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE;
        Native.SetWindowPos(_tray, new IntPtr(1) /* вниз */, 0, 0, 0, 0, Keep);
        if (Native.FindWindow("Shell_TrayWnd", null) == _tray) Native.SetWindowPos(real, new IntPtr(-1), 0, 0, 0, 0, Keep);
        return true;
    }

    public static void StepBack() => Raise();

    private static void Raise()
    {
        IntPtr real = RealTray();
        if (real != IntPtr.Zero) Native.SetWindowPos(real, new IntPtr(1) /* вниз */, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        Native.SetWindowPos(_tray, new IntPtr(-1) /* поверх всех */, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == WM_COPYDATA && lParam != IntPtr.Zero && hwnd == _tray)
            {
                var copy = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
                long kind = copy.dwData.ToInt64();
                if (kind == 1 && copy.cbData >= Marshal.SizeOf<SHELLTRAYDATA>())
                {
                    var data = Marshal.PtrToStructure<SHELLTRAYDATA>(copy.lpData);
                    bool handled = OnIcon(data.dwMessage, data.nid);
                    IntPtr forwarded = Forward(hwnd, msg, wParam, lParam);
                    return handled ? new IntPtr(1) : forwarded;
                }
                if (kind == 3 && copy.cbData >= Marshal.SizeOf<ICONIDENTIFIER>())
                {
                    var id = Marshal.PtrToStructure<ICONIDENTIFIER>(copy.lpData);
                    bool ours = Icons.Any(i => (id.guidItem != Guid.Empty && i.Guid == id.guidItem) || (i.Hwnd == Handle(id.hWnd) && i.Uid == id.uID));
                    if (ours && Area.Width > 0)
                    {
                        if (id.dwMessage == 1) return Pack(Area.Left, Area.Top);
                        if (id.dwMessage == 2) return Pack(Area.Right, Area.Bottom);
                    }
                }
            }
            else if (msg == WM_WINDOWPOSCHANGED && hwnd == _tray)
            {
                // Окно-приёмник не должно становиться видимым.
                long style = Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE).ToInt64();
                if ((style & 0x10000000) != 0) Native.SetWindowLongPtr(hwnd, Native.GWL_STYLE, new IntPtr(style & ~0x10000000L));
            }
        }
        catch (Exception ex) { Log.Write("Трей, сообщение: " + ex.Message); }

        if (hwnd == _tray && (msg == WM_COPYDATA || msg == WM_ACTIVATEAPP || msg == WM_COMMAND || msg >= WM_USER))
            return Forward(hwnd, msg, wParam, lParam);
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static IntPtr Forward(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_real == IntPtr.Zero || !IsWindow(_real)) _real = RealTray();
        if (_real == IntPtr.Zero) return DefWindowProcW(hwnd, msg, wParam, lParam);
        if (msg == WM_USER + 372) { Native.PostMessage(_real, msg, wParam, lParam); return DefWindowProcW(hwnd, msg, wParam, lParam); }
        IntPtr answer = IntPtr.Zero;
        Alive.Do("трей", () => Native.SendMessageTimeout(_real, msg, wParam, lParam, 0x0002 /* зависший Проводник не ждём */, 1500, out answer));
        return answer;
    }

    private static IntPtr Handle(uint value) => new(unchecked((int)value));
    private static IntPtr Pack(int low, int high) => new(unchecked((int)(((uint)high << 16) | ((uint)low & 0xFFFF))));

    private static bool OnIcon(uint message, NOTIFYICONDATA nid)
    {
        IntPtr hwnd = Handle(nid.hWnd);
        bool byGuid = (nid.uFlags & 0x20) != 0 && nid.guidItem != Guid.Empty;
        TrayIcon? icon = Icons.FirstOrDefault(i => (byGuid && i.Guid == nid.guidItem) || (hwnd != IntPtr.Zero && i.Hwnd == hwnd && i.Uid == nid.uID));

        switch (message)
        {
            case 0: // добавить
            case 1: // изменить
                bool added = false;
                if (icon == null)
                {
                    if (hwnd == IntPtr.Zero) return false;
                    icon = new TrayIcon { Hwnd = hwnd, Uid = nid.uID, Process = ProcessName(hwnd) };
                    Icons.Add(icon);
                    added = true;
                }
                if (hwnd != IntPtr.Zero) { icon.Hwnd = hwnd; icon.Uid = nid.uID; }
                if (byGuid) icon.Guid = nid.guidItem;
                if ((nid.uFlags & 0x1) != 0) icon.Callback = nid.uCallbackMessage;
                if ((nid.uFlags & 0x4) != 0 && !string.IsNullOrEmpty(nid.szTip)) icon.Tip = nid.szTip;
                if ((nid.uFlags & 0x8) != 0 && (nid.dwStateMask & 1) != 0) icon.Hidden = (nid.dwState & 1) != 0;
                if ((nid.uFlags & 0x2) != 0 && nid.hIcon != 0) icon.Pixels = Render(Handle(nid.hIcon)) ?? icon.Pixels;
                Changed?.Invoke();
                // Изменение значка, которого у нас ещё не было: сообщаем об ошибке, программа добавит его заново.
                return !(added && message == 1);
            case 2: // удалить
                if (icon == null) return false;
                Icons.Remove(icon);
                Changed?.Invoke();
                return true;
            case 4: // версия протокола
                if (icon == null) return false;
                if (nid.uVersion <= 4) icon.Version = nid.uVersion;
                return true;
            default:
                return icon != null;
        }
    }

    private static string ProcessName(IntPtr hwnd)
    {
        try
        {
            Native.GetWindowThreadProcessId(hwnd, out uint pid);
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch { return ""; }
    }

    /// <summary>Рисует значок в растр 32 × 32 (BGRA). Описатель значка чужой и может исчезнуть, поэтому копируем сразу.</summary>
    private static byte[]? Render(IntPtr hIcon)
    {
        IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return null;
        var header = new BITMAPINFOHEADER { biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = IconSize, biHeight = -IconSize, biPlanes = 1, biBitCount = 32 };
        IntPtr bitmap = CreateDIBSection(dc, ref header, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (bitmap == IntPtr.Zero) { DeleteDC(dc); return null; }
        IntPtr old = SelectObject(dc, bitmap);
        try
        {
            if (!DrawIconEx(dc, 0, 0, hIcon, IconSize, IconSize, 0, IntPtr.Zero, 0x3 /* DI_NORMAL */)) return null;
            byte[] pixels = new byte[IconSize * IconSize * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            bool anyAlpha = false, anyColor = false;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i + 3] != 0) anyAlpha = true;
                if (pixels[i] != 0 || pixels[i + 1] != 0 || pixels[i + 2] != 0) anyColor = true;
            }
            if (!anyAlpha && !anyColor) return null;
            // У старых значков нет прозрачности: считаем непрозрачным всё, что нарисовано.
            if (!anyAlpha)
                for (int i = 0; i < pixels.Length; i += 4)
                    if (pixels[i] != 0 || pixels[i + 1] != 0 || pixels[i + 2] != 0) pixels[i + 3] = 255;
            return pixels;
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }

    /// <summary>Значок целиком белый или серый (рассчитан на тёмную панель задач).</summary>
    private static bool IsLightMono(byte[] p)
    {
        int seen = 0, light = 0;
        for (int i = 0; i < p.Length; i += 4)
        {
            int a = p[i + 3];
            if (a < 60) continue;
            // цвета умножены на прозрачность: возвращаем исходные
            int b = p[i] * 255 / a, g = p[i + 1] * 255 / a, r = p[i + 2] * 255 / a;
            int max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            seen++;
            if (max - min < 36 && max > 150) light++;
        }
        return seen > 0 && light >= seen * 0.92;
    }

    public static ImageSource? Image(TrayIcon icon, bool dark)
    {
        if (icon.Pixels == null) return null;
        try
        {
            byte[] pixels = icon.Pixels;
            if (!dark && IsLightMono(pixels))
            {
                // На светлой панели белый значок не виден: перекрашиваем его в цвет текста, форма остаётся.
                pixels = (byte[])pixels.Clone();
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    int a = pixels[i + 3];
                    pixels[i] = (byte)(0x1A * a / 255); pixels[i + 1] = (byte)(0x18 * a / 255); pixels[i + 2] = (byte)(0x17 * a / 255);
                }
            }
            var bitmap = new WriteableBitmap(IconSize, IconSize);
            using (Stream stream = bitmap.PixelBuffer.AsStream()) stream.Write(pixels, 0, pixels.Length);
            bitmap.Invalidate();
            return bitmap;
        }
        catch { return null; }
    }

    /// <summary>Передаёт программе нажатие на её значок: 0 — левая кнопка, 1 — правая, 2 — двойное нажатие.</summary>
    public static void Click(TrayIcon icon, int kind)
    {
        if (!IsWindow(icon.Hwnd)) { Icons.Remove(icon); Changed?.Invoke(); return; }
        Native.GetWindowThreadProcessId(icon.Hwnd, out uint pid);
        AllowSetForegroundWindow(pid);
        Native.GetCursorPos(out Native.POINT p);
        IntPtr wParam = icon.Version > 3 ? Pack(p.X, p.Y) : new IntPtr(icon.Uid);
        void Send(uint message)
        {
            uint high = icon.Version > 3 ? icon.Uid : 0;
            SendNotifyMessageW(icon.Hwnd, icon.Callback, wParam, new IntPtr(unchecked((int)(message | (high << 16)))));
        }
        if (kind == 0) { Send(0x201); Send(0x202); if (icon.Version >= 3) Send(WM_USER); }
        else if (kind == 1) { Send(0x204); Send(0x205); if (icon.Version >= 3) Send(0x7B); }
        else { Send(0x203); Send(0x202); }
    }

    public static string DebugState() =>
        $"Трей: приёмник {(Running ? "работает" : "не запущен")}, наше окно первое: {Native.FindWindow("Shell_TrayWnd", null) == _tray}, значков {Icons.Count}: " +
        string.Join("; ", Icons.Select(i => $"{i.Title} [{i.Process}, {i.Guid.ToString()[..8]}, версия {i.Version}{(i.Hidden ? ", скрыт" : "")}{(i.Pixels == null ? ", без картинки" : "")}]"));
}

/// <summary>Обои по времени суток: дневные и ночные, смена по восходу и закату или по часам.</summary>
internal static class Wallpaper
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint action, uint param, string value, uint flags);

    private static bool _locating;
    public static string Status { get; private set; } = "";

    /// <summary>Восход и закат по местному времени; null, если солнце в этот день не восходит или не заходит.</summary>
    public static (TimeSpan rise, TimeSpan set)? Sun(DateTime day, double latitude, double longitude)
    {
        static double Rad(double d) => d * Math.PI / 180;
        static double Deg(double r) => r * 180 / Math.PI;
        static double Wrap(double v, double max) => ((v % max) + max) % max;
        double? Event(bool rising)
        {
            double hour = longitude / 15;
            double t = day.DayOfYear + ((rising ? 6 : 18) - hour) / 24;
            double m = 0.9856 * t - 3.289;
            double l = Wrap(m + 1.916 * Math.Sin(Rad(m)) + 0.020 * Math.Sin(Rad(2 * m)) + 282.634, 360);
            double ra = Wrap(Deg(Math.Atan(0.91764 * Math.Tan(Rad(l)))), 360);
            ra = (ra + Math.Floor(l / 90) * 90 - Math.Floor(ra / 90) * 90) / 15;
            double sinDec = 0.39782 * Math.Sin(Rad(l)), cosDec = Math.Cos(Math.Asin(sinDec));
            double cosH = (Math.Cos(Rad(90.833)) - sinDec * Math.Sin(Rad(latitude))) / (cosDec * Math.Cos(Rad(latitude)));
            if (cosH > 1 || cosH < -1) return null;
            double h = (rising ? 360 - Deg(Math.Acos(cosH)) : Deg(Math.Acos(cosH))) / 15;
            double utc = Wrap(h + ra - 0.06571 * t - 6.622 - hour, 24);
            return Wrap(utc + TimeZoneInfo.Local.GetUtcOffset(day).TotalHours, 24);
        }
        double? rise = Event(true), set = Event(false);
        return rise == null || set == null ? null : (TimeSpan.FromHours(rise.Value), TimeSpan.FromHours(set.Value));
    }

    private static TimeSpan Parse(string text, TimeSpan fallback) => TimeSpan.TryParse(text, out TimeSpan value) ? value : fallback;

    /// <summary>Границы дня на сегодня и то, откуда они взяты.</summary>
    public static (TimeSpan from, TimeSpan to, string source) DayRange()
    {
        Settings s = App.Settings;
        if (s.WallpaperBySun && s.WallpaperHasPlace && Sun(DateTime.Today, s.WallpaperLatitude, s.WallpaperLongitude) is (TimeSpan rise, TimeSpan sunset))
            return (rise, sunset, L.T("по солнцу"));
        return (Parse(s.WallpaperDayStart, new TimeSpan(7, 30, 0)), Parse(s.WallpaperNightStart, new TimeSpan(17, 30, 0)), s.WallpaperBySun ? L.T("по часам: место не определено") : L.T("по часам"));
    }

    public static void Tick()
    {
        Settings s = App.Settings;
        if (!s.WallpaperAuto) { Status = L.T("выключено"); return; }
        if (s.WallpaperBySun && !s.WallpaperHasPlace && !_locating) _ = LocateAsync();
        if (!File.Exists(s.WallpaperDay) || !File.Exists(s.WallpaperNight)) { Status = L.T("выберите оба изображения"); return; }

        var (from, to, source) = DayRange();
        TimeSpan now = DateTime.Now.TimeOfDay;
        bool day = from < to ? now >= from && now < to : now >= from || now < to;
        string wanted = day ? s.WallpaperDay : s.WallpaperNight;
        Status = L.T("день с ") + from.ToString("hh\\:mm") + L.T(" до ") + to.ToString("hh\\:mm") + " (" + source + ")" + L.T("; сейчас ") + (day ? L.T("день") : L.T("ночь"));
        if (string.Equals(s.WallpaperApplied, wanted, StringComparison.OrdinalIgnoreCase)) return;

        // SPI_SETDESKWALLPAPER с сохранением в профиле и оповещением программ
        bool ok = SystemParametersInfoW(0x0014, 0, wanted, 0x1 | 0x2);
        Log.Write($"Обои: {(day ? "дневные" : "ночные")} — {(ok ? "установлены" : "ошибка " + Marshal.GetLastWin32Error())}; {Status}");
        if (ok) { s.WallpaperApplied = wanted; s.Save(); }
    }

    private static async System.Threading.Tasks.Task LocateAsync()
    {
        _locating = true;
        try
        {
            var access = await Windows.Devices.Geolocation.Geolocator.RequestAccessAsync();
            if (access != Windows.Devices.Geolocation.GeolocationAccessStatus.Allowed) { Log.Write("Обои: Windows не разрешила определить место (" + access + "), смена по часам"); return; }
            var position = await new Windows.Devices.Geolocation.Geolocator().GetGeopositionAsync();
            Settings s = App.Settings;
            s.WallpaperLatitude = Math.Round(position.Coordinate.Point.Position.Latitude, 1);
            s.WallpaperLongitude = Math.Round(position.Coordinate.Point.Position.Longitude, 1);
            s.WallpaperHasPlace = true;
            s.Save();
            Log.Write("Обои: место определено, восход и закат считаются по нему");
        }
        catch (Exception ex) { Log.Write("Обои: место определить не удалось (" + ex.Message + "), смена по часам"); }
    }

    public static async System.Threading.Tasks.Task<string?> PickAsync(IntPtr owner)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.PicturesLibrary };
            foreach (string ext in new[] { ".jpg", ".jpeg", ".png", ".bmp", ".webp" }) picker.FileTypeFilter.Add(ext);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, owner);
            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        }
        catch (Exception ex) { Log.Write("Обои, выбор файла: " + ex.Message); return null; }
    }
}
