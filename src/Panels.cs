using System;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>Общая настройка окон-панелей: без рамки, поверх остальных, не в Alt+Tab.</summary>
internal static class PanelWindow
{
    /// <summary>
    /// Окно не становится активным от щелчка: полоса и док остаются «поверх», а передним планом по-прежнему считается
    /// программа, с которой человек работает. Иначе после щелчка по доку ввод уходил оболочке, и средства управления
    /// компьютером видели на переднем плане её, а не программу.
    /// </summary>
    public static void NoActivate(IntPtr hwnd)
    {
        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex | 0x08000000 /* WS_EX_NOACTIVATE */));
    }

    public static IntPtr Setup(Window window, bool rounded)
    {
        window.Title = "Space.desk";
        IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        AppWindow aw = window.AppWindow;
        try { aw.IsShownInSwitchers = false; } catch { }
        if (aw.Presenter is OverlappedPresenter p)
        {
            p.IsResizable = false;
            p.IsMaximizable = false;
            p.IsMinimizable = false;
            p.IsAlwaysOnTop = true;
            p.SetBorderAndTitleBar(false, false);
        }

        long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        style &= ~(WS_CAPTION | WS_THICKFRAME | WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX);
        style |= WS_POPUP;
        SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));

        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        ex |= WS_EX_TOOLWINDOW;
        ex &= ~WS_EX_APPWINDOW;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex));

        int corner = rounded ? 2 : 1; // DWMWCP_ROUND : DWMWCP_DONOTROUND
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        int noBorder = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref noBorder, sizeof(int));

        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        return hwnd;
    }

    private static DateTime _raiseLogged = DateTime.MinValue;

    /// <summary>
    /// Следит, чтобы панель оставалась поверх обычных окон. Пометку «поверх всех» Windows иногда снимает или перестаёт учитывать,
    /// и тогда программа (чаще всего браузер) ложится на панель. Чужие окна, которые сами «поверх всех» (меню, подсказки), не трогаем.
    /// </summary>
    public static void KeepOnTop(IntPtr hwnd, string name)
    {
        const long Topmost = 0x00000008; // WS_EX_TOPMOST
        if (!IsWindowVisible(hwnd)) return;
        bool marked = (GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64() & Topmost) != 0;
        string reason = marked ? "" : "снята пометка";
        if (marked)
        {
            RECT own = BoundsOf(hwnd);
            IntPtr above = hwnd;
            for (int i = 0; i < 300 && (above = GetWindow(above, 3 /* GW_HWNDPREV: окно выше */)) != IntPtr.Zero; i++)
            {
                if (!IsWindowVisible(above) || (GetWindowLongPtr(above, GWL_EXSTYLE).ToInt64() & Topmost) != 0) continue;
                GetWindowThreadProcessId(above, out uint pid);
                if (pid == (uint)Environment.ProcessId || !BoundsOf(above).Intersects(own)) continue;
                if (DwmGetWindowAttributeInt(above, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
                reason = "закрывало окно " + ClassOf(above);
                break;
            }
        }
        if (reason.Length == 0) return;
        // Сначала снять пометку, потом поставить: иначе Windows считает, что менять нечего.
        const uint Keep = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE;
        SetWindowPos(hwnd, new IntPtr(-2), 0, 0, 0, 0, Keep);
        SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, Keep);
        if ((DateTime.Now - _raiseLogged).TotalSeconds > 30) { _raiseLogged = DateTime.Now; Log.Write("Окна: " + name + " снова поверх остальных (" + reason + ")"); }
    }

    /// <summary>Скругляет окно: всё за пределами скруглённого прямоугольника отрезается вместе со стеклом.</summary>
    public static void Round(IntPtr hwnd, int width, int height, double radiusPx)
    {
        int d = (int)Math.Round(radiusPx * 2);
        IntPtr region = CreateRoundRectRgn(0, 0, width + 1, height + 1, d, d);
        SetWindowRgn(hwnd, region, true); // после этого областью владеет система
    }

    public static double ScaleOf(IntPtr hwnd)
    {
        uint dpi = GetDpiForWindow(hwnd);
        return dpi == 0 ? 1.0 : dpi / 96.0;
    }
}

