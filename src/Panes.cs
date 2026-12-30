using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace SpaceDesk;

/// <summary>Самостоятельный кусок панели: одинаковый в верхней полосе и в быстром поиске. Update вызывается, пока он на экране.</summary>
internal sealed record Pane(FrameworkElement Root, Action Update);

/// <summary>
/// Список с собственной полосой прокрутки: она стоит отдельным столбцом, всегда видна, когда есть что листать, и ничего не закрывает.
/// </summary>
internal sealed class ScrollList : Grid
{
    private readonly ScrollViewer _view = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollMode = ScrollMode.Enabled,
        HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false,
    };
    private readonly Grid _lane = new() { Width = 14, Background = Ui.Clear, Visibility = Visibility.Collapsed };
    private readonly Border _thumb = new() { Width = 5, CornerRadius = new CornerRadius(2.5), VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Right };
    private double _grab = -1;
    private static DateTime _wheelAt = DateTime.MinValue;

    /// <summary>Колесо только что крутили над списком: внешняя панель не должна принимать его на свой счёт.</summary>
    public static bool JustScrolled => (DateTime.Now - _wheelAt).TotalMilliseconds < 60;

    public ScrollList(UIElement content, double height, bool dark, bool exact = true)
    {
        if (exact) Height = height; else MaxHeight = height;
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _view.Content = content;
        Children.Add(_view);
        SetColumn(_lane, 1);
        Children.Add(_lane);
        _thumb.Background = Ui.Ink(dark);
        _thumb.Opacity = 0.55;
        _lane.Children.Add(new Border { Width = 5, CornerRadius = new CornerRadius(2.5), Background = Ui.Press, HorizontalAlignment = HorizontalAlignment.Right });
        _lane.Children.Add(_thumb);
        _view.ViewChanged += (_, _) => Place();
        _view.SizeChanged += (_, _) => Place();
        if (content is FrameworkElement element) element.SizeChanged += (_, _) => Place();
        AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, _) => { if (_view.ScrollableHeight > 0) _wheelAt = DateTime.Now; }), true);
        _lane.PointerPressed += (_, e) =>
        {
            double y = e.GetCurrentPoint(_lane).Position.Y, top = _thumb.Margin.Top;
            _grab = y >= top && y <= top + _thumb.Height ? y - top : _thumb.Height / 2;
            _lane.CapturePointer(e.Pointer);
            Drag(y);
            e.Handled = true;
        };
        _lane.PointerMoved += (_, e) => { if (_grab >= 0) Drag(e.GetCurrentPoint(_lane).Position.Y); };
        _lane.PointerReleased += (_, e) => { _grab = -1; _lane.ReleasePointerCapture(e.Pointer); };
        _lane.PointerCaptureLost += (_, _) => _grab = -1;
    }

    public double Offset { get => _view.VerticalOffset; set => _view.ChangeView(null, value, null, true); }

    private void Drag(double y)
    {
        double room = _lane.ActualHeight - _thumb.Height;
        if (room > 0) _view.ChangeView(null, Math.Clamp((y - _grab) / room, 0, 1) * _view.ScrollableHeight, null, true);
    }

    private void Place()
    {
        double all = _view.ExtentHeight, seen = _view.ViewportHeight;
        bool need = all > seen + 1 && seen > 0;
        _lane.Visibility = need ? Visibility.Visible : Visibility.Collapsed;
        if (!need) return;
        _thumb.Height = Math.Max(22, seen * seen / all);
        _thumb.Margin = new Thickness(0, _view.ScrollableHeight > 0 ? (seen - _thumb.Height) * _view.VerticalOffset / _view.ScrollableHeight : 0, 0, 0);
    }
}

/// <summary>Панели, которые есть и в быстром меню, и в поиске.</summary>
internal static class Panes
{
    private const double ListHeight = 292;

