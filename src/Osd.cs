using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>
/// Следит за громкостью, звуком «без звука», яркостью и клавишами Caps / Num / Scroll Lock.
/// При изменении показывает маленький островок под верхней полосой; если открыта панель быстрых настроек,
/// вместо островка двигаются её ползунки.
/// </summary>
internal static class Osd
{
    private static DispatcherTimer? _timer;
    private static System.Management.ManagementEventWatcher? _watcher;
    private static OsdPopup? _popup;
    private static int _volume = -2, _brightness = -1;
    private static bool _muted;

    public static void Start()
    {
        if (_timer != null) return;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => Alive.Do("громкость", PollVolume);
        _timer.Start();

        // Системный индикатор громкости и яркости Windows: сворачиваем его, как только он появляется.
        _hider = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _hider.Tick += (_, _) => { Alive.Do("системный индикатор", HideNative); Alive.Do("баннер уведомлений", HideBanner); };
        _hider.Start();
        Hotkey.LockKey += vk => Show(new OsdState { Kind = "lock", Key = vk, On = (GetKeyState(vk) & 1) != 0 });

        // Яркость: Windows сама сообщает об изменении, опрашивать не нужно.
        var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        Task.Run(() =>
        {
            try
            {
                _watcher = new System.Management.ManagementEventWatcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessEvent");
                _watcher.EventArrived += (_, e) =>
                {
                    int value = Convert.ToInt32(e.NewEvent["Brightness"]);
                    queue.TryEnqueue(() => OnBrightness(value));
                };
                _watcher.Start();
            }
            catch (Exception ex) { Log.Write("Яркость, слежение: " + ex.Message); }
        });
    }

    private static DispatcherTimer? _hider;
    private static IntPtr _native;

    /// <summary>
    /// Ищет окно системного индикатора: окно класса XamlExplorerHostIslandWindow с вложенными DesktopWindowContentBridge
    /// и DesktopWindowXamlSource. В окнах этого класса Проводник показывает и другие панели, поэтому берём только маленькое.
    /// </summary>
    private static void HideNative()
    {
        if (!App.Settings.HideSystemOsd) return;
        try
        {
            IntPtr hwnd = IntPtr.Zero;
            while ((hwnd = FindWindowEx(IntPtr.Zero, hwnd, "XamlExplorerHostIslandWindow", null)) != IntPtr.Zero)
            {
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) continue;
                IntPtr bridge = FindWindowEx(hwnd, IntPtr.Zero, "Windows.UI.Composition.DesktopWindowContentBridge", null);
                if (bridge == IntPtr.Zero) continue;
                GetWindowRect(hwnd, out RECT r);
                double scale = PanelWindow.ScaleOf(hwnd);
                if (r.Width <= 0 || r.Width > 420 * scale || r.Height > 150 * scale) continue;
                ShowWindowAsync(hwnd, SW_MINIMIZE);
                if (_native != hwnd) { _native = hwnd; Log.Write($"Системный индикатор громкости свёрнут (окно {r.Width}×{r.Height})"); }
            }
        }
        catch { }
    }

    // Заголовок окна с баннером уведомления Windows: он зависит от языка системы.
    private static readonly string[] BannerTitles =
        { "New notification", "Нове сповіщення", "Новое уведомление", "Neue Benachrichtigung", "Nowe powiadomienie" };
    private const int Away = -32000;
    private static IntPtr _banner;
    private static RECT _bannerRect;

    /// <summary>
    /// Уведомление уже показано своей карточкой, поэтому баннер Windows уводим за край экрана. Само уведомление остаётся в центре уведомлений.
    /// Если оболочка не может читать уведомления, баннеры не трогаем: иначе они пропали бы совсем.
    /// </summary>
    private static void HideBanner()
    {
        if (!Toasts.Healthy) return;
        try
        {
            foreach (string title in BannerTitles)
            {
                IntPtr hwnd = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Windows.UI.Core.CoreWindow", title);
                if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || hwnd == GetForegroundWindow()) continue;
                GetWindowRect(hwnd, out RECT r);
                if (r.Left <= Away + 10 || r.Width <= 0) continue;
                _bannerRect = r;
                SetWindowPos(hwnd, IntPtr.Zero, Away, Away, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | 0x4000 /* SWP_ASYNCWINDOWPOS */);
                if (_banner != hwnd) { _banner = hwnd; Log.Write("Уведомления: баннер Windows убран с экрана"); }
            }
        }
        catch { }
    }

    public static void Stop()
    {
        _hider?.Stop();
        if (_banner != IntPtr.Zero) SetWindowPos(_banner, IntPtr.Zero, _bannerRect.Left, _bannerRect.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | 0x4000);
        if (_native != IntPtr.Zero) ShowWindowAsync(_native, SW_RESTORE);
        _timer?.Stop();
        try { _watcher?.Stop(); _watcher?.Dispose(); } catch { }
    }

    private static void PollVolume()
    {
        try
        {
            int volume = Audio.Volume;
            if (volume < 0) return;
            bool muted = Audio.Muted;
            if (_volume == -2) { _volume = volume; _muted = muted; return; } // первое чтение — только запоминаем
            if (volume == _volume && muted == _muted) return;
            _volume = volume;
            _muted = muted;
            if (App.QuickOpen) App.QuickPopup.Sync(volume, muted, -1);
            else if (App.TopBar?.NotchOpen == true && App.Settings.IslandMode == 2) Media.Notify(); // громкость видна в самом плеере
            else Show(new OsdState { Kind = "volume", Value = volume, On = !muted });
        }
        catch { }
    }

    private static void OnBrightness(int value)
    {
        if (value == _brightness) return;
        _brightness = value;
        if (App.QuickOpen) App.QuickPopup.Sync(-1, false, value);
        else Show(new OsdState { Kind = "brightness", Value = value, On = true });
    }

    /// <summary>Короткое подтверждение под верхней полосой. Вызывать из потока интерфейса.</summary>
    public static void Note(string title, string text) => Show(new OsdState { Kind = "note", Title = title, Text = text, On = true });

    private static void Show(OsdState state)
    {
        if (App.TopBar == null) return;
        _popup ??= new OsdPopup();
        _popup.Show(state, App.TopBar.BarRect, App.TopBar.IsDark);
    }
}

