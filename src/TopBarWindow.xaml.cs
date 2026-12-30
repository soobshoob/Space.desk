using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using static SpaceDesk.Native;

namespace SpaceDesk;

public sealed partial class TopBarWindow : Window
{
    private readonly IntPtr _hwnd;
    private readonly GlassBackdrop _glass = new();
    private readonly AppBar _appBar;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private RECT _rect;
    private RECT _monitor;
    private bool _dark;
    private bool _hiddenForFullscreen;
    private uint _namedPid;
    private DateTime _lastWheel = DateTime.MinValue;
    private int _tick;
    private string _islandSignature = "";
    private bool _micOn;
    private string _batterySignature = "";
    private bool _backgroundDark;

    public IntPtr Hwnd => _hwnd;
    public bool IsDark => _dark;
    internal RECT BarRect => _rect;

    public TopBarWindow()
    {
        InitializeComponent();
        _hwnd = PanelWindow.Setup(this, rounded: false);
        _appBar = new AppBar(_hwnd);
        _glass.TopBar = true;
        SystemBackdrop = _glass;

        UpdateAvatar();
        Profile.Changed += () => DispatcherQueue.TryEnqueue(UpdateAvatar);
        Caffeine.Changed += UpdateCaffeineIcon;
        UpdateCaffeineIcon();

        Hotkey.Register(_hwnd);
        StartLanguageWatch();
        BarMenus();
        Hotkey.Pressed += () => App.Spotlight.Toggle();
        Hotkey.WinPressed += () => App.Dock?.OpenStart();
        Touchpad.DesktopSwipeUp += () => { if (!App.Launchpad.IsOpen) App.Launchpad.Toggle(); };
        Touchpad.OverPanel = SwipeOverNotch;
        Hotkey.MediaKey += () => _ = Media.ToggleAsync();
        Hotkey.SwitchStep += step => App.AltTab.Step(step);
        Hotkey.SwitchCommit += () => App.AltTab.Commit();
        Hotkey.SwitchCancel += () => App.AltTab.Cancel();

        _timer.Tick += (_, _) => Alive.Do("полоса", Tick);
        _timer.Start();
    }

    public void ApplySettings()
    {
        Settings s = App.Settings;
        double scale = PanelWindow.ScaleOf(_hwnd);
        _monitor = MonitorOf(_hwnd).rcMonitor;
        int height = (int)Math.Round((s.Compact ? 28 : 36) * scale);
        CloseNotch();
        Root.Height = s.Compact ? 28 : 36;

        CafButton.Visibility = s.ShowCaffeine ? Visibility.Visible : Visibility.Collapsed;

        // Кнопки слева: подписи или значки; подсказки и размер текста.
        (Button button, FontIcon icon, TextBlock label, string text)[] left =
        {
            (SearchButton, SearchButtonIcon, SearchButtonLabel, L.T("Поиск")), (FilesButton, FilesButtonIcon, FilesButtonLabel, L.T("Файлы")), (GearButton, GearButtonIcon, GearButtonLabel, L.T("Параметры")), (NoteButton, NoteButtonIcon, NoteButtonLabel, L.T("Заметка")),
        };
        foreach (var (button, icon, label, text) in left)
        {
            label.Text = text;
            label.FontSize = 13 * Ui.Scale;
            label.Visibility = s.BarLabels ? Visibility.Visible : Visibility.Collapsed;
            icon.Visibility = s.BarLabels ? Visibility.Collapsed : Visibility.Visible;
            button.Padding = s.BarLabels ? new Thickness(8, 3, 8, 3) : new Thickness(6, 3, 6, 3);
            ToolTipService.SetToolTip(button, s.BarLabels ? null : text);
        }
        ToolTipService.SetToolTip(UserButton, L.T("Профиль и параметры оболочки"));
        ToolTipService.SetToolTip(TrayButton, L.T("Скрытое"));
        ToolTipService.SetToolTip(MicIcon, L.T("Микрофон используется"));
        ToolTipService.SetToolTip(LangButton, L.T("Язык ввода"));
        ToolTipService.SetToolTip(ClockButton, L.T("Календарь"));
        ToolTipService.SetToolTip(ClockCenterButton, L.T("Календарь"));
        AppName.FontSize = 13.5 * Ui.Scale;
        ClockText.FontSize = ClockCenterText.FontSize = LangText.FontSize = BatteryText.FontSize = 13 * Ui.Scale;
        bool clockCenter = s.ClockPlace == "center";
        ClockButton.Visibility = clockCenter ? Visibility.Collapsed : Visibility.Visible;
        ClockCenterButton.Visibility = clockCenter ? Visibility.Visible : Visibility.Collapsed;
        _batterySignature = "";
        StyleIsland();
        HookIsland();
        UpdateAvatar();

        _rect = _appBar.Reserve(ABE_TOP, _monitor, height);
        AppWindow.MoveAndResize(new RectInt32(_rect.Left, _rect.Top, _rect.Width, _rect.Height));
        UpdateTheme(force: true);
        RenderIsland(force: true);
        Tick();
    }