    /// <summary>Заголовок: стрелка назад (если есть куда), название с пояснением, кнопки справа.</summary>
    private static Grid Header(string glyph, string title, string detail, Action? back, params UIElement[] buttons)
    {
        var row = new Grid { ColumnSpacing = 10, MinHeight = 38 };
        foreach (GridLength width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) row.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        if (back != null)
        {
            Button arrow = Ui.Flat(Ui.Icon("\uE72B", 14), back, 12, 8, 8);
            ToolTipService.SetToolTip(arrow, L.T("Назад"));
            row.Children.Add(arrow);
        }
        else { FontIcon icon = Ui.Icon(glyph, 18); icon.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(icon); }
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Ui.Text(title, 15, true));
        if (detail.Length > 0) text.Children.Add(Ui.Text(detail, 12, false, 0.65));
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        foreach (UIElement button in buttons) right.Children.Add(button);
        Grid.SetColumn(right, 2);
        row.Children.Add(right);
        return row;
    }

    /// <summary>Строка списка: значок, название, пояснение или кнопки справа.</summary>
    private static Button Line(UIElement icon, string name, UIElement? right, bool bold, Action click)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        foreach (GridLength width in new[] { new GridLength(20), new GridLength(1, GridUnitType.Star), GridLength.Auto }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        grid.Children.Add(icon);
        TextBlock label = Ui.Text(name, 14, bold);
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        if (right is FrameworkElement element) { Grid.SetColumn(element, 2); grid.Children.Add(element); }
        Button button = Ui.Flat(grid, click, 12, 10, 9);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        return button;
    }

    private static TextBlock Note(string text)
    {
        TextBlock note = Ui.Text(text, 12.5, false, 0.7);
        note.TextWrapping = TextWrapping.Wrap;
        note.Margin = new Thickness(10, 4, 10, 4);
        return note;
    }

    // ---------- Wi-Fi ----------

    public static Pane Wifi(bool dark, Action? back = null, string ask = "")
    {
        Ui.Dark = dark;
        var root = new StackPanel { Spacing = 8 };
        var head = new Border();
        var rows = new StackPanel { Spacing = 2 };
        root.Children.Add(head);
        root.Children.Add(new ScrollList(rows, ListHeight, dark));
        root.Children.Add(Links(dark, (L.T("Все параметры сети"), "ms-settings:network-status")));
        string open = ask, busy = "", problem = ask.Length > 0 ? L.T("введите пароль") : "", shape = "";
        DateTime loaded = DateTime.MinValue;

        async void Connect(string ssid, string? password)
        {
            busy = ssid; problem = ""; Update();
            string result = await Wireless.ConnectAsync(ssid, password);
            await Wireless.LoadAsync();
            busy = "";
            if (result.Length == 0) open = "";
            else { open = ssid; problem = result == "password" ? (password == null ? L.T("введите пароль") : L.T("пароль не подошёл")) : result; }
            shape = "";
            Update();
        }

        async void Load() { await Wireless.LoadAsync(scan: true); Update(); }

        void Update()
        {
            if ((DateTime.Now - loaded).TotalSeconds > 6) { loaded = DateTime.Now; Load(); }
            // Пока вводят пароль, список не перестраиваем: поле потеряло бы текст.
            string now = Wireless.WifiOn + "/" + Wireless.Ssid + "/" + busy + "/" + open + "/" + problem + (open.Length > 0 ? "" : "/" + string.Join(",", Wireless.Networks));
            if (now == shape) return;
            shape = now;
            Ui.Dark = dark;
            bool on = Wireless.WifiOn == true;
            head.Child = Wireless.WifiOn == null ? Header("\uE701", "Wi-Fi", L.T("нет модуля"), back)
                : Header("\uE701", "Wi-Fi", on ? (Wireless.Ssid.Length > 0 ? Wireless.Ssid : L.T("нет подключения")) : L.T("выключен"), back, Ui.Pill(on ? L.T("Выключить") : L.T("Включить"), false, dark, async () =>
                {
                    await Wireless.SetAsync(true, !on);
                    await Task.Delay(900);
                    await Wireless.LoadAsync(scan: true);
                    Update();
                }, 30));
            rows.Children.Clear();
            if (!on) { rows.Children.Add(Note(L.T("Wi-Fi выключен."))); return; }
            if (Wireless.Networks.Count == 0) rows.Children.Add(Note(L.T("Ищу сети…")));
            foreach (WifiNet net in Wireless.Networks)
            {
                bool current = net.Ssid == Wireless.Ssid;
                string state = busy == net.Ssid ? L.T("подключаюсь…") : current ? L.T("подключено") : "";
                UIElement? right = state.Length > 0 ? Ui.Text(state, 12.5, false, 0.7) : net.Secured ? new FontIcon { Glyph = "\uE72E", FontSize = 12, Opacity = 0.5 } : null;
                rows.Children.Add(Line(Ui.Wifi(net.Bars, 16, dark), net.Ssid, right, current, () =>
                {
                    if (busy.Length > 0) return;
                    if (current) { open = open == net.Ssid ? "" : net.Ssid; problem = ""; Update(); }
                    else if (open == net.Ssid) { open = ""; problem = ""; Update(); }
                    else Connect(net.Ssid, null);
                }));
                if (open != net.Ssid || busy == net.Ssid) continue;
                var box = new Grid { ColumnSpacing = 8, Margin = new Thickness(42, 0, 10, 6) };
                box.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                box.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                if (current)
                {
                    Button leave = Ui.Pill(L.T("Отключиться"), false, dark, async () => { Wireless.Disconnect(); open = ""; await Task.Delay(700); await Wireless.LoadAsync(); Update(); }, 30);
                    box.Children.Add(leave);
                }
                else
                {
                    var password = new PasswordBox { PlaceholderText = problem.Length > 0 ? problem : L.T("введите пароль"), FontSize = 13 };
                    void Go() { if (password.Password.Length > 0) Connect(net.Ssid, password.Password); }
                    password.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; Go(); } };
                    password.Loaded += (_, _) => password.Focus(FocusState.Programmatic);
                    box.Children.Add(password);
                    Button go = Ui.Pill(L.T("Подключить"), true, dark, Go, 32);
                    Grid.SetColumn(go, 1);
                    box.Children.Add(go);
                }
                rows.Children.Add(box);
            }
        }
        return new Pane(root, Update);
    }

    private static StackPanel Links(bool dark, params (string text, string target)[] links)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var (text, target) in links) row.Children.Add(Ui.Pill(text, false, dark, () => { App.CloseAllPopups(); Launcher.Open(target); }, 30));
        return row;
    }

    // ---------- Bluetooth ----------

    private static string BtGlyph(BtItem item)
    {
        string n = item.Name.ToLowerInvariant();
        bool Has(params string[] words) => words.Any(n.Contains);
        return item.Audio ? "\uE7F6" : Has("mouse", "master", "мыш") ? "\uE962" : Has("keyboard", "keys", "клав") ? "\uE765" : Has("phone", "galaxy", "pixel", "redmi") ? "\uE8EA" : Has("controller", "gamepad") ? "\uE7FC" : "\uE702";
    }

    public static Pane Bluetooth(bool dark, Action? back = null)
    {
        Ui.Dark = dark;
        var root = new StackPanel { Spacing = 8 };
        var head = new Border();
        var rows = new StackPanel { Spacing = 2 };
        root.Children.Add(head);
        root.Children.Add(new ScrollList(rows, ListHeight, dark));
        root.Children.Add(Links(dark, (L.T("Все параметры Bluetooth"), "ms-settings:bluetooth")));
        string shape = "";
        DateTime loaded = DateTime.MinValue;
        async void Load() { await Wireless.LoadAsync(); if (Wireless.BluetoothOn == true) await BluetoothList.LoadAsync(); Update(); }

        void Update()
        {
            if ((DateTime.Now - loaded).TotalSeconds > 4) { loaded = DateTime.Now; Load(); }
            string now = Wireless.BluetoothOn + "/" + BluetoothList.Version;
            if (now == shape) return;
            shape = now;
            Ui.Dark = dark;
            bool on = Wireless.BluetoothOn == true;
            string detail = Wireless.BluetoothOn == null ? L.T("нет модуля") : on ? string.Join(", ", BluetoothList.Paired.Where(p => p.Connected).Select(p => p.Name)) : L.T("выключен");
            if (Wireless.BluetoothOn == null) head.Child = Header("\uE702", "Bluetooth", detail, back);
            else head.Child = Header("\uE702", "Bluetooth", detail.Length > 0 ? detail : L.T("включён"), back, Ui.Pill(on ? L.T("Выключить") : L.T("Включить"), false, dark, async () =>
            {
                BluetoothList.StopScan();
                await Wireless.SetAsync(false, !on);
                await Task.Delay(700);
                Load();
            }, 30));
            rows.Children.Clear();
            if (!on) { rows.Children.Add(Note(L.T("Bluetooth выключен."))); return; }

            if (BluetoothList.Question is { } question) rows.Children.Add(Pairing(question.kind, question.pin, dark));
            if (BluetoothList.Problem.Length > 0) rows.Children.Add(Note(BluetoothList.Problem));
            foreach (BtItem item in BluetoothList.Paired)
            {
                UIElement right = BluetoothList.BusyId == item.Id ? Ui.Text(L.T("подождите…"), 12.5, false, 0.7)
                    : item.Audio ? Ui.Pill(item.Connected ? L.T("Отключить") : L.T("Подключить"), item.Connected, dark, () => _ = BluetoothList.SwitchAsync(item), 26)
                    : Ui.Text(item.Connected ? L.T("подключено") : L.T("не в сети"), 12.5, false, item.Connected ? 0.8 : 0.5);
                FontIcon icon = Ui.Icon(BtGlyph(item), 16);
                rows.Children.Add(Line(icon, item.Name, right, item.Connected, () => _ = BluetoothList.SwitchAsync(item)));
            }
            if (BluetoothList.Paired.Count == 0) rows.Children.Add(Note(L.T("Сопряжённых устройств нет.")));

            rows.Children.Add(Ui.Divider());
            rows.Children.Add(Line(Ui.Icon(BluetoothList.Scanning ? "\uE711" : "\uE710", 14), BluetoothList.Scanning ? L.T("Остановить поиск") : L.T("Добавить устройство"), null, true,
                () => { if (BluetoothList.Scanning) BluetoothList.StopScan(); else BluetoothList.StartScan(); Update(); }));
            if (BluetoothList.Scanning)
            {
                List<BtItem> found = BluetoothList.Found;
                if (found.Count == 0) rows.Children.Add(Note(L.T("Ищу. Включите на устройстве режим сопряжения.")));
                foreach (BtItem item in found)
                    rows.Children.Add(Line(Ui.Icon(BtGlyph(item), 16), item.Name, BluetoothList.BusyId == item.Id ? Ui.Text(L.T("подождите…"), 12.5, false, 0.7) : Ui.Text(L.T("добавить"), 12.5, false, 0.6), false,
                        () => _ = BluetoothList.PairAsync(item)));
            }
        }
        return new Pane(root, Update);
    }

    private static Border Pairing(string kind, string pin, bool dark)
    {
        var box = new StackPanel { Spacing = 8 };
        TextBlock text = Ui.Text(kind == "show" ? L.T("Наберите этот код на устройстве:") : kind == "enter" ? L.T("Введите код устройства (часто 0000):") : L.T("Совпадает ли код на устройстве?"), 13);
        text.TextWrapping = TextWrapping.Wrap;
        box.Children.Add(text);
        if (pin.Length > 0) box.Children.Add(Ui.Text(pin, 22, true));
        TextBox? input = kind == "enter" ? new TextBox { FontSize = 14 } : null;
        if (input != null) box.Children.Add(input);
        if (kind != "show")
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            buttons.Children.Add(Ui.Pill(kind == "enter" ? L.T("Готово") : L.T("Совпадает"), true, dark, () => BluetoothList.Answer(input?.Text ?? "yes"), 30));
            buttons.Children.Add(Ui.Pill(L.T("Отмена"), false, dark, () => BluetoothList.Answer(null), 30));
            box.Children.Add(buttons);
        }
        return Ui.Card(box);
    }

    // ---------- сон и крышка ----------

    public static Pane Sleep(bool dark, Action? back = null)
    {
        var root = new StackPanel { Spacing = 10 };
        bool mains = PowerPlan.OnMains, battery = PowerPlan.HasBattery;
        string shape = "";

        void Update()
        {
            string now = mains + "/" + Caffeine.Describe() + "/" + string.Join(",", Enum.GetValues<PowerPlan.What>().Select(w => PowerPlan.Get(w, mains)));
            if (now == shape) return;
            shape = now;
            Ui.Dark = dark;
            root.Children.Clear();
            root.Children.Add(Header("\uE708", L.T("Сон и крышка"), Caffeine.Active ? L.T("«Не засыпать» включено, ") + Caffeine.Describe() : "", back));
            if (battery) root.Children.Add(Ui.Seg(new[] { (L.T("От сети"), true), (L.T("От батареи"), false) }, mains, dark, v => { mains = v; Update(); }, stretch: true, height: 30));

            void Block(string glyph, string title, FrameworkElement control)
            {
                var name = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                name.Children.Add(Ui.Icon(glyph, 14));
                name.Children.Add(Ui.Text(title, 13));
                var box = new StackPanel { Spacing = 6 };
                box.Children.Add(name);
                box.Children.Add(control);
                root.Children.Add(box);
            }
            FrameworkElement Times(PowerPlan.What what, int[] usual)
            {
                int current = PowerPlan.Get(what, mains);
                // Своё значение Windows тоже показываем, даже если его нет среди обычных.
                IEnumerable<int> all = current > 0 && !usual.Contains(current) ? usual.Append(current).OrderBy(v => v == 0 ? int.MaxValue : v) : usual;
                return Ui.Seg(all.Select(v => (v == 0 ? L.T("никогда") : v % 60 == 0 ? v / 60 + L.T(" ч") : v.ToString(), v)).ToArray(), current, dark, v => { PowerPlan.Set(what, mains, v); Update(); }, stretch: true);
            }
            Block("\uE7F4", L.T("Гасить экран через, мин"), Times(PowerPlan.What.Screen, new[] { 2, 5, 10, 15, 30, 60, 0 }));
            Block("\uE708", L.T("Засыпать через, мин"), Times(PowerPlan.What.Sleep, new[] { 5, 15, 30, 60, 120, 0 }));
            if (battery || PowerPlan.Get(PowerPlan.What.Lid, mains) > 0)
                Block("\uE7F8", L.T("Когда закрыта крышка"), Ui.Seg(new[] { 0, 1, 2, 3 }.Select(v => (PowerPlan.LidText(v), v)).ToArray(), PowerPlan.Get(PowerPlan.What.Lid, mains), dark, v => { PowerPlan.Set(PowerPlan.What.Lid, mains, v); Update(); }, stretch: true));
            root.Children.Add(Links(dark, (L.T("Все параметры питания"), "ms-settings:powersleep")));
        }
        return new Pane(root, Update);
    }

    // ---------- остальное ----------

    public static Pane Awake(bool dark)
    {
        var root = new Grid();
        string shape = "";
        void Update()
        {
            string now = Caffeine.Choice + "/" + Caffeine.Describe() + "/" + App.Settings.SaverOn;
            if (now == shape) return;
            shape = now;
            root.Children.Clear();
            StackPanel content = CaffeinePopup.Content(dark, () => { shape = ""; Update(); });
            content.Padding = new Thickness(0);
            root.Children.Add(content);
        }
        return new Pane(root, Update);
    }

    public static Pane WeatherOf(bool dark, WeatherPoint? point) { var page = new WeatherPage(dark, point ?? Weather.Main); return new Pane(page.Root, page.Update); }
    public static Pane Network(bool dark) { var page = new NetworkPage(dark); return new Pane(page.Root, () => { SystemInfo.UpdateNetwork(); page.Update(); }); }
    public static Pane System(bool dark) { var page = new SystemPage(dark); return new Pane(page.Root, page.Update); }
    public static Pane Music(bool dark) { var page = new MusicPage(dark); return new Pane(page.Root, () => { _ = Media.UpdateAsync(); page.Update(); }); }

    public static Pane Calendar(bool dark)
    {
        Ui.Dark = dark;
        var view = new CalendarView { Language = L.English ? "en-GB" : "uk-UA", SelectionMode = CalendarViewSelectionMode.None, IsTodayHighlighted = true, Background = Ui.Clear, BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch, Height = 372 };
        return new Pane(view, () => { });
    }
}