internal sealed class OsdState
{
    public string Kind = "";
    public string Title = "", Text = "";
    public int Value, Key;
    public bool On;
}

/// <summary>Островок под верхней полосой: громкость, яркость, состояние клавиш.</summary>
internal sealed class OsdPopup : GlassPopup
{
    public OsdPopup() { Radius = 21; }

    public void Show(OsdState state, RECT bar, bool dark)
    {
        Ui.Dark = dark;
        FrameworkElement content = Build(state, dark);
        HoldUntil = DateTime.Now.AddMilliseconds(1600);
        if (IsOpen)
        {
            Host.Children.Clear();
            Host.Children.Add(content);
            return;
        }
        double scale = Scale;
        int w = (int)(212 * scale), h = (int)(42 * scale);
        int x = bar.Left + (bar.Width - w) / 2, y = bar.Bottom + (int)(10 * scale);
        PresentPassive(content, new RECT { Left = x, Top = y, Right = x + w, Bottom = y + h }, dark);
        Ui.Slide(content, 0, -10, 0, 0, 0, 1, 180);
    }

    private static FrameworkElement Build(OsdState s, bool dark)
    {
        var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(14, 0, 14, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string glyph = s.Kind switch
        {
            "volume" => !s.On || s.Value == 0 ? "\uE74F" : s.Value < 34 ? "\uE993" : s.Value < 67 ? "\uE994" : "\uE995",
            "brightness" => "\uE706",
            "note" => "\uE718",
            _ => s.Key == 0x14 ? "\uE84A" : s.Key == 0x90 ? "\uE75F" : "\uE765",
        };
        FontIcon icon = Ui.Icon(glyph, 17);
        icon.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(icon);

        if (s.Kind == "note")
        {
            TextBlock title = Ui.Text(s.Title, 13.5, true);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(title, 1);
            row.Children.Add(title);
            TextBlock text = Ui.Text(s.Text, 13, false, 0.7);
            Grid.SetColumn(text, 2);
            row.Children.Add(text);
            return row;
        }

        if (s.Kind == "lock")
        {
            TextBlock name = Ui.Text(s.Key == 0x14 ? "Caps Lock" : s.Key == 0x90 ? "Num Lock" : "Scroll Lock", 13.5, true);
            Grid.SetColumn(name, 1);
            row.Children.Add(name);
            TextBlock state = Ui.Text(s.On ? L.T("включён") : L.T("выключен"), 13, false, 0.7);
            Grid.SetColumn(state, 2);
            row.Children.Add(state);
            return row;
        }

        // Полоса уровня
        double percent = s.Kind == "volume" && !s.On ? 0 : Math.Clamp(s.Value, 0, 100);
        var track = new Grid { Height = 6, VerticalAlignment = VerticalAlignment.Center };
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(percent, 0.01), GridUnitType.Star) });
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(100 - percent, 0.01), GridUnitType.Star) });
        var back = new Border { Background = Ui.Press, CornerRadius = new CornerRadius(3) };
        Grid.SetColumnSpan(back, 2);
        track.Children.Add(back);
        if (percent > 0) track.Children.Add(new Border { Background = Ui.Ink(dark), CornerRadius = new CornerRadius(3) });
        Grid.SetColumn(track, 1);
        row.Children.Add(track);

        TextBlock value = Ui.Text(s.Kind == "volume" && !s.On ? L.T("Без звука") : s.Value.ToString(), 13, false, 0.8);
        value.MinWidth = 26;
        value.TextAlignment = TextAlignment.Right;
        Grid.SetColumn(value, 2);
        row.Children.Add(value);
        return row;
    }
}