    public void Shutdown()
    {
        _timer.Stop();
        Hotkey.Unregister();
        _appBar.Remove();
    }

    /// <summary>Место элемента полосы на экране: по нему выравниваются всплывающие панели.</summary>
    private RECT Anchor(FrameworkElement element)
    {
        double scale = PanelWindow.ScaleOf(_hwnd);
        Point p = element.TransformToVisual(null).TransformPoint(new Point(0, 0));
        int left = _rect.Left + (int)(p.X * scale);
        return new RECT { Left = left, Top = _rect.Top, Right = left + (int)(element.ActualWidth * scale), Bottom = _rect.Bottom };
    }

    private void UpdateAvatar()
    {
        UserButton.Content = Profile.Avatar(App.Settings.Compact ? 16 : 22, _dark);
    }

    private void Tick()
    {
        try
        {
            _tick++;
            Foreground.Update(_monitor);
            Taskbar.KeepHidden();
            // Сменили разрешение экрана: полоса и док занимают место заново.
            RECT screen = MonitorOf(_hwnd).rcMonitor;
            if (_tick % 4 == 3 && (screen.Width != _monitor.Width || screen.Height != _monitor.Height)) { Log.Write($"Экран: {screen.Width}×{screen.Height}"); App.ApplySettings(); }

            // В полноэкранном режиме полоса не показывается.
            if (Foreground.IsFullscreen != _hiddenForFullscreen)
            {
                _hiddenForFullscreen = Foreground.IsFullscreen;
                if (_hiddenForFullscreen) { CloseNotch(); AppWindow.Hide(); } else AppWindow.Show(false);
            }

            string clock;
            try { clock = DateTime.Now.ToString(App.Settings.ClockFormat, CultureInfo.CurrentCulture); }
            catch (FormatException) { clock = DateTime.Now.ToString("ddd d MMM  HH:mm", CultureInfo.CurrentCulture); }
            if (ClockText.Text != clock) { ClockText.Text = clock; ClockCenterText.Text = clock; }
            UpdateLanguage();
            UpdateAppName();
            if (_tick % 4 == 1 || _batterySignature.Length == 0)
            {
                UpdateBattery();
                UpdateNetwork();
                bool mic = Microphone.InUse();
                if (mic != _micOn) { _micOn = mic; MicIcon.Visibility = mic ? Visibility.Visible : Visibility.Collapsed; }
                _ = Media.UpdateAsync(); // музыка показывается рядом с любым видом
                if (App.Settings.IslandMode == 3 && _tick % 40 == 1) _ = Weather.UpdateAsync();
                if (_tick % 20 == 1) Hotkey.TryRegister();
            }
            RenderIsland(force: false);
            UpdateTheme(force: false);
            if (!_hiddenForFullscreen) PanelWindow.KeepOnTop(_hwnd, "полоса");
        }
        catch (Exception ex) { Log.Write("Полоса: " + ex.Message); }
    }

    // ---------- тема ----------