/// <summary>
/// Стекло: системный акрил, который размывает всё, что находится за окном.
/// Не гаснет, когда окно неактивно, и переключается между светлым и тёмным.
/// </summary>
public sealed class GlassBackdrop : SystemBackdrop
{
    private static readonly List<WeakReference<GlassBackdrop>> Instances = new();
    private DesktopAcrylicController? _controller;
    private SystemBackdropConfiguration? _config;
    private bool _dark;

    /// <summary>Более прозрачное стекло для полноэкранной панели: сквозь него должен быть виден рабочий стол.</summary>
    public bool Clearer { get; set; }

    /// <summary>Стекло верхней полосы: у неё своя настройка темы.</summary>
    public bool TopBar { get; set; }

    /// <summary>Всегда дымчатое стекло: содержимое должно читаться на любом фоне.</summary>
    public bool Smoked { get; set; }

    private ICompositionSupportsSystemBackdrop? _target;
    private static Microsoft.UI.Dispatching.DispatcherQueue? _ui;
    private static Windows.UI.ViewManagement.UISettings? _effects;

    public GlassBackdrop()
    {
        Instances.Add(new WeakReference<GlassBackdrop>(this));
        Watch();
    }

    /// <summary>
    /// В режиме энергосбережения Windows заменяет стекло сплошным цветом, а когда режим кончается, само оно не возвращается:
    /// панели так и остаются чёрными. Поэтому при смене питания и при включении «эффектов прозрачности» стекло создаётся заново.
    /// </summary>
    private static void Watch()
    {
        if (_ui != null) return;
        _ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        if (_ui == null) return;
        void Again(string why)
        {
            foreach (int delay in new[] { 800, 4000 })
            {
                var timer = _ui.CreateTimer();
                timer.Interval = TimeSpan.FromMilliseconds(delay);
                timer.IsRepeating = false;
                timer.Tick += (_, _) => { foreach (var weak in Instances) if (weak.TryGetTarget(out GlassBackdrop? glass)) glass.Rebuild(); };
                timer.Start();
            }
            Log.Write("Стекло: создаётся заново, " + why);
        }
        try
        {
            Microsoft.Windows.System.Power.PowerManager.EnergySaverStatusChanged += (_, _) => _ui.TryEnqueue(() => Again("сменился режим энергосбережения"));
            Microsoft.Windows.System.Power.PowerManager.PowerSourceKindChanged += (_, _) => _ui.TryEnqueue(() => Again("сменился источник питания"));
        }
        catch (Exception ex) { Log.Write("Стекло, питание: " + ex.Message); }
        try
        {
            _effects = new Windows.UI.ViewManagement.UISettings();
            _effects.AdvancedEffectsEnabledChanged += (_, _) => _ui.TryEnqueue(() => Again("в Windows переключили эффекты прозрачности"));
        }
        catch (Exception ex) { Log.Write("Стекло, эффекты: " + ex.Message); }
    }

    private void Rebuild()
    {
        if (_target == null) return;
        try
        {
            if (_controller != null) { _controller.RemoveSystemBackdropTarget(_target); _controller.Dispose(); }
            _controller = new DesktopAcrylicController();
            _config = new SystemBackdropConfiguration { IsInputActive = true };
            Apply();
            _controller.AddSystemBackdropTarget(_target);
            _controller.SetSystemBackdropConfiguration(_config);
        }
        catch (Exception ex) { Log.Write("Стекло: " + ex.Message); }
    }

    /// <summary>Перечитывает прозрачность из настроек во всех панелях.</summary>
    public static void RefreshAll()
    {
        foreach (var weak in Instances)
            if (weak.TryGetTarget(out GlassBackdrop? glass)) glass.Apply();
    }

    public void SetDark(bool dark)
    {
        _dark = dark;
        Apply();
    }

