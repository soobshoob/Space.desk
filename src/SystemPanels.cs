using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Devices.Radios;
using Windows.Devices.WiFi;
using static SpaceDesk.Native;

namespace SpaceDesk;

// ---------- звук ----------

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal class MMDeviceEnumeratorObject { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
    [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, [MarshalAs(UnmanagedType.Interface)] out IMMDevice device);
    [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, [MarshalAs(UnmanagedType.Interface)] out IMMDevice device);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object result);
}

[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioEndpointVolume
{
    [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
    [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
    [PreserveSig] int GetChannelCount(out uint count);
    [PreserveSig] int SetMasterVolumeLevel(float level, ref Guid context);
    [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
    [PreserveSig] int GetMasterVolumeLevel(out float level);
    [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
    [PreserveSig] int SetChannelVolumeLevel(uint channel, float level, ref Guid context);
    [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
    [PreserveSig] int GetChannelVolumeLevel(uint channel, out float level);
    [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
    [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
    [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
}

/// <summary>Общая громкость устройства вывода по умолчанию.</summary>
internal static class Audio
{
    private static IAudioEndpointVolume? _cached;
    private static DateTime _cachedAt = DateTime.MinValue;

    // Объект устройства живёт несколько секунд: громкость опрашивается часто, а устройство вывода может смениться.
    private static IAudioEndpointVolume? Endpoint()
    {
        if (_cached != null && (DateTime.Now - _cachedAt).TotalSeconds < 5) return _cached;
        _cached = Create();
        _cachedAt = DateTime.Now;
        return _cached;
    }

    private static IAudioEndpointVolume? Create()
    {
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorObject();
            if (enumerator.GetDefaultAudioEndpoint(0 /* вывод */, 1 /* мультимедиа */, out IMMDevice device) != 0 || device == null) return null;
            Guid iid = typeof(IAudioEndpointVolume).GUID;
            if (device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out object result) != 0) return null;
            return result as IAudioEndpointVolume;
        }
        catch (Exception ex) { Log.Write("Звук: " + ex.Message); return null; }
    }

    /// <summary>Громкость 0…100 или -1, если узнать не удалось.</summary>
    public static int Volume
    {
        get
        {
            IAudioEndpointVolume? e = Endpoint();
            return e != null && e.GetMasterVolumeLevelScalar(out float v) == 0 ? (int)Math.Round(v * 100) : -1;
        }
        set
        {
            Guid none = Guid.Empty;
            Endpoint()?.SetMasterVolumeLevelScalar(Math.Clamp(value, 0, 100) / 100f, ref none);
        }
    }

    public static bool Muted
    {
        get
        {
            IAudioEndpointVolume? e = Endpoint();
            return e != null && e.GetMute(out bool m) == 0 && m;
        }
        set
        {
            Guid none = Guid.Empty;
            Endpoint()?.SetMute(value, ref none);
        }
    }
}

/// <summary>Яркость встроенного экрана (на внешних мониторах недоступна).</summary>
internal static class Brightness
{
    public static int Get()
    {
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(@"root\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            foreach (System.Management.ManagementBaseObject o in searcher.Get())
                return Convert.ToInt32(o["CurrentBrightness"]);
        }
        catch { }
        return -1;
    }

    public static void Set(int value)
    {
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            foreach (System.Management.ManagementObject o in searcher.Get())
                o.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)Math.Clamp(value, 0, 100) });
        }
        catch (Exception ex) { Log.Write("Яркость: " + ex.Message); }
    }
}

/// <summary>Сеть Wi-Fi в списке: Secured — нужен пароль, Company — вход по учётной записи (802.1X).</summary>
internal sealed record WifiNet(string Ssid, int Bars, bool Secured, bool Company);

/// <summary>Wi-Fi и Bluetooth: состояние, включение, список сетей.</summary>
internal static class Wireless
{
    public static bool? WifiOn, BluetoothOn;
    public static string Ssid = "";
    public static List<WifiNet> Networks = new();
    private static Radio? _wifi, _bluetooth;
    private static WiFiAdapter? _adapter;
    private static DateTime _scannedAt = DateTime.MinValue;

    public static async Task LoadAsync(bool scan = false)
    {
        try
        {
            var radios = await Radio.GetRadiosAsync();
            _wifi = radios.FirstOrDefault(r => r.Kind == RadioKind.WiFi);
            _bluetooth = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
            WifiOn = _wifi == null ? null : _wifi.State == RadioState.On;
            BluetoothOn = _bluetooth == null ? null : _bluetooth.State == RadioState.On;
        }
        catch (Exception ex) { Log.Write("Радиомодули: " + ex.Message); }

        await NetState.RefreshAsync();
        Ssid = NetState.Ssid;

        try
        {
            if (WifiOn == true && await WiFiAdapter.RequestAccessAsync() == WiFiAccessStatus.Allowed)
            {
                _adapter ??= (await WiFiAdapter.FindAllAdaptersAsync()).FirstOrDefault();
                if (_adapter != null)
                {
                    if (scan && (DateTime.Now - _scannedAt).TotalSeconds > 12) { _scannedAt = DateTime.Now; await _adapter.ScanAsync(); }
                    Networks = _adapter.NetworkReport.AvailableNetworks
                        .Where(n => !string.IsNullOrWhiteSpace(n.Ssid))
                        .GroupBy(n => n.Ssid)
                        .Select(g => g.OrderByDescending(n => n.SignalBars).First())
                        .Select(n => new WifiNet(n.Ssid, Math.Clamp((int)n.SignalBars, 1, 4),
                            n.SecuritySettings.NetworkAuthenticationType != Windows.Networking.Connectivity.NetworkAuthenticationType.Open80211,
                            n.SecuritySettings.NetworkAuthenticationType is Windows.Networking.Connectivity.NetworkAuthenticationType.Rsna or Windows.Networking.Connectivity.NetworkAuthenticationType.Wpa))
                        .OrderByDescending(n => n.Ssid == Ssid).ThenByDescending(n => n.Bars).ThenBy(n => n.Ssid).Take(20).ToList();
                }
            }
            else Networks = new();
        }
        catch (Exception ex) { Log.Write("Сети Wi-Fi: " + ex.Message); }
    }

    public static async Task SetAsync(bool wifi, bool on)
    {
        try
        {
            Radio? radio = wifi ? _wifi : _bluetooth;
            if (radio == null) return;
            if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed) { Log.Write("Радиомодули: доступ не разрешён"); return; }
            RadioAccessStatus result = await radio.SetStateAsync(on ? RadioState.On : RadioState.Off);
            if (result != RadioAccessStatus.Allowed) Log.Write("Радиомодули: переключить не удалось, " + result);
        }
        catch (Exception ex) { Log.Write("Радиомодули: " + ex.Message); }
    }

    public static void Disconnect()
    {
        try { _adapter?.Disconnect(); } catch (Exception ex) { Log.Write("Wi-Fi: " + ex.Message); }
    }

    /// <summary>
    /// Подключается к сети. Пустая строка — получилось, "password" — нужен (или не подошёл) пароль, иначе текст ошибки.
    /// Пароль никуда не записывается: его получает и хранит только Windows.
    /// </summary>
    public static async Task<string> ConnectAsync(string ssid, string? password = null)
    {
        try
        {
            var network = _adapter?.NetworkReport.AvailableNetworks.Where(n => n.Ssid == ssid).OrderByDescending(n => n.SignalBars).FirstOrDefault();
            if (_adapter == null || network == null) return L.T("сеть не видна");
            WiFiConnectionResult result;
            if (string.IsNullOrEmpty(password)) result = await _adapter.ConnectAsync(network, WiFiReconnectionKind.Automatic);
            else result = await _adapter.ConnectAsync(network, WiFiReconnectionKind.Automatic, new Windows.Security.Credentials.PasswordCredential { Password = password });
            Log.Write("Wi-Fi: подключение — " + result.ConnectionStatus);
            if (result.ConnectionStatus == WiFiConnectionStatus.Success) return "";
            WifiNet? known = Networks.FirstOrDefault(n => n.Ssid == ssid);
            if (known?.Company == true) { Launcher.Open("ms-availablenetworks:"); return L.T("для входа нужна учётная запись, открыто окно Windows"); }
            if (result.ConnectionStatus == WiFiConnectionStatus.InvalidCredential || (known?.Secured == true && string.IsNullOrEmpty(password))) return "password";
            return result.ConnectionStatus == WiFiConnectionStatus.Timeout ? L.T("сеть не ответила") : L.T("подключиться не удалось");
        }
        catch (Exception ex) { Log.Write("Wi-Fi: " + ex.Message); return ex.Message; }
    }
}

// ---------- панели ----------

/// <summary>Сеть, звук, яркость, батарея: открывается под значками в верхней полосе.</summary>
internal sealed class QuickPopup : GlassPopup
{
    private RECT _anchor;
    private Slider? _volumeSlider, _brightnessSlider;
    private bool _syncing, _mutedShown, _dark;

    /// <summary>Громкость или яркость изменили клавишами: двигаем ползунки открытой панели. -1 — значение не менялось.</summary>
    public void Sync(int volume, bool muted, int brightness)
    {
        if (!IsOpen) return;
        _syncing = true;
        try
        {
            if (volume >= 0 && _volumeSlider != null) _volumeSlider.Value = volume;
            if (brightness >= 0) { _brightness = brightness; if (_brightnessSlider != null) _brightnessSlider.Value = brightness; }
        }
        finally { _syncing = false; }
        if (volume >= 0 && muted != _mutedShown) Build(_dark);
    }

    private int _brightness = -2; // -2: ещё не спрашивали, -1: недоступна
    private DateTime _lastBrightness = DateTime.MinValue;
    private string _page = "";    // "" — главная, иначе wifi, bluetooth, sleep
    private Pane? _pane;
    private DispatcherTimer? _paneTimer;

    public void Toggle(RECT anchor, bool dark, string page = "", string ssid = "")
    {
        if (!BeginToggle(dark)) return;
        _anchor = anchor;
        _page = page;
        if (page.Length > 0) { ShowPage(dark, page, ssid); return; }
        Build(dark);
        _ = RefreshAsync(dark);
    }

    protected override void OnHidden()
    {
        _paneTimer?.Stop();
        _pane = null;
        _page = "";
        BluetoothList.StopScan();
    }

    /// <summary>Подробности в том же окне: сети Wi-Fi, устройства Bluetooth, сон и крышка.</summary>
    private void ShowPage(bool dark, string page, string ssid = "")
    {
        _dark = dark;
        Ui.Dark = dark;
        _page = page;
        void Back() { _paneTimer?.Stop(); _pane = null; _page = ""; BluetoothList.StopScan(); Build(dark); _ = RefreshAsync(dark); }
        _pane = page switch { "wifi" => Panes.Wifi(dark, Back, ssid), "bluetooth" => Panes.Bluetooth(dark, Back), _ => Panes.Sleep(dark, Back) };
        _pane.Update();
        var panel = new StackPanel { Padding = new Thickness(14) };
        panel.Children.Add(_pane.Root);
        Present(panel, 400, 420, (w, h) => Below(_anchor, w, h, alignRight: true), dark);
        if (_paneTimer == null)
        {
            _paneTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _paneTimer.Tick += (_, _) => { if (IsOpen) _pane?.Update(); };
        }
        _paneTimer.Start();
    }

    private async Task RefreshAsync(bool dark)
    {
        Task<int> brightness = Task.Run(Brightness.Get);
        await Wireless.LoadAsync();
        _brightness = await brightness;
        if (IsOpen && _page.Length == 0) Build(dark);
    }

    /// <summary>Плитка со стрелкой: сама плитка переключает, стрелка открывает подробности.</summary>
    private Grid Split(Button tile, bool on, bool dark, string page)
    {
        var grid = new Grid();
        grid.Children.Add(tile);
        Button more = Ui.Flat(Ui.Icon("\uE76C", 12), () => ShowPage(dark, page), 12, 12, 14);
        more.HorizontalAlignment = HorizontalAlignment.Right;
        more.Margin = new Thickness(0, 0, 4, 0);
        if (on) more.Foreground = Ui.Paper(dark);
        ToolTipService.SetToolTip(more, L.T("Подробнее"));
        grid.Children.Add(more);
        return grid;
    }

    private Button Tile(string glyph, string title, string subtitle, bool on, bool dark, Action click)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Ui.Text(title, 14, true));
        if (subtitle.Length > 0) { TextBlock small = Ui.Text(subtitle, 12, false, 0.75); small.MaxWidth = 94; small.HorizontalAlignment = HorizontalAlignment.Left; text.Children.Add(small); }
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        row.Children.Add(Ui.Icon(glyph, 18));
        row.Children.Add(text);
        var button = new Button
        {
            Content = row,
            Background = on ? Ui.Ink(dark) : Ui.Press,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(14, 10, 10, 10),
            Height = 58,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
        };
        if (on) button.Foreground = Ui.Paper(dark);
        button.Click += (_, _) => click();
        return button;
    }

    private static Grid SliderRow(string glyph, Slider slider, UIElement? right = null)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        FontIcon icon = Ui.Icon(glyph, 16);
        icon.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(icon);
        Grid.SetColumn(slider, 1);
        row.Children.Add(slider);
        if (right is FrameworkElement element)
        {
            Grid.SetColumn(element, 2);
            row.Children.Add(element);
        }
        return row;
    }

    private void Build(bool dark)
    {
        Ui.Dark = dark;
        _dark = dark;
        _volumeSlider = _brightnessSlider = null;
        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(14) };

        // Переключатели
        var tiles = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        tiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 3; i++) tiles.RowDefinitions.Add(new RowDefinition());
        bool wifiOn = Wireless.WifiOn == true, btOn = Wireless.BluetoothOn == true;
        Button wifi = Tile("\uE701", "Wi-Fi", Wireless.WifiOn == null ? L.T("нет модуля") : wifiOn ? (Wireless.Ssid.Length > 0 ? Wireless.Ssid : L.T("включён")) : L.T("выключен"), wifiOn, dark,
            async () => { await Wireless.SetAsync(true, !wifiOn); await Task.Delay(700); await RefreshAsync(dark); });
        Button bluetooth = Tile("\uE702", "Bluetooth", Wireless.BluetoothOn == null ? L.T("нет модуля") : btOn ? L.T("включён") : L.T("выключен"), btOn, dark,
            async () => { await Wireless.SetAsync(false, !btOn); await Task.Delay(500); await RefreshAsync(dark); });
        Button awake = Tile("\uEC32", L.T("Не засыпать"), Caffeine.Describe(), Caffeine.Active, dark, () =>
        {
            Caffeine.Set(Caffeine.Active ? 0 : 120, App.Settings.CaffeineDisplay); // быстрый вариант: два часа
            Build(dark);
        });
        GetSystemPowerStatus(out SYSTEM_POWER_STATUS power);
        bool hasBattery = power.BatteryLifePercent <= 100 && (power.BatteryFlag & 128) == 0;
        Button battery = Tile("\uE83F", hasBattery ? power.BatteryLifePercent + " %" : L.T("От сети"), hasBattery ? (power.ACLineStatus == 1 ? L.T("заряжается") : L.T("сон, крышка")) : L.T("сон, экран"), false, dark,
            () => ShowPage(dark, "sleep"));
        Grid wifiTile = Split(wifi, wifiOn, dark, "wifi"), btTile = Split(bluetooth, btOn, dark, "bluetooth"), powerTile = Split(battery, false, dark, "sleep");
        Grid.SetColumn(btTile, 1);
        Grid.SetRow(awake, 1);
        Grid.SetRow(powerTile, 1);
        Grid.SetColumn(powerTile, 1);
        tiles.Children.Add(wifiTile);
        tiles.Children.Add(btTile);
        tiles.Children.Add(awake);
        tiles.Children.Add(powerTile);
        // Уведомления: здесь только состояние, сроки выбираются в меню.
        Button toasts = Tile(ToastMode.Glyph, L.T("Уведомления"), ToastMode.Describe(), !ToastMode.On, dark, () => { HidePopup(); App.ToastPopup.Toggle(_anchor, dark); });
        Grid.SetRow(toasts, 2);
        Grid.SetColumnSpan(toasts, 2);
        tiles.Children.Add(toasts);
        panel.Children.Add(tiles);

        // Громкость
        int volume = Audio.Volume;
        if (volume >= 0)
        {
            bool muted = Audio.Muted;
            var slider = new Slider { Minimum = 0, Maximum = 100, Value = volume, VerticalAlignment = VerticalAlignment.Center };
            slider.ValueChanged += (_, e) => { if (!_syncing) Audio.Volume = (int)e.NewValue; };
            _volumeSlider = slider;
            _mutedShown = muted;
            Button mute = Ui.Flat(Ui.Text(muted ? L.T("Вкл. звук") : L.T("Без звука"), 13), () => { Audio.Muted = !muted; Build(dark); }, 12, 10, 6);
            panel.Children.Add(SliderRow(muted ? "\uE74F" : "\uE767", slider, mute));
        }

        // Яркость
        if (_brightness >= 0)
        {
            var slider = new Slider { Minimum = 0, Maximum = 100, Value = _brightness, VerticalAlignment = VerticalAlignment.Center };
            _brightnessSlider = slider;
            slider.ValueChanged += (_, e) =>
            {
                if (_syncing) return;
                _brightness = (int)e.NewValue;
                if ((DateTime.Now - _lastBrightness).TotalMilliseconds < 120) return;
                _lastBrightness = DateTime.Now;
                int value = _brightness;
                _ = Task.Run(() => Brightness.Set(value));
            };
            slider.PointerCaptureLost += (_, _) => { int value = _brightness; _ = Task.Run(() => Brightness.Set(value)); };
            panel.Children.Add(SliderRow("\uE706", slider));
        }

        panel.Children.Add(Ui.Divider());
        var foot = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foot.Children.Add(Ui.Pill(L.T("Звук"), false, dark, () => { HidePopup(); Launcher.Open("ms-settings:sound"); }, 32));
        foot.Children.Add(Ui.Pill(L.T("Все параметры"), false, dark, () => { HidePopup(); Launcher.Open("ms-settings:"); }, 32));
        panel.Children.Add(foot);

        Present(panel, 400, 420, (w, h) => Below(_anchor, w, h, alignRight: true), dark);
    }
}

