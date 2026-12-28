using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>Погода для центрального поля. Данные — открытая служба Open-Meteo, ключ не нужен.</summary>
internal static class Weather
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static DateTime _loadedAt = DateTime.MinValue;
    private static string _loadedFor = "";
    private static bool _busy;

    public static bool Ready { get; private set; }
    public static string Problem { get; private set; } = "";
    public static double Temp, Feels, Wind, Max, Min;
    public static int Code;
    public static string Place => App.Settings.WeatherPlace;

    public static string Describe(int code) => code switch
    {
        0 => L.T("ясно"),
        1 or 2 => L.T("малооблачно"),
        3 => L.T("пасмурно"),
        45 or 48 => L.T("туман"),
        >= 51 and <= 57 => L.T("морось"),
        >= 61 and <= 67 => L.T("дождь"),
        >= 71 and <= 77 => L.T("снег"),
        >= 80 and <= 82 => L.T("ливень"),
        85 or 86 => L.T("снег"),
        >= 95 => L.T("гроза"),
        _ => L.T("облачно"),
    };

    /// <summary>Короткая строка для полосы.</summary>
    public static string Short =>
        Ready ? $"{(Place.Length > 0 ? Place + "   " : "")}{Temp:0}°  ·  {Describe(Code)}" : (Problem.Length > 0 ? Problem : L.T("погода загружается"));

    private static string Num(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    public static async Task UpdateAsync(bool force = false)
    {
        Settings s = App.Settings;
        string key = s.WeatherCity.Trim().ToLowerInvariant();
        if (_busy) return;
        if (!force && key == _loadedFor && (DateTime.Now - _loadedAt).TotalMinutes < 20) return;
        _busy = true;
        try
        {
            // 1. Место: город из параметров, иначе то, что разрешила определить Windows.
            if (key.Length > 0 && s.WeatherResolved != key)
            {
                string url = "https://geocoding-api.open-meteo.com/v1/search?count=1&language=" + (L.English ? "en" : "uk") + "&name=" + Uri.EscapeDataString(s.WeatherCity.Trim());
                using JsonDocument found = JsonDocument.Parse(await Http.GetStringAsync(url));
                if (!found.RootElement.TryGetProperty("results", out JsonElement results) || results.GetArrayLength() == 0)
                {
                    Ready = false; Problem = L.T("город не найден"); _loadedFor = key; _loadedAt = DateTime.Now;
                    return;
                }
                JsonElement first = results[0];
                s.WeatherLatitude = first.GetProperty("latitude").GetDouble();
                s.WeatherLongitude = first.GetProperty("longitude").GetDouble();
                s.WeatherPlace = first.GetProperty("name").GetString() ?? s.WeatherCity.Trim();
                s.WeatherResolved = key;
                s.Save();
            }
            else if (key.Length == 0 && s.WeatherResolved != "auto")
            {
                if (s.WallpaperHasPlace) { s.WeatherLatitude = s.WallpaperLatitude; s.WeatherLongitude = s.WallpaperLongitude; }
                else
                {
                    var access = await Windows.Devices.Geolocation.Geolocator.RequestAccessAsync();
                    if (access != Windows.Devices.Geolocation.GeolocationAccessStatus.Allowed)
                    {
                        Ready = false; Problem = L.T("укажите город в параметрах"); _loadedFor = key; _loadedAt = DateTime.Now;
                        return;
                    }
                    var position = await new Windows.Devices.Geolocation.Geolocator().GetGeopositionAsync();
                    s.WeatherLatitude = Math.Round(position.Coordinate.Point.Position.Latitude, 2);
                    s.WeatherLongitude = Math.Round(position.Coordinate.Point.Position.Longitude, 2);
                }
                s.WeatherPlace = "";
                s.WeatherResolved = "auto";
                s.Save();
            }

            // 2. Сама погода.
            string request = "https://api.open-meteo.com/v1/forecast?latitude=" + Num(s.WeatherLatitude) + "&longitude=" + Num(s.WeatherLongitude) +
                             "&current=temperature_2m,apparent_temperature,weather_code,wind_speed_10m&daily=temperature_2m_max,temperature_2m_min&forecast_days=1&timezone=auto";
            using JsonDocument doc = JsonDocument.Parse(await Http.GetStringAsync(request));
            JsonElement current = doc.RootElement.GetProperty("current");
            Temp = current.GetProperty("temperature_2m").GetDouble();
            Feels = current.GetProperty("apparent_temperature").GetDouble();
            Code = current.GetProperty("weather_code").GetInt32();
            Wind = current.GetProperty("wind_speed_10m").GetDouble();
            JsonElement daily = doc.RootElement.GetProperty("daily");
            Max = daily.GetProperty("temperature_2m_max")[0].GetDouble();
            Min = daily.GetProperty("temperature_2m_min")[0].GetDouble();
            Ready = true;
            Problem = "";
            _loadedFor = key;
            _loadedAt = DateTime.Now;
        }
        catch (Exception ex)
        {
            if (!Ready) Problem = L.T("нет связи");
            _loadedFor = key;
            _loadedAt = DateTime.Now.AddMinutes(-18); // повтор через пару минут
            Log.Write("Погода: " + ex.Message);
        }
        finally { _busy = false; }
    }
}

[ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioMeterInformation
{
    [PreserveSig] int GetPeakValue(out float peak);
}

/// <summary>Текущий уровень звука на устройстве вывода: по нему двигаются «волны» рядом с названием песни.</summary>
internal static class AudioLevel
{
    private static IAudioMeterInformation? _meter;
    private static DateTime _triedAt = DateTime.MinValue;

    public static float Peak()
    {
        try
        {
            if (_meter == null)
            {
                if ((DateTime.Now - _triedAt).TotalSeconds < 5) return 0;
                _triedAt = DateTime.Now;
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorObject();
                if (enumerator.GetDefaultAudioEndpoint(0, 1, out IMMDevice device) != 0 || device == null) return 0;
                Guid iid = typeof(IAudioMeterInformation).GUID;
                if (device.Activate(ref iid, 23, IntPtr.Zero, out object result) != 0) return 0;
                _meter = result as IAudioMeterInformation;
                if (_meter == null) return 0;
            }
            if (_meter.GetPeakValue(out float peak) != 0) { _meter = null; return 0; }
            return Math.Clamp(peak, 0, 1);
        }
        catch { _meter = null; return 0; }
    }
}

/// <summary>Переключатель окон по Alt+Tab в стиле оболочки: уменьшенные живые окна, выбор — пока удерживается Alt.</summary>
internal sealed class AltTabPopup : GlassPopup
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

    private const double TileWidth = 216, ThumbHeight = 124, TitleHeight = 34, Pad = 12, Gap = 8;
    private readonly List<IntPtr> _thumbnails = new();
    private readonly List<Border> _tiles = new();
    private List<WinInfo> _windows = new();
    private int _selected;
    private bool _dark;

    public AltTabPopup() { Radius = 22; }

    public void Step(int direction)
    {
        if (!IsOpen) { Open(direction); return; }
        if (_windows.Count == 0) return;
        _selected = ((_selected + direction) % _windows.Count + _windows.Count) % _windows.Count;
        Highlight();
    }

    public void Commit()
    {
        if (!IsOpen) return;
        IntPtr target = _selected >= 0 && _selected < _windows.Count ? _windows[_selected].Hwnd : IntPtr.Zero;
        HidePopup();
        if (target == IntPtr.Zero) return;
        WindowTracker.Activate(target);
    }

    public void Cancel() { if (IsOpen) HidePopup(); }

    private void Highlight()
    {
        for (int i = 0; i < _tiles.Count; i++)
        {
            _tiles[i].Background = i == _selected ? Ui.Ink(_dark) : Ui.Clear;
            if (_tiles[i].Tag is TextBlock label) label.Foreground = i == _selected ? Ui.Paper(_dark) : Ui.Ink(_dark);
        }
    }

    private void Open(int direction)
    {
        // Монитор с курсором; окно сразу переносится туда — от монитора зависит масштаб.
        GetCursorPos(out POINT cursor);
        IntPtr monitor = MonitorFromPoint(cursor, 2);
        RECT work = InfoOf(monitor).rcWork;
        if (MonitorFromWindow(Hwnd, 2) != monitor)
            SetWindowPos(Hwnd, IntPtr.Zero, work.Left + 20, work.Top + 20, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        double scale = Scale;

        int columns = Math.Clamp((int)((work.Width / scale - 80) / (TileWidth + Gap)), 1, 6);
        _windows = WindowTracker.Snapshot().Take(columns * 3).ToList();
        if (_windows.Count == 0) return;
        _selected = direction > 0 ? Math.Min(1, _windows.Count - 1) : _windows.Count - 1;
        _dark = App.Dock?.IsDark ?? true;
        Ui.Dark = _dark;

        int cols = Math.Min(columns, _windows.Count), rows = (_windows.Count + cols - 1) / cols;
        double tileHeight = TitleHeight + ThumbHeight;
        double width = Pad * 2 + cols * TileWidth + (cols - 1) * Gap, height = Pad * 2 + rows * tileHeight + (rows - 1) * Gap;
        int w = (int)Math.Ceiling(width * scale), h = (int)Math.Ceiling(height * scale);
        int x = work.Left + (work.Width - w) / 2, y = work.Top + (work.Height - h) / 2;
        var rect = new RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };

        var canvas = new Canvas { Width = width, Height = height };
        _tiles.Clear();
        for (int i = 0; i < _windows.Count; i++)
        {
            WinInfo window = _windows[i];
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(10, 7, 10, 0), VerticalAlignment = VerticalAlignment.Top };
            var icon = new Image { Width = 18, Height = 18 };
            if (WindowIcons.For(window.Key) is { } own) icon.Source = own;
            else _ = Ui.LoadIconAsync(icon, window.Aumid.Length > 0 ? @"shell:AppsFolder\" + window.Aumid : window.ExePath, 64);
            head.Children.Add(icon);
            TextBlock label = Ui.Text(window.Title, 12.5, false, 1);
            label.MaxWidth = TileWidth - 54;
            head.Children.Add(label);
            var tile = new Border { Width = TileWidth, Height = tileHeight, CornerRadius = new CornerRadius(14), Child = head, Tag = label };
            int index = i;
            tile.Tapped += (_, _) => { _selected = index; Commit(); };
            Canvas.SetLeft(tile, Pad + (i % cols) * (TileWidth + Gap));
            Canvas.SetTop(tile, Pad + (i / cols) * (tileHeight + Gap));
            canvas.Children.Add(tile);
            _tiles.Add(tile);
        }
        Highlight();

        HoldUntil = DateTime.Now.AddHours(1); // закрывается только отпусканием Alt, Esc или выбором
        PresentPassive(canvas, rect, _dark);

        for (int i = 0; i < _windows.Count; i++)
        {
            if (DwmRegisterThumbnail(Hwnd, _windows[i].Hwnd, out IntPtr thumbnail) != 0 || thumbnail == IntPtr.Zero) continue;
            _thumbnails.Add(thumbnail);
            DwmQueryThumbnailSourceSize(thumbnail, out SIZE source);
            double areaW = (TileWidth - 16) * scale, areaH = (ThumbHeight - 10) * scale;
            double k = source.cx > 0 && source.cy > 0 ? Math.Min(areaW / source.cx, areaH / source.cy) : 1;
            int tw = (int)Math.Max(1, source.cx * k), th = (int)Math.Max(1, source.cy * k);
            int left = (int)((Pad + (i % cols) * (TileWidth + Gap) + 8) * scale + (areaW - tw) / 2);
            int top = (int)((Pad + (i / cols) * (tileHeight + Gap) + TitleHeight) * scale + (areaH - th) / 2);
            var properties = new THUMBNAIL
            {
                dwFlags = 0x1 | 0x4 | 0x8,
                rcDestination = new RECT { Left = left, Top = top, Right = left + tw, Bottom = top + th },
                opacity = 255,
                fVisible = true,
            };
            DwmUpdateThumbnailProperties(thumbnail, ref properties);
        }
    }

    protected override void OnHidden()
    {
        foreach (IntPtr thumbnail in _thumbnails) DwmUnregisterThumbnail(thumbnail);
        _thumbnails.Clear();
    }
}

