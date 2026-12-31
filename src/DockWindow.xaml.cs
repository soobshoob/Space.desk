using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using static SpaceDesk.Native;

namespace SpaceDesk;

public sealed partial class DockWindow : Window
{
    private const int MarginBottom = 14; // отступ от нижнего края, в независимых от масштаба единицах
    private const double DockRadius = 22;

    /// <summary>Программа в доке: закреплённая, запущенная или и то и другое.</summary>
    private sealed class DockItem
    {
        public string Key = "";
        public string Name = "";
        public string Launch = "";
        public string Icon = "";
        public bool Pinned;
        public List<WinInfo> Windows = new();
    }

    private readonly IntPtr _hwnd;
    private readonly GlassBackdrop _glass = new();
    private readonly AppBar _appBar;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _slide = new() { Interval = TimeSpan.FromMilliseconds(15) };
    private readonly List<string> _order = new();                       // порядок появления запущенных программ
    private readonly Dictionary<string, string> _names = new();        // описания exe-файлов
    private List<DockItem> _items = new();
    private string _signature = "";
    private RECT _monitor;
    private RECT _shown;      // место дока, когда он виден
    private int _hiddenTop;   // верх окна, когда док спрятан
    private int _currentTop;
    private int _targetTop;
    private int _width, _height;
    private int _workBottom;  // до какой высоты доступны окна, когда у дока своя полоса
    private bool _dark;
    private bool _wantShown = true;
    private bool _menuOpen => App.MenuOpen;
    private bool _placed;
    private int _hoverTicks;
    private bool _backgroundDark;
    private DateTime _leftAt = DateTime.MinValue;
    private int _tick;

    public IntPtr Hwnd => _hwnd;
    public bool IsDark => _dark;

    /// <summary>Монитор дополнительного дока; у основного дока здесь ноль.</summary>
    public IntPtr MonitorHandle { get; }
    private bool Secondary => MonitorHandle != IntPtr.Zero;
    private IntPtr _current;   // монитор, на котором док стоит сейчас

    public DockWindow() : this(IntPtr.Zero) { }

    public DockWindow(IntPtr monitor)
    {
        MonitorHandle = monitor;
        InitializeComponent();
        _hwnd = PanelWindow.Setup(this, rounded: false);
        PanelWindow.NoActivate(_hwnd);
        _appBar = new AppBar(_hwnd);
        DownloadsButton.RightTapped += Files_RightTapped;
        BinButton.RightTapped += Bin_RightTapped;
        AppsButton.RightTapped += Apps_RightTapped;
        Root.Background = Ui.Clear; // иначе промежутки между значками не ловят нажатия
        Root.RightTapped += Dock_RightTapped;
        SystemBackdrop = _glass;

        ImportPinned();
        _timer.Tick += (_, _) => Alive.Do("док", Tick);
        _slide.Tick += (_, _) => SlideStep();
        Apps.Changed += () => DispatcherQueue.TryEnqueue(() => RefreshApps(force: true));
    }

    public void ApplySettings()
    {
        ToolTipService.SetToolTip(StartButton, L.T("Пуск"));
        ToolTipService.SetToolTip(AppsButton, L.T("Все приложения"));
        ToolTipService.SetToolTip(BinButton, L.T("Корзина"));
        RefreshApps(force: true);
        Layout();
        UpdateTheme(force: true);
        _timer.Start();
    }

    public void Shutdown()
    {
        _timer.Stop();
        _slide.Stop();
        _appBar.Remove();
    }

    internal void OpenStart() => App.StartPopup.Toggle(_shown, _dark);

    internal string DebugState() =>
        $"Док: режим {App.Settings.DockMode}, виден {_wantShown}, верх {_currentTop} (показан {_shown.Top}, спрятан {_hiddenTop}), ширина {_width}; " +
        $"активное окно: {ClassOf(Foreground.Hwnd)} [{Foreground.Bounds.Left},{Foreground.Bounds.Top},{Foreground.Bounds.Right},{Foreground.Bounds.Bottom}], " +
        $"рабочий стол {Foreground.IsDesktop}, полный экран {Foreground.IsFullscreen}, тёмный {_dark}";

    // ---------- размещение ----------