/// <summary>Дата и календарь: открывается под часами.</summary>
internal sealed class ClockPopup : GlassPopup
{
    public void Toggle(RECT anchor, bool dark, bool center = false)
    {
        if (!BeginToggle(dark)) return;
        var panel = new StackPanel { Spacing = 10, Padding = new Thickness(16) };
        panel.Children.Add(Ui.Text(DateTime.Now.ToString("HH:mm"), 34, true));
        string date = DateTime.Now.ToString("dddd, d MMMM yyyy", CultureInfo.CurrentCulture);
        panel.Children.Add(Ui.Text(date.Length > 0 ? char.ToUpper(date[0]) + date.Substring(1) : date, 14, false, 0.75));
        var calendar = new CalendarView
        {
            Language = L.English ? "en-GB" : "uk-UA",
            SelectionMode = CalendarViewSelectionMode.None,
            IsTodayHighlighted = true,
            Background = Ui.Clear,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 372,
        };
        panel.Children.Add(calendar);
        panel.Children.Add(Ui.Divider());
        panel.Children.Add(Ui.Row("\uEA8F", L.T("Уведомления Windows"), "", () => { HidePopup(); PressWin(0x4E); }));
        Present(panel, 350, 560, (w, h) => Below(anchor, w, h, alignRight: !center, center: center), dark);
    }
}