/// <summary>Меню по правой кнопке на «Пуске»: системные инструменты, как в меню Win+X. Строки появляются по одной.</summary>
internal sealed class SystemMenuPopup : GlassPopup
{
    public void Toggle(RECT button, bool dark)
    {
        if (!BeginToggle(dark)) return;
        (string glyph, string title, Action run)[] items =
        {
            ("\uE71D", L.T("Установленные приложения"), () => Launcher.Open("ms-settings:appsfeatures")),
            ("\uE7E8", L.T("Управление электропитанием"), () => Launcher.Open("ms-settings:powersleep")),
            ("\uE7BA", L.T("Просмотр событий"), () => Launcher.Open("eventvwr.msc")),
            ("\uE770", L.T("О системе"), () => Launcher.Open("ms-settings:about")),
            ("\uE772", L.T("Диспетчер устройств"), () => Launcher.Open("devmgmt.msc")),
            ("\uE774", L.T("Сетевые подключения"), () => Launcher.Open("ms-settings:network")),
            ("\uEDA2", L.T("Управление дисками"), () => Launcher.Open("diskmgmt.msc")),
            ("\uE977", L.T("Управление компьютером"), () => Launcher.Open("compmgmt.msc")),
            ("\uE756", L.T("Терминал"), () => Launcher.Open("wt.exe")),
            ("\uE7EF", L.T("Терминал (администратор)"), () =>
            {
                _ = Task.Run(() =>
                {
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("wt.exe") { UseShellExecute = true, Verb = "runas" }); }
                    catch (Exception ex) { Log.Write("Терминал от администратора: " + ex.Message); }
                });
            }),
            ("\uE9D9", L.T("Диспетчер задач"), () => Launcher.Open("taskmgr.exe")),
            ("\uE713", L.T("Параметры Windows"), () => Launcher.Open("ms-settings:")),
            ("\uEC50", L.T("Файловый менеджер"), () => Launcher.OpenFileManager()),
            ("\uE721", L.T("Поиск"), () => App.Spotlight.Toggle()),
            ("\uE768", L.T("Выполнить"), () => Launcher.Open("explorer.exe", "shell:::{2559a1f2-21d7-11d4-bdaf-00c04f60b9f0}")),
            ("\uE8FC", L.T("Рабочий стол"), () => Launcher.Open("explorer.exe", "shell:::{3080F90D-D7AD-11D9-BD98-0000947B0257}")),
        };

        var panel = new StackPanel { Spacing = 0, Padding = new Thickness(8) };
        for (int i = 0; i < items.Length; i++)
        {
            var (glyph, title, run) = items[i];
            Button row = Ui.Row(glyph, title, "", () => { HidePopup(); run(); });
            panel.Children.Add(row);
            if (i == 1 || i == 7 || i == 10 || i == 12) panel.Children.Add(Ui.Divider());
            // Строки появляются по одной, снизу вверх от кнопки.
            Ui.Slide(row, 0, 10, 0, 0, 0, 1, 160, (items.Length - 1 - i) * 18);
        }
        int gap = (int)(14 * Scale);
        Present(panel, 290, 660, (w, h) =>
        {
            RECT work = WorkArea;
            int x = Math.Clamp(button.Left, work.Left + 8, Math.Max(work.Left + 8, work.Right - w - 8));
            int bottom = button.Top - gap;
            return new RECT { Left = x, Top = bottom - h, Right = x + w, Bottom = bottom };
        }, dark);
    }
}