    private void Apply()
    {
        if (_controller == null || _config == null) return;
        // Прозрачность 0…100: чем больше, тем слабее подкраска и тем лучше видно размытый фон.
        double t = Math.Clamp(App.Settings.Transparency, 0, 100) / 100.0;
        _config.Theme = _dark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
        Windows.UI.Color tint = _dark ? Windows.UI.Color.FromArgb(255, 28, 29, 33) : Windows.UI.Color.FromArgb(255, 246, 247, 249);
        _controller.TintColor = tint;
        _controller.FallbackColor = tint;
        // Нижняя граница высокая: тёмная панель на белом фоне должна оставаться тёмной, а светлая на тёмном — светлой.
        if (App.Settings.LiquidGlass)
        {
            string theme = TopBar ? App.Settings.TopTheme : App.Settings.DockTheme;
            if (theme == "auto")
            {
                // Контраст: стекло дымчатое, чтобы тёмная панель оставалась тёмной на светлом фоне и наоборот.
                _controller.TintOpacity = (float)(0.66 - 0.30 * t);
                _controller.LuminosityOpacity = (float)(0.80 - 0.30 * t);
            }
            else
            {
                // Почти без подкраски: виден размытый фон.
                _controller.TintOpacity = (float)(0.16 - 0.14 * t);
                _controller.LuminosityOpacity = (float)(0.34 - 0.30 * t);
            }
            return;
        }
        _controller.TintOpacity = (float)(Clearer ? 0.55 - 0.30 * t : 0.92 - 0.45 * t);
        _controller.LuminosityOpacity = (float)(Clearer ? 0.75 - 0.30 * t : 0.99 - 0.33 * t);
    }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        _target = connectedTarget;
        _controller = new DesktopAcrylicController();
        _config = new SystemBackdropConfiguration { IsInputActive = true };
        Apply();
        _controller.AddSystemBackdropTarget(connectedTarget);
        _controller.SetSystemBackdropConfiguration(_config);
    }

    // Стандартная реализация рассчитана на встроенные материалы и здесь завершается ошибкой: тему мы задаём сами.
    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot) { }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        base.OnTargetDisconnected(disconnectedTarget);
        _target = null;
        if (_controller != null)
        {
            _controller.RemoveSystemBackdropTarget(disconnectedTarget);
            _controller.Dispose();
            _controller = null;
        }
    }

    /// <summary>Пишет в журнал всё, от чего зависит, покажет ли Windows настоящее стекло.</summary>
    public static void LogDiagnostics()
    {
        try
        {
            object? transparency = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", null);
            GetSystemPowerStatus(out SYSTEM_POWER_STATUS power);
            Log.Write($"Стекло: Windows {Environment.OSVersion.Version}, акрил поддерживается: {DesktopAcrylicController.IsSupported()}, " +
                      $"«Эффекты прозрачности» в Windows: {(transparency is int v ? (v != 0 ? "вкл" : "ВЫКЛ") : "?")}, экономия заряда: {(power.SystemStatusFlag == 1 ? "ВКЛ" : "выкл")}, " +
                      $"удалённый сеанс: {GetSystemMetrics(0x1000) != 0}, прозрачность в настройках: {App.Settings.Transparency}");
        }
        catch (Exception ex) { Log.Write("Стекло, диагностика: " + ex.Message); }
    }
}

/// <summary>
/// Полностью прозрачное окно: видно только то, что нарисовано в нём самом.
/// Переработано из WinUIEx, класс TransparentTintBackdrop (https://github.com/dotMorten/WinUIEx, Copyright (c) 2021 Morten Nielsen, лицензия MIT):
/// прозрачная кисть вместо материала и очистка фона окна. Текст лицензии — в THIRD-PARTY-LICENSES.txt.
/// </summary>
public sealed class TransparentBackdrop : SystemBackdrop
{
    private static Windows.UI.Composition.Compositor? _compositor;
    private static SubclassProc? _proc;
    private static IntPtr _brush;
    private readonly IntPtr _hwnd;