/// <summary>Выбор раскладки клавиатуры.</summary>
internal sealed class LanguagePopup : GlassPopup
{
    public static List<IntPtr> Layouts()
    {
        int count = GetKeyboardLayoutList(0, null);
        if (count <= 0) return new();
        var list = new IntPtr[count];
        GetKeyboardLayoutList(count, list);
        return list.ToList();
    }

    public static string NameOf(IntPtr layout, bool full)
    {
        int lcid = (int)(layout.ToInt64() & 0xFFFF);
        try
        {
            var culture = new CultureInfo(lcid);
            if (!full)
            {
                string code = culture.ThreeLetterWindowsLanguageName.ToUpperInvariant();
                return code.Length > 3 ? code.Substring(0, 3) : code;
            }
            string name = culture.NativeName;
            return name.Length > 0 ? char.ToUpper(name[0]) + name.Substring(1) : name;
        }
        catch { return "?"; }
    }

    /// <summary>Включает раскладку и в программе, с которой работает пользователь, и в самой оболочке.</summary>
    public static void Switch(IntPtr layout)
    {
        if (Foreground.Hwnd != IntPtr.Zero) PostMessage(Foreground.Hwnd, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, layout);
        ActivateKeyboardLayout(layout, 0);
    }

    public void Toggle(RECT anchor, bool dark)
    {
        if (!BeginToggle(dark)) return;
        IntPtr current = Foreground.ThreadId != 0 ? GetKeyboardLayout(Foreground.ThreadId) : GetKeyboardLayout(0);
        var panel = new StackPanel { Padding = new Thickness(8) };
        foreach (IntPtr layout in Layouts())
        {
            IntPtr target = layout;
            panel.Children.Add(Ui.Row(layout == current ? "\uE73E" : "\uE765", NameOf(layout, true), NameOf(layout, false), () => { HidePopup(); Switch(target); }));
        }
        panel.Children.Add(Ui.Divider());
        panel.Children.Add(Ui.Row("\uE713", L.T("Параметры языка"), "", () => { HidePopup(); Launcher.Open("ms-settings:regionlanguage"); }));
        Present(panel, 300, 200, (w, h) => Below(anchor, w, h, alignRight: true), dark);
    }
}

