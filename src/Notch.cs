using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace SpaceDesk;

/// <summary>Плитка «Главной»: что показывать, сколько клеток занимает и, для программы, какую запускать.</summary>
public sealed class TileSpec
{
    public string Kind { get; set; } = "";
    public int W { get; set; } = 1;
    public int H { get; set; } = 1;
    public string Arg { get; set; } = "";
}

/// <summary>Недавние уведомления: остаются во вкладке «Уведомления», пока их не уберут.</summary>
internal static class NotifyLog
{
    public static readonly List<ToastData> Items = new();
    public static event Action? Changed;
    public static void Add(ToastData toast) { Items.Insert(0, toast); if (Items.Count > 60) Items.RemoveRange(60, Items.Count - 60); Changed?.Invoke(); }
    public static void Remove(ToastData toast) { Items.Remove(toast); Changed?.Invoke(); }
    public static void RemoveApp(string app) { Items.RemoveAll(t => t.App == app); Changed?.Invoke(); }
    public static void Clear() { Items.Clear(); Changed?.Invoke(); }
}

/// <summary>
/// Текст песни в такт музыке. Что играет, оболочка узнаёт у Windows (вход в Spotify не нужен); сам текст берётся из открытой
/// базы lrclib.net по названию и исполнителю. Больше туда ничего не уходит; в настройках это выключается.
/// </summary>
internal static class Lyrics
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly Dictionary<string, List<(double at, string text)>> Known = new();
    private static string _key = "", _asking = "";
    public static event Action? Changed;

    static Lyrics() { Http.DefaultRequestHeaders.UserAgent.ParseAdd("Space.desk/" + App.VersionText + " (https://github.com/soobshoob/Space.desk)"); }

    private static List<(double at, string text)> Lines => Known.GetValueOrDefault(_key) ?? new();
    public static bool Has => Lines.Count > 0;

    /// <summary>Вызывается при смене песни.</summary>
    public static void Follow()
    {
        string key = Media.Title.Length == 0 || !App.Settings.Lyrics ? "" : Media.Artist + "\n" + Media.Title;
        if (key == _key) return;
        _key = key;
        Changed?.Invoke();
        if (key.Length > 0 && !Known.ContainsKey(key) && _asking != key) _ = LoadAsync(key, Media.Artist, Media.Title);
    }

    private static async Task LoadAsync(string key, string artist, string title)
    {
        _asking = key;
        var lines = new List<(double, string)>();
        try
        {
            // Название в плеере часто с хвостом «- Remastered 2011» или «(feat. …)»: в базе его обычно нет.
            string clean = System.Text.RegularExpressions.Regex.Replace(title, @"\s+[-–(\[].*$", "").Trim();
            foreach (string name in new[] { title, clean }.Distinct())
            {
                if (name.Length == 0) continue;
                string url = "https://lrclib.net/api/search?track_name=" + Uri.EscapeDataString(name) + (artist.Length > 0 ? "&artist_name=" + Uri.EscapeDataString(artist) : "");
                using JsonDocument json = JsonDocument.Parse(await Http.GetStringAsync(url));
                foreach (JsonElement item in json.RootElement.EnumerateArray())
                {
                    if (!item.TryGetProperty("syncedLyrics", out JsonElement synced) || synced.ValueKind != JsonValueKind.String) continue;
                    lines = Parse(synced.GetString() ?? "");
                    if (lines.Count > 0) break;
                }
                if (lines.Count > 0) break;
            }
            Log.Write("Текст песни: " + (lines.Count > 0 ? "найден, строк " + lines.Count : "в базе нет"));
        }
        catch (Exception ex) { Log.Write("Текст песни: " + ex.Message); }
        Known[key] = lines;
        if (Known.Count > 40) Known.Remove(Known.Keys.First(k => k != _key));
        _asking = "";
        if (key == _key) Changed?.Invoke();
    }

    private static List<(double, string)> Parse(string lrc)
    {
        var lines = new List<(double, string)>();
        foreach (string raw in lrc.Split('\n'))
        {
            string line = raw.Trim();
            int close = line.IndexOf(']');
            if (!line.StartsWith("[") || close < 5) continue;
            string[] parts = line.Substring(1, close - 1).Split(':');
            if (parts.Length != 2 || !int.TryParse(parts[0], out int minutes) || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)) continue;
            string text = line.Substring(close + 1).Trim();
            lines.Add((minutes * 60 + seconds, text.Length == 0 ? "♪" : text));
        }
        return lines;
    }

    /// <summary>Строки вокруг текущей: сколько-то до, сама и сколько-то после. index — место текущей в ответе.</summary>
    public static (List<string> lines, int index) Around(int before, int after)
    {
        var all = Lines;
        if (all.Count == 0) return (new(), -1);
        double now = Media.Timeline().position.TotalSeconds + 0.25;
        int at = all.FindLastIndex(l => l.at <= now);
        int from = Math.Max(0, at - before), to = Math.Min(all.Count - 1, Math.Max(at, 0) + after);
        return (all.Skip(from).Take(to - from + 1).Select(l => l.text).ToList(), at < 0 ? -1 : at - from);
    }
}

/// <summary>Подключение беспроводных устройств: центральное поле коротко показывает имя.</summary>
internal static class DeviceWatch
{
    private static readonly Dictionary<string, (string name, bool on)> Seen = new();
    private static readonly List<Windows.Devices.Enumeration.DeviceWatcher> Watchers = new();