/// <summary>
/// Всё, что есть в верхней полосе, — словами в быстром поиске. Слово или его начало даёт строки с действиями,
/// а справа открывается та же панель, что и в полосе.
/// </summary>
internal static class BarCommands
{
    public static readonly (string id, string words)[] Names =
    {
        ("weather", "weather погода"), ("wifi", "wifi вайфай"), ("bluetooth", "bluetooth bt блютус блютуз"),
        ("network", "vpn network net мережа сеть впн"), ("system", "system sys cpu ram gpu система процесор процессор"),
        ("music", "music player музика музыка плеєр плеер"), ("volume", "volume vol sound mute гучність громкость звук"),
        ("light", "brightness br яскравість яркость"), ("awake", "caffeine caf coffee awake кофеїн кофеин кава кофе"),
        ("sleep", "sleep battery сон живлення питание батарея екран экран screen"), ("lid", "lid кришка крышка"),
        ("quiet", "dnd notifications сповіщення уведомления"), ("calendar", "calendar clock календар календарь"),
        ("language", "language layout lang мова язык розкладка раскладка"), ("tray", "tray трей"),
        ("shell", "space.desk spacedesk оболонка оболочка"), ("update", "update оновлення обновление"), ("clipboard", "clip clipboard буфер history"), ("shelf", "shelf полка полиця"), ("profile", "profile профіль профиль"),
    };