/// <summary>Панель по стрелке: то, что скрыто из верхней полосы.</summary>
internal sealed class TrayPopup : GlassPopup
{
    private RECT _anchor;
    private bool _dark;

    public TrayPopup()
    {
        TrayHost.Changed += () => { if (IsOpen) DispatcherQueue.TryEnqueue(() => { if (IsOpen) Build(); }); };
    }

    public void Toggle(RECT anchor, bool dark)
    {
        if (!BeginToggle(dark)) return;
        _anchor = anchor;
        _dark = dark;
        TrayHost.Area = anchor;
        Build();
    }

    private void Build()
    {
        Ui.Dark = _dark;
        var panel = new StackPanel { Spacing = 6, Padding = new Thickness(10) };
        List<TrayIcon> icons = TrayHost.Visible();
        const int columns = 5;
        double size = Math.Clamp(App.Settings.TrayIconSize, 14, 28), cell = size + 20;
        if (icons.Count > 0)
        {
            var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
            for (int c = 0; c < Math.Min(columns, icons.Count); c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(cell) });
            for (int r = 0; r < (icons.Count + columns - 1) / columns; r++) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(cell) });
            for (int i = 0; i < icons.Count; i++)
            {
                TrayIcon icon = icons[i];
                FrameworkElement picture = TrayHost.Image(icon, _dark) is ImageSource source
                    ? new Image { Width = size, Height = size, Source = source }
                    : Ui.Icon("\uE7B8", size - 2);
                Button button = Ui.Flat(picture, () => TrayHost.Click(icon, 0), 12, 0, 0);
                button.Width = cell - 4;
                button.Height = cell - 4;
                button.HorizontalAlignment = HorizontalAlignment.Center;
                button.RightTapped += (_, e) => { e.Handled = true; TrayHost.Click(icon, 1); };
                button.DoubleTapped += (_, e) => { e.Handled = true; TrayHost.Click(icon, 2); };
                if (icon.Title.Length > 0) ToolTipService.SetToolTip(button, icon.Tip.Length > 0 ? icon.Tip : icon.Title);
                Grid.SetColumn(button, i % columns);
                Grid.SetRow(button, i / columns);
                grid.Children.Add(button);
            }
            panel.Children.Add(grid);
        }
        else
        {
            TextBlock note = Ui.Text(TrayHost.Running ? L.T("Скрытых значков пока нет. Программы присылают их в первые секунды после запуска оболочки.") : L.T("Свой список значков выключен."), 13, false, 0.65);
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(8, 6, 8, 6);
            panel.Children.Add(note);
        }

        var rows = new StackPanel { Spacing = 2 };
        if (!App.Settings.ShowCaffeine)
            rows.Children.Add(Ui.Row("\uEC32", L.T("Не засыпать"), Caffeine.Describe(), () => { HidePopup(); App.CaffeinePopup.Toggle(_anchor, _dark); }));
        if (rows.Children.Count > 0)
        {
            panel.Children.Add(Ui.Divider());
            panel.Children.Add(rows);
        }
        // Ширина по сетке значков: без пустых полей по бокам.
        Present(panel, Math.Max(Math.Min(columns, Math.Max(icons.Count, 4)) * cell + 20, rows.Children.Count > 0 ? 250 : 200) / Ui.Scale, 180, (w, h) => Below(_anchor, w, h, alignRight: true), _dark);
    }
}