    public static void Start()
    {
        DispatcherQueue ui = DispatcherQueue.GetForCurrentThread();
        try
        {
            foreach (string selector in new[] { Windows.Devices.Bluetooth.BluetoothDevice.GetDeviceSelectorFromPairingState(true), Windows.Devices.Bluetooth.BluetoothLEDevice.GetDeviceSelectorFromPairingState(true) })
            {
                var watcher = Windows.Devices.Enumeration.DeviceInformation.CreateWatcher(selector, new[] { "System.Devices.Aep.IsConnected" }, Windows.Devices.Enumeration.DeviceInformationKind.AssociationEndpoint);
                bool ready = false;
                static bool On(IReadOnlyDictionary<string, object> p) => p.TryGetValue("System.Devices.Aep.IsConnected", out object? v) && v is true;
                watcher.Added += (_, d) => { lock (Seen) Seen[d.Id] = (d.Name, On(d.Properties)); };
                watcher.EnumerationCompleted += (_, _) => ready = true;
                watcher.Removed += (_, d) => { lock (Seen) Seen.Remove(d.Id); };
                watcher.Updated += (_, d) =>
                {
                    if (!d.Properties.ContainsKey("System.Devices.Aep.IsConnected")) return;
                    bool on = On(d.Properties), was;
                    string name;
                    lock (Seen) { if (!Seen.TryGetValue(d.Id, out var old)) return; (name, was) = old; Seen[d.Id] = (name, on); }
                    if (!ready || on == was || name.Length == 0) return;
                    ui.TryEnqueue(() => App.TopBar?.ShowLine("\uE702", name, on ? L.T("подключено") : L.T("отключено"), 3));
                };
                watcher.Start();
                Watchers.Add(watcher);
            }
        }
        catch (Exception ex) { Log.Write("Устройства: " + ex.Message); }
    }
}

/// <summary>
/// Раскрытое центральное поле. При открытии всегда «Главная» с плитками; вкладки сверху — уведомления, буфер и полка.
/// Плитка ведёт на свою подробную страницу (музыка, система, сеть, погода).
/// </summary>
internal sealed class NotchView
{
    public const int Sys = 0, Net = 1, Tunes = 2, Sky = 3, Clip = 4, ShelfTab = 5, Home = 6, Notify = 7, Cal = 8;
    public const double Width = 460, Side = 24, Cell = 76, Gap = 8, Columns = 5;
    private static readonly int[] Tabs = { Home, Notify, Clip, ShelfTab, Tunes, Cal, Sky, Sys, Net };
    private static string Glyph(int page) => page switch
    {
        Notify => "\uEA8F", Clip => "\uE8C8", ShelfTab => "\uE7B8", Tunes => "\uE8D6", Cal => "\uE787", Sky => "\uE9CA", Sys => "\uE950", Net => "\uE701", _ => "\uE80F",
    };

    private readonly Grid _root = new() { Width = Width, Background = Ui.Clear, VerticalAlignment = VerticalAlignment.Top };
    private readonly Grid _head = new();
    private readonly Grid _body = new() { Margin = new Thickness(Side, 10, Side, 18) };
    private bool _dark, _edit;
    private double _headHeight = 36;
    private MusicPage? _music;
    private SystemPage? _system;
    private NetworkPage? _network;
    private WeatherPage? _weather;
    private ClipPage? _clip;
    private ShelfPage? _shelf;
    private StackPanel? _lyrics;
    private string _lyricsKey = "", _homeKey = "";
    private DateTime _lastWheel = DateTime.MinValue;
    private double _swipe;

    public FrameworkElement Root => _root;
    public int Page { get; private set; } = Home;
    public double Height { get; private set; } = 300;
    /// <summary>Панели нужен другой размер: окно полосы подстраивается.</summary>
    public event Action? Resized;

    public static string Name(int page) => page switch
    {
        Sys => L.T("Система"), Net => L.T("Сеть"), Tunes => L.T("Музыка"), Sky => L.T("Погода"),
        Clip => L.T("Буфер"), ShelfTab => L.T("Полка"), Notify => L.T("Уведомления"), Cal => L.T("Календарь"), _ => L.T("Главная"),
    };

