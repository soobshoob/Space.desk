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
        PanelWindow.NoActivate(_hwnd);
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
        ClockCenterButton.Visibility = Visibility.Collapsed; // часы «в центре» стоят внутри самого поля: оно остаётся посередине и просто шире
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

    internal const int ModeCount = 4;
    /// <summary>Центральное поле — чёрная «капля» от верхнего края экрана (иначе пилюля в цвет полосы).</summary>
    internal static bool NotchLook => App.Settings.IslandLook != "pill";
    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush Black = new(Windows.UI.Color.FromArgb(255, 0, 0, 0));
    private Microsoft.UI.Xaml.Media.Brush? _pillBrush;

    private void StyleIsland()
    {
        Settings s = App.Settings;
        _pillBrush ??= Island.Background;
        if (s.IslandMode is not (0 or 1 or 3 or 4)) s.IslandMode = 0; // в покое поле показывает систему, сеть, погоду или дату
        Island.Padding = new Thickness(6, 0, 6, 0);
        if (NotchLook)
        {
            double radius = s.Compact ? 11 : 14;
            Island.Height = Root.Height;
            Island.CornerRadius = new CornerRadius(0, 0, radius, radius);
            Island.Background = Black;
            Island.RequestedTheme = ElementTheme.Dark;
        }
        else
        {
            Island.Height = s.Compact ? 22 : 28;
            Island.CornerRadius = new CornerRadius(s.Compact ? 11 : 14);
            Island.Background = _pillBrush;
            Island.RequestedTheme = ElementTheme.Default;
        }
    }

    private bool _islandHooked;

    private void HookIsland()
    {
        if (_islandHooked) return;
        _islandHooked = true;
        // Файл несут к полосе: панель раскрывается на «Полке», бросить можно и прямо на поле, и в раскрытую панель.
        var later = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        int tries = 0;
        later.Tick += (_, _) =>
        {
            // Внутренние окна XAML появляются не сразу и берут приём перетаскивания на себя: повторяем несколько раз.
            Shelf.Catch(_hwnd, ShelfHit);
            later.Interval = TimeSpan.FromSeconds(++tries < 3 ? 6 : 45);
        };
        later.Start();
        Island.LayoutUpdated += (_, _) => EarsAtIsland();
        // Наведение проверяем и сами, по положению курсора: событие XAML «курсор вошёл» приходит не всегда
        // (например, когда поле только что свернулось под неподвижным курсором).
        var hover = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        int dwell = 0;
        hover.Tick += (_, _) =>
        {
            if (_notchKind != 0 || _hiddenForFullscreen || _rect.Width == 0 || (GetAsyncKeyState(0x01) & 0x8000) != 0) { dwell = 0; return; }
            GetCursorPos(out POINT p);
            RECT island = Anchor(Island);
            bool over = p.X >= island.Left && p.X <= island.Right && p.Y >= _rect.Top && p.Y < _rect.Bottom && GetAncestor(WindowFromPoint(p), 2) == _hwnd;
            dwell = over ? dwell + 1 : 0;
            if (dwell == 2) OpenNotch(false);
        };
        hover.Start();
        _notch.Resized += () => { if (_notchKind == 1) { _notchW = NotchView.Width; _notchH = _notch.Height; ShapeNotch(1); } };
        ClipHistory.Copied += item => ShowLine(item.Kind == ClipKind.Files ? "\uE8E5" : item.Kind == ClipKind.Image ? "\uEB9F" : "\uE8C8", L.T("Скопировано"), item.Title, 1.8);
        Media.Changed += () => Lyrics.Follow();
    }

    /// <summary>Точка экрана над центральным полем или раскрытой панелью: сюда можно бросить файл на полку.</summary>
    private bool ShelfHit(int x, int y)
    {
        if (_hiddenForFullscreen) return false;
        RECT island = Anchor(Island);
        bool over = x >= island.Left && x <= island.Right && y >= _rect.Top && y <= _rect.Bottom;
        if (_notchKind == 1) over |= x >= _notchRect.Left && x <= _notchRect.Right && y >= _rect.Top && y <= _notchRect.Bottom;
        if (over && (_notchKind != 1 || _notch.Page != NotchView.ShelfTab)) OpenPage(NotchView.ShelfTab);
        if (over) _notchHold = DateTime.Now.AddSeconds(2);
        return over;
    }

    /// <summary>Раскрыть панель сразу на нужной странице (из поиска, при перетаскивании файла).</summary>
    internal void OpenPage(int page)
    {
        if (_notchKind == 1) { _notch.Jump(page); _notchHold = DateTime.Now.AddSeconds(4); return; }
        OpenNotch(true, page);
    }

    internal void OpenShelf() => OpenPage(NotchView.ShelfTab);

    /// <summary>Win + V: история буфера в поле, выбор цифрами.</summary>
    internal void OpenClipKeys()
    {
        if (App.Settings.ClipPlace == "cursor") { ClipPopup.One.Toggle(); return; } // окно у курсора, как в Windows
        if (_notchKind == 1 && _notch.Page == NotchView.Clip && Hotkey.ClipKeys) { CloseNotch(true); return; } // второе нажатие закрывает
        OpenPage(NotchView.Clip);
        _notchHold = DateTime.Now.AddSeconds(8);
        Hotkey.ClipKeys = _notchKind == 1;
    }

    internal void PickClip(int index)
    {
        if (ClipPopup.One.IsOpen) { ClipPopup.One.Pick(index); return; }
        if (_notchKind != 1) { Hotkey.ClipKeys = false; return; }
        CloseNotch();
        if (index >= 0 && index < ClipHistory.Items.Count) ClipHistory.Use(ClipHistory.Items[index]);
    }
    internal bool MusicShown => _notchKind == 1 && _notch.Page == NotchView.Tunes;
    internal void HoldNotch(double seconds) => _notchHold = DateTime.Now.AddSeconds(seconds);
    internal void CloseNotchNow() => CloseNotch();

    private readonly List<Microsoft.UI.Xaml.Shapes.Rectangle> _bars = new();
    private readonly Random _random = new();
    private DispatcherTimer? _barsTimer;
    private double _level;
    private static readonly Windows.UI.Color[] WaveColors =
    {
        Windows.UI.Color.FromArgb(255, 0xFF, 0x6B, 0x6B), Windows.UI.Color.FromArgb(255, 0xFF, 0xB0, 0x2E), Windows.UI.Color.FromArgb(255, 0x3D, 0xDC, 0x84),
        Windows.UI.Color.FromArgb(255, 0x3B, 0xA7, 0xFF), Windows.UI.Color.FromArgb(255, 0xB8, 0x6B, 0xFF),
    };

    /// <summary>
    /// Свёрнутое поле. Играет музыка — название и цветная волна; иначе выбранный вид покоя (система, сеть или погода).
    /// События (уведомление, «скопировано», устройство) поле показывает, вырастая под их размер, — см. ShowEvent.
    /// </summary>
    private void RenderIsland(bool force)
    {
        int mode = App.Settings.IslandMode is 1 or 3 or 4 ? App.Settings.IslandMode : 0;
        if (mode == 1) SystemInfo.UpdateNetwork();
        bool playing = Media.Playing && Media.Title.Length > 0;
        string body = playing ? Media.Title : mode switch
        {
            1 => $"↓ {SystemInfo.Rate(SystemInfo.DownRate)}    ↑ {SystemInfo.Rate(SystemInfo.UpRate)}",
            3 => Weather.Short,
            4 => DateTime.Now.ToString("dddd, d MMMM", L.Culture),
            _ => SystemText(),
        };
        string clock = App.Settings.ClockPlace == "center" ? ClockCenterText.Text : "";
        string signature = clock + "/" + mode + "/" + _dark + "/" + App.Settings.IslandLook + "/" + App.Settings.Colorful + "/" + App.Settings.Compact + "/" + body + "/" + playing;
        if (signature == _islandSignature && !force) return;
        _islandSignature = signature;

        bool ink = NotchLook || _dark; // на чёрной «капле» текст всегда светлый
        Ui.Dark = ink;
        double size = App.Settings.Compact ? 12 : 13;
        IslandPanel.Children.Clear();
        _bars.Clear();
        if (clock.Length > 0)
        {
            TextBlock time = Ui.Text(clock, size, true);
            time.Margin = new Thickness(12, 0, 0, 0);
            IslandPanel.Children.Add(time);
            IslandPanel.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 1, Height = 14, Fill = Ui.Line, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) });
        }
        TextBlock label = Ui.Text(body, size);
        label.MaxWidth = playing ? 260 : 420;
        label.Margin = new Thickness(12, 0, 12, 0); // отступ от краёв один и тот же при любом содержимом
        IslandPanel.Children.Add(label);
        if (playing)
        {
            label.Margin = new Thickness(12, 0, 8, 0);
            var waves = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2.5, Height = 16, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            for (int i = 0; i < 5; i++)
            {
                var bar = new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 2.5, Height = 3, RadiusX = 1.25, RadiusY = 1.25, Fill = App.Settings.Colorful ? new Microsoft.UI.Xaml.Media.SolidColorBrush(WaveColors[i]) : Ui.Ink(ink), VerticalAlignment = VerticalAlignment.Center };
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
        if (_bars.Count == 0 || _hiddenForFullscreen || _notchKind != 0) return;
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

    /// <summary>Что показывать в покое: 0 — система, 1 — сеть, 3 — погода.</summary>
    internal void SetIslandMode(int mode)
    {
        App.Settings.IslandMode = mode is 1 or 3 or 4 ? mode : 0;
        if (mode == 3) _ = Weather.UpdateAsync();
        App.Settings.Save();
        RenderIsland(force: true);
    }

    // ---------- поле раскрывается ----------
    // Поле не дополняется панелью, а целиком превращается в неё: свёрнутая строка исчезает, содержимое вырастает из её места.
    // Тем же способом поле показывает событие: вырастает ровно под его размер и через несколько секунд сворачивается.

    private void Island_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_notchKind != 0) return;
        // Когда поле сворачивается, XAML ещё раз сообщает «курсор вошёл», хотя тот давно ушёл: верим только настоящему положению.
        GetCursorPos(out POINT p);
        RECT island = Anchor(Island);
        if (p.X >= island.Left && p.X <= island.Right && p.Y >= _rect.Top && p.Y <= _rect.Bottom) OpenNotch(false);
    }

    private readonly NotchView _notch = new();
    private DispatcherTimer? _notchTimer;
    private int _notchKind; // 0 — свёрнуто, 1 — панель, 2 — событие
    internal bool NotchOpen => _notchKind == 1;
    private RECT _notchRect, _notchIsland;
    private DateTime _notchHold = DateTime.MinValue, _notchOutside = DateTime.MinValue;
    private int _notchTicks;
    private double _notchW, _notchH, _grow;
    private bool _closing;
    private Action? _eventClick;

    private void OpenNotch(bool hold, int page = NotchView.Home)
    {
        if (_hiddenForFullscreen || _rect.Width == 0) return;
        if (_notchKind != 0) CloseNotch();
        _notchIsland = Anchor(Island);
        _notchHold = hold ? DateTime.Now.AddSeconds(4) : DateTime.MinValue;
        _notch.Show(NotchLook || _dark, Root.Height, page);
        _notchW = NotchView.Width;
        _notchH = _notch.Height;
        Present(_notch.Root, 1);
    }

    private void Present(FrameworkElement content, int kind)
    {
        _notchOutside = DateTime.MinValue;
        _closing = false;
        NotchHost.Children.Clear();
        NotchHost.Children.Add(content);
        // У прозрачного вида поле ложится на саму полосу: лёгкая подложка в её тон, чтобы надписи полосы не просвечивали сквозь вкладки.
        NotchHost.Background = NotchLook ? Black : new Microsoft.UI.Xaml.Media.SolidColorBrush(_dark ? Windows.UI.Color.FromArgb(0xE0, 0x1E, 0x1E, 0x20) : Windows.UI.Color.FromArgb(0xE0, 0xF2, 0xF2, 0xF4));
        NotchHost.RequestedTheme = NotchLook ? ElementTheme.Dark : Root.RequestedTheme;
        NotchHost.Visibility = Visibility.Visible;
        Island.Opacity = 0; // свёрнутая строка уходит целиком
        _notchKind = kind;
        _grow = 0.02;
        ShapeNotch(_grow);
        StartGrow();
        if (_notchTimer == null)
        {
            _notchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _notchTimer.Tick += (_, _) => NotchTick();
        }
        _notchTicks = 0;
        _notchTimer.Start();
    }

    private readonly System.Diagnostics.Stopwatch _growClock = new();
    private double _growFrom;
    private bool _growing;

    /// <summary>Рост и сворачивание идут по кадрам экрана, а не по таймеру: так движение ровное на любом мониторе.</summary>
    private void StartGrow()
    {
        _growFrom = _grow;
        _growClock.Restart();
        if (_growing) return;
        _growing = true;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += GrowFrame;
    }

    private void StopGrow()
    {
        if (!_growing) return;
        _growing = false;
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= GrowFrame;
    }

    private void GrowFrame(object? sender, object e)
    {
        double t = _growClock.Elapsed.TotalMilliseconds / (_closing ? 190 : 320);
        if (_closing)
        {
            _grow = _growFrom * (1 - Math.Min(1, t));
            if (t >= 1) { StopGrow(); FinishClose(); return; }
            ShapeNotch(_grow * _grow * (3 - 2 * _grow));
            return;
        }
        _grow = _growFrom + (1 - _growFrom) * Math.Min(1, t);
        if (t >= 1) StopGrow();
        // Быстро в начале, мягко в конце, с едва заметным перелётом, как у капли.
        double p = _grow - 1, eased = 1 + 2.2 * p * p * p + 1.2 * p * p;
        ShapeNotch(Math.Max(0.02, eased));
    }

    /// <summary>Размер и форма раскрытого поля. grow от 0 до 1: поле растёт из своей свёрнутой ширины.</summary>
    private void ShapeNotch(double grow)
    {
        double scale = PanelWindow.ScaleOf(_hwnd);
        bool notch = NotchLook;
        int fullW = (int)(_notchW * scale), fullH = (int)(_notchH * scale);
        int top = 0; // раскрытое поле начинается от самого края экрана и занимает саму полосу — и у «капли», и у прозрачного вида
        int x = Math.Clamp((_notchIsland.Left + _notchIsland.Right) / 2 - _rect.Left - fullW / 2, 0, Math.Max(0, _rect.Width - fullW));
        _notchRect = new RECT { Left = _rect.Left + x, Top = _rect.Top + top, Right = _rect.Left + x + fullW, Bottom = _rect.Top + top + fullH };
        NotchHost.Margin = new Thickness(x / scale, top / scale, 0, 0);
        NotchHost.Width = _notchW;
        NotchHost.Height = _notchH;

        int startW = Math.Min(fullW, Math.Max(_notchIsland.Width, (int)(60 * scale))), startH = _rect.Height;
        int w = (int)(startW + (fullW - startW) * grow), h = (int)(startH + (fullH - startH) * grow);
        int left = x + (fullW - w) / 2;
        PlaceEars(left / scale, (left + w) / scale, notch);
        SetWindowPos(_hwnd, IntPtr.Zero, _rect.Left, _rect.Top, _rect.Width, Math.Max(_rect.Height, top + fullH) + (int)(40 * scale), SWP_NOZORDER | SWP_NOACTIVATE); // запас на лёгкий перелёт при росте
        int d = (int)(2 * Math.Min(24, 10 + 14 * grow) * scale);
        IntPtr region = CreateRectRgn(0, 0, _rect.Width, _rect.Height);
        IntPtr part = CreateRoundRectRgn(left, top - d, left + w + 1, top + h + 1, d, d);
        CombineRgn(region, region, part, 2 /* RGN_OR */);
        DeleteObject(part);
        SetWindowRgn(_hwnd, region, true);
        // Содержимое проявляется вместе с ростом; пока поле узкое, оно обрезано краями самого поля.
        NotchHost.Opacity = Math.Clamp((grow - 0.25) / 0.6, 0, 1);
        NotchHost.Clip = new Microsoft.UI.Xaml.Media.RectangleGeometry { Rect = new Windows.Foundation.Rect((left - x) / scale, 0, w / scale, Math.Max(1, h / scale)) };
    }

    private void NotchTick()
    {
        if (_notchKind == 0) { _notchTimer?.Stop(); return; }
        if (_notchKind == 1) { _notch.Tick(); if (++_notchTicks % 8 == 0) _notch.Refresh(); }
        GetCursorPos(out POINT p);
        int pad = (int)(14 * PanelWindow.ScaleOf(_hwnd));
        bool Inside(RECT r) => p.X >= r.Left - pad && p.X <= r.Right + pad && p.Y >= r.Top - pad && p.Y <= r.Bottom + pad;
        bool inside = Inside(_notchRect) || (_notchKind == 1 && Inside(_notchIsland));
        Hotkey.HoldSpace(_notchKind == 1 && inside && Media.Title.Length > 0);
        if (inside || Shelf.Dragging || DateTime.Now < _notchHold) { _notchOutside = DateTime.MinValue; return; }
        if (_notchOutside == DateTime.MinValue) _notchOutside = DateTime.Now;
        else if ((DateTime.Now - _notchOutside).TotalMilliseconds > (_notchKind == 2 ? 120 : 350)) CloseNotch(true);
    }

    /// <summary>Двумя пальцами вверх или вниз над раскрытым плеером: другой источник музыки.</summary>
    private bool SwipeOverNotch(POINT p, int direction)
    {
        if (!MusicShown) return false;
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

    private void CloseNotch(bool smooth = false)
    {
        if (_notchKind == 0) return;
        if (smooth && !_closing) { _closing = true; StartGrow(); return; }
        if (smooth) return;
        StopGrow();
        FinishClose();
    }

    private double _earLeft = -1, _earRight = -1;

    /// <summary>
    /// «Ушки»: там, где чёрное поле примыкает к верхнему краю экрана, оно расходится наружу плавным скруглением,
    /// как капля, которая отстаёт от стенки. Только у вида «капля».
    /// </summary>
    private void PlaceEars(double left, double right, bool show)
    {
        Visibility state = show ? Visibility.Visible : Visibility.Collapsed;
        if (EarLeft.Visibility != state) EarLeft.Visibility = EarRight.Visibility = state;
        if (!show || (Math.Abs(left - _earLeft) < 0.3 && Math.Abs(right - _earRight) < 0.3)) return;
        _earLeft = left; _earRight = right;
        EarLeft.Margin = new Thickness(left - 9, 0, 0, 0);
        EarRight.Margin = new Thickness(right, 0, 0, 0);
    }

    private void EarsAtIsland()
    {
        if (_notchKind != 0) return;
        try
        {
            Point p = Island.TransformToVisual(Outer).TransformPoint(new Point(0, 0));
            PlaceEars(p.X, p.X + Island.ActualWidth, NotchLook && !_hiddenForFullscreen && Island.ActualWidth > 0);
        }
        catch { }
    }

    private void FinishClose()
    {
        _notchKind = 0;
        Hotkey.ClipKeys = false;
        _closing = false;
        _eventClick = null;
        Hotkey.HoldSpace(false);
        _notchTimer?.Stop();
        NotchHost.Visibility = Visibility.Collapsed;
        NotchHost.Children.Clear();
        NotchHost.Clip = null;
        Island.Opacity = 1;
        SetWindowRgn(_hwnd, IntPtr.Zero, true);
        SetWindowPos(_hwnd, IntPtr.Zero, _rect.Left, _rect.Top, _rect.Width, _rect.Height, SWP_NOZORDER | SWP_NOACTIVATE);
        RenderIsland(force: true);
        _earLeft = -1;
        EarsAtIsland();
    }

    // ---------- события в поле ----------

    /// <summary>
    /// Поле вырастает под содержимое события и через seconds сворачивается (пока курсор над ним — ждёт).
    /// false — показать негде (полный экран или панель раскрыта и человек в ней работает).
    /// </summary>
    private bool ShowEvent(FrameworkElement content, double width, double seconds, Action? click)
    {
        if (_hiddenForFullscreen || _rect.Width == 0 || _notchKind == 1) return false;
        if (_notchKind == 2) { StopGrow(); FinishClose(); }
        bool notch = NotchLook;
        Ui.Dark = notch || _dark;
        double pad = 16; // один и тот же отступ со всех сторон у любого события
        var frame = new Border { Padding = new Thickness(pad, 10, pad, pad - 2), Child = content, Background = Ui.Clear, Width = width, VerticalAlignment = VerticalAlignment.Top };
        frame.Measure(new Windows.Foundation.Size(width, 600));
        _notchIsland = Anchor(Island);
        _notchW = width;
        _notchH = Math.Max(Math.Ceiling(frame.DesiredSize.Height), Root.Height);
        _notchHold = DateTime.Now.AddSeconds(seconds);
        _eventClick = click;
        frame.Tapped += (_, _) => { Action? run = _eventClick; CloseNotch(); run?.Invoke(); };
        Present(frame, 2);
        return true;
    }

    /// <summary>Короткое событие в одну строку: значок, что случилось и подробность.</summary>
    internal void ShowLine(string glyph, string title, string detail, double seconds)
    {
        if (_notchKind == 1 || !NotchLook) return; // события в поле — поведение «капли»; у прозрачного вида их нет
        Ui.Dark = NotchLook || _dark;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        FontIcon mark = Ui.Icon(glyph, 14);
        if (Ui.Accent(glyph) is { } tint) mark.Foreground = tint;
        row.Children.Add(mark);
        row.Children.Add(Ui.Text(title, 13, true));
        TextBlock more = Ui.Text(detail, 12.5, false, 0.65);
        more.MaxWidth = 250;
        if (detail.Length > 0) row.Children.Add(more);
        row.Measure(new Windows.Foundation.Size(600, 100));
        ShowEvent(row, Math.Ceiling(row.DesiredSize.Width) + 34, seconds, null);
    }

    /// <summary>Уведомление в поле: значок программы, её имя, заголовок и текст целиком (до четырёх строк).</summary>
    internal bool ShowToast(ToastData toast)
    {
        if (_notchKind == 1) return true; // панель открыта: уведомление уже лежит во вкладке «Уведомления», счётчик обновился
        if (_hiddenForFullscreen || _rect.Width == 0) return false;
        Ui.Dark = NotchLook || _dark;
        const double width = 380;
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (toast.Aumid.Length > 0)
        {
            var icon = new Image { Width = 30, Height = 30, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
            _ = Ui.LoadIconAsync(icon, @"shell:AppsFolder\" + toast.Aumid, 96);
            grid.Children.Add(icon);
        }
        else grid.Children.Add(new Border { Width = 30, Height = 30, VerticalAlignment = VerticalAlignment.Top, Child = Ui.Icon("\uEA8F", 16) });
        var texts = new StackPanel { Spacing = 2 };
        var head = new Grid();
        head.Children.Add(Ui.Text(toast.App, 11.5, false, 0.6));
        TextBlock time = Ui.Text(toast.Time.ToString("HH:mm"), 11, false, 0.45);
        time.HorizontalAlignment = HorizontalAlignment.Right;
        head.Children.Add(time);
        texts.Children.Add(head);
        if (toast.Title.Length > 0) { TextBlock title = Ui.Text(toast.Title, 13.5, true); title.TextWrapping = TextWrapping.Wrap; title.MaxLines = 2; texts.Children.Add(title); }
        if (toast.Body.Length > 0) { TextBlock body = Ui.Text(toast.Body, 12.5, false, 0.85); body.TextWrapping = TextWrapping.Wrap; body.MaxLines = 4; texts.Children.Add(body); }
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        return ShowEvent(grid, width, 5.5, () => { Toasts.Launch(toast); NotifyLog.Remove(toast); });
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
            case "mode": SetIslandMode(App.Settings.IslandMode == 0 ? 1 : App.Settings.IslandMode == 1 ? 3 : 0); break;
            case "event": Toasts.Show(new ToastData(0, "", "Telegram", "Папа", "Привет! Это проверка длинного уведомления: поле должно вырасти под весь этот текст и показать его целиком, с ровными отступами со всех сторон.", DateTime.Now)); break;
            case "clip": OpenClipKeys(); break;
            case "line": ShowLine("\uE702", "WH-1000XM5", L.T("подключено"), 4); break;
            case "quick": App.QuickPopup.Toggle(Anchor(QuickButton), _dark); break;
            case "clock": Clock_Click(this, new RoutedEventArgs()); break;
            case "lang": App.LanguagePopup.Toggle(Anchor(LangButton), _dark); break;
            case "tray": Tray_Click(this, new RoutedEventArgs()); break;
            case "stack": App.Dock?.DebugStack(); break;
        }
    }
}