    private void UpdateTheme(bool force)
    {
        string mode = App.Settings.TopTheme;
        bool dark = _dark;
        if (mode == "dark") dark = true;
        else if (mode == "light") dark = false;
        else if (!_hiddenForFullscreen && _rect.Width > 0)
        {
            // Меряем широкую полосу экрана под панелью: по ней видно, какой фон рядом.
            double scale = PanelWindow.ScaleOf(_hwnd);
            var probe = new RECT
            {
                Left = _rect.Left + _rect.Width / 8,
                Right = _rect.Right - _rect.Width / 8,
                Top = _rect.Bottom + (int)(3 * scale),
                Bottom = _rect.Bottom + (int)(60 * scale),
            };
            // Прозрачное стекло показывает то, что за самой полосой (обычно обои), а не окно под ней:
            // цвет текста подбираем по самой полосе, иначе тёмный текст окажется на тёмном фоне.
            if (App.Settings.LiquidGlass && mode != "auto")
                probe = new RECT { Left = _rect.Left + _rect.Width / 8, Right = _rect.Right - _rect.Width / 8, Top = _rect.Top + 2, Bottom = _rect.Bottom - 2 };
            dark = ThemeSampler.Resolve(mode, probe, ref _backgroundDark, _dark);
        }
        if (dark == _dark && !force) return;
        _dark = dark;
        Root.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        NotchHost.RequestedTheme = NotchLook ? ElementTheme.Dark : Root.RequestedTheme;
        CloseNotch();
        _glass.SetDark(dark);
        UpdateAvatar();
        _batterySignature = "";
        UpdateBattery();
        UpdateNetwork();
        RenderIsland(force: true);
    }

    // ---------- правая часть ----------

    private void UpdateBattery()
    {
        bool has = GetSystemPowerStatus(out SYSTEM_POWER_STATUS st) && st.BatteryLifePercent <= 100 && (st.BatteryFlag & 128) == 0;
        string style = App.Settings.BatteryStyle;
        bool charging = st.ACLineStatus == 1;
        string signature = has + "/" + st.BatteryLifePercent + "/" + charging + "/" + style + "/" + _dark;
        if (signature == _batterySignature) return;
        _batterySignature = signature;
        if (!has) { BatteryHost.Content = null; BatteryText.Visibility = Visibility.Collapsed; return; } // батареи нет
        BatteryHost.Content = Ui.Battery(st.BatteryLifePercent, charging, style == "inside", _dark);
        BatteryText.Text = style == "beside" ? st.BatteryLifePercent + " %" : "";
        BatteryText.Visibility = style == "beside" ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(QuickButton, L.T("Заряд ") + st.BatteryLifePercent + " %" + (charging ? L.T(", заряжается") : "") + L.T(". Сеть, звук, яркость"));
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize, flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public RECT rcCaret;
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);

    private DispatcherTimer? _langTimer;

    /// <summary>Язык ввода проверяется часто и отдельно от остальной полосы: смена раскладки видна сразу.</summary>
    private void StartLanguageWatch()
    {
        _langTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _langTimer.Tick += (_, _) => { Hotkey.SyncRemote(); UpdateLanguage(); };
        _langTimer.Start();
    }