    public NotchView()
    {
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _root.Children.Add(_head);
        Grid.SetRow(_body, 1);
        _root.Children.Add(_body);
        bool Open() => App.TopBar?.NotchOpen == true;
        Media.Changed += () => { Lyrics.Follow(); if (!Open()) return; _music?.Update(); if (Page == Home) Build(false); };
        Lyrics.Changed += () => { if (Open()) { _lyricsKey = ""; Tick(); } };
        ClipHistory.Changed += () => { if (Open()) { _clip?.Update(); if (Page == Home) Build(false); } };
        Shelf.Changed += () => { if (Open()) { _shelf?.Update(); if (Page == Home) Build(false); } };
        NotifyLog.Changed += () => { if (Open()) Build(false); };
        // Колесо и жест двумя пальцами листают вкладки.
        _root.AddHandler(UIElement.PointerWheelChangedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, e) =>
        {
            if (ScrollList.JustScrolled) return;
            var props = e.GetCurrentPoint(_root).Properties;
            if (!props.IsHorizontalMouseWheel && Page is Notify or Clip or ShelfTab or Cal or Net) return; // там колесо крутит список
            _swipe += props.MouseWheelDelta;
            if (Math.Abs(_swipe) < 110 || (DateTime.Now - _lastWheel).TotalMilliseconds < 280) return;
            bool next = props.IsHorizontalMouseWheel ? _swipe > 0 : _swipe < 0;
            _swipe = 0;
            _lastWheel = DateTime.Now;
            e.Handled = true;
            int at = Math.Max(0, Array.IndexOf(Tabs, Page));
            Go(Tabs[Math.Clamp(at + (next ? 1 : -1), 0, Tabs.Length - 1)]);
        }), true);
    }

    /// <summary>Подготовка к показу. headHeight — высота строки вкладок (у «капли» она совпадает с высотой полосы).</summary>
    public void Show(bool dark, double headHeight, int page = Home)
    {
        _dark = dark;
        _headHeight = headHeight;
        _edit = false;
        if (Wireless.Ssid.Length == 0) _ = Wireless.LoadAsync();
        _ = Media.UpdateAsync();
        _ = Weather.UpdateAsync();
        _music = null; _system = null; _network = null; _weather = null; _clip = null; _shelf = null;
        Page = page;
        Build(true);
    }

    public void Jump(int page) => Go(page);

    private void Go(int page)
    {
        if (page == Page && !_edit) return;
        int from = Array.IndexOf(Tabs, Page), to = Array.IndexOf(Tabs, page);
        Page = page;
        _edit = false;
        Build(true, from >= 0 && to >= 0 ? Math.Sign(to - from) : 0);
    }

    /// <summary>Раз в долю секунды, пока панель открыта: строка текста песни идёт за музыкой.</summary>
    public void Tick()
    {
        if (Page == Tunes && _lyrics != null) FillLyrics(_lyrics, 1, 2, ref _lyricsKey, 13.5);
        else if (Page == Home && !_edit)
        {
            var (lines, index) = Lyrics.Around(0, 0);
            string key = index >= 0 ? lines[index] : "";
            if (key != _homeKey && Tiles().Any(t => t.Kind == "music" && t.W >= 3)) Build(false);
        }
    }

    public void Refresh()
    {
        Ui.Dark = _dark;
        if (Page == Sys) _system?.Update();
        if (Page == Net) { SystemInfo.UpdateNetwork(); _network?.Update(); }
        if (Page == Sky) _weather?.Update();
        if (Page == Tunes) _music?.Update();
        if (Page == Home && !_edit) Build(false);
    }

    // ---------- сборка ----------

    private void Build(bool slide, int direction = 0)
    {
        Ui.Dark = _dark;
        _head.Children.Clear();
        _head.Height = _headHeight;
        _head.Margin = new Thickness(Side - 8, 0, Side - 8, 0);
        int count = NotifyLog.Items.Count;
        // Все страницы в одну строку: значки, у открытой — ещё и название.
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        foreach (int tab in Tabs)
        {
            bool on = tab == Page;
            int badge = tab == Notify ? count : tab == ShelfTab ? Shelf.Items.Count : 0;
            var inner = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            FontIcon icon = Ui.Icon(Glyph(tab), 12.5);
            icon.Opacity = on ? 1 : 0.6;
            if (on && Ui.Accent(Glyph(tab)) is { } tint) icon.Foreground = tint;
            inner.Children.Add(icon);
            if (on) inner.Children.Add(Ui.Text(Name(tab), 12, true));
            if (badge > 0) inner.Children.Add(Ui.Text(badge.ToString(), 11, false, 0.6));
            int target = tab;
            Button button = Ui.Flat(inner, () => Go(target), 10, on ? 10 : 8, 5);
            if (on) button.Background = Ui.Press;
            ToolTipService.SetToolTip(button, Name(tab));
            tabs.Children.Add(button);
        }
        _head.Children.Add(tabs);
        if (Page == Home)
        {
            Button gear = Ui.Flat(Ui.Icon(_edit ? "\uE73E" : "\uE70F", 12), () => { _edit = !_edit; Build(false); }, 10, 8, 6);
            gear.HorizontalAlignment = HorizontalAlignment.Right;
            gear.VerticalAlignment = VerticalAlignment.Center;
            gear.Opacity = _edit ? 1 : 0.6;
            ToolTipService.SetToolTip(gear, _edit ? L.T("Готово") : L.T("Настроить плитки"));
            _head.Children.Add(gear);
        }

        double height = 262;
        FrameworkElement content;
        switch (Page)
        {
            case Home: content = HomeGrid(out height); break;
            case Notify: content = NotifyList(); break;
            case Clip: content = (_clip ??= new ClipPage(_dark)).Root; _clip.Update(); break;
            case ShelfTab: Shelf.Prune(); content = (_shelf ??= new ShelfPage(_dark)).Root; _shelf.Update(); break;
            case Tunes:
                _music ??= new MusicPage(_dark);
                _music.Update();
                _lyrics = new StackPanel { Spacing = 3, Margin = new Thickness(2, 12, 2, 0) };
                _lyricsKey = "";
                FillLyrics(_lyrics, 1, 2, ref _lyricsKey, 13.5);
                var both = new StackPanel();
                both.Children.Add(_music.Root);
                both.Children.Add(_lyrics);
                content = both;
                height = Lyrics.Has ? 250 : 170;
                break;
            case Cal: content = Panes.Calendar(_dark).Root; height = 300; break;
            case Sys: content = (_system ??= new SystemPage(_dark)).Root; _system.Update(); break;
            case Net: SystemInfo.UpdateNetwork(); content = (_network ??= new NetworkPage(_dark)).Root; _network.Update(); break;
            default: content = (_weather ??= new WeatherPage(_dark)).Root; _weather.Update(); break;
        }
        _body.Children.Clear();
        _body.Height = height;
        _body.Children.Add(content);
        if (slide) Ui.Slide(content, direction * 26, direction == 0 ? -8 : 0, 0, 0, 0, 1, 200);
        double total = _headHeight + 10 + height + 18;
        if (Math.Abs(total - Height) > 0.5) { Height = total; Resized?.Invoke(); }
    }

    private void FillLyrics(StackPanel panel, int before, int after, ref string shown, double size)
    {
        var (lines, index) = Lyrics.Around(before, after);
        string key = string.Join("\n", lines) + "/" + index;
        if (key == shown) return;
        shown = key;
        panel.Children.Clear();
        Ui.Dark = _dark;
        for (int i = 0; i < lines.Count; i++)
        {
            TextBlock line = Ui.Text(lines[i], i == index ? size : size - 1.5, i == index, i == index ? 1 : 0.45);
            if (i == index) Tint(line, "music");
            line.TextWrapping = TextWrapping.Wrap;
            line.MaxLines = 2;
            panel.Children.Add(line);
        }
    }

    // ---------- уведомления ----------

    private FrameworkElement NotifyList()
    {
        var list = new StackPanel { Spacing = 10 };
        if (NotifyLog.Items.Count == 0)
        {
            TextBlock none = Ui.Text(L.T("Новых уведомлений нет"), 12.5, false, 0.5);
            none.HorizontalAlignment = HorizontalAlignment.Center;
            none.Margin = new Thickness(0, 100, 0, 0);
            return none;
        }
        foreach (var group in NotifyLog.Items.GroupBy(t => t.App).ToList())
        {
            var card = new StackPanel { Spacing = 2 };
            var top = new Grid { Height = 24 };
            var name = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            ToastData first = group.First();
            if (first.Aumid.Length > 0)
            {
                var icon = new Image { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
                _ = Ui.LoadIconAsync(icon, @"shell:AppsFolder\" + first.Aumid, 48);
                name.Children.Add(icon);
            }
            name.Children.Add(Ui.Text(group.Key + (group.Count() > 1 ? " · " + group.Count() : ""), 11.5, true, 0.7));
            top.Children.Add(name);
            string app = group.Key;
            Button clear = Ui.Flat(Ui.Icon("\uE711", 9), () => NotifyLog.RemoveApp(app), 9, 6, 6);
            clear.HorizontalAlignment = HorizontalAlignment.Right;
            clear.Opacity = 0.6;
            top.Children.Add(clear);
            card.Children.Add(top);
            foreach (ToastData toast in group.Take(4))
            {
                var row = new Grid { ColumnSpacing = 10, Width = Width - 2 * Side - 44 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var texts = new StackPanel { Spacing = 1 };
                if (toast.Title.Length > 0) texts.Children.Add(Ui.Text(toast.Title, 12.5, true));
                if (toast.Body.Length > 0) { TextBlock body = Ui.Text(toast.Body, 12, false, 0.75); body.TextWrapping = TextWrapping.Wrap; body.MaxLines = 2; texts.Children.Add(body); }
                row.Children.Add(texts);
                TextBlock time = Ui.Text(toast.Time.ToString("HH:mm"), 11, false, 0.45);
                time.VerticalAlignment = VerticalAlignment.Top;
                Grid.SetColumn(time, 1);
                row.Children.Add(time);
                ToastData item = toast;
                Button open = Ui.Flat(row, () => { Toasts.Launch(item); NotifyLog.Remove(item); }, 10, 10, 7);
                open.HorizontalAlignment = HorizontalAlignment.Stretch;
                open.HorizontalContentAlignment = HorizontalAlignment.Left;
                card.Children.Add(open);
            }
            list.Children.Add(new Border { CornerRadius = new CornerRadius(14), Background = TileBrush, Padding = new Thickness(10, 8, 8, 8), Child = card });
        }
        Button all = Ui.Flat(Ui.Text(L.T("Очистить все"), 11.5, false, 0.7), NotifyLog.Clear, 10, 10, 5);
        all.HorizontalAlignment = HorizontalAlignment.Center;
        list.Children.Add(all);
        return new ScrollList(list, 262, _dark);
    }

    // ---------- плитки ----------

    private SolidColorBrush TileBrush => new(_dark ? Color.FromArgb(0x1F, 255, 255, 255) : Color.FromArgb(0x12, 20, 22, 26));

    /// <summary>Какие размеры бывают у плитки: первый — обычный, дальше по кругу.</summary>
    private static readonly (string kind, string glyph, string title, (int w, int h)[] sizes)[] Kinds =
    {
        ("music", "\uE8D6", "Музыка", new[] { (3, 2), (5, 2), (3, 3), (2, 2), (2, 1), (1, 1) }),
        ("calendar", "\uE787", "Календарь", new[] { (2, 2), (2, 1), (1, 1) }),
        ("weather", "\uE9CA", "Погода", new[] { (2, 2), (2, 1), (1, 1) }),
        ("system", "\uE950", "Система", new[] { (2, 1), (2, 2), (1, 1) }),
        ("network", "\uE701", "Сеть", new[] { (2, 1), (1, 1) }),
        ("clipboard", "\uE8C8", "Буфер", new[] { (2, 2), (2, 1), (1, 1) }),
        ("shelf", "\uE7B8", "Полка", new[] { (2, 2), (2, 1), (1, 1) }),
        ("notify", "\uEA8F", "Уведомления", new[] { (1, 1), (2, 1) }),
        ("note", "\uE70B", "Заметка", new[] { (1, 1) }),
        ("search", "\uE721", "Поиск", new[] { (1, 1) }),
        ("settings", "\uE713", "Параметры", new[] { (1, 1) }),
        ("app", "\uE8FC", "Программа", new[] { (1, 1) }),
    };

    private static List<TileSpec> Defaults() => new()
    {
        new() { Kind = "music", W = 3, H = 2 }, new() { Kind = "calendar", W = 2, H = 2 },
        new() { Kind = "weather", W = 2, H = 2 }, new() { Kind = "system", W = 2, H = 1 }, new() { Kind = "clipboard", W = 1, H = 1 },
        new() { Kind = "network", W = 2, H = 1 }, new() { Kind = "shelf", W = 1, H = 1 },
    };

    private static List<TileSpec> Tiles() => App.Settings.NotchTiles ??= Defaults();
    private static int Rows => Math.Clamp(App.Settings.NotchRows, 2, 6);

    private FrameworkElement HomeGrid(out double height)
    {
        List<TileSpec> tiles = Tiles();
        int rows = Rows, columns = (int)Columns;
        var taken = new bool[rows, columns];
        var canvas = new Canvas { Width = columns * Cell + (columns - 1) * Gap, Height = rows * Cell + (rows - 1) * Gap, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var hidden = new List<TileSpec>();
        var (around, at) = Lyrics.Around(0, 0);
        _homeKey = at >= 0 ? around[at] : "";
        foreach (TileSpec spec in tiles)
        {
            int w = Math.Clamp(spec.W, 1, columns), h = Math.Clamp(spec.H, 1, rows);
            bool placed = false;
            for (int r = 0; r + h <= rows && !placed; r++)
                for (int c = 0; c + w <= columns && !placed; c++)
                {
                    bool free = true;
                    for (int y = r; y < r + h && free; y++) for (int x = c; x < c + w && free; x++) free = !taken[y, x];
                    if (!free) continue;
                    for (int y = r; y < r + h; y++) for (int x = c; x < c + w; x++) taken[y, x] = true;
                    FrameworkElement tile = Tile(spec, w, h);
                    Canvas.SetLeft(tile, c * (Cell + Gap));
                    Canvas.SetTop(tile, r * (Cell + Gap));
                    canvas.Children.Add(tile);
                    placed = true;
                }
            if (!placed) hidden.Add(spec);
        }
        height = canvas.Height;
        if (!_edit) return canvas;

        // Настройка: размер и место у каждой плитки меняются на ней самой, ниже — что добавить и сколько рядов.
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(canvas);
        var add = new Grid();
        var chips = new StackPanel { Spacing = 4 };
        StackPanel? line = null;
        int n = 0;
        foreach (var kind in Kinds)
        {
            if (n++ % 6 == 0) chips.Children.Add(line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 });
            var k = kind;
            Button chip = Ui.Flat(Ui.Icon(k.glyph, 13), () => AddTile(k.kind, k.sizes[0]), 10, 9, 7);
            chip.Background = TileBrush;
            ToolTipService.SetToolTip(chip, L.T("Добавить: ") + L.T(k.title));
            line!.Children.Add(chip);
        }
        add.Children.Add(chips);
        FrameworkElement rowsPick = Ui.Seg(new[] { ("4", 4), ("5", 5), ("6", 6) }, Math.Max(4, rows), _dark, v => { App.Settings.NotchRows = v; App.Settings.Save(); Build(false); }, height: 26);
        var right = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
        right.Children.Add(Ui.Text(L.T("Рядов клеток"), 11, false, 0.55));
        right.Children.Add(rowsPick);
        add.Children.Add(right);
        panel.Children.Add(add);
        if (hidden.Count > 0) panel.Children.Add(Ui.Text(L.T("Не поместилось плиток: ") + hidden.Count, 11.5, false, 0.6));
        height += 10 + 70 + (hidden.Count > 0 ? 26 : 0);
        return panel;
    }

    private async void AddTile(string kind, (int w, int h) size)
    {
        string arg = "";
        if (kind == "app")
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker, App.TopBar!.Hwnd);
                foreach (string type in new[] { ".exe", ".lnk", ".url" }) picker.FileTypeFilter.Add(type);
                picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Desktop;
                App.TopBar.HoldNotch(120);
                var file = await picker.PickSingleFileAsync();
                App.TopBar.HoldNotch(3);
                if (file == null) return;
                arg = file.Path;
            }
            catch (Exception ex) { Log.Write("Плитки: " + ex.Message); return; }
        }
        Tiles().Add(new TileSpec { Kind = kind, W = size.w, H = size.h, Arg = arg });
        App.Settings.Save();
        Build(false);
    }

    private FrameworkElement Tile(TileSpec spec, int w, int h)
    {
        double width = w * Cell + (w - 1) * Gap, height = h * Cell + (h - 1) * Gap;
        var tile = new Grid { Width = width, Height = height, CornerRadius = new CornerRadius(16), Background = TileBrush };
        Action? click = null;
        FrameworkElement content;
        try { content = Content(spec, w, h, out click); }
        catch (Exception ex) { content = Ui.Text(ex.Message, 10); }
        if (w == 1 && h == 1) content.HorizontalAlignment = HorizontalAlignment.Center;
        content.VerticalAlignment = VerticalAlignment.Center; // содержимое стоит по середине плитки, а не прижато кверху
        var pad = new Border { Padding = new Thickness(w == 1 ? 6 : 12, h == 1 ? 8 : 12, w == 1 ? 6 : 12, h == 1 ? 8 : 12), Child = content };
        tile.Children.Add(pad);
        if (_edit)
        {
            pad.IsHitTestVisible = false;
            pad.Opacity = 0.45;
            List<TileSpec> all = Tiles();
            var kind = Kinds.FirstOrDefault(k => k.kind == spec.Kind);
            var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            void Tool(string glyph, string tip, Action run)
            {
                Button b = Ui.Flat(Ui.Icon(glyph, 10), () => { run(); App.Settings.Save(); Build(false); }, 8, w == 1 ? 3 : 6, 6);
                ToolTipService.SetToolTip(b, tip);
                tools.Children.Add(b);
            }
            int at = all.IndexOf(spec);
            if (w > 1) Tool("\uE76B", L.T("Раньше"), () => { if (at > 0) (all[at - 1], all[at]) = (all[at], all[at - 1]); });
            if (kind.sizes is { Length: > 1 }) Tool("\uE740", L.T("Другой размер"), () =>
            {
                int now = Array.FindIndex(kind.sizes, s => s.w == spec.W && s.h == spec.H);
                var next = kind.sizes[(now + 1) % kind.sizes.Length];
                spec.W = next.w; spec.H = next.h;
            });
            Tool("\uE711", L.T("Убрать"), () => all.Remove(spec));
            if (w > 1) Tool("\uE76C", L.T("Позже"), () => { if (at < all.Count - 1) (all[at + 1], all[at]) = (all[at], all[at + 1]); });
            tile.Children.Add(tools);
        }
        else if (click != null)
        {
            Action run = click;
            tile.Tapped += (_, e) => { if (!e.Handled) run(); };
            tile.PointerEntered += (_, _) => tile.Opacity = 0.86;
            tile.PointerExited += (_, _) => tile.Opacity = 1;
        }
        return tile;
    }

    private static FrameworkElement Stack(params UIElement?[] items)
    {
        var stack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        foreach (UIElement? item in items) if (item != null) stack.Children.Add(item);
        return stack;
    }

    private static TextBlock Small(string text, double opacity = 0.6) => Ui.Text(text, 11.5, false, opacity);

    /// <summary>Красит текст или значок акцентом плитки, если в настройках включены цвета.</summary>
    private static T Tint<T>(T element, string key) where T : FrameworkElement
    {
        if (Ui.Accent(key) is not { } brush) return element;
        if (element is TextBlock text) { text.Foreground = brush; text.Opacity = 1; }
        else if (element is FontIcon icon) icon.Foreground = brush;
        return element;
    }

    private static FrameworkElement IconTile(string glyph, string? label, string key = "")
    {
        FontIcon icon = Tint(Ui.Icon(glyph, 20), key.Length > 0 ? key : glyph);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        if (label == null) return icon;
        TextBlock text = Small(label, 0.75);
        text.HorizontalAlignment = HorizontalAlignment.Center;
        var stack = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(icon);
        stack.Children.Add(text);
        return stack;
    }

    private FrameworkElement Content(TileSpec spec, int w, int h, out Action? click)
    {
        click = null;
        switch (spec.Kind)
        {
            case "music":
            {
                click = () => Go(Tunes);
                bool any = Media.Title.Length > 0;
                Button Key(string glyph, double size, Action run) { Button b = Ui.Flat(Ui.Icon(glyph, size), run, 10, 7, 6); b.Tapped += (_, e) => e.Handled = true; return b; }
                Button play = Key(Media.Playing ? "\uE769" : "\uE768", 16, () => _ = Media.ToggleAsync());
                if (w == 1) return any ? play : IconTile("\uE8D6", null, "music");
                if (!any) return IconTile("\uE8D6", L.T("Сейчас ничего не играет"), "music");
                double side = h == 1 ? 52 : w == 2 ? 62 : h >= 3 ? 104 : 88;
                var cover = new Border { CornerRadius = new CornerRadius(h == 1 ? 9 : 12), Background = Ui.Press, Width = side, Height = side, VerticalAlignment = VerticalAlignment.Center };
                if (Media.Cover != null) cover.Child = new Image { Source = Media.Cover, Stretch = Stretch.UniformToFill };
                else cover.Child = Ui.Icon("\uE8D6", 20);
                TextBlock title = Ui.Text(Media.Title, h == 1 ? 12.5 : 13.5, true);
                if (h > 1 && w > 2) { title.TextWrapping = TextWrapping.Wrap; title.MaxLines = 2; }
                TextBlock artist = Small(Media.Artist, 0.65);
                var keys = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(-7, 2, 0, 0) };
                keys.Children.Add(Key("\uE892", 13, () => _ = Media.SkipAsync(false)));
                keys.Children.Add(play);
                keys.Children.Add(Key("\uE893", 13, () => _ = Media.SkipAsync(true)));
                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.Children.Add(cover);
                FrameworkElement texts = h == 1 || w == 2 ? Stack(title, artist) : Stack(title, artist, keys);
                Grid.SetColumn(texts, 1);
                row.Children.Add(texts);
                if (h == 1) { row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); Grid.SetColumn(play, 2); row.Children.Add(play); return row; }
                var whole = new StackPanel { Spacing = 8 };
                whole.Children.Add(row);
                if (w == 2) { keys.HorizontalAlignment = HorizontalAlignment.Center; keys.Margin = new Thickness(0); whole.Children.Add(keys); return whole; }
                // Полоса: сколько песни прошло.
                var (position, length) = Media.Timeline();
                if (length.TotalSeconds > 1)
                {
                    var bar = new Grid { Height = 3, CornerRadius = new CornerRadius(1.5), Background = Ui.Press };
                    bar.Children.Add(new Border { HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(1.5), Background = Ui.Accent("music") ?? Ui.Ink(_dark),
                        Width = Math.Max(3, (w * Cell + (w - 1) * Gap - 24) * Math.Clamp(position.TotalSeconds / length.TotalSeconds, 0, 1)) });
                    whole.Children.Add(bar);
                }
                var words = new StackPanel { Spacing = 2 };
                string none = "";
                FillLyrics(words, 0, h >= 3 ? 2 : 0, ref none, 12.5);
                if (words.Children.Count > 0) whole.Children.Add(words);
                return whole;
            }
            case "calendar":
            {
                click = () => Go(Cal);
                DateTime now = DateTime.Now;
                CultureInfo culture = L.Culture;
                var format = culture.DateTimeFormat;
                TextBlock day = Tint(Ui.Text(now.Day.ToString(), w == 1 ? 22 : 26, true), "calendar");
                TextBlock week = Small(format.GetAbbreviatedDayName(now.DayOfWeek), 0.7);
                if (w == 1) { day.HorizontalAlignment = week.HorizontalAlignment = HorizontalAlignment.Center; return Stack(week, day); }
                if (h == 1)
                {
                    var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                    top.Children.Add(day);
                    top.Children.Add(Stack(Ui.Text(format.GetMonthName(now.Month), 12.5, true), Small(format.GetDayName(now.DayOfWeek))));
                    return top;
                }
                // Месяц целиком: неделя с понедельника, сегодня выделено.
                var month = new Grid { RowSpacing = 1 };
                for (int c = 0; c < 7; c++) month.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                DateTime first = new DateTime(now.Year, now.Month, 1), start = first.AddDays(-(((int)first.DayOfWeek + 6) % 7));
                int weeks = (int)Math.Ceiling((((int)first.DayOfWeek + 6) % 7 + DateTime.DaysInMonth(now.Year, now.Month)) / 7.0);
                for (int r = 0; r < weeks + 2; r++) month.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                TextBlock name = Tint(Ui.Text(format.GetMonthName(now.Month) + " " + now.Year, 12, true), "calendar");
                name.Margin = new Thickness(3, 0, 0, 3);
                Grid.SetColumnSpan(name, 7);
                month.Children.Add(name);
                for (int c = 0; c < 7; c++)
                {
                    string letter = format.GetShortestDayName((DayOfWeek)((c + 1) % 7));
                    TextBlock head = Centered(Ui.Text(letter.Substring(0, Math.Min(2, letter.Length)), 9.5, false, 0.45));
                    Grid.SetRow(head, 1); Grid.SetColumn(head, c);
                    month.Children.Add(head);
                }
                for (int i = 0; i < weeks * 7; i++)
                {
                    DateTime d = start.AddDays(i);
                    bool today = d == now.Date, other = d.Month != now.Month;
                    TextBlock number = Centered(Ui.Text(d.Day.ToString(), 10.5, today, other ? 0.25 : today ? 1 : 0.8));
                    var cell = new Border { CornerRadius = new CornerRadius(7), Height = weeks > 5 ? 15 : 17, Child = number, Background = today ? new SolidColorBrush(Color.FromArgb(255, 0x37, 0x8A, 0xDD)) : null };
                    if (today) number.Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
                    Grid.SetRow(cell, 2 + i / 7); Grid.SetColumn(cell, i % 7);
                    month.Children.Add(cell);
                }
                return month;
            }
            case "weather":
            {
                click = () => Go(Sky);
                Forecast? f = Weather.Current;
                TextBlock temp = Ui.Text(f == null ? "…" : Weather.Deg(f.Temp) + "°", w == 1 ? 20 : h == 1 ? 22 : 28, true);
                Tint(temp, "weather");
                if (w == 1) { temp.HorizontalAlignment = HorizontalAlignment.Center; return Stack(temp, Centered(Small(Weather.Place))); }
                TextBlock place = Ui.Text(Weather.Place, 12.5, true);
                TextBlock what = Small(f == null ? L.T("погода загружается") : Weather.Describe(f.Code), 0.7);
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                line.Children.Add(temp);
                line.Children.Add(Stack(place, what));
                if (h == 1 || f == null) return line;
                // Ниже — три ближайших дня.
                var days = new Grid { Margin = new Thickness(0, 10, 0, 0) };
                int shown = 0;
                foreach (var d in f.Days.Take(3))
                {
                    days.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    FrameworkElement one = Stack(Centered(Small(shown == 0 ? L.T("сегодня") : L.Culture.DateTimeFormat.GetAbbreviatedDayName(d.day.DayOfWeek), 0.55)),
                        Centered(Ui.Text(Weather.Deg(d.max) + "°", 12.5, true)), Centered(Small(Weather.Deg(d.min) + "°", 0.5)), Centered(Small(d.rain + "%", 0.45)));
                    Grid.SetColumn(one, shown++);
                    days.Children.Add(one);
                }
                var all = new StackPanel();
                all.Children.Add(line);
                all.Children.Add(days);
                return all;
            }
            case "system":
            {
                click = () => Go(Sys);
                var (used, total) = SystemInfo.Memory();
                int load = SystemInfo.CpuCached();
                string cpu = load + " %", ram = $"{used:0.#}{L.T(" из ")}{total:0}{L.T(" ГБ")}";
                if (w == 1) return Stack(Centered(Small(L.T("ЦП"))), Centered(Tint(Ui.Text(cpu, 15, true), "cpu")));
                FrameworkElement Meter(string label, string value, double share, string key)
                {
                    var bar = new Grid { Height = 3, CornerRadius = new CornerRadius(1.5), Background = Ui.Press, Margin = new Thickness(0, 4, 0, 0) };
                    bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Clamp(share, 0.02, 1), GridUnitType.Star) });
                    bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - Math.Clamp(share, 0.02, 1), GridUnitType.Star) });
                    bar.Children.Add(new Border { CornerRadius = new CornerRadius(1.5), Background = Ui.Accent(key) ?? Ui.Ink(_dark) });
                    var top = new Grid();
                    top.Children.Add(Small(label));
                    TextBlock number = Tint(Ui.Text(value, 12.5, true), key);
                    number.HorizontalAlignment = HorizontalAlignment.Right;
                    top.Children.Add(number);
                    return Stack(top, bar);
                }
                var meters = new StackPanel { Spacing = h == 1 ? 7 : 10 };
                meters.Children.Add(Meter(L.T("ЦП"), cpu, load / 100.0, "cpu"));
                meters.Children.Add(Meter(L.T("ОЗУ"), ram, total > 0 ? used / total : 0, "ram"));
                if (h == 1) return meters;
                SystemInfo.UpdateNetwork();
                var net = new Grid();
                net.Children.Add(Tint(Small("↓ " + SystemInfo.Rate(SystemInfo.DownRate), 0.7), "down"));
                TextBlock up = Tint(Small("↑ " + SystemInfo.Rate(SystemInfo.UpRate), 0.7), "up");
                up.HorizontalAlignment = HorizontalAlignment.Right;
                net.Children.Add(up);
                meters.Children.Add(net);
                meters.Children.Add(Small(DateTime.Now.ToString("HH:mm") + "  ·  " + L.Culture.DateTimeFormat.GetDayName(DateTime.Now.DayOfWeek), 0.45));
                return meters;
            }
            case "network":
            {
                click = () => Go(Net);
                SystemInfo.UpdateNetwork();
                if (w == 1) return IconTile("\uE701", Wireless.Ssid.Length > 0 ? Wireless.Ssid : null, "network");
                return Stack(Ui.Text(Wireless.Ssid.Length > 0 ? Wireless.Ssid : L.T("Сеть"), 12.5, true), Small($"↓ {SystemInfo.Rate(SystemInfo.DownRate)}   ↑ {SystemInfo.Rate(SystemInfo.UpRate)}"));
            }
            case "clipboard":
            {
                click = () => Go(Clip);
                int count = ClipHistory.Items.Count;
                if (w == 1) return IconTile("\uE8C8", count > 0 ? count.ToString() : null, "clipboard");
                if (count == 0) return Stack(Ui.Text(L.T("Буфер"), 12.5, true), Small(L.T("Буфер пуст")));
                var list = new StackPanel { Spacing = 5 };
                list.Children.Add(Tint(Small(L.T("Буфер") + " · " + count, 0.55), "clipboard"));
                foreach (ClipItem item in ClipHistory.Items.Take(h == 1 ? 1 : 3))
                {
                    TextBlock line = Ui.Text(item.Title, 12);
                    line.MaxLines = 1;
                    list.Children.Add(line);
                }
                return list;
            }
            case "shelf":
            {
                click = () => Go(ShelfTab);
                int count = Shelf.Items.Count;
                if (w == 1) return IconTile("\uE7B8", count > 0 ? count.ToString() : null, "shelf");
                if (count == 0) return Stack(Ui.Text(L.T("Полка"), 12.5, true), Small(L.T("Полка пуста")));
                var icons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                foreach (string path in Shelf.Items.Take(h == 1 ? 3 : 4))
                {
                    var icon = new Image { Width = 28, Height = 28 };
                    _ = Ui.LoadIconAsync(icon, path, 64);
                    var holder = new Border { Child = icon, Background = Ui.Clear };
                    ToolTipService.SetToolTip(holder, Path.GetFileName(path.TrimEnd('\\')));
                    Shelf.MakeSource(holder, () => new[] { path });
                    icons.Children.Add(holder);
                }
                return h == 1 ? icons : Stack(Small(L.T("Полка") + " · " + count, 0.55), icons);
            }
            case "notify":
            {
                click = () => Go(Notify);
                int count = NotifyLog.Items.Count;
                if (w == 1) return IconTile("\uEA8F", count > 0 ? count.ToString() : null, "notify");
                return Stack(Ui.Text(L.T("Уведомления"), 12.5, true), Small(count == 0 ? L.T("Новых уведомлений нет") : NotifyLog.Items[0].App + ": " + NotifyLog.Items[0].Title));
            }
            case "note": click = () => { App.TopBar?.CloseNotchNow(); Notes.New(); }; return IconTile("\uE70B", L.T("Заметка"));
            case "search": click = () => { App.TopBar?.CloseNotchNow(); App.Spotlight.Toggle(); }; return IconTile("\uE721", L.T("Поиск"));
            case "settings": click = () => { App.TopBar?.CloseNotchNow(); App.TopBar?.DebugOpen("settings"); }; return IconTile("\uE713", null);
            default:
            {
                string path = spec.Arg;
                click = () => { App.TopBar?.CloseNotchNow(); Launcher.Open(path); };
                var icon = new Image { Width = 36, Height = 36, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                if (path.Length > 0) _ = Ui.LoadIconAsync(icon, path, 96);
                ToolTipService.SetToolTip(icon, Path.GetFileNameWithoutExtension(path));
                return icon;
            }
        }
    }

    private static TextBlock Centered(TextBlock text) { text.HorizontalAlignment = HorizontalAlignment.Center; return text; }
}