    private static SearchResult Row(string glyph, string name, string detail, Action open, string key = "", Func<bool, Pane>? pane = null) =>
        new() { Glyph = glyph, Name = name, Detail = detail, Open = open, PaneKey = key, Pane = pane };

    public static List<SearchResult> Rows(string text, CancellationToken cancel)
    {
        var rows = new List<SearchResult>();
        string line = text.Trim().ToLowerInvariant();
        foreach (var (from, to) in new[] { ("wi-fi", "wifi"), ("wi fi", "wifi"), ("вай-фай", "вайфай"), ("вай фай", "вайфай") }) if (line.StartsWith(from)) line = to + line.Substring(from.Length);
        if (line.Length == 0) return rows;
        int space = line.IndexOf(' ');
        string word = space < 0 ? line : line.Substring(0, space), rest = space < 0 ? "" : line.Substring(space + 1).Trim();
        string id = "";
        // Свои названия человека важнее встроенных и совпадают только целиком: так можно назначить и одну букву.
        foreach (var (name, words) in App.Settings.CommandNames)
            if (words.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries).Contains(word)) { id = name; break; }
        if (id.Length == 0 && word == "w") id = "weather";
        if (id.Length == 0)
            foreach (var (name, words) in Names)
                foreach (string w in words.Split(' '))
                    if (w == word || (rest.Length == 0 && word.Length >= 3 && w.StartsWith(word) && !(w == "calendar" && word.Length < 5))) { id = name; goto found; }
        found:
        if (id.Length == 0) return rows;
        if (rest.Length > 0 && id is "network" or "system" or "music" or "calendar" or "language" or "tray" or "shell" or "update" or "clipboard" or "shelf" or "profile" or "quiet") return rows; // это уже другой запрос, например «net use»
        int? number = int.TryParse(rest.TrimEnd('%', ' '), out int parsed) ? parsed : null;