    private void UpdateLanguage()
    {
        // Раскладка — у того окна, куда сейчас идёт ввод: это может быть поле внутри активного окна
        // (например, имя файла при переименовании) со своим потоком.
        IntPtr active = GetForegroundWindow();
        if (active == IntPtr.Zero) return;
        uint thread = GetWindowThreadProcessId(active, out _);
        var info = new GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>() };
        if (GetGUIThreadInfo(thread, ref info) && info.hwndFocus != IntPtr.Zero)
        {
            uint focus = GetWindowThreadProcessId(info.hwndFocus, out _);
            if (focus != 0) thread = focus;
        }
        int lcid = (int)(GetKeyboardLayout(thread).ToInt64() & 0xFFFF);
        if (lcid == 0) return;
        try
        {
            string name = new CultureInfo(lcid).ThreeLetterWindowsLanguageName.ToUpperInvariant();
            name = name.Length > 3 ? name.Substring(0, 3) : name;
            if (LangText.Text != name) LangText.Text = name;
        }
        catch (CultureNotFoundException) { }
    }

    private string _netSignature = "";

    /// <summary>Три разных состояния: связи нет, кабель, Wi-Fi с силой сигнала.</summary>
    private async void UpdateNetwork()
    {
        await NetState.RefreshAsync();
        string signature = NetState.Kind + "/" + NetState.Bars + "/" + _dark + "/" + NetState.Text;
        if (signature == _netSignature) return;
        _netSignature = signature;
        NetHost.Content = Ui.Net(NetState.Kind, NetState.Bars, 14, _dark);
        ToolTipService.SetToolTip(NetHost, NetState.Text);
    }

    private void UpdateAppName()
    {
        if (Foreground.IsDesktop) { AppName.Text = L.T("Рабочий стол"); _namedPid = 0; return; }
        uint pid = Foreground.ProcessId;
        if (pid == 0 || pid == _namedPid) return;
        _namedPid = pid;
        string name = "";
        try
        {
            using Process p = Process.GetProcessById((int)pid);
            name = p.ProcessName;
            try
            {
                string? description = p.MainModule?.FileVersionInfo.FileDescription;
                if (!string.IsNullOrWhiteSpace(description)) name = description;
            }
            catch { /* к системным процессам доступа нет: остаётся имя процесса */ }
        }
        catch { }
        AppName.Text = name;
    }

    private async void Tray_Click(object sender, RoutedEventArgs e)
    {
        RECT anchor = Anchor(TrayButton);
        try
        {
            if (TrayHost.Running) App.TrayPopup.Toggle(anchor, _dark);
            else if (!await TrayOverflow.ToggleAsync(anchor)) App.TrayPopup.Toggle(anchor, _dark);
        }
        catch (Exception ex) { Log.Write("Скрытые значки: " + ex.Message); }
    }

    private void Lang_Click(object sender, RoutedEventArgs e) => App.LanguagePopup.Toggle(Anchor(LangButton), _dark);

    private void Quick_Click(object sender, RoutedEventArgs e) => App.QuickPopup.Toggle(Anchor(QuickButton), _dark);

    private void Clock_Click(object sender, RoutedEventArgs e)
    {
        bool center = App.Settings.ClockPlace == "center";
        App.ClockPopup.Toggle(Anchor(center ? ClockCenterButton : ClockButton), _dark, center);
    }

    private void Search_Click(object sender, RoutedEventArgs e) => App.Spotlight.Toggle();

    private void Files_Click(object sender, RoutedEventArgs e) => Launcher.OpenFileManager();

    // «Параметры» в полосе — параметры Windows; параметры оболочки открываются из профиля.
    private void Gear_Click(object sender, RoutedEventArgs e) => Launcher.Open("ms-settings:");

    // Левая кнопка — новая заметка; правая — поднять все заметки поверх окон.
    private void Note_Click(object sender, RoutedEventArgs e) => Notes.New();
    private void Note_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e) 
    {
        e.Handled = true;
        int count = Notes.All.Count();
        Menu.Show(Anchor(NoteButton), _dark, new MenuHeader(L.T("Заметки"), count == 0 ? L.T("пока нет") : L.T("на рабочем столе: ") + count, Glyph: "\uE70B"), new List<MenuEntry>
        {
            new("\uE710", L.T("Новая заметка"), Notes.New),
            new("\uE8A9", L.T("Показать все заметки"), Notes.ShowAll) { Enabled = count > 0 },
        });
    }

    private void BarMenus()
    {
        GearButton.RightTapped += (_, e) =>
        {
            e.Handled = true;
            Menu.Show(Anchor(GearButton), _dark, null, new List<MenuEntry>
            {
                new("\uE713", L.T("Параметры Space.desk"), () => App.SettingsPopup.Toggle(Anchor(GearButton), _dark)),
                new("\uE767", L.T("Звуки"), () => App.SettingsPopup.OpenAt(6)),
                new("\uE897", L.T("Справка"), () => App.SettingsPopup.OpenAt(5)),
                MenuEntry.Rule,
                new("\uE770", L.T("Параметры Windows"), () => Launcher.Open("ms-settings:")),
                new("\uE9D9", L.T("Диспетчер задач"), () => Launcher.Open("taskmgr.exe")),
            });
        };
        FilesButton.RightTapped += (_, e) =>
        {
            e.Handled = true;
            (string glyph, string title, Environment.SpecialFolder folder)[] places =
            {
                ("\uE8FC", L.T("Рабочий стол"), Environment.SpecialFolder.DesktopDirectory), ("\uE8A5", L.T("Документы"), Environment.SpecialFolder.MyDocuments),
                ("\uE91B", L.T("Изображения"), Environment.SpecialFolder.MyPictures), ("\uE8D6", L.T("Музыка"), Environment.SpecialFolder.MyMusic),
            };
            var items = new List<MenuEntry> { new("\uEC50", L.T("Файловый менеджер"), Launcher.OpenFileManager), new("\uE896", L.T("Открыть «Загрузки»"), () => Launcher.OpenFolder(Launcher.DownloadsFolder)) };
            items.AddRange(places.Select(p => new MenuEntry(p.glyph, p.title, () => Launcher.OpenFolder(Environment.GetFolderPath(p.folder)))));
            items.Add(MenuEntry.Rule);
            items.Add(new("\uE74D", L.T("Корзина"), Launcher.OpenRecycleBin) { Right = RecycleBin.Query().count == 0 ? L.T("пусто") : "" });
            Menu.Show(Anchor(FilesButton), _dark, null, items);
        };
        ClockButton.RightTapped += (_, e) => { e.Handled = true; ClockMenu(ClockButton); };
        ClockCenterButton.RightTapped += (_, e) => { e.Handled = true; ClockMenu(ClockCenterButton); };
    }

    private void ClockMenu(FrameworkElement at)
    {
        string date = DateTime.Now.ToString("dd.MM.yyyy");
        Menu.Show(Anchor(at), _dark, null, new List<MenuEntry>
        {
            new("\uE8C8", L.T("Копировать дату"), () => Launcher.CopyText(date)) { Right = date },
            new("\uE823", L.T("Формат даты и времени"), () => App.SettingsPopup.OpenAt(1)),
            new("\uE713", L.T("Дата и время в Windows"), () => Launcher.Open("ms-settings:dateandtime")),
        });
    }


    private void User_Click(object sender, RoutedEventArgs e) => App.UserPopup.Toggle(Anchor(UserButton), _dark);

    private void Caf_Click(object sender, RoutedEventArgs e) => App.CaffeinePopup.Toggle(Anchor(CafButton), _dark);

    // ---------- центральное поле ----------

    internal const int ModeCount = 6;
    internal static string[] ModeNames => new[] { L.T("Система"), L.T("Сеть"), L.T("Музыка"), L.T("Погода"), L.T("Буфер"), L.T("Полка") };

    /// <summary>Центральное поле — чёрная «капля» от верхнего края экрана (иначе пилюля в цвет полосы).</summary>
    internal static bool NotchLook => App.Settings.IslandLook != "pill";
    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush Black = new(Windows.UI.Color.FromArgb(255, 0, 0, 0));
    private Microsoft.UI.Xaml.Media.Brush? _pillBrush;

    private void StyleIsland()
    {
        Settings s = App.Settings;
        _pillBrush ??= Island.Background;
        if (NotchLook)
        {
            double radius = s.Compact ? 11 : 14;
            Island.Height = Root.Height;
            Island.CornerRadius = new CornerRadius(0, 0, radius, radius);
            Island.Background = Black;
            Island.RequestedTheme = ElementTheme.Dark;
            Island.Padding = new Thickness(8, 0, 8, 0);
        }
        else
        {
            Island.Height = s.Compact ? 22 : 28;
            Island.CornerRadius = new CornerRadius(s.Compact ? 11 : 14);
            Island.Background = _pillBrush;
            Island.RequestedTheme = ElementTheme.Default;
            Island.Padding = new Thickness(4, 0, 4, 0);
        }
    }

    private bool _islandHooked;

    private void HookIsland()
    {
        if (_islandHooked) return;
        _islandHooked = true;
        // Файл несут к полосе: панель раскрывается на «Полке», бросить можно и прямо на поле, и в раскрытую панель.
        var later = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        later.Tick += (_, _) => { later.Stop(); Shelf.Catch(_hwnd, ShelfHit); };
        later.Start();
        ClipHistory.Changed += () => { if (App.Settings.IslandMode == 4) RenderIsland(force: false); };
        Shelf.Changed += () => { if (App.Settings.IslandMode == 5) RenderIsland(force: false); };
    }

    /// <summary>Точка экрана над центральным полем или раскрытой панелью: сюда можно бросить файл на полку.</summary>
    private bool ShelfHit(int x, int y)
    {
        if (_hiddenForFullscreen) return false;
        RECT island = Anchor(Island);
        bool over = x >= island.Left && x <= island.Right && y >= _rect.Top && y <= _rect.Bottom;
        if (_notchOpen) over |= x >= _notchRect.Left && x <= _notchRect.Right && y >= _rect.Top && y <= _notchRect.Bottom;
        if (over && (!_notchOpen || App.Settings.IslandMode != 5)) OpenShelf();
        if (over) _notchHold = DateTime.Now.AddSeconds(2);
        return over;
    }

    internal void OpenShelf()
    {
        if (App.Settings.IslandMode != 5) SetIslandMode(5);
        if (_notchOpen) _notch.Jump(5); else OpenNotch(true);
    }

    private readonly List<Microsoft.UI.Xaml.Shapes.Rectangle> _bars = new();
    private readonly Random _random = new();
    private DispatcherTimer? _barsTimer;
    private double _level;

    private void RenderIsland(bool force)
    {
        int mode = Math.Clamp(App.Settings.IslandMode, 0, ModeCount - 1);
        if (mode == 1) SystemInfo.UpdateNetwork();
        bool playing = Media.Playing && Media.Text.Length > 0;
        string body = mode switch
        {
            0 => SystemText(),
            1 => $"↓ {SystemInfo.Rate(SystemInfo.DownRate)}    ↑ {SystemInfo.Rate(SystemInfo.UpRate)}",
            3 => Weather.Short,
            4 => ClipHistory.Short,
            5 => Shelf.Short,
            _ => Media.Text.Length > 0 ? (Media.Playing ? "" : "❙❙  ") + Media.Text : L.T("Сейчас ничего не играет"),
        };
        string signature = mode + "/" + _dark + "/" + App.Settings.IslandLook + "/" + App.Settings.Compact + "/" + body + "/" + playing + "/" + Media.Text;
        if (signature == _islandSignature && !force) return;
        _islandSignature = signature;

        bool ink = NotchLook || _dark; // на чёрной «капле» текст всегда светлый
        Ui.Dark = ink;
        double size = App.Settings.Compact ? 12 : 13;
        IslandPanel.Children.Clear();
        _bars.Clear();
        TextBlock label = Ui.Text(body, size, false, mode == 2 && Media.Text.Length == 0 ? 0.7 : 1);
        label.MaxWidth = playing && mode != 2 ? 300 : 420;
        label.Margin = new Thickness(12, 0, 12, 0);
        IslandPanel.Children.Add(label);

        // Играет музыка: поле делится на две части — выбранный вид и песня с «волнами» по громкости.
        if (playing)
        {
            if (mode != 2)
            {
                IslandPanel.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 1, Height = 14, Fill = Ui.Line, VerticalAlignment = VerticalAlignment.Center });
                TextBlock song = Ui.Text(Media.Text, size);
                song.MaxWidth = 240;
                song.Margin = new Thickness(12, 0, 8, 0);
                IslandPanel.Children.Add(song);
            }
            var waves = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2.5, Height = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            for (int i = 0; i < 5; i++)
            {
                var bar = new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 2.5, Height = 3, RadiusX = 1.25, RadiusY = 1.25, Fill = Ui.Ink(ink), VerticalAlignment = VerticalAlignment.Center };
                _bars.Add(bar);
                waves.Children.Add(bar);
            }
            IslandPanel.Children.Add(waves);
            if (_barsTimer == null)
            {
                _barsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
                _barsTimer.Tick += (_, _) => MoveBars();
            }
            _barsTimer.Start();
        }
        else _barsTimer?.Stop();
    }

    private static readonly double[] BarWeights = { 0.55, 0.85, 1.0, 0.8, 0.5 };

    private void MoveBars()
    {
        if (_bars.Count == 0 || _hiddenForFullscreen) return;
        // Уровень звука сглаживается: резко растёт, плавно спадает.
        double peak = AudioLevel.Peak();
        _level = peak > _level ? peak : _level * 0.78 + peak * 0.22;
        for (int i = 0; i < _bars.Count; i++)
            _bars[i].Height = 3 + 13 * Math.Min(1, _level * 1.6) * BarWeights[i] * (0.55 + 0.45 * _random.NextDouble());
    }

    private static string SystemText()
    {
        var (used, total) = SystemInfo.Memory();
        return $"{L.T("ЦП")} {SystemInfo.CpuCached()} %   ·   {L.T("ОЗУ")} {used:0.#}{L.T(" из ")}{total:0}{L.T(" ГБ")}";
    }

    internal void SetIslandMode(int mode)
    {
        App.Settings.IslandMode = (mode % ModeCount + ModeCount) % ModeCount;
        if (App.Settings.IslandMode == 3) _ = Weather.UpdateAsync();
        App.Settings.Save();
        if (App.Settings.IslandMode == 2) _ = Media.UpdateAsync();
        RenderIsland(force: true);
        if (_notchOpen && App.Settings.IslandMode != 2 && !_notchTall) { _notchTall = true; ShapeNotch(); }
    }

    /// <summary>По наведению поле вырастает вниз из полосы: подробности и выбор того, что показывать.</summary>
    private void Island_PointerEntered(object sender, PointerRoutedEventArgs e) => OpenNotch(false);

    private readonly NotchView _notch = new();
    private DispatcherTimer? _notchTimer;
    private bool _notchOpen;
    internal bool NotchOpen => _notchOpen;
    private RECT _notchRect, _notchIsland;
    private DateTime _notchHold = DateTime.MinValue, _notchOutside = DateTime.MinValue;
    private int _notchTicks;
    private bool _notchTall;

    private void OpenNotch(bool hold)
    {
        if (_notchOpen || _hiddenForFullscreen || _rect.Width == 0) return;
        _notchIsland = Anchor(Island);
        _notchTall = App.Settings.IslandMode != 2;
        if (App.Settings.IslandMode == 5) Shelf.Prune();
        _notchHold = hold ? DateTime.Now.AddSeconds(4) : DateTime.MinValue;
        _notchOutside = DateTime.MinValue;
        NotchHost.Children.Clear();
        NotchHost.Children.Add(_notch.Root);
        NotchHost.Visibility = Visibility.Visible;
        // «Капля» раскрывается целиком чёрной: и выпавшая панель, и часть полосы над ней.
        NotchHost.Background = NotchLook ? Black : null;
        NotchHost.RequestedTheme = NotchLook ? ElementTheme.Dark : Root.RequestedTheme;
        NotchCap.Visibility = NotchLook ? Visibility.Visible : Visibility.Collapsed;
        ClockCenterButton.RequestedTheme = NotchLook ? ElementTheme.Dark : ElementTheme.Default;
        ShapeNotch();

        _notchOpen = true;
        _notch.Show(NotchLook || _dark);
        if (_notchTimer == null)
        {
            _notchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _notchTimer.Tick += (_, _) => NotchTick();
        }
        _notchTicks = 0;
        _notchTimer.Start();
    }

    /// <summary>Размер и форма раскрытой панели под полосой.</summary>
    private void ShapeNotch()
    {
        double scale = PanelWindow.ScaleOf(_hwnd);
        double height = _notchTall ? NotchView.Tall : NotchView.Low;
        _notch.SetHeight(height);
        int w = (int)(NotchView.Width * scale), h = (int)(height * scale);
        int x = Math.Clamp((_notchIsland.Left + _notchIsland.Right) / 2 - _rect.Left - w / 2, 0, Math.Max(0, _rect.Width - w));
        _notchRect = new RECT { Left = _rect.Left + x, Top = _rect.Bottom, Right = _rect.Left + x + w, Bottom = _rect.Bottom + h };
        NotchHost.Margin = new Thickness(x / scale, Root.Height, 0, 0);
        NotchCap.Width = NotchView.Width;
        NotchCap.Margin = new Thickness(x / scale - Root.Padding.Left, 0, 0, 0);

        // Окно полосы становится выше; форма — полоса и под ней панель со скруглёнными нижними углами.
        SetWindowPos(_hwnd, IntPtr.Zero, _rect.Left, _rect.Top, _rect.Width, _rect.Height + h, SWP_NOZORDER | SWP_NOACTIVATE);
        int d = (int)(2 * 24 * scale);
        IntPtr region = CreateRectRgn(0, 0, _rect.Width, _rect.Height);
        IntPtr part = CreateRoundRectRgn(x, _rect.Height - d, x + w + 1, _rect.Height + h + 1, d, d);
        CombineRgn(region, region, part, 2 /* RGN_OR */);
        DeleteObject(part);
        SetWindowRgn(_hwnd, region, true);
    }

    private void NotchTick()
    {
        if (!_notchOpen) { _notchTimer?.Stop(); return; }
        if (++_notchTicks % 8 == 0) _notch.Refresh();
        GetCursorPos(out POINT p);
        int pad = (int)(14 * PanelWindow.ScaleOf(_hwnd));
        bool Inside(RECT r) => p.X >= r.Left - pad && p.X <= r.Right + pad && p.Y >= r.Top - pad && p.Y <= r.Bottom + pad;
        bool inside = Inside(_notchRect) || Inside(_notchIsland);
        Hotkey.HoldSpace(inside && Media.Title.Length > 0);
        if (inside || Shelf.Dragging || DateTime.Now < _notchHold) { _notchOutside = DateTime.MinValue; return; }
        if (_notchOutside == DateTime.MinValue) _notchOutside = DateTime.Now;
        else if ((DateTime.Now - _notchOutside).TotalMilliseconds > 350) CloseNotch();
    }

    /// <summary>Двумя пальцами вверх или вниз над раскрытым плеером: другой источник музыки.</summary>
    private bool SwipeOverNotch(POINT p, int direction)
    {
        if (!_notchOpen || App.Settings.IslandMode != 2) return false;
        if (p.X < _notchRect.Left || p.X > _notchRect.Right || p.Y < _notchIsland.Top || p.Y > _notchRect.Bottom) return false;
        Media.Cycle(direction);
        return true;
    }

    /// <summary>Быстрое меню сразу на нужной странице (из поиска).</summary>
    internal void OpenQuick(string page, string ssid = "") => App.QuickPopup.Toggle(Anchor(QuickButton), _dark, page, ssid);

    /// <summary>Окно «Города» на месте раскрытой панели.</summary>
    internal void OpenCities()
    {
        CloseNotch();
        App.CitiesPopup.Toggle(Anchor(Island), _dark);
    }

    private void CloseNotch()
    {
        if (!_notchOpen) return;
        _notchOpen = false;
        Hotkey.HoldSpace(false);
        _notchTimer?.Stop();
        NotchHost.Visibility = Visibility.Collapsed;
        NotchHost.Children.Clear();
        NotchCap.Visibility = Visibility.Collapsed;
        ClockCenterButton.RequestedTheme = ElementTheme.Default;
        SetWindowRgn(_hwnd, IntPtr.Zero, true);
        SetWindowPos(_hwnd, IntPtr.Zero, _rect.Left, _rect.Top, _rect.Width, _rect.Height, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    // ---------- «Не засыпать» ----------

    private void UpdateCaffeineIcon()
    {
        CafIcon.Opacity = Caffeine.Active ? 1.0 : 0.45;
        ToolTipService.SetToolTip(CafButton, L.T("Не засыпать: ") + Caffeine.Describe());
    }

    // ---------- отладка ----------

    internal void DebugOpen(string what)
    {
        switch (what)
        {
            case "user": App.UserPopup.Toggle(Anchor(UserButton), _dark); break;
            case "settings": App.SettingsPopup.Toggle(Anchor(UserButton), _dark); break;
            case "caf": App.CaffeinePopup.Toggle(Anchor(CafButton), _dark); break;
            case "spot": App.Spotlight.Toggle(); break;
            case "launch": App.Launchpad.Toggle(); break;
            case "note": Notes.New(); break;
            case "notes": Notes.ShowAll(); break;
            case "start": App.Dock?.OpenStart(); break;
            case "ai":
                OpenNotch(true);
                break;
            case "mode": SetIslandMode(App.Settings.IslandMode + 1); break;
            case "quick": App.QuickPopup.Toggle(Anchor(QuickButton), _dark); break;
            case "clock": Clock_Click(this, new RoutedEventArgs()); break;
            case "lang": App.LanguagePopup.Toggle(Anchor(LangButton), _dark); break;
            case "tray": Tray_Click(this, new RoutedEventArgs()); break;
            case "stack": App.Dock?.DebugStack(); break;
        }
    }
}