    public TransparentBackdrop(IntPtr hwnd) { _hwnd = hwnd; }

    private static void ConfigureDwm(IntPtr hwnd)
    {
        var margins = new MARGINS();
        DwmExtendFrameIntoClientArea(hwnd, ref margins);
        var blur = new DWM_BLURBEHIND { dwFlags = 3, fEnable = true, hRgnBlur = CreateRectRgn(-2, -2, -1, -1) };
        DwmEnableBlurBehindWindow(hwnd, ref blur);
    }

    private static bool Clear(IntPtr hwnd, IntPtr dc)
    {
        if (!GetClientRect(hwnd, out RECT rect)) return false;
        if (_brush == IntPtr.Zero) _brush = CreateSolidBrush(0);
        FillRect(dc, ref rect, _brush);
        return true;
    }

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (msg == 0x0014 /* WM_ERASEBKGND */ && Clear(hwnd, wParam)) return new IntPtr(1);
        if (msg == 0x031E /* WM_DWMCOMPOSITIONCHANGED */) { ConfigureDwm(hwnd); return IntPtr.Zero; }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        _proc ??= WndProc;
        SetWindowSubclass(_hwnd, _proc, new UIntPtr(2), UIntPtr.Zero);
        ConfigureDwm(_hwnd);
        _compositor ??= new Windows.UI.Composition.Compositor();
        connectedTarget.SystemBackdrop = _compositor.CreateColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        IntPtr dc = GetDC(_hwnd);
        Clear(_hwnd, dc);
        ReleaseDC(_hwnd, dc);
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot) { }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        disconnectedTarget.SystemBackdrop = null;
    }
}

/// <summary>Резервирование места у края экрана: окна разворачиваются только до панели.</summary>
internal sealed class AppBar
{
    private readonly IntPtr _hwnd;
    private bool _registered;

    public AppBar(IntPtr hwnd) { _hwnd = hwnd; }

    private APPBARDATA Data() => new() { cbSize = (uint)Marshal.SizeOf<APPBARDATA>(), hWnd = _hwnd, uCallbackMessage = 0x8001 };

    /// <summary>Занимает полосу толщиной thickness пикселей у края edge. Возвращает выданный прямоугольник.</summary>
    public RECT Reserve(uint edge, RECT monitor, int thickness)
    {
        APPBARDATA d = Data();
        if (!_registered)
        {
            Taskbar.Send(ABM_NEW, ref d);
            _registered = true;
        }
        d.uEdge = edge;
        d.rc = monitor;
        if (edge == ABE_TOP) d.rc.Bottom = monitor.Top + thickness; else d.rc.Top = monitor.Bottom - thickness;
        Taskbar.Send(ABM_QUERYPOS, ref d);
        if (edge == ABE_TOP) d.rc.Bottom = d.rc.Top + thickness; else d.rc.Top = d.rc.Bottom - thickness;
        Taskbar.Send(ABM_SETPOS, ref d);
        return d.rc;
    }

    public void Remove()
    {
        if (!_registered) return;
        APPBARDATA d = Data();
        Taskbar.Send(ABM_REMOVE, ref d);
        _registered = false;
    }
}