/// <summary>
/// Веер недавних загрузок: раскрывается по наведению на кнопку «Загрузки» в доке.
/// Окно прозрачное: на экране только значки и подписи, без подложек. Строки уходят вверх со сдвигом по диагонали.
/// </summary>
internal sealed class StackPopup : GlassPopup
{
    private const double ItemWidth = 330, ItemHeight = 40, Gap = 6;
    private readonly List<RECT> _pieces = new();
    private DispatcherTimer? _settle;
    private bool _animating;

    protected override bool Transparent => true;
    protected override bool CustomShape => true;

    protected override void Shape(RECT r)
    {
        // Пока строки выезжают, окно целое; потом оно сужается до самих строк, чтобы не перехватывать нажатия рядом.
        if (_animating) { SetWindowRgn(Hwnd, IntPtr.Zero, true); return; }
        IntPtr region = CreateRectRgn(0, 0, 0, 0);
        foreach (RECT piece in _pieces)
        {
            IntPtr part = CreateRectRgn(piece.Left, piece.Top, piece.Right, piece.Bottom);
            CombineRgn(region, region, part, 2 /* RGN_OR */);
            DeleteObject(part);
        }
        SetWindowRgn(Hwnd, region, true);
    }

    /// <summary>Подпись с тенью: читается и на светлом, и на тёмном фоне без подложки.</summary>
    private static Grid Label(string text, bool light)
    {
        var grid = new Grid();
        grid.Children.Add(new TextBlock
        {
            Text = text, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(light ? Windows.UI.Color.FromArgb(0xB0, 0, 0, 0) : Windows.UI.Color.FromArgb(0xC0, 255, 255, 255)),
            Margin = new Thickness(0.8, 1.2, 0, 0),
        });
        grid.Children.Add(new TextBlock
        {
            Text = text, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(light ? Windows.UI.Color.FromArgb(255, 255, 255, 255) : Windows.UI.Color.FromArgb(255, 0x17, 0x18, 0x1A)),
        });
        return grid;
    }