        switch (id)
        {
            case "weather": Cities(rows, rest, cancel); break;
            case "wifi":
            {
                _ = Wireless.LoadAsync();
                Func<bool, Pane> pane = d => Panes.Wifi(d);
                bool on = Wireless.WifiOn == true;
                rows.Add(Row("\uE701", "Wi-Fi", NetState.Ssid.Length > 0 ? NetState.Ssid : on ? L.T("нет подключения") : L.T("выключен"), () => App.TopBar?.OpenQuick("wifi"), id, pane));
                if (Wireless.WifiOn != null) rows.Add(Row("\uE7E8", on ? L.T("Выключить Wi-Fi") : L.T("Включить Wi-Fi"), L.T("Команда"), () => _ = Wireless.SetAsync(true, !on), id, pane));
                foreach (WifiNet net in Wireless.Networks.Where(n => n.Ssid != Wireless.Ssid && n.Ssid.Contains(rest, StringComparison.OrdinalIgnoreCase)).Take(5))
                    rows.Add(Row("\uE701", net.Ssid, L.T("Подключить"), async () =>
                    {
                        string result = await Wireless.ConnectAsync(net.Ssid);
                        if (result == "password") App.TopBar?.OpenQuick("wifi", net.Ssid);
                        else Osd.Note(net.Ssid, result.Length == 0 ? L.T("подключено") : result);
                    }, id, pane));
                break;
            }
            case "bluetooth":
            {
                _ = Wireless.LoadAsync();
                _ = BluetoothList.LoadAsync();
                Func<bool, Pane> pane = d => Panes.Bluetooth(d);
                bool on = Wireless.BluetoothOn == true;
                rows.Add(Row("\uE702", "Bluetooth", on ? L.T("включён") : L.T("выключен"), () => App.TopBar?.OpenQuick("bluetooth"), id, pane));
                if (Wireless.BluetoothOn != null) rows.Add(Row("\uE7E8", on ? L.T("Выключить Bluetooth") : L.T("Включить Bluetooth"), L.T("Команда"), () => _ = Wireless.SetAsync(false, !on), id, pane));
                foreach (BtItem item in BluetoothList.Paired.Where(p => p.Audio && p.Name.Contains(rest, StringComparison.OrdinalIgnoreCase)).Take(5))
                    rows.Add(Row("\uE7F6", item.Name, item.Connected ? L.T("Отключить") : L.T("Подключить"), async () =>
                    {
                        await BluetoothList.SwitchAsync(item);
                        Osd.Note(item.Name, BluetoothList.Problem.Length > 0 ? L.T("не отвечает") : L.T("выполнено"));
                    }, id, pane));
                break;
            }
            case "network":
                _ = Vpn.RefreshAsync();
                rows.Add(Row("\uE774", L.T("Сеть") + ", VPN", NetState.Text, () => Island(1), id, Panes.Network));
                foreach (VpnItem item in Vpn.Items.Where(v => v.CanSwitch))
                    rows.Add(Row("\uE705", (item.On ? L.T("Отключить") : L.T("Подключить")) + " " + item.Name, "VPN", () => _ = Vpn.SwitchAsync(item), id, Panes.Network));
                break;
            case "system": rows.Add(Row("\uE950", L.T("Система"), L.T("ЦП, память, видео, температура"), () => Island(0), id, Panes.System)); break;
            case "music":
                rows.Add(Row("\uE8D6", Media.Title.Length > 0 ? Media.Text : L.T("Музыка"), L.T("Воспроизведение или пауза"), () => _ = Media.ToggleAsync(), id, Panes.Music));
                rows.Add(Row("\uE893", L.T("Следующий"), L.T("Музыка"), () => _ = Media.SkipAsync(true), id, Panes.Music));
                rows.Add(Row("\uE892", L.T("Предыдущий"), L.T("Музыка"), () => _ = Media.SkipAsync(false), id, Panes.Music));
                break;
            case "volume":
                if (number is int volume) rows.Add(Row("\uE767", L.T("Громкость ") + Math.Clamp(volume, 0, 100) + " %", L.T("Команда"), () => { Audio.Muted = false; Audio.Volume = volume; }, id, Panes.Music));
                rows.Add(Row("\uE74F", L.T("Включить или выключить звук"), L.T("Команда"), () => Audio.Muted = !Audio.Muted, id, Panes.Music));
                if (number == null) rows.Add(Row("\uEA8F", L.T("Звуки уведомлений и системы"), L.T("Параметры Space.desk"), () => App.SettingsPopup.OpenAt(6)));
                if (number == null) foreach (int v in new[] { 25, 50, 75 }) rows.Add(Row("\uE767", L.T("Громкость ") + v + " %", L.T("или число: vol 40"), () => { Audio.Muted = false; Audio.Volume = v; }, id, Panes.Music));
                break;
            case "light":
                foreach (int v in number is int light ? new[] { Math.Clamp(light, 0, 100) } : new[] { 25, 50, 75, 100 })
                    rows.Add(Row("\uE706", L.T("Яркость ") + v + " %", number == null ? L.T("или число: br 60") : L.T("Команда"), () => _ = Task.Run(() => Brightness.Set(v))));
                break;
            case "awake":
            {
                void Add(string name, int minutes) => rows.Add(Row("\uEC32", L.T("Не засыпать: ") + name, Caffeine.Choice == minutes ? L.T("включено") : L.T("Команда"), () =>
                {
                    Caffeine.Set(minutes, App.Settings.CaffeineDisplay);
                    Osd.Note(L.T("Не засыпать"), Caffeine.Describe());
                }, id, Panes.Awake));
                if (number is int own && own > 0) Add(PowerPlan.Time(Math.Min(own, 24 * 60)), Math.Min(own, 24 * 60));
                else
                {
                    if (Caffeine.Active) Add(L.T("выключить"), 0);
                    foreach (int m in new[] { 120, 30, 60, 240 }) Add(PowerPlan.Time(m), m);
                    Add(L.T("без срока"), -1);
                }
                break;
            }
            case "sleep":
            {
                Func<bool, Pane> pane = d => Panes.Sleep(d);
                bool screen = word is "екран" or "экран" or "screen";
                PowerPlan.What what = screen ? PowerPlan.What.Screen : PowerPlan.What.Sleep;
                string label = screen ? L.T("Гасить экран через ") : L.T("Засыпать через ");
                if (number is int minutes && minutes >= 0)
                {
                    void Both(bool ac, bool dc) { bool ok = (!ac || PowerPlan.Set(what, true, minutes)) & (!dc || PowerPlan.Set(what, false, minutes)); Osd.Note(L.T("Сон и крышка"), ok ? L.T("выполнено") : L.T("не удалось")); }
                    rows.Add(Row("\uE708", minutes == 0 ? label + "∞" : label + PowerPlan.Time(minutes), L.T("от сети и от батареи"), () => Both(true, true), id, pane));
                    rows.Add(Row("\uE83E", minutes == 0 ? label + "∞" : label + PowerPlan.Time(minutes), L.T("только от сети"), () => Both(true, false), id, pane));
                    rows.Add(Row("\uE83F", minutes == 0 ? label + "∞" : label + PowerPlan.Time(minutes), L.T("только от батареи"), () => Both(false, true), id, pane));
                }
                else rows.Add(Row("\uE708", L.T("Сон и крышка"), L.T("или число минут: сон 30, экран 10"), () => App.TopBar?.OpenQuick("sleep"), id, pane));
                break;
            }
            case "lid":
            {
                Func<bool, Pane> pane = d => Panes.Sleep(d);
                bool mains = PowerPlan.OnMains;
                rows.Add(Row("\uE7F8", L.T("Сон и крышка"), L.T("сейчас: ") + PowerPlan.LidText(PowerPlan.Get(PowerPlan.What.Lid, mains)), () => App.TopBar?.OpenQuick("sleep"), id, pane));
                foreach (int v in new[] { 0, 1, 2, 3 })
                    rows.Add(Row("\uE7F8", L.T("Закрыта крышка: ") + PowerPlan.LidText(v), L.T("от сети и от батареи"), () =>
                    {
                        bool ok = PowerPlan.Set(PowerPlan.What.Lid, true, v) & PowerPlan.Set(PowerPlan.What.Lid, false, v);
                        Osd.Note(L.T("Когда закрыта крышка"), ok ? PowerPlan.LidText(v) : L.T("не удалось"));
                    }, id, pane));
                break;
            }
            case "quiet":
                rows.Add(Row("\uE708", L.T("Не беспокоить: 1 час"), ToastMode.Describe(), () => ToastMode.Set("dnd", 60)));
                rows.Add(Row("\uE708", L.T("Не беспокоить: без срока"), L.T("Команда"), () => ToastMode.Set("dnd")));
                rows.Add(Row("\uEA8F", L.T("Показывать уведомления"), L.T("Команда"), () => ToastMode.Set("on")));
                rows.Add(Row("\uE74F", L.T("Отключить уведомления"), L.T("Команда"), () => ToastMode.Set("off")));
                break;
            case "calendar": rows.Add(Row("\uE787", L.T("Календарь"), DateTime.Now.ToString("D", CultureInfo.CurrentCulture), () => App.TopBar?.DebugOpen("clock"), id, Panes.Calendar)); break;
            case "language":
                foreach (IntPtr layout in LanguagePopup.Layouts()) rows.Add(Row("\uE765", LanguagePopup.NameOf(layout, true), L.T("Язык ввода"), () => LanguagePopup.Switch(layout)));
                break;
            case "tray": rows.Add(Row("\uE70D", L.T("Скрытые значки"), L.T("Команда"), () => App.TopBar?.DebugOpen("tray"))); break;
            case "clipboard": rows.Add(Row("\uE8C8", L.T("История буфера обмена"), L.T("Команда"), () => Island(4))); break;
            case "shelf": rows.Add(Row("\uE7B8", L.T("Полка для файлов"), L.T("Команда"), () => Island(5))); break;
            case "update": rows.Add(Row("\uE895", L.T("Проверить обновления"), "Space.desk " + App.VersionText, () => _ = Updater.CheckAsync(true))); break;
            case "shell": rows.Add(Row("\uE713", L.T("Параметры Space.desk"), L.T("Команда"), () => App.TopBar?.DebugOpen("settings"))); break;
            case "profile": rows.Add(Row("\uE77B", L.T("Профиль и параметры оболочки"), L.T("Команда"), () => App.TopBar?.DebugOpen("user"))); break;
        }
        return rows;
    }

    private static void Island(int mode)
    {
        App.TopBar?.SetIslandMode(mode);
        App.TopBar?.DebugOpen("ai");
    }

    private static void Cities(List<SearchResult> rows, string name, CancellationToken cancel)
    {
        if (name.Length < 2)
        {
            _ = Weather.UpdateAsync();
            foreach (WeatherPoint saved in Weather.Places.ToList()) _ = Weather.LoadAsync(saved);
            for (int i = 0; i <= Weather.Places.Count; i++)
            {
                int index = i;
                WeatherPoint? point = i == 0 ? Weather.Main : Weather.Places[i - 1];
                if (point == null) { rows.Add(Row("\uE9CA", L.T("Погода"), Weather.Problem, () => { })); continue; }
                rows.Add(Row("\uE9CA", point.Name, Weather.Brief(point), () => Weather.Show(index), Weather.KeyOf(point), d => Panes.WeatherOf(d, point)));
            }
            return;
        }
        // Ждём, пока допишут название: лишние запросы не нужны.
        if (cancel.WaitHandle.WaitOne(280)) return;
        List<WeatherPoint> found;
        try { found = Weather.SearchAsync(name).GetAwaiter().GetResult(); }
        catch { rows.Add(Row("\uE9CA", L.T("Погода"), L.T("нет связи"), () => { })); return; }
        foreach (WeatherPoint point in found)
            rows.Add(Row("\uE9CA", point.Name, point.Detail, () => Weather.Add(point), Weather.KeyOf(point), d => Panes.WeatherOf(d, point)));
        if (found.Count == 0) rows.Add(Row("\uE9CA", L.T("Погода"), L.T("город не найден"), () => { }));
    }
}