    private void Layout()
    {
        // Основной док: на главном мониторе или на том, где сейчас курсор. Дополнительный — на своём мониторе.
        if (Secondary) _current = MonitorHandle;
        else if (App.Settings.DockScreens != "cursor" || _current == IntPtr.Zero) _current = MonitorFromPoint(new POINT { X = 0, Y = 0 }, 1);
        _monitor = InfoOf(_current).rcMonitor;
        if (MonitorFromWindow(_hwnd, 2) != _current)
        {
            // Сначала переносим окно на нужный монитор: от него зависит масштаб.
            SetWindowPos(_hwnd, IntPtr.Zero, _monitor.Left + 40, _monitor.Bottom - 200, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
        double scale = PanelWindow.ScaleOf(_hwnd);
        // На дополнительном доке только «Пуск», все приложения и окна этого монитора.
        Visibility extra = Secondary ? Visibility.Collapsed : Visibility.Visible;
        DownloadsCell.Visibility = extra;
        BinButton.Visibility = extra;
        TailDivider.Visibility = extra;

        Items.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        // Размер дока: содержимое раскладывается как обычно и целиком увеличивается, окно — вместе с ним.
        double zoom = Math.Clamp(App.Settings.DockZoom, 70, 150) / 100.0, wide = Math.Max(Items.DesiredSize.Width, 200);
        Root.Width = wide;
        Root.Height = 64;
        Root.HorizontalAlignment = HorizontalAlignment.Left;
        Root.VerticalAlignment = VerticalAlignment.Top;
        Root.RenderTransform = new Microsoft.UI.Xaml.Media.ScaleTransform { ScaleX = zoom, ScaleY = zoom };
        _width = (int)Math.Ceiling(wide * scale * zoom);
        _height = (int)Math.Ceiling(64 * scale * zoom);
        int margin = (int)Math.Round(MarginBottom * scale);

        int left = _monitor.Left + (_monitor.Width - _width) / 2;
        int top = _monitor.Bottom - margin - _height;
        _shown = new RECT { Left = left, Top = top, Right = left + _width, Bottom = top + _height };
        _hiddenTop = _monitor.Bottom + 2;

        if (App.Settings.DockMode == "reserve")
        {
            int gap = margin; // расстояние от окон до дока постоянное, такое же, как от дока до края экрана
            _appBar.Reserve(ABE_BOTTOM, _monitor, _height + margin + gap);
            int bottom = InfoOf(_current).rcWork.Bottom;
            if (bottom != _workBottom)
            {
                _workBottom = bottom;
                Tiler.RefitAll();
                Log.Write($"Док: своя полоса {_height + margin + gap}, окнам доступно до {bottom} из {_monitor.Bottom}");
            }
        }
        else { _appBar.Remove(); _workBottom = 0; }

        if (!_placed)
        {
            _placed = true;
            _wantShown = App.Settings.DockMode != "always";
        }
        _targetTop = _wantShown ? _shown.Top : _hiddenTop;
        if (!_slide.IsEnabled) _currentTop = _targetTop;
        SetWindowPos(_hwnd, IntPtr.Zero, left, _currentTop, _width, _height, SWP_NOZORDER | SWP_NOACTIVATE);
        PanelWindow.Round(_hwnd, _width, _height, DockRadius * scale * zoom);
    }

    private void Tick()
    {
        try
        {
            _tick++;
            if (!Secondary && App.Settings.DockScreens == "cursor")
            {
                // Док переезжает на монитор, где сейчас курсор.
                GetCursorPos(out POINT at);
                IntPtr under = MonitorFromPoint(at, 2);
                if (under != IntPtr.Zero && under != _current && !_menuOpen && !App.StartOpen) { _current = under; _slide.Stop(); Layout(); UpdateTheme(force: true); }
            }
            Foreground.Update(_monitor);
            if (_tick % 5 == 0) RefreshApps(force: false);
            if (_tick % 5 == 2 && App.Settings.DockMode == "reserve") Tiler.FitAbove(_current);

            bool show = DecideShown();
            if (show != _wantShown)
            {
                _wantShown = show;
                _targetTop = show ? _shown.Top : _hiddenTop;
                _slide.Start();
            }
            if (_wantShown && _tick % 2 == 0) PanelWindow.KeepOnTop(_hwnd, "док");
            if (_tick % 3 == 0) UpdateTheme(force: false);
            HoverDownloads();
        }
        catch (Exception ex) { Log.Write("Док: " + ex.Message); }
    }

    private RECT RectOf(FrameworkElement element)
    {
        double scale = PanelWindow.ScaleOf(_hwnd);
        Point p = element.TransformToVisual(null).TransformPoint(new Point(0, 0));
        int left = _shown.Left + (int)(p.X * scale), top = _currentTop + (int)(p.Y * scale);
        return new RECT { Left = left, Top = top, Right = left + (int)(element.ActualWidth * scale), Bottom = top + (int)(element.ActualHeight * scale) };
    }

    private RECT DownloadsRect()
    {
        double scale = PanelWindow.ScaleOf(_hwnd);
        Point p = DownloadsButton.TransformToVisual(null).TransformPoint(new Point(0, 0));
        int left = _shown.Left + (int)(p.X * scale), top = _currentTop + (int)(p.Y * scale);
        return new RECT { Left = left, Top = top, Right = left + (int)(DownloadsButton.ActualWidth * scale), Bottom = top + (int)(DownloadsButton.ActualHeight * scale) };
    }

    /// <summary>Курсор задержался над кнопкой «Загрузки» — раскрываем веер недавних файлов.</summary>
    private void HoverDownloads()
    {
        if (Secondary || _currentTop != _shown.Top || App.StartOpen) { _hoverTicks = 0; return; }
        GetCursorPos(out POINT c);
        RECT r = DownloadsRect();
        bool over = c.X >= r.Left && c.X <= r.Right && c.Y >= r.Top && c.Y <= r.Bottom;
        _hoverTicks = over ? _hoverTicks + 1 : 0;
        if (_hoverTicks == 2) App.StackPopup.Open(r, _dark);
    }

    internal void DebugStack() => App.StackPopup.Open(DownloadsRect(), _dark, hold: true);

    /// <summary>Виден ли док: зависит от режима, активного окна и курсора.</summary>
    private bool DecideShown()
    {
        string mode = App.Settings.DockMode;
        GetCursorPos(out POINT cursor);

        bool overDock = cursor.X >= _shown.Left - 24 && cursor.X <= _shown.Right + 24 && cursor.Y >= _shown.Top - 12;
        bool atEdge = cursor.Y >= _monitor.Bottom - 2 && cursor.X >= _shown.Left - 60 && cursor.X <= _shown.Right + 60;

        if (_menuOpen || App.StartOpen || App.StackOpen || App.PreviewOpen || App.SystemMenuOpen) return true; // пока открыто меню, док не уезжает
        if (Foreground.IsFullscreen) return false;           // в полноэкранном режиме док не показывается
        if (mode is "reserve" or "top") return true;         // место занято или док нарочно лежит поверх окон: всегда на виду

        bool covered = mode == "always" || (!Foreground.IsDesktop && Foreground.Hwnd != IntPtr.Zero && Foreground.Bounds.Intersects(_shown));
        if (!covered) return true;

        // Док спрятан: выезжает от нижнего края и остаётся, пока курсор над ним.
        if (atEdge || (_wantShown && overDock)) { _leftAt = DateTime.MinValue; return true; }
        if (_wantShown)
        {
            if (_leftAt == DateTime.MinValue) _leftAt = DateTime.Now;
            return (DateTime.Now - _leftAt).TotalMilliseconds < 500; // небольшая задержка перед уходом
        }
        return false;
    }

    private void SlideStep()
    {
        int distance = _targetTop - _currentTop;
        if (Math.Abs(distance) <= 2)
        {
            _currentTop = _targetTop;
            _slide.Stop();
        }
        else _currentTop += (int)Math.Ceiling(Math.Abs(distance) * 0.35) * Math.Sign(distance);
        SetWindowPos(_hwnd, IntPtr.Zero, _shown.Left, _currentTop, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    // ---------- тема ----------

    private void UpdateTheme(bool force)
    {
        string mode = App.Settings.DockTheme;
        bool dark = _dark;
        if (mode == "dark") dark = true;
        else if (mode == "light") dark = false;
        else if (_shown.Width > 0)
        {
            double scale = PanelWindow.ScaleOf(_hwnd);
            // Док виден: меряем полоску над ним. Спрятан: меряем само место, куда он выедет.
            RECT probe = _currentTop == _shown.Top
                ? new RECT { Left = _shown.Left, Right = _shown.Right, Top = _shown.Top - (int)(50 * scale), Bottom = _shown.Top - (int)(3 * scale) }
                : _shown;
            if (App.Settings.DockMode == "reserve")
            {
                // У дока своя полоса, окна на неё не заходят: под доком обои. Меряем их по бокам от дока, на его высоте,
                // а не окно над ним, иначе на тёмных обоях под светлым окном док становится тёмным и теряется.
                int pad = (int)(24 * scale);
                double left = ThemeSampler.Luma(new RECT { Left = _monitor.Left + pad, Right = _shown.Left - pad, Top = _shown.Top, Bottom = _shown.Bottom });
                double right = ThemeSampler.Luma(new RECT { Left = _shown.Right + pad, Right = _monitor.Right - pad, Top = _shown.Top, Bottom = _shown.Bottom });
                double luma = left < 0 ? right : right < 0 ? left : (left + right) / 2;
                if (luma >= 0)
                {
                    _backgroundDark = ThemeSampler.Decide(luma, _backgroundDark);
                    dark = mode == "match" ? _backgroundDark : !_backgroundDark;
                }
            }
            else if (_currentTop == _shown.Top || _currentTop == _hiddenTop)
                dark = ThemeSampler.Resolve(mode, probe, ref _backgroundDark, _dark);
        }
        if (dark == _dark && !force) return;
        _dark = dark;
        Root.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        Rim.BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(0x33, 255, 255, 255) : Color.FromArgb(0xB0, 255, 255, 255));
        _glass.SetDark(dark);
        RefreshApps(force: true);
    }

    // ---------- программы ----------

    /// <summary>При первом запуске переносит в док ярлыки, закреплённые на панели задач Windows.</summary>
    private static void ImportPinned()
    {
        Settings s = App.Settings;
        if (s.PinnedImported) return;
        try
        {
            string folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
            if (Directory.Exists(folder))
            {
                foreach (string link in Directory.GetFiles(folder, "*.lnk").OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase).Take(12))
                {
                    string target = ShellIcons.ResolveLink(link);
                    string key = target.Length > 0 ? target.ToLowerInvariant() : link.ToLowerInvariant();
                    if (s.Pinned.Any(p => p.Key == key)) continue;
                    s.Pinned.Add(new PinnedApp { Key = key, Name = System.IO.Path.GetFileNameWithoutExtension(link), Launch = link, Icon = link });
                }
            }
        }
        catch (Exception ex) { Log.Write("Перенос закреплённых программ: " + ex.Message); }
        s.PinnedImported = true;
        s.Save();
        Log.Write("В док перенесено закреплённых программ: " + s.Pinned.Count);
    }

    private string NameFor(WinInfo window)
    {
        if (window.Aumid.Length > 0)
        {
            AppEntry? app = Apps.ById(window.Aumid);
            if (app != null) return app.Name;
        }
        if (window.ExePath.Length > 0)
        {
            if (_names.TryGetValue(window.ExePath, out string? cached)) return cached;
            string name = System.IO.Path.GetFileNameWithoutExtension(window.ExePath);
            try
            {
                string? description = FileVersionInfo.GetVersionInfo(window.ExePath).FileDescription;
                if (!string.IsNullOrWhiteSpace(description)) name = description;
            }
            catch { }
            _names[window.ExePath] = name;
            return name;
        }
        return window.Title;
    }

    private void RefreshApps(bool force)
    {
        List<WinInfo> windows = WindowTracker.Snapshot();
        if (Secondary) windows = windows.Where(w => MonitorFromWindow(w.Hwnd, 2) == MonitorHandle).ToList();
        else if (App.Settings.DockScreens == "all")
        {
            // Как в Windows: окна других мониторов показывает док того монитора.
            var others = App.ExtraDocks.Select(x => x.MonitorHandle).ToHashSet();
            windows = windows.Where(w => !others.Contains(MonitorFromWindow(w.Hwnd, 2))).ToList();
        }
        // Space.Explore отдельным значком не показываем: его место занимает кнопка с папкой.
        // На дополнительных доках такой кнопки нет, поэтому там он остаётся обычным значком.
        List<WinInfo> files = Secondary ? new() : windows.Where(w => Launcher.IsSpaceExplore(w.ExePath)).ToList();
        if (files.Count > 0) windows = windows.Except(files).ToList();
        var byKey = windows.GroupBy(w => w.Key).ToDictionary(g => g.Key, g => g.ToList());
        foreach (string key in byKey.Keys) if (!_order.Contains(key)) _order.Add(key);
        _order.RemoveAll(k => !byKey.ContainsKey(k));

        var items = new List<DockItem>();
        foreach (PinnedApp pin in Secondary ? new List<PinnedApp>() : App.Settings.Pinned)
        {
            if (pin.StartOnly) continue; // закреплено только в «Пуске»
            if (Launcher.IsSpaceExplore(pin.Key) || Launcher.IsSpaceExplore(pin.Launch) || pin.Name.Equals("Space.Explore", StringComparison.OrdinalIgnoreCase)) continue;
            items.Add(new DockItem
            {
                Key = pin.Key, Name = pin.Name, Launch = pin.Launch, Icon = pin.Icon, Pinned = true,
                Windows = byKey.TryGetValue(pin.Key, out var list) ? list : new List<WinInfo>(),
            });
        }
        foreach (string key in _order)
        {
            if (items.Any(i => i.Key == key)) continue;
            List<WinInfo> list = byKey[key];
            WinInfo first = list[0];
            string source = first.Aumid.Length > 0 ? @"shell:AppsFolder\" + first.Aumid : first.ExePath;
            items.Add(new DockItem { Key = key, Name = NameFor(first), Launch = source, Icon = source, Windows = list });
        }

        Ui.Dark = _dark;
        IntPtr active = Foreground.Hwnd;
        string signature = _dark + "|" + string.Join("|", items.Select(i => i.Key + (i.Windows.Count > 0 ? "+" : "-") + (i.Windows.Any(w => w.Hwnd == active) ? "*" : "") + (i.Windows.Count > 0 ? WindowIcons.Stamp(i.Key).ToString("x") : "")));
        signature += "|files:" + files.Count + (files.Any(w => w.Hwnd == active) ? "*" : "");
        _items = items;
        _filesItem.Windows = files;
        if (_dragCell != null) return; // значок тащат: не перестраиваем док у него под рукой
        if (signature == _signature && !force) return;
        _signature = signature;

        AppsPanel.Children.Clear();
        foreach (DockItem item in items) AppsPanel.Children.Add(MakeButton(item, active));
        UpdateFilesButton(active);
        Layout();
    }

    private FrameworkElement MakeButton(DockItem item, IntPtr active)
    {
        bool running = item.Windows.Count > 0;
        bool isActive = item.Windows.Any(w => w.Hwnd == active);

        double size = Math.Clamp(App.Settings.DockIconSize, 24, 44);
        var image = new Image { Width = size, Height = size };
        // Программа запущена и сменила значок окна (например, под свою тему) — показываем его, иначе обычный.
        if (running && WindowIcons.For(item.Key) is { } own) image.Source = own;
        else _ = Ui.LoadIconAsync(image, item.Icon, 96);
        var button = new Button
        {
            Width = 48,
            Height = 48,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(14),
            Background = isActive ? Ui.Press : Ui.Clear,
            Content = image,
        };
        if (!running) ToolTipService.SetToolTip(button, item.Name);
        button.Click += (_, _) => { if (_dragCell != null || _dragDone) { _dragDone = false; return; } App.Preview.HidePopup(); Activate(item); }; // значок тащили — это не щелчок
        if (running)
        {
            // Курсор задержался над значком — показываем уменьшенные окна программы.
            DispatcherTimer? wait = null;
            button.PointerEntered += (_, _) =>
            {
                wait ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
                wait.Tick -= Show;
                wait.Tick += Show;
                wait.Start();
            };
            button.PointerExited += (_, _) => wait?.Stop();
            void Show(object? sender, object e)
            {
                wait?.Stop();
                if (_menuOpen || _currentTop != _shown.Top) return;
                App.Preview.Open(item.Name, item.Windows.Select(w => (w.Hwnd, w.Title)).ToList(), RectOf(button), _dark);
            }
        }

        button.RightTapped += (_, e) => { e.Handled = true; ShowAppMenu(item, button); };

        var cell = new Grid { Width = 48, Height = 48 };
        cell.Children.Add(button);
        if (running)
        {
            cell.Children.Add(new Ellipse
            {
                Width = isActive ? 12 : 4,
                Height = 4,
                Fill = Ui.Ink(_dark),
                Opacity = 0.85,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, -6),
                IsHitTestVisible = false,
            });
        }
        cell.Tag = item;
        if (item.Pinned && !Secondary) MakeMovable(cell, button, item);
        return cell;
    }

    // ---------- порядок закреплённых значков ----------
    // Закреплённый значок можно перетащить на другое место среди закреплённых: остальные расступаются, порядок запоминается.

    private const double Pitch = 54; // значок 48 и промежуток 6
    private Grid? _dragCell;
    private bool _dragDone;

    private void MakeMovable(Grid cell, Button button, DockItem item)
    {
        POINT from = default;
        bool pressed = false;
        int index = 0, target = 0;
        double Unit() => PanelWindow.ScaleOf(_hwnd) * Math.Clamp(App.Settings.DockZoom, 70, 150) / 100.0;

        List<Grid> PinnedCells() => AppsPanel.Children.OfType<Grid>().Where(c => c.Tag is DockItem { Pinned: true }).ToList();

        void Finish(bool keep)
        {
            pressed = false;
            if (_dragCell != cell) return;
            _dragCell = null;
            _dragDone = true;
            foreach (Grid other in PinnedCells()) other.RenderTransform = null;
            Canvas.SetZIndex(cell, 0);
            cell.Opacity = 1;
            if (keep && target != index)
            {
                List<Grid> cells = PinnedCells();
                var s = App.Settings;
                PinnedApp? moved = s.Pinned.FirstOrDefault(p => p.Key == item.Key);
                string? anchor = (cells[target].Tag as DockItem)?.Key; // на чьё место встаёт значок
                if (moved != null && anchor != null)
                {
                    s.Pinned.Remove(moved);
                    int at = s.Pinned.FindIndex(p => p.Key == anchor);
                    s.Pinned.Insert(Math.Clamp(target > index ? at + 1 : at, 0, s.Pinned.Count), moved);
                    s.Save();
                    Log.Write("Док: значок " + item.Name + " переставлен на место " + (target + 1));
                }
            }
            _signature = "";
            RefreshApps(force: true);
        }

        button.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, e) =>
        {
            if (!e.GetCurrentPoint(button).Properties.IsLeftButtonPressed) return;
            pressed = true;
            _dragDone = false;
            GetCursorPos(out from);
        }), true);
        button.AddHandler(UIElement.PointerMovedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, e) =>
        {
            if (!pressed) return;
            GetCursorPos(out POINT now);
            double dx = (now.X - from.X) / Unit();
            if (_dragCell == null)
            {
                if (Math.Abs(dx) < 9) return;
                List<Grid> all = PinnedCells();
                if (all.Count < 2) { pressed = false; return; }
                _dragCell = cell;
                index = target = all.IndexOf(cell);
                App.Preview.HidePopup();
                button.CapturePointer(e.Pointer);
                Canvas.SetZIndex(cell, 10);
                cell.Opacity = 0.85;
            }
            if (_dragCell != cell) return;
            List<Grid> cells = PinnedCells();
            double least = -index * Pitch, most = (cells.Count - 1 - index) * Pitch, shift = Math.Clamp(dx, least - 10, most + 10);
            cell.RenderTransform = new TranslateTransform { X = shift };
            target = Math.Clamp(index + (int)Math.Round(shift / Pitch), 0, cells.Count - 1);
            // Соседи расступаются, освобождая место.
            for (int i = 0; i < cells.Count; i++)
            {
                if (cells[i] == cell) continue;
                double move = i > index && i <= target ? -Pitch : i < index && i >= target ? Pitch : 0;
                cells[i].RenderTransform = move == 0 ? null : new TranslateTransform { X = move };
            }
        }), true);
        button.AddHandler(UIElement.PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, e) =>
        {
            bool dragging = _dragCell == cell;
            pressed = false;
            if (!dragging) return;
            Finish(true);
            button.ReleasePointerCapture(e.Pointer);
        }), true);
        // Кнопка сама отпускает захват раньше, чем приходит «отпущено»: место запоминаем и здесь.
        button.PointerCaptureLost += (_, _) => { if (_dragCell == cell) Finish(true); };
    }

    private static void ForceQuit(DockItem item)
    {
        foreach (uint pid in item.Windows.Select(w => { GetWindowThreadProcessId(w.Hwnd, out uint p); return p; }).Distinct().ToList())
        {
            try
            {
                using Process process = Process.GetProcessById((int)pid);
                if (process.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                {
                    // Проводник — ещё и рабочий стол с панелью задач: сам процесс не трогаем, закрываем только его окна.
                    foreach (WinInfo w in item.Windows) PostMessage(w.Hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    Log.Write("Док: окнам Проводника отправлена команда закрытия");
                    continue;
                }
                Log.Write("Док: принудительно завершён процесс " + process.ProcessName);
                process.Kill();
            }
            catch (Exception ex) { Log.Write("Док, завершение: " + ex.Message); }
        }
    }

    /// <summary>Нажатие на значок: запустить, показать окно, перейти к следующему окну или свернуть.</summary>
    private void Activate(DockItem item)
    {
        if (item.Windows.Count == 0) { Launcher.OpenLaunchString(item.Launch); return; }
        int index = item.Windows.FindIndex(w => w.Hwnd == Foreground.Hwnd);
        if (index >= 0 && item.Windows.Count == 1 && !IsIconic(item.Windows[0].Hwnd)) ShowWindowAsync(item.Windows[0].Hwnd, SW_MINIMIZE);
        else WindowTracker.Activate(item.Windows[(index + 1) % item.Windows.Count].Hwnd);
    }

    public void ReloadPins() => RefreshApps(force: true);

    /// <summary>Сменился значок окна: перерисовать, если он есть в этом доке и меню не открыто.</summary>
    public void RefreshIcons() { if (!_menuOpen) RefreshApps(force: false); }

    private void TogglePin(DockItem item)
    {
        Settings s = App.Settings;
        if (item.Pinned) s.Pinned.RemoveAll(p => p.Key == item.Key);
        else if (s.Pinned.FirstOrDefault(p => p.Key.Equals(item.Key, StringComparison.OrdinalIgnoreCase)) is { } known) { known.StartOnly = false; known.Key = item.Key; } // уже есть в «Пуске» — показать и в доке
        else s.Pinned.Add(new PinnedApp { Key = item.Key, Name = item.Name, Launch = item.Launch, Icon = item.Icon });
        s.Save();
        RefreshApps(force: true);
    }

    // ---------- кнопки ----------

    private void Start_Click(object sender, RoutedEventArgs e) => OpenStart();

    // Правая кнопка на «Пуске»: системные инструменты.
    private void Start_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        App.SystemMenu.Toggle(RectOf(StartButton), _dark);
    }

    private void Apps_Click(object sender, RoutedEventArgs e) => App.Launchpad.Toggle();

    /// <summary>Окна Space.Explore, которыми управляет кнопка с папкой.</summary>
    private readonly DockItem _filesItem = new() { Name = "Space.Explore" };

    /// <summary>Точка под кнопкой с папкой и её меню — по открытым окнам Space.Explore.</summary>
    private void UpdateFilesButton(IntPtr active)
    {
        bool running = _filesItem.Windows.Count > 0;
        FilesDot.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        FilesDot.Width = _filesItem.Windows.Any(w => w.Hwnd == active) ? 12 : 4;
        FilesDot.Fill = Ui.Ink(_dark);
    }

    private void Downloads_Click(object sender, RoutedEventArgs e)
    {
        App.StackPopup.HidePopup();
        // Space.Explore открыт — показать его окно (или свернуть, если оно уже впереди), как у обычного значка.
        if (_filesItem.Windows.Count > 0) { Activate(_filesItem); return; }
        // Без папки в запуске: Space.Explore сам возвращает вкладки прошлого раза. «Загрузки» открываются из веера и меню.
        Launcher.OpenFileManager();
    }

    private void Bin_Click(object sender, RoutedEventArgs e) => Launcher.OpenRecycleBin();

    // ---------- меню по правой кнопке ----------

    private void OpenMenu(FrameworkElement at, MenuHeader? header, List<MenuEntry> items)
    {
        App.Preview.HidePopup();
        App.StackPopup.HidePopup();
        Menu.Show(RectOf(at), _dark, header, items, center: true);
    }

    private void CloseOrQuit(List<MenuEntry> items, DockItem item)
    {
        items.Add(MenuEntry.Rule);
        items.Add(new("\uE8BB", item.Windows.Count > 1 ? L.T("Закрыть все окна") : L.T("Закрыть окно"), () => { foreach (WinInfo w in item.Windows) PostMessage(w.Hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); }));
        // Для зависших программ: процесс завершается без вопросов, как «Снять задачу» в диспетчере задач. Поэтому со второго нажатия.
        items.Add(new("\uE71A", L.T("Завершить принудительно"), () => ForceQuit(item)) { Danger = true, Confirm = true });
    }

    private void ShowAppMenu(DockItem item, FrameworkElement button)
    {
        bool running = item.Windows.Count > 0;
        var items = new List<MenuEntry>();
        if (item.Windows.Count > 1)
        {
            items.Add(MenuEntry.Title(L.T("Окна")));
            foreach (WinInfo w in item.Windows.Take(7))
                items.Add(new("\uE737", w.Title.Length > 0 ? w.Title : item.Name, () => WindowTracker.Activate(w.Hwnd)) { Right = IsIconic(w.Hwnd) ? L.T("свёрнуто") : w.Hwnd == Foreground.Hwnd ? "●" : "" });
            items.Add(MenuEntry.Rule);
        }
        items.Add(new(running ? "\uE78B" : "\uE8E5", running ? L.T("Новое окно") : L.T("Открыть"), () => Launcher.OpenLaunchString(item.Launch)));
        string exe = running ? item.Windows[0].ExePath : System.IO.File.Exists(item.Launch) ? item.Launch : "";
        if (exe.Length > 0) items.Add(new("\uE838", L.T("Открыть расположение"), () => Launcher.Reveal(exe)));
        items.Add(new(item.Pinned ? "\uE77A" : "\uE718", item.Pinned ? L.T("Открепить от дока") : L.T("Закрепить в доке"), () => TogglePin(item)));
        if (running)
        {
            bool wide = Tiler.IsWide(item.Key, item.Windows[0].ExePath);
            items.Add(new("\uF0E2", L.T("Не делить экран плитками"), () => Tiler.SetWide(item.Key, !wide)) { Checked = wide });
            CloseOrQuit(items, item);
        }
        string detail = !running ? L.T("не запущено") : item.Windows.Count == 1 ? (item.Windows[0].Title.Length > 0 && item.Windows[0].Title != item.Name ? item.Windows[0].Title : L.T("запущено")) : L.T("окон: ") + item.Windows.Count;
        OpenMenu(button, new MenuHeader(item.Name, detail, item.Icon, running ? WindowIcons.For(item.Key) : null), items);
    }

    private void Files_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        var items = new List<MenuEntry>
        {
            new("\uEC50", L.T("Файловый менеджер"), Launcher.OpenFileManager),
            new("\uE896", L.T("Открыть «Загрузки»"), () => Launcher.OpenFolder(Launcher.DownloadsFolder)),
            new("\uE8A5", L.T("Документы"), () => Launcher.OpenFolder(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))),
            new("\uE8FC", L.T("Рабочий стол"), () => Launcher.OpenFolder(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory))),
        };
        if (_filesItem.Windows.Count > 0) CloseOrQuit(items, _filesItem);
        OpenMenu(DownloadsButton, new MenuHeader(L.T("Файлы"), _filesItem.Windows.Count > 0 ? L.T("окон: ") + _filesItem.Windows.Count : "", Glyph: "\uE8B7"), items);
    }

    private void Bin_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        bool empty = RecycleBin.Query().count == 0;
        OpenMenu(BinButton, new MenuHeader(L.T("Корзина"), RecycleBin.Describe(), Glyph: "\uE74D"), new List<MenuEntry>
        {
            new("\uE8E5", L.T("Открыть"), Launcher.OpenRecycleBin),
            MenuEntry.Rule,
            new("\uE74D", L.T("Очистить корзину"), RecycleBin.Empty) { Danger = true, Confirm = true, Enabled = !empty },
        });
    }

    private void Apps_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        OpenMenu(AppsButton, null, new List<MenuEntry>
        {
            new("\uE71D", L.T("Все приложения"), () => App.Launchpad.Toggle()),
            new("\uE721", L.T("Поиск"), () => App.Spotlight.Toggle()),
            new("\uE74C", L.T("Установленные приложения"), () => Launcher.Open("ms-settings:appsfeatures")),
        });
    }

    /// <summary>Правая кнопка по самому доку: его режим и то, что рядом.</summary>
    private void Dock_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        Settings s = App.Settings;
        var items = new List<MenuEntry> { MenuEntry.Title(L.T("Док")) };
        foreach (var (glyph, title, mode) in new[] { ("\uE73F", L.T("Прятать под окном"), "smart"), ("\uE70D", L.T("Всегда прятать"), "always"), ("\uE75B", L.T("Оставлять место"), "reserve") })
            items.Add(new(glyph, title, () => { s.DockMode = mode; s.Save(); App.ApplySettings(); }) { Checked = s.DockMode == mode });
        items.Add(MenuEntry.Rule);
        items.Add(new("\uF0E2", L.T("Расставить окна плитками сейчас"), Tiler.ArrangeNow));
        items.Add(new("\uE9D9", L.T("Диспетчер задач"), () => Launcher.Open("taskmgr.exe")));
        items.Add(new("\uE713", L.T("Параметры дока"), () => App.SettingsPopup.OpenAt(2)));
        App.Preview.HidePopup();
        Menu.Show(Menu.Cursor() with { Top = _shown.Top, Bottom = _shown.Bottom }, _dark, null, items, center: true);
    }
}