    public void Open(RECT button, bool dark, bool hold = false)
    {
        if (IsOpen || JustClosed) return;
        HoldUntil = hold ? DateTime.Now.AddSeconds(4) : DateTime.MinValue;
        var files = new List<FileInfo>();
        try
        {
            files = new DirectoryInfo(Launcher.DownloadsFolder).EnumerateFiles()
                .Where(f => (f.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0 && !f.Name.EndsWith(".crdownload") && !f.Name.EndsWith(".tmp"))
                .OrderByDescending(f => f.LastWriteTime).Take(7).ToList();
        }
        catch (Exception ex) { Log.Write("Загрузки: " + ex.Message); }

        double scale = Scale;
        int count = files.Count + 1;
        double Shift(int i) => 3.2 * i * i; // сдвиг вправо растёт к верху: получается дуга
        double width = ItemWidth + Shift(count - 1) + 4, height = count * ItemHeight + (count - 1) * Gap;

        int w = (int)Math.Ceiling(width * scale), h = (int)Math.Ceiling(height * scale);
        RECT screen = Screen;
        int x = Math.Min(button.Left + button.Width / 2 - (int)(24 * scale), screen.Right - w - (int)(8 * scale));
        int bottom = button.Top - (int)(18 * scale);
        var rect = new RECT { Left = x, Top = bottom - h, Right = x + w, Bottom = bottom };

        // Цвет подписей по тому, что сейчас на экране под веером.
        double luma = ThemeSampler.Luma(rect);
        bool lightText = luma >= 0 && luma < 0.5;
        Ui.Dark = lightText;

        var canvas = new Canvas { Width = width, Height = height };
        _pieces.Clear();
        for (int i = 0; i < count; i++)
        {
            // i = 0 — нижняя строка (сама папка), дальше файлы от новых к старым
            double left = Shift(i), top = height - ItemHeight - i * (ItemHeight + Gap);
            string name, source;
            string? key = null;
            Action click;
            if (i == 0)
            {
                name = L.T("Открыть «Загрузки»");
                source = Launcher.DownloadsFolder;
                click = () => { HidePopup(); Launcher.OpenFolder(Launcher.DownloadsFolder); };
            }
            else
            {
                FileInfo file = files[i - 1];
                string ext = file.Extension.ToLowerInvariant();
                name = file.Name;
                source = file.FullName;
                key = ext is ".exe" or ".lnk" or ".ico" or "" ? null : "ext:" + ext;
                click = () => { HidePopup(); Launcher.Open(file.FullName); };
            }

            var image = new Image { Width = 30, Height = 30 };
            _ = Ui.LoadIconAsync(image, source, 64, key);
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            content.Children.Add(image);
            Grid label = Label(name, lightText);
            label.MaxWidth = ItemWidth - 62;
            content.Children.Add(label);
            Button row = Ui.Flat(content, click, ItemHeight / 2, 6, 4);
            row.Height = ItemHeight;
            row.MaxWidth = ItemWidth;
            ToolTipService.SetToolTip(row, name);
            Canvas.SetLeft(row, left);
            Canvas.SetTop(row, top);
            canvas.Children.Add(row);
            _pieces.Add(new RECT
            {
                Left = (int)Math.Round(left * scale), Top = (int)Math.Round(top * scale),
                Right = (int)Math.Round((left + ItemWidth) * scale), Bottom = (int)Math.Round((top + ItemHeight) * scale),
            });

            // Раскрытие: строки по очереди выезжают от кнопки вверх.
            Ui.Slide(row, -left, (i + 1) * 14, 0, 0, 0, 1, 300, i * 35);
        }

        KeepOpenArea = new RECT { Left = button.Left, Top = bottom, Right = button.Right, Bottom = button.Bottom };
        _animating = true;
        PresentPassive(canvas, rect, lightText);
        _settle ??= new DispatcherTimer();
        _settle.Stop();
        _settle.Interval = TimeSpan.FromMilliseconds(320 + count * 35);
        _settle.Tick -= Settle;
        _settle.Tick += Settle;
        _settle.Start();
    }

    private void Settle(object? sender, object e)
    {
        _settle?.Stop();
        _animating = false;
        if (IsOpen) Reshape();
    }
}

/// <summary>
/// Центральное поле в раскрытом виде. Живёт в том же окне, что и верхняя полоса: окно просто становится выше,
/// поэтому стыка между полосой и раскрытой частью нет. Виды листаются лентой — она идёт за пальцами.
/// </summary>
internal sealed class NotchView
{
    public const double Width = 460, Low = 218, Tall = 350; // низкая — только «Музыка»
    private readonly Grid _root = new() { Width = Width, Height = Low, Background = Ui.Clear, Padding = new Thickness(0, 6, 0, 14), RowSpacing = 8 };
    private readonly TextBlock _title = new() { FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Opacity = 0.5, Margin = new Thickness(18, 0, 18, 0) };
    private readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal };
    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalSnapPointsType = SnapPointsType.MandatorySingle, HorizontalSnapPointsAlignment = Microsoft.UI.Xaml.Controls.Primitives.SnapPointsAlignment.Near,
        ZoomMode = ZoomMode.Disabled, IsTabStop = false,
    };
    private readonly Grid[] _pages = new Grid[TopBarWindow.ModeCount];
    private readonly Border _footer = new() { Margin = new Thickness(18, 0, 18, 0) };
    private DateTime _lastWheel = DateTime.MinValue;
    private bool _dark;
    private int _shownMode = -1;
    private bool _ready;
    private MusicPage? _music;
    private SystemPage? _system;
    private NetworkPage? _network;
    private WeatherPage? _weather;
    private static readonly int[] Order = { 0, 1, 3, 2, 4, 5 }; // Система, Сеть, Погода, Музыка, Буфер, Полка
    private ClipPage? _clip;
    private ShelfPage? _shelf;

    /// <summary>Перейти на вид, когда панель уже открыта.</summary>
    public void Jump(int mode) => Go(mode);

    public FrameworkElement Root => _root;

    /// <summary>Высота панели. Пока она открыта, меньше не становится: иначе кнопки внизу уезжали бы из-под курсора.</summary>
    public void SetHeight(double height) => _root.Height = height;

    public NotchView()
    {
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.Children.Add(_title);
        for (int i = 0; i < TopBarWindow.ModeCount; i++)
            _pages[i] = new Grid { Width = Width, Padding = new Thickness(18, 0, 18, 0), Background = Ui.Clear };
        foreach (int mode in Order) _strip.Children.Add(_pages[mode]); // лента идёт в том же порядке, что кнопки внизу
        _scroll.Content = _strip;
        Grid.SetRow(_scroll, 1);
        _root.Children.Add(_scroll);
        Grid.SetRow(_footer, 2);
        _root.Children.Add(_footer);

        Media.Changed += () => { if (App.TopBar?.NotchOpen == true) _music?.Update(); };
        ClipHistory.Changed += () => { if (App.TopBar?.NotchOpen == true) _clip?.Update(); };
        Shelf.Changed += () => { if (App.TopBar?.NotchOpen == true) _shelf?.Update(); };

        // Лента остановилась на другой странице — это и есть новый вид центрального поля.
        _scroll.ViewChanged += (_, e) =>
        {
            if (e.IsIntermediate || !_ready) return;
            int page = Order[Math.Clamp((int)Math.Round(_scroll.HorizontalOffset / Width), 0, TopBarWindow.ModeCount - 1)];
            if (page != App.Settings.IslandMode) { App.TopBar?.SetIslandMode(page); Refresh(); }
        };
        // Колесо мыши листает по одному виду; жест тачпада обрабатывает сама лента.
        _root.AddHandler(UIElement.PointerWheelChangedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, e) =>
        {
            if (ScrollList.JustScrolled) { e.Handled = true; return; } // колесо крутили над списком
            var props = e.GetCurrentPoint(_root).Properties;
            int delta = props.MouseWheelDelta;
            if (delta == 0 || delta % 120 != 0) return;
            e.Handled = true;
            if ((DateTime.Now - _lastWheel).TotalMilliseconds < 300) return;
            _lastWheel = DateTime.Now;
            bool next = props.IsHorizontalMouseWheel ? delta > 0 : delta < 0;
            int at = Array.IndexOf(Order, Math.Clamp(App.Settings.IslandMode, 0, TopBarWindow.ModeCount - 1));
            Go(Order[Math.Clamp(at + (next ? 1 : -1), 0, TopBarWindow.ModeCount - 1)]);
        }), true);
    }

    private DispatcherTimer? _snapBack;

    /// <summary>
    /// Ставит ленту на страницу. Лента «липнет» к страницам по одной, и из-за этого переход через несколько страниц
    /// останавливался на соседней: на время перехода прилипание снимается.
    /// </summary>
    private void ScrollTo(int index, bool instant)
    {
        _scroll.HorizontalSnapPointsType = SnapPointsType.None;
        _scroll.ChangeView(index * Width, null, null, instant);
        if (_snapBack == null)
        {
            _snapBack = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _snapBack.Tick += (_, _) => { _snapBack!.Stop(); _scroll.HorizontalSnapPointsType = SnapPointsType.MandatorySingle; };
        }
        _snapBack.Stop();
        _snapBack.Start();
    }

    private void Go(int mode)
    {
        App.TopBar?.SetIslandMode(mode);
        Refresh();
        int from = (int)Math.Round(_scroll.HorizontalOffset / Width), to = Array.IndexOf(Order, mode);
        ScrollTo(to, Math.Abs(to - from) > 1); // к соседнему виду лента едет плавно, через несколько — встаёт сразу
    }

    /// <summary>Подготовка к показу: тема, свежие данные, лента на текущем виде.</summary>
    public void Show(bool dark)
    {
        _dark = dark;
        _shownMode = -1;
        if (Wireless.Ssid.Length == 0) _ = Wireless.LoadAsync();
        _ = Media.UpdateAsync();
        _ = Weather.UpdateAsync();
        _music = new MusicPage(dark);
        Set(2, _music.Root);
        _system = new SystemPage(dark);
        Set(0, _system.Root);
        _network = new NetworkPage(dark);
        Set(1, _network.Root);
        _weather = new WeatherPage(dark);
        Set(3, _weather.Root);
        _clip = new ClipPage(dark);
        Set(4, _clip.Root);
        _shelf = new ShelfPage(dark);
        Set(5, _shelf.Root);
        Refresh();
        int mode = Math.Clamp(App.Settings.IslandMode, 0, TopBarWindow.ModeCount - 1);
        // Ленту можно прокрутить только после разметки: ставим её на текущий вид чуть позже и до тех пор не слушаем её.
        _ready = false;
        var once = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        once.Tick += (_, _) =>
        {
            once.Stop();
            _scroll.UpdateLayout();
            ScrollTo(Array.IndexOf(Order, Math.Clamp(App.Settings.IslandMode, 0, TopBarWindow.ModeCount - 1)), true);
            _ready = true;
        };
        once.Start();
        Ui.Slide(_root, 0, -16, 0, 0, 0, 1, 220);
    }

    /// <summary>Обновляет цифры на всех страницах, не трогая положение ленты.</summary>
    public void Refresh()
    {
        Ui.Dark = _dark;
        if (App.Settings.IslandMode == 2) _ = Media.UpdateAsync();
        Header();

        // Подробности собираются, только пока «Система» на экране.
        if (App.Settings.IslandMode == 0) _system?.Update();

        SystemInfo.UpdateNetwork();
        if (App.Settings.IslandMode == 1) _network?.Update();
        _music?.Update();
        if (App.Settings.IslandMode == 3) _weather?.Update();
    }

    private void Set(int page, UIElement content)
    {
        _pages[page].Children.Clear();
        _pages[page].Children.Add(content);
    }

    private void Header()
    {
        int mode = Math.Clamp(App.Settings.IslandMode, 0, TopBarWindow.ModeCount - 1);
        if (mode == _shownMode) return;
        _shownMode = mode;
        Ui.Dark = _dark;
        _title.Text = TopBarWindow.ModeNames[mode].ToUpperInvariant();
        _title.Foreground = Ui.Ink(_dark);
        string[] names = TopBarWindow.ModeNames;
        _footer.Child = Ui.Seg(Order.Select(m => (names[m], m)).ToArray(), mode, _dark, Go, stretch: true);
    }
}