/// <summary>Определяет, светлый или тёмный участок экрана.</summary>
internal static class ThemeSampler
{
    /// <summary>Средняя яркость участка экрана от 0 (чёрный) до 1 (белый); -1, если измерить не удалось.</summary>
    public static double Luma(RECT area)
    {
        if (area.Width <= 0 || area.Height <= 0) return -1;
        const int n = 16;
        IntPtr screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return -1;
        IntPtr mem = CreateCompatibleDC(screen);
        IntPtr bmp = CreateCompatibleBitmap(screen, n, 1);
        IntPtr old = SelectObject(mem, bmp);
        double sum = -1;
        try
        {
            SetStretchBltMode(mem, 4); // HALFTONE: усреднение при сжатии
            if (StretchBlt(mem, 0, 0, n, 1, screen, area.Left, area.Top, area.Width, area.Height, 0x00CC0020))
            {
                sum = 0;
                for (int i = 0; i < n; i++)
                {
                    uint c = GetPixel(mem, i, 0);
                    double r = c & 0xFF, g = (c >> 8) & 0xFF, b = (c >> 16) & 0xFF;
                    sum += (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
                }
                sum /= n;
            }
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(bmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
        return sum;
    }

    /// <summary>
    /// Тема панели по настройке и по фону в месте probe.
    /// auto — контраст с фоном (на светлом тёмная, на тёмном светлая), match — как фон, light и dark — всегда одна.
    /// backgroundDark хранит прошлое решение о фоне, чтобы тема не мигала на границе.
    /// </summary>
    public static bool Resolve(string mode, RECT probe, ref bool backgroundDark, bool current)
    {
        if (mode == "dark") return true;
        if (mode == "light") return false;
        double luma = Luma(probe);
        if (luma < 0) return current;
        backgroundDark = Decide(luma, backgroundDark);
        return mode == "match" ? backgroundDark : !backgroundDark;
    }

    /// <summary>Решение с запасом, чтобы тема не мигала на границе.</summary>
    public static bool Decide(double luma, bool currentDark)
    {
        if (luma < 0) return currentDark;
        if (luma < 0.40) return true;
        if (luma > 0.52) return false;
        return currentDark;
    }
}

/// <summary>Сведения об активном окне.</summary>
internal static class Foreground
{
    public static IntPtr Hwnd { get; private set; }
    public static RECT Bounds { get; private set; }
    public static bool IsFullscreen { get; private set; }
    public static bool IsDesktop { get; private set; }
    public static uint ProcessId { get; private set; }
    public static uint ThreadId { get; private set; }

    private static readonly uint OwnPid = (uint)Environment.ProcessId;

    /// <summary>Обновляет сведения. Собственные окна оболочки пропускает: остаётся прежнее состояние.</summary>
    public static void Update(RECT monitor)
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return;
        uint tid = GetWindowThreadProcessId(fg, out uint pid);
        if (pid == OwnPid) return;

        string cls = ClassOf(fg);
        Hwnd = fg;
        ProcessId = pid;
        ThreadId = tid;
        IsDesktop = cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
        Bounds = BoundsOf(fg);
        RECT b = Bounds;
        IsFullscreen = !IsDesktop && b.Left <= monitor.Left && b.Top <= monitor.Top && b.Right >= monitor.Right && b.Bottom >= monitor.Bottom;
    }
}

/// <summary>Панель задач Windows: спрятать на время работы оболочки и вернуть обратно.</summary>
internal static class Taskbar
{
    /// <summary>
    /// Запрос о месте у края экрана. Windows передаёт его первому окну класса Shell_TrayWnd, а первым стоит наш приёмник значков:
    /// на время запроса уступаем место настоящей панели задач, иначе он до неё не дойдёт.
    /// </summary>
    public static UIntPtr Send(uint message, ref APPBARDATA data)
    {
        bool stepped = TrayHost.StepAside();
        try { return SHAppBarMessage(message, ref data); }
        finally { if (stepped) TrayHost.StepBack(); }
    }

    private delegate void WinEventProc(IntPtr hook, uint what, IntPtr hwnd, int item, int child, uint thread, uint time);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint from, uint to, IntPtr module, WinEventProc proc, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    private static WinEventProc? _onShow;
    private static IntPtr _hook;
    private static uint _hookPid;
    private static DateTime _loggedAt = DateTime.MinValue;

    /// <summary>
    /// Проводник сам показывает спрятанную панель, когда курсор касается края экрана (особенно на втором мониторе).
    /// Узнаём об этом сразу и прячем её обратно, не дожидаясь очередной проверки.
    /// </summary>
    private static void WatchShow(IntPtr tray)
    {
        GetWindowThreadProcessId(tray, out uint pid);
        if (pid == _hookPid && _hook != IntPtr.Zero) return;
        if (_hook != IntPtr.Zero) UnhookWinEvent(_hook);
        _hookPid = pid;
        _onShow ??= (_, _, hwnd, item, _, _, _) =>
        {
            if (item != 0 || !App.Settings.HideTaskbar || Peeking || ClassOf(hwnd) is not ("Shell_TrayWnd" or "Shell_SecondaryTrayWnd") || hwnd == TrayHost.OwnTray) return;
            ShowWindowAsync(hwnd, SW_HIDE);
        };
        _hook = SetWinEventHook(0x8002 /* EVENT_OBJECT_SHOW */, 0x8002, IntPtr.Zero, _onShow, pid, 0, 0);
    }

    private static List<IntPtr> Seconds()
    {
        var list = new List<IntPtr>();
        IntPtr second = IntPtr.Zero;
        while ((second = FindWindowEx(IntPtr.Zero, second, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero) list.Add(second);
        return list;
    }

    public static void Hide()
    {
        IntPtr tray = TrayHost.RealTray();
        if (tray == IntPtr.Zero) return;
        Settings s = App.Settings;
        if (!s.TaskbarHiddenByUs)
        {
            var d = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>(), hWnd = tray };
            s.TaskbarPrevState = (int)(uint)Taskbar.Send(ABM_GETSTATE, ref d);
            d.lParam = new IntPtr(1); // ABS_AUTOHIDE: панель перестаёт занимать место
            Taskbar.Send(ABM_SETSTATE, ref d);
            s.TaskbarHiddenByUs = true;
            s.Save();
        }
        ShowAll(false);
    }

    public static void Restore()
    {
        Settings s = App.Settings;
        IntPtr tray = TrayHost.RealTray();
        if (tray == IntPtr.Zero) return;
        if (s.TaskbarHiddenByUs)
        {
            var d = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>(), hWnd = tray, lParam = new IntPtr(s.TaskbarPrevState) };
            Taskbar.Send(ABM_SETSTATE, ref d);
            s.TaskbarHiddenByUs = false;
            s.Save();
            ShowAll(true);
        }
    }

    /// <summary>Панель задач временно показана по кнопке в верхней полосе.</summary>
    public static bool Peeking { get; private set; }

    public static void TogglePeek()
    {
        if (!App.Settings.HideTaskbar) return;
        Peeking = !Peeking;
        IntPtr tray = TrayHost.RealTray();
        if (tray == IntPtr.Zero) return;
        // Пока панель показана, возвращаем ей обычное состояние; потом снова прячем.
        var d = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>(), hWnd = tray, lParam = new IntPtr(Peeking ? App.Settings.TaskbarPrevState : 1) };
        Taskbar.Send(ABM_SETSTATE, ref d);
        ShowAll(Peeking);
    }

    /// <summary>Проводник иногда сам возвращает панель: прячем снова.</summary>
    public static void KeepHidden()
    {
        if (!App.Settings.HideTaskbar || Peeking) return;
        IntPtr tray = TrayHost.RealTray();
        if (tray == IntPtr.Zero) return;
        WatchShow(tray);
        bool second = Seconds().Any(IsWindowVisible);
        if (!second && !IsWindowVisible(tray)) return;
        ShowAll(false);
        if (second && (DateTime.Now - _loggedAt).TotalMinutes > 10) { _loggedAt = DateTime.Now; Log.Write("Панель задач на другом мониторе была видна — спрятана"); }
    }

    private static void ShowAll(bool show)
    {
        int cmd = show ? SW_SHOWNOACTIVATE : SW_HIDE;
        IntPtr tray = TrayHost.RealTray();
        if (tray != IntPtr.Zero) ShowWindowAsync(tray, cmd);
        foreach (IntPtr second in Seconds()) ShowWindowAsync(second, cmd);
    }
}

/// <summary>«Не засыпать»: тот же системный запрос, что у PowerToys Awake. Схема питания не меняется.</summary>
internal static class Caffeine
{
    private static DispatcherTimer? _timer;

