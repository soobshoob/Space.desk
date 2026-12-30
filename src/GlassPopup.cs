using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>
/// Всплывающая стеклянная панель: появляется у места вызова, получает фокус
/// и закрывается сама, когда фокус уходит или нажата Esc.
/// </summary>
internal class GlassPopup : Window
{
    protected readonly Grid Host = new();
    private readonly Grid _outer = new();
    private readonly Border _rim = new() { IsHitTestVisible = false, BorderThickness = new Thickness(1) };
    private readonly GlassBackdrop _glass = new();
    private DispatcherTimer? _passiveTimer;
    private DispatcherTimer? _watch;
    private bool _watchArmed;
    private bool _layoutCombo;
    private IntPtr _layoutBefore;
    private DateTime _outsideSince = DateTime.MinValue;
    protected GlassBackdrop Glass => _glass;
    /// <summary>Дополнительная область (например кнопка в доке), над которой курсор не закрывает пассивную панель.</summary>
    protected RECT KeepOpenArea;
    /// <summary>До этого момента пассивная панель не закрывается сама (нужно для отладочных снимков).</summary>
    protected DateTime HoldUntil = DateTime.MinValue;
    /// <summary>Панель не закрывается оттого, что человек перешёл в другое окно (плашка обновления).</summary>
    protected bool Sticky;
    private DateTime _hiddenAt = DateTime.MinValue;
    private RECT _rect;

    public IntPtr Hwnd { get; }
    public bool IsOpen { get; private set; }
    protected bool Dark { get; private set; }
    protected double Radius { get; set; } = 22;

    /// <summary>Панель только что закрылась сама (тем же нажатием, которым её пытаются открыть снова).</summary>
    public bool JustClosed => (DateTime.Now - _hiddenAt).TotalMilliseconds < 350;