/// <summary>Уменьшенные окна программы: показываются над значком в доке, пока курсор над ним.</summary>
internal sealed class PreviewPopup : GlassPopup
{
    [StructLayout(LayoutKind.Sequential)]
    private struct THUMBNAIL
    {
        public uint dwFlags;
        public RECT rcDestination, rcSource;
        public byte opacity;
        [MarshalAs(UnmanagedType.Bool)] public bool fVisible;
        [MarshalAs(UnmanagedType.Bool)] public bool fSourceClientAreaOnly;
    }

    [DllImport("dwmapi.dll")] private static extern int DwmRegisterThumbnail(IntPtr destination, IntPtr source, out IntPtr thumbnail);
    [DllImport("dwmapi.dll")] private static extern int DwmUnregisterThumbnail(IntPtr thumbnail);
    [DllImport("dwmapi.dll")] private static extern int DwmQueryThumbnailSourceSize(IntPtr thumbnail, out SIZE size);
    [DllImport("dwmapi.dll")] private static extern int DwmUpdateThumbnailProperties(IntPtr thumbnail, ref THUMBNAIL properties);

    private const double TileWidth = 220, ThumbHeight = 128, TitleHeight = 30, Pad = 10, Gap = 8;
    private readonly List<IntPtr> _thumbnails = new();
    private bool _behindDark;
    private int _opened; // номер показа: отложенное обновление не должно трогать уже другой набор окон

    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);

    public PreviewPopup() { Radius = 18; }

    public void Open(string name, List<(IntPtr hwnd, string title)> windows, RECT button, bool dark)
    {
        if (windows.Count == 0) return;
        if (IsOpen) HidePopup();
        windows = windows.Take(4).ToList();
        double scale = Scale;
        double width = Pad * 2 + windows.Count * TileWidth + (windows.Count - 1) * Gap, height = Pad * 2 + TitleHeight + ThumbHeight;
        int w = (int)Math.Ceiling(width * scale), h = (int)Math.Ceiling(height * scale);
        RECT screen = MonitorOfPoint(button);
        int x = Math.Clamp((button.Left + button.Right) / 2 - w / 2, screen.Left + 8, Math.Max(screen.Left + 8, screen.Right - w - 8));
        int bottom = button.Top - (int)(16 * scale);
        var rect = new RECT { Left = x, Top = bottom - h, Right = x + w, Bottom = bottom };
        KeepOpenArea = button;
        _opened++;

        // Миниатюра висит выше дока, фон под ней может быть другим: тему берём по своему месту, иначе светлый текст ложится на светлое.
        _behindDark = dark;
        dark = ThemeSampler.Resolve(App.Settings.DockTheme, rect, ref _behindDark, dark);
        Ui.Dark = dark;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = Gap, Padding = new Thickness(Pad) };
        foreach (var (hwnd, title) in windows)
        {
            var tile = new Grid { Width = TileWidth, Height = TitleHeight + ThumbHeight };
            TextBlock label = Ui.Text(title.Length > 0 ? title : name, 12.5, false, 0.85);
            label.VerticalAlignment = VerticalAlignment.Top;
            label.Margin = new Thickness(8, 6, 34, 0);
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            tile.Children.Add(label);
            IntPtr target = hwnd;
            Button click = Ui.Flat(tile, () => { HidePopup(); WindowTracker.Activate(target); }, 12, 0, 0);
            click.VerticalContentAlignment = VerticalAlignment.Stretch;

            // Крестик лежит рядом с плиткой, а не внутри неё: нажатие на него не должно открывать окно.
            FontIcon cross = Ui.Icon("\uE711", 10);
            Button close = Ui.Flat(cross, () => _ = CloseAsync(name, windows, target, button, dark), 12, 0, 0);
            close.Width = 26;
            close.Height = 26;
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.VerticalAlignment = VerticalAlignment.Top;
            close.Margin = new Thickness(0, 2, 2, 0);
            ToolTipService.SetToolTip(close, L.T("Закрыть окно"));
            var cell = new Grid();
            cell.Children.Add(click);
            cell.Children.Add(close);
            row.Children.Add(cell);
        }
        PresentPassive(row, rect, dark);

        // Живые уменьшенные копии окон рисует сама Windows поверх нашей панели.
        for (int i = 0; i < windows.Count; i++)
        {
            if (DwmRegisterThumbnail(Hwnd, windows[i].hwnd, out IntPtr thumbnail) != 0 || thumbnail == IntPtr.Zero) continue;
            _thumbnails.Add(thumbnail);
            DwmQueryThumbnailSourceSize(thumbnail, out SIZE source);
            double areaW = (TileWidth - 12) * scale, areaH = (ThumbHeight - 8) * scale;
            double k = source.cx > 0 && source.cy > 0 ? Math.Min(areaW / source.cx, areaH / source.cy) : 1;
            int tw = (int)Math.Max(1, source.cx * k), th = (int)Math.Max(1, source.cy * k);
            int left = (int)((Pad + i * (TileWidth + Gap) + 6) * scale + (areaW - tw) / 2);
            int top = (int)((Pad + TitleHeight) * scale + (areaH - th) / 2);
            var properties = new THUMBNAIL
            {
                dwFlags = 0x1 | 0x4 | 0x8, // место, непрозрачность, видимость
                rcDestination = new RECT { Left = left, Top = top, Right = left + tw, Bottom = top + th },
                opacity = 255,
                fVisible = true,
            };
            DwmUpdateThumbnailProperties(thumbnail, ref properties);
        }
    }

    /// <summary>Закрыть само окно программы. Остальные миниатюры остаются на месте.</summary>
    private async Task CloseAsync(string name, List<(IntPtr hwnd, string title)> windows, IntPtr target, RECT button, bool dark)
    {
        try
        {
            int opened = _opened;
            PostMessage(target, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            for (int i = 0; i < 12 && IsWindow(target) && IsWindowVisible(target); i++) await Task.Delay(60);
            if (!IsOpen || opened != _opened) return;
            HidePopup();
            if (IsWindow(target) && IsWindowVisible(target)) { WindowTracker.Activate(target); return; } // программа спрашивает, сохранить ли файл
            Open(name, windows.Where(w => w.hwnd != target && IsWindow(w.hwnd)).ToList(), button, dark);
        }
        catch (Exception ex) { Log.Write("Миниатюры, закрытие окна: " + ex.Message); }
    }

    private static RECT MonitorOfPoint(RECT near) =>
        InfoOf(MonitorFromPoint(new POINT { X = (near.Left + near.Right) / 2, Y = near.Top }, 2)).rcMonitor;

    protected override void OnHidden()
    {
        foreach (IntPtr thumbnail in _thumbnails) DwmUnregisterThumbnail(thumbnail);
        _thumbnails.Clear();
    }
}