    /// <summary>0 — выключено, -1 — без срока, иначе число минут.</summary>
    public static int Minutes { get; private set; }
    public static DateTime? Until { get; private set; }
    public static bool Active => Minutes != 0;
    /// <summary>Выбранный пользователем вариант (0, 30, 60, 120, 240 или -1), чтобы подсветить его в панели.</summary>
    public static int Choice { get; private set; }
    public static event Action? Changed;

    public static string Describe()
    {
        if (!Active) return L.T("выключено");
        return Until is DateTime until ? L.T("до ") + until.ToString("HH:mm") : L.T("без срока");
    }

    /// <summary>Меняет только «экран тоже не гасить», срок остаётся прежним.</summary>
    public static void Reapply(bool keepDisplay)
    {
        if (!Active) return;
        uint flags = ES_CONTINUOUS | ES_SYSTEM_REQUIRED;
        if (keepDisplay) flags |= ES_DISPLAY_REQUIRED;
        SetThreadExecutionState(flags);
    }

    /// <summary>Вызывать только из основного потока: запрос привязан к потоку.</summary>
    public static void Set(int minutes, bool keepDisplay)
    {
        _timer?.Stop();
        _timer = null;
        Minutes = minutes;
        Choice = minutes;
        Until = minutes > 0 ? DateTime.Now.AddMinutes(minutes) : null;

        uint flags = ES_CONTINUOUS;
        if (minutes != 0)
        {
            flags |= ES_SYSTEM_REQUIRED;
            if (keepDisplay) flags |= ES_DISPLAY_REQUIRED;
        }
        SetThreadExecutionState(flags);

        if (minutes > 0)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(minutes) };
            _timer.Tick += (_, _) => Set(0, false);
            _timer.Start();
        }
        Changed?.Invoke();
    }
}