    public GlassPopup()
    {
        Hwnd = PanelWindow.Setup(this, rounded: false);
        SystemBackdrop = Transparent ? new TransparentBackdrop(Hwnd) : _glass;
        _outer.Children.Add(Host);
        _outer.Children.Add(_rim);
        Content = _outer;

        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated && IsOpen && !Sticky) HidePopup();
        };
        var escape = new KeyboardAccelerator { Key = VirtualKey.Escape };
        escape.Invoked += (_, a) => { HidePopup(); a.Handled = true; };
        _outer.KeyboardAccelerators.Add(escape);
        _outer.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
    }

    protected double Scale => PanelWindow.ScaleOf(Hwnd);
    protected RECT WorkArea => MonitorOf(Hwnd).rcWork;
    protected RECT Screen => MonitorOf(Hwnd).rcMonitor;

    /// <summary>Открыть, если закрыта; закрыть, если открыта. Возвращает true, когда панель нужно построить и показать.</summary>
    public bool BeginToggle(bool dark)
    {
        if (IsOpen) { HidePopup(); return false; }
        if (JustClosed) return false;
        Ui.Dark = dark;
        return true;
    }

    public void HidePopup()
    {
        if (!IsOpen) return;
        _passiveTimer?.Stop();
        IsOpen = false;
        _hiddenAt = DateTime.Now;
        AppWindow.Hide();
        CloseMenuInside();
        OnHidden();
    }

    protected virtual void OnHidden() { }

    private Grid? _menuLayer;

    protected void CloseMenuInside()
    {
        if (_menuLayer != null) _outer.Children.Remove(_menuLayer);
        _menuLayer = null;
    }

    /// <summary>Контекстное меню поверх самой панели, у курсора: отдельное окно закрыло бы панель, из которой его открыли.</summary>
    protected void MenuInside(Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e, MenuHeader? header, List<MenuEntry> items)
    {
        e.Handled = true;
        CloseMenuInside();
        Windows.Foundation.Point at = e.GetPosition(_outer);
        double width = Menu.Width * Ui.Scale;
        double room = Math.Max(120, _outer.ActualHeight - 16);
        var card = new Border
        {
            Width = width, CornerRadius = new CornerRadius(16),
            Background = new SolidColorBrush(Dark ? Color.FromArgb(0xFF, 0x26, 0x27, 0x2B) : Color.FromArgb(0xFF, 0xFA, 0xFA, 0xFB)),
            BorderBrush = Ui.Line, BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Translation = new System.Numerics.Vector3(0, 0, 32), Shadow = new ThemeShadow(),
        };
        // В невысокой панели меню обходится без шапки, а если и так не помещается — прокручивается.
        double height = 0;
        foreach (MenuHeader? head in header != null ? new[] { header, null } : new MenuHeader?[] { null })
        {
            card.Child = new ScrollViewer { Content = Menu.Build(head, items, Dark, CloseMenuInside, false), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollMode = ScrollMode.Auto, IsTabStop = false };
            card.Measure(new Windows.Foundation.Size(width, double.PositiveInfinity));
            height = card.DesiredSize.Height;
            if (height <= room) break;
        }
        if (height > room) { card.MaxHeight = room; height = room; }
        card.Margin = new Thickness(Math.Clamp(at.X, 8, Math.Max(8, _outer.ActualWidth - width - 8)), Math.Clamp(at.Y, 8, Math.Max(8, _outer.ActualHeight - height - 8)), 0, 0);
        var layer = new Grid { Background = Ui.Clear };
        layer.PointerPressed += (_, a) => { if (ReferenceEquals(a.OriginalSource, layer)) { a.Handled = true; CloseMenuInside(); } };
        layer.RightTapped += (_, a) => { if (ReferenceEquals(a.OriginalSource, layer)) { a.Handled = true; CloseMenuInside(); } };
        layer.Children.Add(card);
        _outer.Children.Add(layer);
        _menuLayer = layer;
    }

    private void ApplyLook(bool dark)
    {
        Dark = dark;
        _outer.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        _glass.SetDark(dark);
        _rim.CornerRadius = new CornerRadius(Math.Max(0, Radius));
        _rim.Visibility = Radius > 0 && !CustomShape ? Visibility.Visible : Visibility.Collapsed;
        _rim.BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(0x33, 255, 255, 255) : Color.FromArgb(0xB0, 255, 255, 255));
    }

    private void MoveTo(RECT r)
    {
        _rect = r;
        SetWindowPos(Hwnd, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE);
        Shape(r);
    }

    /// <summary>Окно без стекла: на экране только содержимое.</summary>
    protected virtual bool Transparent => false;

    protected RECT CurrentRect => _rect;

    /// <summary>Заново применяет форму окна (после окончания анимации).</summary>
    protected void Reshape() => Shape(_rect);

    /// <summary>Панель сама задаёт форму окна (несколько отдельных стеклянных плашек).</summary>
    protected virtual bool CustomShape => false;

    /// <summary>Форма окна: по умолчанию скруглённый прямоугольник; при нулевом радиусе окно прямоугольное.</summary>
    protected virtual void Shape(RECT r)
    {
        if (Radius > 0) PanelWindow.Round(Hwnd, r.Width, r.Height, Radius * Scale);
        else SetWindowRgn(Hwnd, IntPtr.Zero, true);
    }

    /// <summary>Какой раскладкой начнётся ввод в панели.</summary>
    protected virtual void PickLayout() => SyncLayout();

    /// <summary>Раскладка клавиатуры как в программе, из которой вызвали панель: иначе ввод начнётся на другом языке.</summary>
    internal static void SyncLayout()
    {
        if (Foreground.ThreadId == 0) return;
        IntPtr layout = GetKeyboardLayout(Foreground.ThreadId);
        if (layout != IntPtr.Zero && layout != GetKeyboardLayout(0)) ActivateKeyboardLayout(layout, 0);
    }

    /// <summary>Показывает содержимое в заданном месте и заданного размера (для полноэкранной панели).</summary>
    protected void PresentFixed(FrameworkElement content, RECT rect, bool dark)
    {
        Ui.Dark = dark;
        ApplyLook(dark);
        Host.Children.Clear();
        Host.Children.Add(content);
        MoveTo(rect);
        IsOpen = false;
        Activate();
        ForceForeground(Hwnd);
        PickLayout();
        IsOpen = true;
        StartWatch();
    }

    /// <summary>
    /// Показывает панель без передачи ей фокуса (для панелей по наведению).
    /// Закрывается сама, когда курсор ушёл и с неё, и с области KeepOpenArea.
    /// </summary>
    protected void PresentPassive(FrameworkElement content, RECT rect, bool dark)
    {
        Ui.Dark = dark;
        ApplyLook(dark);
        Host.Children.Clear();
        Host.Children.Add(content);
        MoveTo(rect);
        AppWindow.Show(false);
        IsOpen = true;
        _outsideSince = DateTime.MinValue;
        if (_passiveTimer == null)
        {
            _passiveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _passiveTimer.Tick += (_, _) =>
            {
                GetCursorPos(out POINT p);
                int pad = (int)(14 * Scale);
                bool inside = In(_rect, p, pad) || In(KeepOpenArea, p, pad);
                if (inside || DateTime.Now < HoldUntil) { _outsideSince = DateTime.MinValue; return; }
                if (_outsideSince == DateTime.MinValue) _outsideSince = DateTime.Now;
                else if ((DateTime.Now - _outsideSince).TotalMilliseconds > 350) HidePopup();
            };
        }
        _passiveTimer.Start();
    }

    private static bool In(RECT r, POINT p, int pad) =>
        r.Width > 0 && p.X >= r.Left - pad && p.X <= r.Right + pad && p.Y >= r.Top - pad && p.Y <= r.Bottom + pad;

    /// <summary>
    /// Показывает содержимое. place получает ширину и высоту в пикселях и возвращает место на экране;
    /// высота подбирается по содержимому.
    /// </summary>
    protected void Present(FrameworkElement content, double widthDip, double estimateDip, Func<int, int, RECT> place, bool dark, double maxHeightDip = 0)
    {
        widthDip *= Ui.Scale; // крупный текст — шире панель
        Ui.Dark = dark;
        ApplyLook(dark);
        Host.Children.Clear();
        content.VerticalAlignment = VerticalAlignment.Top;
        Host.Children.Add(content);

        double scale = Scale;
        int w = (int)Math.Round(widthDip * scale);
        double limit = maxHeightDip > 0 ? maxHeightDip : (WorkArea.Height / scale - 24);
        double height = Math.Min(estimateDip, limit);
        if (_outer.XamlRoot != null)
        {
            double measured = Measure(content, widthDip);
            if (measured > 1) height = Math.Min(measured, limit);
        }
        MoveTo(place(w, (int)Math.Ceiling(height * scale)));

        IsOpen = false;
        Activate();
        ForceForeground(Hwnd);
        PickLayout();
        IsOpen = true;
        StartWatch();

        // После первого показа размеры известны точно: поправляем высоту.
        _outer.UpdateLayout();
        double exact = Math.Min(Measure(content, widthDip), limit);
        if (exact > 1 && Math.Abs(exact - height) > 0.5) MoveTo(place(w, (int)Math.Ceiling(exact * scale)));
    }

    /// <summary>Выводит окно на передний план, даже если оболочка сейчас не активная программа.</summary>
    internal static void ForceForeground(IntPtr hwnd)
    {
        // Windows разрешает выйти на передний план программе, от которой пришёл последний ввод: отправляем пустое событие мыши.
        SendInput(1, new[] { new INPUT { type = 0 } }, Marshal.SizeOf<INPUT>());
        ForegroundOnce(hwnd);
        if (GetForegroundWindow() != hwnd)
        {
            // Запасной приём: нажатие Alt снимает запрет на смену активного окна.
            keybd_event(0x12, 0, 0, UIntPtr.Zero);
            ForegroundOnce(hwnd);
            keybd_event(0x12, 0, 2, UIntPtr.Zero);
        }
        if (GetForegroundWindow() != hwnd) Log.Write("Окно не смогло стать активным: " + ClassOf(hwnd));
    }

    private static void ForegroundOnce(IntPtr hwnd)
    {
        IntPtr current = GetForegroundWindow();
        uint me = GetCurrentThreadId();
        uint other = current != IntPtr.Zero ? GetWindowThreadProcessId(current, out _) : 0;
        if (other != 0 && other != me && Responds(current))
        {
            AttachThreadInput(me, other, true);
            SetForegroundWindow(hwnd);
            BringWindowToTop(hwnd);
            AttachThreadInput(me, other, false);
        }
        else SetForegroundWindow(hwnd);
    }

    /// <summary>
    /// Страховка: панель закрывается по Esc и по нажатию мыши вне её, даже если Windows не сделала её активным окном.
    /// </summary>
    private void StartWatch()
    {
        _watchArmed = false;
        if (_watch == null)
        {
            _watch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _watch.Tick += (_, _) =>
            {
                if (!IsOpen) { _watch!.Stop(); return; }
                bool mouse = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;
                if (!_watchArmed) { if (!mouse) _watchArmed = true; return; } // ждём, пока отпустят кнопку, которой панель открыли
                if ((GetAsyncKeyState(0x1B) & 0x8000) != 0) { HidePopup(); return; }

                // Смена раскладки: если Windows сама не переключила язык по Alt+Shift или Win+Пробел, переключаем мы.
                bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;
                bool shift = Down(0x10), alt = Down(0x12), ctrl = Down(0x11), win = Down(0x5B) || Down(0x5C);
                bool combo = (shift && alt && !ctrl) || (win && Down(0x20));
                if (combo && !_layoutCombo) { _layoutCombo = true; _layoutBefore = GetKeyboardLayout(0); }
                else if (_layoutCombo && !shift && !alt && !ctrl && !win)
                {
                    _layoutCombo = false;
                    if (GetKeyboardLayout(0) == _layoutBefore) ActivateKeyboardLayout(new IntPtr(1) /* следующая */, 0);
                }
                if (mouse)
                {
                    GetCursorPos(out POINT p);
                    if (!In(_rect, p, 0)) HidePopup();
                }
            };
        }
        _watch.Start();
    }

    /// <summary>Меняет высоту открытой панели (например, когда появились результаты поиска).</summary>
    protected void ResizeTo(double widthDip, double heightDip, Func<int, int, RECT> place)
    {
        double scale = Scale;
        MoveTo(place((int)Math.Round(widthDip * scale), (int)Math.Ceiling(heightDip * scale)));
    }

    private static double Measure(FrameworkElement content, double widthDip)
    {
        content.Measure(new Size(widthDip, double.PositiveInfinity));
        return content.DesiredSize.Height;
    }

    /// <summary>Место под якорем: левый край по якорю, с поправкой, чтобы панель не вышла за экран.</summary>
    protected RECT Below(RECT anchor, int w, int h, bool alignRight = false, bool center = false)
    {
        RECT work = Screen;
        int gap = (int)(8 * Scale);
        int x = center ? anchor.Left + (anchor.Width - w) / 2 : alignRight ? anchor.Right - w : anchor.Left;
        x = Math.Max(work.Left + gap, Math.Min(x, work.Right - w - gap));
        return new RECT { Left = x, Top = anchor.Bottom + gap, Right = x + w, Bottom = anchor.Bottom + gap + h };
    }
}