/// <summary>Загрузка процессора и памяти для центрального поля.</summary>
internal static class SystemInfo
{
    /// <summary>Загрузка процессора: снимается раз в секунду, её читают и полоса, и раскрытая панель.</summary>
    public static int CpuCached() => (int)Math.Round(Sensors.Now.Cpu);

    private static DateTime _netAt = DateTime.MinValue;
    private static long _netDown, _netUp;
    public static readonly double[] DownLine = Enumerable.Repeat(-1.0, 60).ToArray(), UpLine = Enumerable.Repeat(-1.0, 60).ToArray();

    private static void Push(double[] line, double value)
    {
        Array.Copy(line, 1, line, 0, line.Length - 1);
        line[^1] = value;
    }
    public static double DownRate { get; private set; }
    public static double UpRate { get; private set; }

    /// <summary>Скорость сети в байтах в секунду по всем активным подключениям.</summary>
    public static void UpdateNetwork()
    {
        double seconds = (DateTime.Now - _netAt).TotalSeconds;
        if (seconds < 0.95) return;
        try
        {
            long down = 0, up = 0;
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                var stats = nic.GetIPStatistics();
                down += stats.BytesReceived;
                up += stats.BytesSent;
            }
            if (_netAt != DateTime.MinValue && seconds < 10)
            {
                DownRate = Math.Max(0, (down - _netDown) / seconds);
                UpRate = Math.Max(0, (up - _netUp) / seconds);
                Push(DownLine, DownRate);
                Push(UpLine, UpRate);
            }
            _netDown = down; _netUp = up; _netAt = DateTime.Now;
        }
        catch { }
    }

    public static string Rate(double bytesPerSecond) =>
        bytesPerSecond >= 1024 * 1024 ? $"{bytesPerSecond / 1024 / 1024:0.0} {L.T("МБ/с")}" : $"{bytesPerSecond / 1024:0} {L.T("КБ/с")}";

    public static (double usedGb, double totalGb) Memory()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m)) return (0, 0);
        const double gb = 1024.0 * 1024 * 1024;
        return ((m.ullTotalPhys - m.ullAvailPhys) / gb, m.ullTotalPhys / gb);
    }
}
