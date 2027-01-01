using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>Имя и фотография пользователя Windows.</summary>
internal static class Profile
{
    public static string Name { get; private set; } = Environment.UserName;
    public static ImageSource? Picture { get; private set; }
    public static event Action? Changed;

    public static async Task LoadAsync()
    {
        try
        {
            var users = await User.FindAllAsync();
            User? user = users.FirstOrDefault();
            if (user != null)
            {
                if (await user.GetPropertyAsync(KnownUserProperties.DisplayName) is string display && display.Length > 0) Name = display;
                var reference = await user.GetPictureAsync(UserPictureSize.Size208x208);
                if (reference != null)
                {
                    using var stream = await reference.OpenReadAsync();
                    var bitmap = new BitmapImage();
                    await bitmap.SetSourceAsync(stream);
                    Picture = bitmap;
                }
            }
        }
        catch (Exception ex) { Log.Write("Профиль: " + ex.Message); }

        if (Picture == null)
        {
            try
            {
                string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? "";
                string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "..", "Users", "Public", "AccountPictures", sid);
                dir = System.IO.Path.GetFullPath(dir);
                if (sid.Length > 0 && Directory.Exists(dir))
                {
                    string? file = Directory.GetFiles(dir, "*.*").Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault();
                    if (file != null) Picture = new BitmapImage(new Uri(file));
                }
            }
            catch (Exception ex) { Log.Write("Профиль, файл фотографии: " + ex.Message); }
        }
        Log.Write("Профиль: имя «" + Name + "», фотография " + (Picture != null ? "есть" : "не найдена"));
        Changed?.Invoke();
    }

    public static FrameworkElement Avatar(double size, bool dark)
    {
        if (Picture != null)
            return new Ellipse { Width = size, Height = size, Fill = new ImageBrush { ImageSource = Picture, Stretch = Stretch.UniformToFill } };
        var grid = new Grid { Width = size, Height = size };
        grid.Children.Add(new Ellipse { Fill = Ui.Ink(dark) });
        grid.Children.Add(new TextBlock
        {
            Text = Name.Length > 0 ? Name.Substring(0, 1).ToUpper() : "?",
            FontSize = size * 0.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Ui.Paper(dark),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return grid;
    }
}

/// <summary>Панель профиля: открывается по нажатию на фотографию в верхней полосе.</summary>
internal sealed class UserPopup : GlassPopup
{
    public void Toggle(RECT anchor, bool dark)
    {
        if (!BeginToggle(dark)) return;
        var panel = new StackPanel { Spacing = 10, Padding = new Thickness(14) };

        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(4, 2, 4, 2) };
        head.Children.Add(Profile.Avatar(48, dark));
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(Ui.Text(Profile.Name, 16, true));
        names.Children.Add(Ui.Text(L.T("Учётная запись Windows"), 13, false, 0.65));
        head.Children.Add(names);
        panel.Children.Add(head);

        var phone = new StackPanel { Spacing = 8 };
        phone.Children.Add(Ui.Row("\uE8EA", L.T("Связь с телефоном"), L.T("открыть"), () => { HidePopup(); Launcher.Open("ms-phone:"); }));
        panel.Children.Add(Ui.Card(phone));

        var rows = new StackPanel();
        rows.Children.Add(Ui.Row("\uEC32", L.T("Не засыпать"), Caffeine.Describe(), () => { HidePopup(); App.CaffeinePopup.Toggle(anchor, dark); }));
        rows.Children.Add(Ui.Row("\uE713", L.T("Параметры оболочки"), "", () => { HidePopup(); App.SettingsPopup.Toggle(anchor, dark); }));
        panel.Children.Add(rows);
        panel.Children.Add(Ui.Divider());

        // Сеанс и питание: отдельные значки. Всё, кроме блокировки, выполняется со второго нажатия.
        var power = new Grid { ColumnSpacing = 4 };
        void Add(string glyph, string title, Action action, bool confirm)
        {
            int column = power.ColumnDefinitions.Count;
            power.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bool armed = false;
            Button? button = null;
            button = Ui.Flat(Ui.Icon(glyph, 17), () =>
            {
                if (confirm && !armed)
                {
                    armed = true;
                    button!.Background = Ui.Ink(dark);
                    button.Foreground = Ui.Paper(dark);
                    ToolTipService.SetToolTip(button, L.T("Нажмите ещё раз: ") + title);
                    return;
                }
                HidePopup();
                action();
            }, 14, 0, 0);
            button.Height = 44;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Background = Ui.Press;
            ToolTipService.SetToolTip(button, title);
            Grid.SetColumn(button, column);
            power.Children.Add(button);
        }
        Add("\uE72E", L.T("Заблокировать"), () => LockWorkStation(), false);
        Add("\uF3B1", L.T("Выйти из системы"), () => Launcher.Open("shutdown.exe", "/l"), true);
        Add("\uE708", L.T("Сон"), () => Launcher.Open("rundll32.exe", "powrprof.dll,SetSuspendState 0,1,0"), true);
        Add("\uE72C", L.T("Перезагрузка"), () => Launcher.Open("shutdown.exe", "/r /t 0"), true);
        Add("\uE7E8", L.T("Выключение"), () => Launcher.Open("shutdown.exe", "/s /t 0"), true);
        Add("\uE711", L.T("Закрыть оболочку"), App.Quit, true);
        panel.Children.Add(power);

        Present(panel, 320, 400, (w, h) => Below(anchor, w, h), dark);
    }
}

/// <summary>«Не засыпать».</summary>
internal sealed class CaffeinePopup : GlassPopup
{
    private RECT _anchor;

    public void Toggle(RECT anchor, bool dark)
    {
        if (!BeginToggle(dark)) return;
        _anchor = anchor;
        Build(dark);
    }

    private void Build(bool dark) => Present(Content(dark, () => Build(dark)), 310, 280, (w, h) => Below(_anchor, w, h, alignRight: true), dark);

    /// <summary>Содержимое: то же самое показывает быстрый поиск.</summary>
    internal static StackPanel Content(bool dark, Action rebuild)
    {
        Ui.Dark = dark;
        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(14) };
        var head = new Grid { ColumnSpacing = 10 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(Ui.Icon("\uEC32", 18));
        TextBlock title = Ui.Text(L.T("Не засыпать"), 16, true);
        Grid.SetColumn(title, 1);
        head.Children.Add(title);
        TextBlock state = Ui.Text(Caffeine.Describe(), 13, false, 0.65);
        Grid.SetColumn(state, 2);
        head.Children.Add(state);
        panel.Children.Add(head);

        (string label, int minutes)[] options = { (L.T("Выкл."), 0), (L.T("30 мин"), 30), (L.T("1 час"), 60), (L.T("2 часа"), 120), (L.T("4 часа"), 240), (L.T("Без срока"), -1) };
        var grid = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
        for (int i = 0; i < 3; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition());
        for (int i = 0; i < options.Length; i++)
        {
            int minutes = options[i].minutes;
            Button pill = Ui.Pill(options[i].label, Caffeine.Choice == minutes, dark, () =>
            {
                Caffeine.Set(minutes, App.Settings.CaffeineDisplay);
                rebuild();
            });
            pill.HorizontalAlignment = HorizontalAlignment.Stretch;
            pill.Padding = new Thickness(4, 0, 4, 0);
            Grid.SetColumn(pill, i % 3);
            Grid.SetRow(pill, i / 3);
            grid.Children.Add(pill);
        }
        panel.Children.Add(grid);

        var display = new CheckBox { Content = L.T("Экран тоже не гасить"), IsChecked = App.Settings.CaffeineDisplay };
        display.Click += (_, _) =>
        {
            App.Settings.CaffeineDisplay = display.IsChecked == true;
            App.Settings.Save();
            Caffeine.Reapply(App.Settings.CaffeineDisplay);
        };
        panel.Children.Add(display);
        TextBlock note = Ui.Text(L.T("Схема питания Windows не меняется. Когда срок истечёт, всё вернётся само."), 13, false, 0.65);
        note.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(note);

        // Та же настройка, что на вкладке «Заставка»: здесь её удобно переключить на ходу. Менять можно всегда, действует — пока включена заставка.
        panel.Children.Add(Ui.Divider());
        var lockText = Ui.Text(L.T("Блокировать компьютер после заставки"), 14);
        lockText.TextWrapping = TextWrapping.Wrap;
        var saverLock = new CheckBox { Content = lockText, IsChecked = App.Settings.SaverLock };
        saverLock.Click += (_, _) =>
        {
            App.Settings.SaverLock = saverLock.IsChecked == true;
            App.Settings.Save();
        };
        panel.Children.Add(saverLock);
        if (!App.Settings.SaverOn)
        {
            TextBlock off = Ui.Text(L.T("Сейчас заставка выключена, поэтому оболочка компьютер не блокирует."), 13, false, 0.65);
            off.TextWrapping = TextWrapping.Wrap;
            panel.Children.Add(off);
        }

        return panel;
    }
}

/// <summary>Параметры оболочки.</summary>
internal sealed class SettingsPopup : GlassPopup
{
    private RECT _anchor;
    private int _tab, _help;
    private bool _keyWait;
    private string _soundProblem = "";

    /// <summary>После окна выбора файла: оно закрывает параметры, поэтому открываем их снова на том же разделе.</summary>
    private void ShowSounds(string problem)
    {
        _soundProblem = problem;
        OpenAt(6);
    }

    public void OpenAt(int tab)
    {
        _tab = tab;
        if (IsOpen) Build(); else App.TopBar?.DebugOpen("settings");
    }

    protected override void OnHidden() { _soundProblem = ""; _keyWait = false; Hotkey.Capture(null); }

    public void Toggle(RECT anchor, bool dark)
    {
        if (!BeginToggle(dark)) return;
        _anchor = anchor;
        Build();
    }

    private void Change(Action change)
    {
        change();
        App.ApplySettings();
        Build();
    }

    // Значки параметров: по ним строку находят быстрее, чем по тексту.
    private static readonly Dictionary<string, string> Glyphs = new()
    {
        ["Жидкое стекло"] = "\uE81E", ["Прозрачность"] = "\uEB42", ["Размер текста"] = "\uE8D2", ["Значки трея"] = "\uE70D", ["Значки дока"] = "\uE71D",
        ["Значок программы"] = "\uE790", ["Заметки"] = "\uE70B", ["Верхняя полоса"] = "\uE8A1", ["Док и «Пуск»"] = "\uE771", ["Поиск и уведомления"] = "\uE721", ["Размер дока"] = "\uE740", ["Обои по времени суток"] = "\uE91B",
        ["Днём"] = "\uE706", ["Ночью"] = "\uE708", ["Смена"] = "\uE823", ["Кнопки слева"] = "\uE8FD", ["Высота"] = "\uE740", ["Заряд"] = "\uE83F",
        ["Кнопка «Не засыпать»"] = "\uEC32", ["Город для погоды"] = "\uE707", ["Часы"] = "\uE823", ["Формат даты и времени"] = "\uE787", ["Док"] = "\uE75B",
        ["Док всегда поверх окон"] = "\uE718", ["Док на мониторах"] = "\uE7F4", ["Плитки окон"] = "\uF0E2", ["Просвет между окнами"] = "\uE799",
        ["Показывать заставку"] = "\uE7F4", ["Папка с фотографиями"] = "\uE8B7", ["Включать через"] = "\uE916", ["Движение"] = "\uE7C2", ["Одна фотография"] = "\uE8B9",
        ["Переход"] = "\uE8AB", ["Блокировать компьютер после заставки"] = "\uE72E", ["Проверка"] = "\uE768", ["Файловый менеджер"] = "\uE8B7",
        ["Клавиша Win открывает «Пуск» оболочки"] = "\uE765", ["Поиск на мониторе с курсором"] = "\uE7F4", ["Английская раскладка в поиске"] = "\uE8C1", ["Предпросмотр файлов в поиске"] = "\uE8FF",
        ["Уведомления в стиле оболочки"] = "\uEA8F", ["Где показывать уведомления"] = "\uE8A0", ["Win + V — буфер оболочки"] = "\uE8C8", ["Рамка выделения в цвет оболочки"] = "\uEF20", ["Где открывать буфер"] = "\uE8B0", ["Уведомления в Windows"] = "\uE7E7", ["В Windows они выключены"] = "\uE7E7", ["Свой переключатель окон Alt+Tab"] = "\uE7C4",
        ["Прятать системный индикатор громкости"] = "\uE767", ["Свой список значков трея"] = "\uE70D", ["Скрывать панель задач Windows"] = "\uE75B", ["Запускать вместе с Windows"] = "\uE7E8", ["Сообщать об обновлениях"] = "\uE895",
    };

    private static UIElement Name(string title, string? hint)
    {
        string glyph = title.StartsWith("Мова") ? "\uE774" : Glyphs.FirstOrDefault(g => L.T(g.Key) == title).Value ?? "\uE713";
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        FontIcon icon = Ui.Icon(glyph, 15);
        icon.Width = 18;
        icon.Opacity = 0.8;
        row.Children.Add(icon);
        row.Children.Add(Ui.Text(title, 13.5));
        if (hint != null)
        {
            // Пояснение не занимает место: оно появляется, если навести на значок.
            var info = new Border { Background = Ui.Clear, Padding = new Thickness(2), Child = new FontIcon { Glyph = "\uE946", FontSize = 12, Opacity = 0.5 } };
            ToolTipService.SetToolTip(info, hint);
            row.Children.Add(info);
        }
        return row;
    }

    /// <summary>Строка параметра: значок и название слева, управление справа.</summary>
    private static Grid Row(string title, FrameworkElement control, string? hint = null)
    {
        var grid = new Grid { ColumnSpacing = 12, MinHeight = 42 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(Name(title, hint));
        control.VerticalAlignment = VerticalAlignment.Center;
        control.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }

    /// <summary>Строка, где управление занимает всю ширину под названием.</summary>
    private static StackPanel Wide(string title, FrameworkElement control, string? hint = null)
    {
        var panel = new StackPanel { Spacing = 7, Padding = new Thickness(0, 9, 0, 9) };
        panel.Children.Add(Name(title, hint));
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        panel.Children.Add(control);
        return panel;
    }

    private ToggleSwitch Switch(bool on, Action<bool> set)
    {
        var toggle = new ToggleSwitch { IsOn = on, OnContent = null, OffContent = null, MinWidth = 0, Margin = new Thickness(0, 0, -8, 0) };
        toggle.Toggled += (_, _) => { if (toggle.IsOn != on) set(toggle.IsOn); };
        return toggle;
    }

    private static Border Group(params UIElement?[] all)
    {
        UIElement[] rows = all.Where(r => r != null).ToArray()!;
        var stack = new StackPanel();
        for (int i = 0; i < rows.Length; i++)
        {
            if (i > 0) stack.Children.Add(new Rectangle { Height = 1, Fill = Ui.Line, Opacity = 0.6 });
            stack.Children.Add(rows[i]);
        }
        return new Border { Background = Ui.Press, CornerRadius = new CornerRadius(14), Padding = new Thickness(14, 4, 14, 4), Child = stack };
    }

    private const string Home = "https://github.com/soobshoob/Space.desk";

    /// <summary>«О программе»: значок, версия, лицензия.</summary>
    private Border About(bool dark)
    {
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Margin = new Thickness(0, 10, 0, 6) };
        head.Children.Add(AppIcon.View(44, dark));
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(Ui.Text("Space.desk " + App.VersionText, 15, true));
        names.Children.Add(Ui.Text(L.T("автор — soobshoob, 2026; разработкой занимается ИИ"), 12.5, false, 0.65));
        head.Children.Add(names);
        Button check = Ui.Pill(L.T("Проверить обновления"), false, dark, () => { HidePopup(); _ = Updater.CheckAsync(true); }, 30);
        check.Margin = new Thickness(6, 0, 0, 0);
        head.Children.Add(check);
        TextBlock terms = Ui.Text(L.T("Исходный код открыт для просмотра и изменения. Пользоваться и переделывать можно свободно, продавать нельзя."), 12.5, false, 0.75);
        terms.TextWrapping = TextWrapping.Wrap;
        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 8, 0, 10) };
        links.Children.Add(Ui.Pill(L.T("Лицензия"), false, dark, () => { HidePopup(); Launcher.Open(Home + "/blob/main/" + (L.English ? "LICENSE.md" : "LICENSE.uk.md")); }, 30));
        links.Children.Add(Ui.Pill(L.T("Сторонние части"), false, dark, () => { HidePopup(); Launcher.Open(System.IO.Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-LICENSES.txt")); }, 30));
        links.Children.Add(Ui.Pill(L.T("Исходный код"), false, dark, () => { HidePopup(); Launcher.Open(Home); }, 30));
        var box = new StackPanel();
        box.Children.Add(head);
        box.Children.Add(terms);
        box.Children.Add(links);
        return Group(box);
    }

    private void Build()
    {
        Settings s = App.Settings;
        bool dark = App.TopBar?.IsDark ?? false;
        Ui.Dark = dark;
        (string, string)[] themes = { (L.T("Контраст"), "auto"), (L.T("Как фон"), "match"), (L.T("Светлая"), "light"), (L.T("Тёмная"), "dark") };

        // Слева разделы со значками, справа — выбранный раздел.
        (string glyph, string title, int tab)[] sections =
        {
            ("\uE790", L.T("Вид"), 0), ("\uE8A1", L.T("Полоса"), 1), ("\uE7C4", L.T("Окна и док"), 2), ("\uE91B", L.T("Заставка"), 4), ("\uE767", L.T("Звуки"), 6), ("\uE770", L.T("Система"), 3), ("\uE897", L.T("Справка"), 5),
        };
        var outer = new Grid { Padding = new Thickness(12, 14, 16, 16), ColumnSpacing = 16 };
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(166 * Ui.Scale) });
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var nav = new StackPanel { Spacing = 3 };
        foreach (var (glyph, title, tab) in sections)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            FontIcon icon = Ui.Icon(glyph, 17);
            icon.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(icon);
            line.Children.Add(Ui.Text(title, 14, tab == _tab));
            Button button = Ui.Flat(line, () => { _tab = tab; Build(); }, 12, 12, 10);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            if (tab == _tab) { button.Background = Ui.Ink(dark); button.Foreground = Ui.Paper(dark); }
            nav.Children.Add(button);
        }
        TextBlock version = Ui.Text(L.T("версия ") + App.VersionText, 11.5, false, 0.45);
        version.Margin = new Thickness(12, 10, 0, 0);
        nav.Children.Add(version);
        outer.Children.Add(nav);

        var panel = new StackPanel { Spacing = 12 };
        Grid.SetColumn(panel, 1);
        outer.Children.Add(panel);
        TextBlock heading = Ui.Text(sections.First(x => x.tab == _tab).title, 18, true);
        heading.Margin = new Thickness(2, 2, 0, 0);
        panel.Children.Add(heading);

        if (_tab == 0)
        {
            var slider = new Slider { Minimum = 0, Maximum = 100, StepFrequency = 5, Value = s.Transparency, Width = 200 };
            slider.ValueChanged += (_, e) => { s.Transparency = (int)e.NewValue; GlassBackdrop.RefreshAll(); };
            slider.PointerCaptureLost += (_, _) => s.Save();
            panel.Children.Add(Group(
                Row(L.T("Жидкое стекло"), Switch(s.LiquidGlass, v => Change(() => s.LiquidGlass = v)), L.T("Панели почти прозрачные, без белой подкраски")),
                Row(L.T("Прозрачность"), slider)));
            panel.Children.Add(Group(
                Row(L.T("Размер текста"), Ui.Seg(new[] { ("90 %", 0.9), ("100 %", 1.0), ("110 %", 1.1), ("125 %", 1.25) }, s.TextScale, dark, v => Change(() => s.TextScale = v))),
                Row(L.T("Значки трея"), Ui.Seg(new[] { ("16", 16), ("20", 20), ("24", 24) }, s.TrayIconSize, dark, v => Change(() => s.TrayIconSize = v))),
                Row(L.T("Значки дока"), Ui.Seg(new[] { ("28", 28), ("32", 32), ("36", 36), ("40", 40) }, s.DockIconSize, dark, v => Change(() => s.DockIconSize = v))),
                Row(L.T("Значок программы"), Ui.Seg(new[] { (L.T("цветной"), "color"), (L.T("чёрно-белый"), "mono") }, s.ProgramIcon, dark, v => Change(() => { s.ProgramIcon = v; AppIcon.Apply(); }))),
                Row(L.T("Заметки"), Ui.Seg(new[] { (L.T("Бумажные"), "paper"), (L.T("Системные"), "system") }, s.NotesStyle, dark, v => Change(() => { s.NotesStyle = v; Notes.Reload(); })))));
            panel.Children.Add(Group(
                Wide(L.T("Верхняя полоса"), Ui.Seg(themes, s.TopTheme, dark, v => Change(() => s.TopTheme = v), stretch: true)),
                Wide(L.T("Док и «Пуск»"), Ui.Seg(themes, s.DockTheme, dark, v => Change(() => s.DockTheme = v), stretch: true)),
                Wide(L.T("Поиск и уведомления"), Ui.Seg(themes, s.CenterTheme, dark, v => Change(() => s.SpotTheme = v), stretch: true), L.T("Каждая часть смотрит на то, что на экране под ней."))));
            string Name(string path) => path.Length == 0 ? L.T("Выбрать…") : System.IO.Path.GetFileName(path);
            Button Pick(string current, Action<string> set)
            {
                TextBlock label = Ui.Text(Name(current), 12.5, false, current.Length == 0 ? 0.7 : 1);
                label.MaxWidth = 220;
                label.TextTrimming = TextTrimming.CharacterEllipsis;
                Button button = Ui.Flat(label, async () =>
                {
                    IntPtr owner = App.TopBar?.Hwnd ?? IntPtr.Zero;
                    string? path = await Wallpaper.PickAsync(owner);
                    if (path == null) return;
                    set(path);
                    s.WallpaperApplied = "";
                    s.Save();
                    Wallpaper.Tick();
                }, 10, 10, 5);
                button.Background = Ui.Press;
                return button;
            }
            var wallRows = new List<UIElement> { Row(L.T("Обои по времени суток"), Switch(s.WallpaperAuto, v => Change(() => { s.WallpaperAuto = v; s.WallpaperApplied = ""; Wallpaper.Tick(); })), s.WallpaperAuto ? Wallpaper.Status : L.T("Дневные и ночные обои меняются сами")) };
            if (s.WallpaperAuto)
            {
                wallRows.Add(Row(L.T("Днём"), Pick(s.WallpaperDay, v => s.WallpaperDay = v)));
                wallRows.Add(Row(L.T("Ночью"), Pick(s.WallpaperNight, v => s.WallpaperNight = v)));
                wallRows.Add(Row(L.T("Смена"), Ui.Seg(new[] { (L.T("По восходу и закату"), true), (L.T("По часам"), false) }, s.WallpaperBySun, dark, v => Change(() => { s.WallpaperBySun = v; s.WallpaperApplied = ""; Wallpaper.Tick(); })),
                    s.WallpaperBySun ? null : L.T("День с ") + s.WallpaperDayStart + L.T(", ночь с ") + s.WallpaperNightStart + L.T(" (меняется в settings.json)")));
            }
            panel.Children.Add(Group(wallRows.ToArray()));
        }
        else if (_tab == 1)
        {
            var formats = new StackPanel { Spacing = 6 };
            (string, string)[] presets =
            {
                (DateTime.Now.ToString("ddd d MMM  HH:mm"), "ddd d MMM  HH:mm"), (DateTime.Now.ToString("HH:mm"), "HH:mm"),
                (DateTime.Now.ToString("dd.MM.yyyy  HH:mm"), "dd.MM.yyyy  HH:mm"), (DateTime.Now.ToString("dddd  HH:mm"), "dddd  HH:mm"),
            };
            formats.Children.Add(Ui.Seg(presets, s.ClockFormat, dark, v => Change(() => s.ClockFormat = v), stretch: true));
            var custom = new TextBox { Text = s.ClockFormat, PlaceholderText = L.T("Свой формат, например dddd, d MMMM  HH:mm"), FontSize = 13 };
            custom.LostFocus += (_, _) => Apply();
            custom.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) Apply(); };
            void Apply()
            {
                string value = custom.Text.Trim();
                if (value.Length == 0 || value == s.ClockFormat) return;
                try { DateTime.Now.ToString(value); } catch { return; }
                Change(() => s.ClockFormat = value);
            }
            formats.Children.Add(custom);

            panel.Children.Add(Group(
                Row(L.T("Кнопки слева"), Ui.Seg(new[] { (L.T("Подписи"), true), (L.T("Значки"), false) }, s.BarLabels, dark, v => Change(() => s.BarLabels = v))),
                Row(L.T("Высота"), Ui.Seg(new[] { (L.T("Обычная"), false), (L.T("Компактная"), true) }, s.Compact, dark, v => Change(() => s.Compact = v))),
                Row(L.T("Заряд"), Ui.Seg(new[] { (L.T("Число в значке"), "inside"), (L.T("Число рядом"), "beside"), (L.T("Значок"), "icon") }, s.BatteryStyle, dark, v => Change(() => s.BatteryStyle = v))),
                Row(L.T("Кнопка «Не засыпать»"), Switch(s.ShowCaffeine, v => Change(() => s.ShowCaffeine = v)))));
            var city = new TextBox { Text = s.WeatherCity, PlaceholderText = L.T("Пусто — определить автоматически"), FontSize = 13, Width = 220 };
            void SaveCity()
            {
                string value = city.Text.Trim();
                if (value == s.WeatherCity) return;
                s.WeatherCity = value;
                s.WeatherResolved = "";
                s.WeatherPlace = "";
                s.WeatherShown = 0;
                s.Save();
                _ = Weather.UpdateAsync(force: true);
            }
            city.LostFocus += (_, _) => SaveCity();
            city.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) SaveCity(); };
            panel.Children.Add(Group(Row(L.T("Город для погоды"), city)));
            panel.Children.Add(Group(
                Row(L.T("Часы"), Ui.Seg(new[] { (L.T("Справа"), "right"), (L.T("В центре"), "center") }, s.ClockPlace, dark, v => Change(() => s.ClockPlace = v))),
                Wide(L.T("Свёрнутое поле показывает"), Ui.Seg(new[] { (L.T("Система"), 0), (L.T("Сеть"), 1), (L.T("Погода"), 3), (L.T("Дата"), 4) }, s.IslandMode is 1 or 3 or 4 ? s.IslandMode : 0, dark, v => { App.TopBar?.SetIslandMode(v); Build(); })),
                Row(L.T("Больше цвета"), Switch(s.Colorful, v => Change(() => s.Colorful = v)), L.T("Цветные акценты в центральном поле: значки, цифры, графики, волна музыки. Хорошо смотрится на чёрном.")),
                Row(L.T("Текст песен"), Switch(s.Lyrics, v => Change(() => s.Lyrics = v)), L.T("Название и исполнитель играющей песни уходят в открытую базу lrclib.net; вход в Spotify не нужен.")),
                Row(L.T("Центральное поле"), Ui.Seg(new[] { (L.T("Капля"), "notch"), (L.T("Пилюля"), "pill") }, s.IslandLook == "pill" ? "pill" : "notch", dark, v => Change(() => s.IslandLook = v)), L.T("Капля — чёрная, от верхнего края экрана; пилюля — в цвет полосы.")),
                Wide(L.T("Формат даты и времени"), formats)));
        }
        else if (_tab == 2)
        {
            TextBlock gapValue = Ui.Text(s.TileGap + " px", 12.5, false, 0.6);
            gapValue.Width = 40;
            gapValue.TextAlignment = TextAlignment.Right;
            gapValue.VerticalAlignment = VerticalAlignment.Center;
            var gap = new Slider { Minimum = 0, Maximum = 24, StepFrequency = 1, Value = s.TileGap, Width = 170 };
            gap.ValueChanged += (_, e) => { s.TileGap = (int)e.NewValue; gapValue.Text = s.TileGap + " px"; if (s.Tiling != "off") Tiler.ArrangeNow(); };
            gap.PointerCaptureLost += (_, _) => s.Save();
            var gapRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            gapRow.Children.Add(gap);
            gapRow.Children.Add(gapValue);

            TextBlock dockGapValue = Ui.Text(s.DockZoom + " %", 12.5, false, 0.6);
            dockGapValue.Width = 46;
            dockGapValue.TextAlignment = TextAlignment.Right;
            dockGapValue.VerticalAlignment = VerticalAlignment.Center;
            var dockGap = new Slider { Minimum = 70, Maximum = 150, StepFrequency = 5, Value = s.DockZoom, Width = 170 };
            dockGap.ValueChanged += (_, e) => { s.DockZoom = (int)e.NewValue; dockGapValue.Text = s.DockZoom + " %"; App.ApplySettings(); };
            dockGap.PointerCaptureLost += (_, _) => s.Save();
            var dockGapRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            dockGapRow.Children.Add(dockGap);
            dockGapRow.Children.Add(dockGapValue);
            panel.Children.Add(Group(
                Wide(L.T("Док"), Ui.Seg(new[] { (L.T("Прятать под окном"), "smart"), (L.T("Всегда прятать"), "always"), (L.T("Оставлять место"), "reserve") }, s.DockMode, dark, v => Change(() => s.DockMode = v), stretch: true)),
                Row(L.T("Размер дока"), dockGapRow),
                Row(L.T("Док всегда поверх окон"), Switch(s.DockMode == "top", v => Change(() => s.DockMode = v ? "top" : "smart"))),
                Wide(L.T("Док на мониторах"), Ui.Seg(new[] { (L.T("Только главный"), "primary"), (L.T("Где курсор"), "cursor"), (L.T("На каждом"), "all") }, s.DockScreens, dark, v => Change(() => s.DockScreens = v), stretch: true))));
            panel.Children.Add(Group(
                Wide(L.T("Плитки окон"), Ui.Seg(new[] { (L.T("Выкл."), "off"), (L.T("Авто"), "auto"), (L.T("Колонки"), "columns"), (L.T("Ряды"), "rows"), (L.T("Главное"), "master"), (L.T("Спираль"), "spiral") },
                    s.Tiling, dark, v => Change(() => { s.Tiling = v; Tiler.ArrangeNow(); }), stretch: true)),
                Row(L.T("Просвет между окнами"), gapRow)));
        }
        else if (_tab == 5)
        {
            // Справка: коротко обо всех командах и возможностях.
            var helpList = new StackPanel { Spacing = 10 };
            helpList.Children.Add(About(dark));
            (string, string, (string, string)[])[] helpSections =
            {
                ("\uE8A1", L.T("Полоса из поиска"), new[]
                {
                    ("w, w berlin", L.T("погода: свои города или любой другой")),
                    ("wifi, bt", L.T("сети и устройства, подключение прямо в поиске")),
                    ("caf, caf 45", L.T("не засыпать: выбор срока или число минут")),
                    (L.T("сон 30, экран 10"), L.T("через сколько минут засыпать и гасить экран")),
                    (L.T("lid"), L.T("что делать, когда закрыта крышка")),
                    ("vol 40, br 60, mute", L.T("громкость, яркость, без звука")),
                    ("vpn, sys, music", L.T("сеть и VPN, показатели компьютера, плеер")),
                    ("dnd, cal, lang, tray", L.T("не беспокоить, календарь, язык ввода, скрытые значки")),
                }),
                ("\uE721", L.T("Быстрый поиск"), new[]
                {
                    (Hotkey.Text, L.T("открыть поиск: программы, файлы, папки")),
                    (L.T("f название"), L.T("искать только файлы")),
                    (L.T(".pdf"), L.T("все файлы с этим расширением; список листается и догружается")),
                    (L.T(".pdf счёт"), L.T("то же, но в имени есть слово")),
                    (L.T("d programs .pdf"), L.T("расширение только в папке Programs на диске D (можно слитно: d.programs.pdf)")),
                    (L.T("2*(3+4)"), L.T("калькулятор; Enter копирует ответ")),
                    (L.T("> команда"), L.T("PowerShell или CMD: что-то делает — без окна, что-то показывает — в терминале; ipconfig, tree, reboot узнаются и без знака")),
                    (L.T("sudo команда"), L.T("то же, но от имени администратора")),
                    (L.T("g, yt, ai, gpt + запрос"), L.T("поиск в Google, YouTube, вопрос Claude или ChatGPT")),
                    (L.T("Enter / Ctrl+Enter / Shift+Enter"), L.T("открыть / показать в папке / открыть с помощью")),
                    (L.T("Правая кнопка"), L.T("действия: расположение, от имени администратора, свойства, путь")),
                    (L.T("заметка, плитки, не засыпать"), L.T("команды оболочки набираются словами")),
                }),
                ("\uE765", L.T("Клавиши и жесты"), new[]
                {
                    (L.T("Win"), L.T("«Пуск» оболочки; правая кнопка по «Пуску» — системные инструменты")),
                    (L.T("Alt + Tab"), L.T("переключатель окон с миниатюрами")),
                    (L.T("Два пальца вверх по рабочему столу"), L.T("все программы; два пальца вниз — свернуть")),
                    (L.T("Перетащить окно на другое"), L.T("поменять окна местами при расстановке плитками")),
                }),
                ("\uE75B", L.T("Док и полоса"), new[]
                {
                    (L.T("Правая кнопка по значку"), L.T("закрепить, открепить, закрыть, завершить принудительно")),
                    (L.T("Наведение на значок"), L.T("миниатюры окон программы")),
                    (L.T("Центр полосы"), L.T("наведите — раскроется: система, сеть, погода, музыка, буфер обмена, полка для файлов")),
                    (L.T("Полка"), L.T("перетащите файл на центр полосы — он останется под рукой; потом тяните его оттуда в любую программу")),
                    (L.T("Плеер в центре полосы"), L.T("пробел — пауза; два пальца вверх или вниз — другой источник музыки")),
                    (L.T("Заметка"), L.T("новая заметка; правая кнопка — показать все заметки поверх окон")),
                }),
            };
            // Свои клавиши и названия команд.
            bool ownOpen = _help == 100;
            helpList.Children.Add(Ui.Row("\uE765", L.T("Свои клавиши и названия"), ownOpen ? "▴" : "▾", () => { _help = ownOpen ? -1 : 100; Hotkey.Capture(null); _keyWait = false; Build(); }));
            if (ownOpen)
            {
                var keyRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                keyRow.Children.Add(Ui.Pill(_keyWait ? L.T("Нажмите сочетание…") : Hotkey.Text, _keyWait, dark, () =>
                {
                    _keyWait = !_keyWait;
                    Hotkey.Capture(_keyWait ? keys => { _keyWait = false; if (keys != null) Hotkey.Assign(keys); if (IsOpen) Build(); } : null);
                    Build();
                }, 30));
                if (!Hotkey.IsDefault && !_keyWait) keyRow.Children.Add(Ui.Pill(L.T("Сбросить"), false, dark, () => { Hotkey.Assign("Alt+Space"); Build(); }, 30));
                var own = new List<UIElement> { Row(L.T("Быстрый поиск"), keyRow, L.T("Нажмите на сочетание, затем на клавиши: с Ctrl, Alt, Shift или Win, либо одну F-клавишу. Esc — отмена.")) };
                (string id, string title)[] commands =
                {
                    ("weather", L.T("Погода")), ("wifi", "Wi-Fi"), ("bluetooth", "Bluetooth"), ("network", L.T("Сеть") + ", VPN"), ("system", L.T("Система")),
                    ("music", L.T("Плеер")), ("volume", L.T("Громкость")), ("light", L.T("Яркость")), ("awake", L.T("Не засыпать")), ("sleep", L.T("Сон и экран")),
                    ("lid", L.T("Крышка")), ("quiet", L.T("Не беспокоить")), ("calendar", L.T("Календарь")), ("language", L.T("Язык ввода")), ("tray", L.T("Скрытые значки")),
                    ("shell", "Space.desk"), ("update", L.T("Обновление")), ("clipboard", L.T("Буфер")), ("shelf", L.T("Полка")), ("profile", L.T("Профиль")),
                };
                foreach (var (id, title) in commands)
                {
                    string builtIn = string.Join(", ", BarCommands.Names.First(n => n.id == id).words.Split(' ').Take(3));
                    var box = new TextBox { Text = s.CommandNames.TryGetValue(id, out string? mine) ? mine : "", PlaceholderText = builtIn, FontSize = 12.5, Width = 210, MinHeight = 30 };
                    string command = id;
                    box.LostFocus += (_, _) =>
                    {
                        string words = string.Join(" ", box.Text.ToLowerInvariant().Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries));
                        if (words == (s.CommandNames.TryGetValue(command, out string? old) ? old : "")) return;
                        if (words.Length == 0) s.CommandNames.Remove(command); else s.CommandNames[command] = words;
                        s.Save();
                    };
                    var line = new Grid { ColumnSpacing = 12, MinHeight = 40 };
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    TextBlock label = Ui.Text(title, 12.5, true);
                    label.VerticalAlignment = VerticalAlignment.Center;
                    box.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(box, 1);
                    line.Children.Add(label);
                    line.Children.Add(box);
                    own.Add(line);
                }
                helpList.Children.Add(Group(own.ToArray()));
                TextBlock ownNote = Ui.Text(L.T("Свои названия команд для поиска: несколько слов через пробел. Встроенные (они показаны серым) продолжают работать."), 11.5, false, 0.55);
                ownNote.TextWrapping = TextWrapping.Wrap;
                ownNote.Margin = new Thickness(6, 0, 6, 2);
                helpList.Children.Add(ownNote);
            }
            // Разделы раскрываются по одному: сразу видно, что где искать.
            for (int section = 0; section < helpSections.Length; section++)
            {
                var (helpGlyph, helpTitle, helpLines) = helpSections[section];
                int mine = section;
                bool opened = _help == mine;
                helpList.Children.Add(Ui.Row(helpGlyph, helpTitle, opened ? "▴" : "▾", () => { _help = opened ? -1 : mine; Build(); }));
                if (!opened) continue;
                var helpRows = new List<UIElement>();
                foreach (var (helpWhat, helpHow) in helpLines)
                {
                    var helpLine = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 7, 0, 7) };
                    helpLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                    helpLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    TextBlock helpLeft = Ui.Text(helpWhat, 12.5, true);
                    helpLeft.TextWrapping = TextWrapping.Wrap;
                    TextBlock helpRight = Ui.Text(helpHow, 12.5, false, 0.75);
                    helpRight.TextWrapping = TextWrapping.Wrap;
                    Grid.SetColumn(helpRight, 1);
                    helpLine.Children.Add(helpLeft);
                    helpLine.Children.Add(helpRight);
                    helpRows.Add(helpLine);
                }
                helpList.Children.Add(Group(helpRows.ToArray()));
            }
            panel.Children.Add(new ScrollList(helpList, 520, dark, exact: false));
        }
        else if (_tab == 6) panel.Children.Add(Sounds.Page(dark, Build, ShowSounds, _soundProblem));
        else if (_tab == 4)
        {
            TextBlock folderLabel = Ui.Text(s.SaverFolder.Length == 0 ? L.T("Выбрать…") : System.IO.Path.GetFileName(s.SaverFolder.TrimEnd('\\')), 12.5, false, s.SaverFolder.Length == 0 ? 0.7 : 1);
            folderLabel.MaxWidth = 220;
            Button folder = Ui.Flat(folderLabel, async () =>
            {
                string? path = await Saver.PickFolderAsync(App.TopBar?.Hwnd ?? IntPtr.Zero);
                if (path == null) return;
                s.SaverFolder = path;
                s.Save();
            }, 10, 10, 5);
            folder.Background = Ui.Press;
            Button test = Ui.Flat(Ui.Text(L.T("Показать сейчас"), 12.5), () => { HidePopup(); Saver.Start(preview: true); }, 10, 10, 5);
            test.Background = Ui.Press;

            panel.Children.Add(Group(
                Row(L.T("Показывать заставку"), Switch(s.SaverOn, v => Change(() => s.SaverOn = v)), L.T("Не включается, пока идёт видео или что-то открыто на весь экран")),
                Row(L.T("Папка с фотографиями"), folder),
                Wide(L.T("Включать через"), Ui.Seg(new[] { (L.T("1 мин"), 1), (L.T("3 мин"), 3), (L.T("5 мин"), 5), (L.T("10 мин"), 10), (L.T("15 мин"), 15), (L.T("30 мин"), 30) }, s.SaverIdleMinutes, dark, v => Change(() => s.SaverIdleMinutes = v), stretch: true))));
            panel.Children.Add(Group(
                Row(L.T("Движение"), Ui.Seg(new[] { (L.T("Без движения"), "static"), (L.T("Приближение"), "zoom"), (L.T("Плавание"), "pan") }, s.SaverMotion, dark, v => Change(() => s.SaverMotion = v))),
                Row(L.T("Одна фотография"), Ui.Seg(new[] { (L.T("5 с"), 5), (L.T("10 с"), 10), (L.T("20 с"), 20), (L.T("30 с"), 30), (L.T("60 с"), 60) }, s.SaverSeconds, dark, v => Change(() => s.SaverSeconds = v))),
                Row(L.T("Переход"), Ui.Seg(new[] { (L.T("Плавный"), "fade"), (L.T("Сдвиг"), "slide"), (L.T("Без перехода"), "none") }, s.SaverTransition, dark, v => Change(() => s.SaverTransition = v)))));
            panel.Children.Add(Group(
                Row(L.T("Блокировать компьютер после заставки"), Switch(s.SaverLock, v => Change(() => s.SaverLock = v))),
                Row(L.T("Проверка"), test)));
            TextBlock note = Ui.Text(L.T("Экран Windows гасит по своему таймеру; заставка должна включаться раньше него."), 11.5, false, 0.55);
            note.TextWrapping = TextWrapping.Wrap;
            panel.Children.Add(note);
        }
        else
        {
            var rows = new List<UIElement>();
            var managers = new List<(string, string)>();
            if (Launcher.HasOneCommander) managers.Add(("OneCommander", Launcher.OneCommander));
            if (Launcher.SpaceExplore.Length > 0) managers.Add(("Space.Explore", Launcher.SpaceExplore));
            managers.Add((L.T("Проводник"), "explorer.exe"));
            if (managers.Count > 1)
                rows.Add(Wide(L.T("Файловый менеджер"), Ui.Seg(managers.ToArray(), Launcher.FileManager, dark, v => Change(() => s.FileManager = v), stretch: true)));
            rows.Add(Row(L.T("Клавиша Win открывает «Пуск» оболочки"), Switch(s.WinKeyStart, v => Change(() => s.WinKeyStart = v))));
            rows.Add(Row("Мова / Language", Ui.Seg(new[] { ("Українська", "uk"), ("English", "en") }, s.Language, dark, v => Change(() => { s.Language = v; L.Apply(); }))));
            rows.Add(Row(L.T("Поиск на мониторе с курсором"), Switch(s.SpotlightAtCursor, v => Change(() => s.SpotlightAtCursor = v))));
            rows.Add(Row(L.T("Английская раскладка в поиске"), Switch(s.SpotlightEnglish, v => Change(() => s.SpotlightEnglish = v)), L.T("Когда поиск закрывается, возвращается прежний язык")));
            rows.Add(Row(L.T("Предпросмотр файлов в поиске"), Switch(s.SpotlightPreview, v => Change(() => s.SpotlightPreview = v))));
            rows.Add(Row(L.T("Уведомления в стиле оболочки"), Switch(!ToastMode.Off, v => Change(() => ToastMode.Set(v ? "on" : "off")))));
            rows.Add(Row(L.T("Рамка выделения в цвет оболочки"), Switch(s.DeskFrame, v => Change(() => s.DeskFrame = v)),
                L.T("Серая рамка вместо голубой, когда тянете мышью по рабочему столу. Тем же цветом Windows показывает выделенный текст и ссылки в некоторых старых программах. При выходе из оболочки цвета Windows возвращаются.")));
            rows.Add(Row(L.T("Win + V — буфер оболочки"), Switch(s.WinVClip, v => Change(() => s.WinVClip = v)), L.T("История буфера раскрывается в центральном поле; цифра вставляет запись, Esc закрывает. Выключите, чтобы вернуть окно Windows.")));
            if (s.WinVClip) rows.Add(Row(L.T("Где открывать буфер"), Ui.Seg(new[] { (L.T("В поле"), "field"), (L.T("У курсора"), "cursor") }, s.ClipPlace == "cursor" ? "cursor" : "field", dark, v => Change(() => s.ClipPlace = v)),
                L.T("В поле — раскрывается центр полосы. У курсора — отдельное окно рядом с указателем, как в Windows.")));
            rows.Add(Row(L.T("Где показывать уведомления"), Ui.Seg(new[] { (L.T("В поле"), "field"), (L.T("Справа"), "cards") }, s.ToastsInField ? "field" : "cards", dark, v => Change(() => s.ToastPlace = v)),
                L.T("В поле — центр полосы раскрывается под уведомление. Справа — карточки выезжают из правого края. От вида поля это не зависит.")));
            var toastLinks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            toastLinks.Children.Add(Ui.Flat(Ui.Text(L.T("Пример"), 13), Toasts.Example, 12, 10, 5));
            toastLinks.Children.Add(Ui.Flat(Ui.Text(L.T("Открыть настройку"), 13), () => { HidePopup(); Toasts.OpenSettings(); }, 12, 10, 5));
            rows.Add(Row(Toasts.WindowsEnabled ? L.T("Уведомления в Windows") : L.T("В Windows они выключены"), toastLinks));
            rows.Add(Row(L.T("Свой переключатель окон Alt+Tab"), Switch(s.OwnAltTab, v => Change(() => s.OwnAltTab = v))));
            rows.Add(Row(L.T("Прятать системный индикатор громкости"), Switch(s.HideSystemOsd, v => Change(() => s.HideSystemOsd = v))));
            rows.Add(Row(L.T("Свой список значков трея"), Switch(s.OwnTray, v => Change(() => { s.OwnTray = v; if (v) TrayHost.Start(); else TrayHost.Stop(); }))));
            rows.Add(Row(L.T("Скрывать панель задач Windows"), Switch(s.HideTaskbar, v => Change(() => s.HideTaskbar = v))));
            rows.Add(Row(L.T("Запускать вместе с Windows"), Switch(Autostart.Enabled, v => Autostart.Enabled = v)));
            rows.Add(Row(L.T("Сообщать об обновлениях"), Switch(s.UpdateNotify, v => Change(() => s.UpdateNotify = v)), L.T("Раз в сутки программа спрашивает у GitHub номер последней версии. Данные не отправляются.")));
            panel.Children.Add(Group(rows.ToArray()));
            TextBlock info = Ui.Text(L.T("Быстрый поиск: ") + Hotkey.Description + ".", 11.5, false, 0.55);
            info.TextWrapping = TextWrapping.Wrap;
            panel.Children.Add(info);
        }

        Present(outer, 694, 480, (w, h) => Below(_anchor, w, h), dark);
    }
}

/// <summary>Подробности об одном ИИ-агенте: раскрывается вниз из центрального поля.</summary>
internal sealed class AiPopup : GlassPopup
{
    public void Toggle(RECT anchor, bool dark, AgentInfo agent)
    {
        if (!BeginToggle(dark)) return;
        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(16) };

        var head = new Grid { ColumnSpacing = 9 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(new Ellipse { Width = 9, Height = 9, Fill = agent.Working ? Ui.Good(dark) : Ui.Warn(dark), VerticalAlignment = VerticalAlignment.Center });
        TextBlock name = Ui.Text(agent.Name, 16, true);
        Grid.SetColumn(name, 1);
        head.Children.Add(name);
        TextBlock project = Ui.Text(agent.Project, 14, false, 0.65);
        Grid.SetColumn(project, 2);
        head.Children.Add(project);
        var state = new Border { Background = Ui.Press, CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 3, 10, 3), Child = Ui.Text(agent.State, 13) };
        Grid.SetColumn(state, 3);
        head.Children.Add(state);
        panel.Children.Add(head);

        if (agent.Now.Length > 0)
        {
            TextBlock now = Ui.Text(agent.Now, 15);
            now.TextWrapping = TextWrapping.Wrap;
            now.MaxLines = 4;
            panel.Children.Add(now);
        }
        if (agent.Log.Count > 0)
        {
            panel.Children.Add(Ui.Divider());
            var log = new StackPanel { Spacing = 4 };
            foreach (var (at, text) in agent.Log)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Opacity = 0.7 };
                row.Children.Add(Ui.Text(at, 13));
                TextBlock step = Ui.Text(text, 13);
                step.MaxWidth = 340;
                row.Children.Add(step);
                log.Children.Add(row);
            }
            panel.Children.Add(log);
        }

        var foot = new Grid();
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        TextBlock meta = Ui.Text(agent.Meta, 13, false, 0.65);
        meta.TextWrapping = TextWrapping.Wrap;
        meta.Margin = new Thickness(0, 0, 10, 0);
        foot.Children.Add(meta);
        if (agent.Window != IntPtr.Zero)
        {
            IntPtr window = agent.Window;
            Button show = Ui.Pill(L.T("Показать окно"), true, dark, () => { HidePopup(); WindowTracker.Activate(window); }, 32);
            Grid.SetColumn(show, 1);
            foot.Children.Add(show);
        }
        else if (agent.Folder.Length > 0 && Directory.Exists(agent.Folder))
        {
            Button open = Ui.Pill(L.T("Открыть папку проекта"), true, dark, () => { HidePopup(); Launcher.OpenFolder(agent.Folder); }, 32);
            Grid.SetColumn(open, 1);
            foot.Children.Add(open);
        }
        panel.Children.Add(foot);

        Present(panel, 460, 220, (w, h) => Below(anchor, w, h, center: true), dark);
    }
}

/// <summary>Общая логика поля поиска со списком результатов.</summary>
internal sealed class SearchBox
{
    public readonly TextBox Input = new() { BorderThickness = new Thickness(0), Background = Ui.Clear, FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
    public readonly StackPanel Results = new() { Spacing = 2 };
    public List<SearchResult> Items = new();
    public int Selected;
    public int Max = 9;
    public bool Dark;
    public Action? Updated;
    public Action? Close;
    /// <summary>Какая строка сейчас в фокусе (выбрана клавишами или под курсором) — для предпросмотра.</summary>
    public Action<SearchResult?>? Focused;
    private SearchResult? _hover;
    private CancellationTokenSource? _cancel;
    private Grid? _row;
    private int _menu = -1; // строка, под которой раскрыто меню действий

    private readonly Func<string> _placeholder; // спрашиваем при каждом открытии: язык могли сменить

    public SearchBox(Func<string> placeholder)
    {
        _placeholder = placeholder;
        Ui.Plain(Input);
        Input.TextChanged += async (_, _) => await RunAsync();
        Input.PreviewKeyDown += OnKey;
    }

    public void Reset()
    {
        _cancel?.Cancel();
        Input.PlaceholderText = _placeholder();
        Input.Text = "";
        Items = new();
        Selected = 0;
        _menu = -1;
        _hover = null;
        _enterWaits = false;
        _shownFor = "";
        _pagedText = null;
        Status = null;
        _rows.Clear();
        Results.Children.Clear();
    }

    private const int PageSize = 100;
    private readonly List<Button> _rows = new();
    private string? _pagedText;   // запрос по расширению, который можно догружать страницами
    private int _total;
    private bool _loading;
    /// <summary>Список прокручивается и может быть длинным (быстрый поиск); иначе показывается только Max строк.</summary>
    public bool Paged;
    /// <summary>Строка состояния для длинного списка: сколько найдено и сколько показано.</summary>
    public string? Status;

    private async Task RunAsync()
    {
        _cancel?.Cancel();
        _enterWaits = false; // текст изменился — прежнее нажатие Enter не в счёт
        var cancel = _cancel = new CancellationTokenSource();
        string text = Input.Text.Trim();
        List<SearchResult> found = new();
        string? paged = null;
        int total = 0;
        if (text.Length > 0)
        {
            int count = Paged ? PageSize : Max;
            var page = ShellCommands.Explicit(text) ? null : await Task.Run(() => SearchService.ExtPage(text, 0, count));
            if (cancel.IsCancellationRequested) return;
            if (page != null)
            {
                found = page.Value.items;
                total = page.Value.total;
                if (Paged) paged = text;
            }
            else found = await Task.Run(() => SearchService.Query(text, Max, cancel.Token));
        }
        if (cancel.IsCancellationRequested) return;
        Items = found;
        _shownFor = text;
        Selected = 0;
        _menu = -1;
        _pagedText = paged;
        _total = total;
        SetStatus();
        Render();
        Reloaded?.Invoke();
        Updated?.Invoke();
        if (_enterWaits)
        {
            _enterWaits = false;
            if (Items.Count == 0) return;
            SearchResult item = Items[0];
            if (item.Fill != null) { Complete(item.Fill); return; }
            Close?.Invoke();
            item.Open();
        }
    }

    private string _shownFor = "";   // для какого текста показан список
    private bool _enterWaits;        // Enter нажали раньше, чем пришли результаты

    /// <summary>Пришли результаты нового запроса (а не догрузка): список нужно показать с начала.</summary>
    public Action? Reloaded;

    private void SetStatus() =>
        Status = _pagedText == null ? null : string.Format(L.T("Найдено файлов: {0}    Показано: {1}    Листайте вниз — список догружается"), _total, Items.Count);

    /// <summary>Догрузить следующую страницу длинного списка.</summary>
    public async void LoadMore()
    {
        if (_pagedText == null || _loading || Items.Count >= _total) return;
        _loading = true;
        try
        {
            string text = _pagedText;
            int offset = Items.Count;
            var page = await Task.Run(() => SearchService.ExtPage(text, offset, PageSize));
            if (page == null || _pagedText != text || offset != Items.Count) return;
            if (page.Value.items.Count == 0) { _total = Items.Count; SetStatus(); Updated?.Invoke(); return; }
            Items.AddRange(page.Value.items);
            _total = Math.Max(page.Value.total, Items.Count);
            Ui.Dark = Dark;
            for (int i = offset; i < Items.Count; i++) AddRow(i);
            SetStatus();
            Updated?.Invoke();
        }
        catch (Exception ex) { Log.Write("Поиск, догрузка: " + ex.Message); }
        finally { _loading = false; }
    }

    private void Render()
    {
        Ui.Dark = Dark;
        Results.Children.Clear();
        _rows.Clear();
        for (int i = 0; i < Items.Count; i++) AddRow(i);
        _hover = null;
        Focused?.Invoke(Items.Count > 0 ? Items[Math.Min(Selected, Items.Count - 1)] : null);
    }

    private void AddRow(int i)
    {
        SearchResult item = Items[i];
        int index = i;
        Button row = Ui.ResultRow(item, i == Selected, () =>
        {
            if (item.Fill != null) { Complete(item.Fill); return; }
            Close?.Invoke();
            item.Open();
        });
        // Правая кнопка: действия раскрываются списком прямо под строкой (всплывающее меню закрыло бы саму панель).
        if (item.Menu != null)
            row.RightTapped += (_, e) => { e.Handled = true; ToggleMenu(index); };
        // Движение мыши над строкой показывает её предпросмотр (без перерисовки списка).
        row.PointerMoved += (_, _) => { if (!ReferenceEquals(_hover, item)) { _hover = item; Focused?.Invoke(item); } };
        Results.Children.Add(row);
        _rows.Add(row);
        if (i == _menu && item.Menu != null) Results.Children.Add(MenuPanel(item));
    }

    /// <summary>Перенести выделение без перерисовки всего списка (он может быть длинным).</summary>
    private void Select(int index)
    {
        if (Items.Count == 0) return;
        index = Math.Clamp(index, 0, Items.Count - 1);
        if (_menu != -1) { _menu = -1; Selected = index; Render(); Updated?.Invoke(); }
        else
        {
            Ui.Dark = Dark;
            if (Selected < _rows.Count) _rows[Selected].Background = Ui.Clear;
            Selected = index;
            if (Selected < _rows.Count) _rows[Selected].Background = Ui.Press;
            _hover = null;
            Focused?.Invoke(Items[Selected]);
        }
        if (Selected < _rows.Count) _rows[Selected].StartBringIntoView();
        if (Selected >= Items.Count - 12) LoadMore();
    }

    private void ToggleMenu(int index)
    {
        _menu = _menu == index ? -1 : index;
        Selected = index;
        Render();
        Updated?.Invoke();
    }

    private FrameworkElement MenuPanel(SearchResult item)
    {
        var list = new StackPanel { Spacing = 0 };
        foreach (var (glyph, title, run) in item.Menu!)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            FontIcon icon = Ui.Icon(glyph, 14);
            icon.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(icon);
            line.Children.Add(Ui.Text(title, 14));
            Button button = Ui.Flat(line, () => { Close?.Invoke(); run(); }, 10, 12, 7);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.IsTabStop = false;
            list.Children.Add(button);
        }
        return new Border
        {
            Child = list, Background = Ui.Press, CornerRadius = new CornerRadius(12),
            Padding = new Thickness(4), Margin = new Thickness(40, 0, 0, 4),
        };
    }

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Down && Items.Count > 0) { Select(Selected + 1 >= Items.Count ? (_pagedText != null ? Selected : 0) : Selected + 1); e.Handled = true; }
        else if (e.Key == VirtualKey.Up && Items.Count > 0) { Select(Selected == 0 ? (_pagedText != null ? 0 : Items.Count - 1) : Selected - 1); e.Handled = true; }
        else if (e.Key == VirtualKey.PageDown && Items.Count > 0) { Select(Selected + 8); e.Handled = true; }
        else if (e.Key == VirtualKey.PageUp && Items.Count > 0) { Select(Selected - 8); e.Handled = true; }
        else if (e.Key == VirtualKey.Application && Items.Count > 0) { ToggleMenu(Math.Min(Selected, Items.Count - 1)); e.Handled = true; }
        else if (e.Key == VirtualKey.Enter && Items.Count == 0 && Input.Text.Trim().Length > 0) { _enterWaits = Input.Text.Trim() != _shownFor; e.Handled = true; }
        else if (e.Key == VirtualKey.Enter && Items.Count > 0)
        {
            // Список ещё от прежнего текста: дождёмся нового, иначе выполнилось бы не то, что набрано (например, команда без ключей).
            if (Input.Text.Trim() != _shownFor) { _enterWaits = true; e.Handled = true; return; }
            SearchResult item = Items[Math.Min(Selected, Items.Count - 1)];
            if (item.Fill != null) { Complete(item.Fill); e.Handled = true; return; }
            bool ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            bool shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            Close?.Invoke();
            if (shift && item.OpenWith != null) item.OpenWith();
            else if (ctrl && item.Reveal != null) item.Reveal();
            else item.Open();
            e.Handled = true;
        }
    }

    private void Complete(string text)
    {
        Input.Text = text;
        Input.SelectionStart = text.Length;
        Input.Focus(FocusState.Programmatic);
    }

    /// <summary>Строка ввода с лупой слева.</summary>
    public Grid InputRow(double height)
    {
        var row = new Grid { Height = height, ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        FontIcon icon = Ui.Icon("\uE721", 18);
        icon.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(icon);
        // Поле ввода одно на все показы. Прежнюю строку помним сами: у элемента вне дерева свойство Parent бывает пустым,
        // и тогда поле оставалось в старой строке, а добавление в новую завершалось ошибкой — панель не открывалась.
        _row?.Children.Remove(Input);
        if (Input.Parent is Panel old) old.Children.Remove(Input);
        Grid.SetColumn(Input, 1);
        row.Children.Add(Input);
        _row = row;
        return row;
    }

    public void Focus() => Input.DispatcherQueue.TryEnqueue(() => Input.Focus(FocusState.Programmatic));
}

/// <summary>Быстрый поиск по Alt + Пробел: программы, файлы, папки.</summary>
internal sealed class SpotlightPopup : GlassPopup
{
    private const double Width = 680;
    private double _wide = 1066;              // ширина панели с предпросмотром
    private const double PreviewWidth = 456;  // колонка предпросмотра
    private readonly Grid _body = new();
    private readonly ScrollViewer _list = new()
    {
        MaxHeight = 500, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false,
    };
    private readonly ColumnDefinition _previewColumn = new() { Width = new GridLength(0) };
    private readonly Border _previewHost = new() { Width = PreviewWidth - 16, Margin = new Thickness(12, 2, 4, 2), HorizontalAlignment = HorizontalAlignment.Left, MaxHeight = 470, VerticalAlignment = VerticalAlignment.Top };
    private DispatcherTimer? _grow;
    private double _width = Width, _growFrom, _growTo;
    private DateTime _growStart;
    private bool _previewOn;
    private string? _previewPath;
    private int _previewToken;
    private readonly SearchBox _search = new(() => L.T("Программы, файлы, папки"));
    private readonly StackPanel _panel = new();
    private readonly Border _resultsArea = new() { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(10, 8, 10, 6) };
    private static string _hintText => L.T("Enter: открыть    Ctrl+Enter: в папке    f файл    > команда    w погода    wifi    g, ai, yt + запрос");
    private readonly TextBlock _hint = Ui.Text(_hintText, 13, false, 0.6);

    public SpotlightPopup()
    {
        Radius = 26;
        _search.Close = HidePopup;
        _search.Updated = Refit;
        _search.Focused = OnFocused;
        _resultsArea.BorderBrush = Ui.Line;
        _body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _body.ColumnDefinitions.Add(_previewColumn);
        // Список прокручивается: поиск по расширению отдаёт сотни и тысячи файлов, они догружаются по мере прокрутки.
        _search.Paged = true;
        _search.Reloaded = () => _list.ChangeView(null, 0, null, true);
        _list.Content = _search.Results;
        _list.ViewChanged += (_, _) => { if (_list.ScrollableHeight - _list.VerticalOffset < 500) _search.LoadMore(); };
        _body.Children.Add(_list);
        Grid.SetColumn(_previewHost, 1);
        _body.Children.Add(_previewHost);
        _resultsArea.Child = _body;
        _hint.Margin = new Thickness(22, 8, 22, 12);
    }

    // ---------- предпросмотр файла ----------

    private async void OnFocused(SearchResult? item)
    {
        try
        {
            if (item?.Pane != null)
            {
                string key = "pane:" + item.PaneKey;
                if (key == _previewPath) return;
                _previewPath = key;
                _previewToken++;
                Ui.Dark = Dark;
                Pane pane = item.Pane(Dark);
                pane.Update();
                _pane = pane;
                _previewHost.Child = pane.Root;
                pane.Root.VerticalAlignment = VerticalAlignment.Top;
                Ui.Slide(pane.Root, 18, 0, 0, 0, 0, 1, 240);
                if (_paneTimer == null)
                {
                    _paneTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                    _paneTimer.Tick += (_, _) => { if (IsOpen) _pane?.Update(); };
                }
                _paneTimer.Start();
                SetPreview(true);
                return;
            }
            string? path = App.Settings.SpotlightPreview && item?.PreviewPath != null && FilePreview.Supports(item.PreviewPath) ? item.PreviewPath : null;
            if (path == _previewPath) return;
            _previewPath = path;
            DropPane();
            int token = ++_previewToken;
            if (path == null) { SetPreview(false); return; }
            await Task.Delay(120); // при быстром переборе стрелками файлы не открываются зря
            if (token != _previewToken || !IsOpen) return;
            FrameworkElement? view = await FilePreview.BuildAsync(path, Dark);
            if (token != _previewToken || !IsOpen) return;
            if (view == null) { SetPreview(false); return; }
            _previewHost.Child = view;
            Ui.Slide(view, 18, 0, 0, 0, 0, 1, 240);
            SetPreview(true);
        }
        catch (Exception ex) { Log.Write("Поиск, предпросмотр: " + ex.Message); }
    }

    private Pane? _pane;
    private DispatcherTimer? _paneTimer;

    private void DropPane()
    {
        _paneTimer?.Stop();
        if (_pane != null) BluetoothList.StopScan();
        _pane = null;
    }

    private IntPtr _layoutBefore;

    /// <summary>В поиске ввод начинается с английской раскладки; прежняя вернётся, когда он закроется.</summary>
    protected override void PickLayout()
    {
        SyncLayout();
        if (!App.Settings.SpotlightEnglish) return;
        IntPtr now = GetKeyboardLayout(0), english = LanguagePopup.Layouts().FirstOrDefault(l => (l.ToInt64() & 0x3FF) == 9);
        if (english == IntPtr.Zero || (now.ToInt64() & 0x3FF) == 9) return;
        _layoutBefore = now;
        ActivateKeyboardLayout(english, 0);
    }

    protected override void OnHidden()
    {
        DropPane();
        if (_layoutBefore == IntPtr.Zero) return;
        LanguagePopup.Switch(_layoutBefore);
        _layoutBefore = IntPtr.Zero;
    }

    /// <summary>Панель плавно расширяется, список сдвигается влево, справа открывается колонка предпросмотра.</summary>
    private void SetPreview(bool on)
    {
        if (on == _previewOn && _grow == null) return;
        _previewOn = on;
        _growFrom = _width;
        _growTo = on ? _wide : Width;
        _growStart = DateTime.Now;
        if (on) _body.MinHeight = 430;
        if (_grow == null)
        {
            _grow = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
            _grow.Tick += (_, _) => GrowStep();
        }
        _grow.Start();
    }

    private void GrowStep()
    {
        double t = Math.Clamp((DateTime.Now - _growStart).TotalMilliseconds / 220.0, 0, 1);
        double eased = 1 - Math.Pow(1 - t, 3);
        _width = _growFrom + (_growTo - _growFrom) * eased;
        _previewColumn.Width = new GridLength(Math.Max(0, (_width - Width) / (_wide - Width) * PreviewWidth));
        if (t >= 1)
        {
            _grow?.Stop();
            _grow = null;
            if (!_previewOn) { _previewHost.Child = null; _body.MinHeight = 0; }
        }
        if (IsOpen) Refit();
    }

    private void ResetPreview()
    {
        _grow?.Stop();
        _grow = null;
        _previewOn = false;
        _previewPath = null;
        _previewToken++;
        DropPane();
        _width = Width;
        _previewColumn.Width = new GridLength(0);
        _previewHost.Child = null;
        _body.MinHeight = 0;
    }

    private RECT _work;

    private RECT Place(int w, int h)
    {
        RECT work = _work.Width > 0 ? _work : WorkArea;
        int x = work.Left + (work.Width - w) / 2, y = work.Top + (int)(work.Height * 0.18);
        return new RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
    }

    public void Toggle()
    {
        if (!IsOpen)
        {
            // Монитор: тот, где курсор, либо главный. Окно сразу переносится туда — от монитора зависит масштаб.
            GetCursorPos(out POINT cursor);
            IntPtr monitor = App.Settings.SpotlightAtCursor ? MonitorFromPoint(cursor, 2) : MonitorFromPoint(new POINT { X = 0, Y = 0 }, 1);
            _work = InfoOf(monitor).rcWork;
            if (MonitorFromWindow(Hwnd, 2) != monitor)
                SetWindowPos(Hwnd, IntPtr.Zero, _work.Left + 20, _work.Top + 20, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
        // Тема по тому, что сейчас на экране в месте появления панели.
        double scale = Scale;
        _wide = Math.Max(Width + 1, Math.Min(1066, _work.Width / scale / Ui.Scale - 24));
        RECT probe = Place((int)(Width * scale), (int)(64 * scale));
        bool backgroundDark = false;
        bool dark = ThemeSampler.Resolve(App.Settings.CenterTheme, probe, ref backgroundDark, App.Dock?.IsDark ?? false);
        bool wasOpen = IsOpen, justClosed = JustClosed;
        if (!BeginToggle(dark)) { Log.Write($"Поиск: вызов — {(wasOpen ? "закрыт" : justClosed ? "пропущен (только что закрылся)" : "не открыт")}"); return; }
        Log.Write("Поиск: вызов — открывается");
        _search.Dark = dark;
        _resultsArea.BorderBrush = Ui.Line;
        ResetPreview();
        _search.Reset();
        _panel.Children.Clear();
        Grid row = _search.InputRow(64);
        row.Margin = new Thickness(22, 0, 16, 0);
        _panel.Children.Add(row);
        _panel.Children.Add(_resultsArea);
        _panel.Children.Add(_hint);
        _resultsArea.Visibility = Visibility.Collapsed;
        _hint.Visibility = Visibility.Collapsed;

        Present(_panel, Width, 64, Place, dark, 600);
        _search.Focus();
    }

    internal void DebugType(string text) => _search.Input.Text = text;

    private void Refit()
    {
        bool any = _search.Items.Count > 0;
        _resultsArea.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        _hint.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        string hint = _search.Status ?? _hintText;
        if (_hint.Text != hint) _hint.Text = hint;
        _panel.UpdateLayout();
        double width = _width * Ui.Scale;
        _panel.Measure(new Windows.Foundation.Size(width, double.PositiveInfinity));
        ResizeTo(width, Math.Max(64, _panel.DesiredSize.Height), Place);
    }
}

/// <summary>
/// Все приложения: на весь экран, на полупрозрачном стекле, крупными значками.
/// Страницы листаются влево и вправо; поиск работает сразу, достаточно начать печатать.
/// </summary>
internal sealed class LaunchpadPopup : GlassPopup
{
    private readonly TextBox _input = new() { PlaceholderText = L.T("Поиск"), FontSize = 17, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal };
    // Лента страниц в прокрутке: тачпад ведёт её за пальцами, после отпускания она доезжает до ближайшей страницы.
    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        // По вертикали лента может съехать вниз на Pull точек: так ловится жест «двумя пальцами вниз — свернуть».
        VerticalScrollMode = ScrollMode.Enabled, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
        HorizontalSnapPointsType = SnapPointsType.MandatorySingle, HorizontalSnapPointsAlignment = Microsoft.UI.Xaml.Controls.Primitives.SnapPointsAlignment.Near,
        ZoomMode = ZoomMode.Disabled, IsTabStop = false,
    };
    private readonly StackPanel _dots = new() { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly List<Grid> _pages = new();
    private List<AppEntry> _shown = new();
    private int _page, _cols = 7, _rows = 4;
    private double _pageWidth = 1000;
    private DateTime _lastWheel = DateTime.MinValue;
    private DateTime _swipeAt = DateTime.MinValue, _openedAt = DateTime.MinValue;
    private int _swipeSum;
    private const double Pull = 170;
    private bool _pullReady;
    private DateTime _wheelAt = DateTime.MinValue;
    private bool _dark = true;
    private Grid? _searchHost, _rootHost;

    public LaunchpadPopup()
    {
        Radius = 0;
        Glass.Clearer = true;
        Ui.Plain(_input);
        _scroll.Content = _strip;
        _strip.Margin = new Thickness(0, Pull, 0, 0);
        _scroll.ViewChanged += (_, e) =>
        {
            if (_pullReady && IsOpen)
            {
                double v = _scroll.VerticalOffset;
                if ((DateTime.Now - _wheelAt).TotalMilliseconds < 500)
                {
                    // Колесо мыши листает страницы, а не тянет ленту вниз.
                    if (Math.Abs(v - Pull) > 1) _scroll.ChangeView(null, Pull, null, true);
                }
                else if (v <= Pull - 140 && Math.Abs(_scroll.HorizontalOffset - _page * _pageWidth) < 24)
                {
                    // Сворачивает только длинное движение строго вниз: при листании вбок лента просто возвращается на место.
                    _pullReady = false;
                    Log.Write("Все программы: свёрнуто жестом вниз");
                    HidePopup();
                    return;
                }
                else if (!e.IsIntermediate && Math.Abs(v - Pull) > 1) _scroll.ChangeView(null, Pull, null, false);
            }
            int page = Math.Clamp((int)Math.Round(_scroll.HorizontalOffset / _pageWidth), 0, Math.Max(0, _pages.Count - 1));
            Ensure(page - 1); Ensure(page); Ensure(page + 1);
            if (page != _page) { _page = page; Dots(); }
        };
        _input.TextChanged += (_, _) => Fill();
        _input.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && _shown.Count > 0) { HidePopup(); Apps.Launch(_shown[0]); e.Handled = true; }
            else if (e.Key == VirtualKey.PageDown || (e.Key == VirtualKey.Right && _input.Text.Length == 0)) { Turn(1); e.Handled = true; }
            else if (e.Key == VirtualKey.PageUp || (e.Key == VirtualKey.Left && _input.Text.Length == 0)) { Turn(-1); e.Handled = true; }
        };
    }

    private int PageSize => _cols * _rows;
    private int PageCount => Math.Max(1, (_shown.Count + PageSize - 1) / PageSize);

    public void Toggle()
    {
        // Полноэкранная панель тёмная, как в macOS; светлая только если тема дока задана светлой явно.
        bool dark = App.Settings.DockTheme != "light";
        if (!BeginToggle(dark)) return;
        _dark = dark;
        _openedAt = DateTime.Now;
        _swipeSum = 0;
        _ = Apps.RefreshAsync();

        double scale = Scale;
        RECT screen = Screen;
        double w = screen.Width / scale, h = screen.Height / scale;
        _cols = Math.Clamp((int)((w - 200) / 176), 4, 9);
        _rows = Math.Clamp((int)((h - 330) / 164), 2, 6);
        _pageWidth = Math.Floor(w);

        var root = new Grid { Background = Ui.Clear, Padding = new Thickness(0, 64, 0, 110), RowSpacing = 26, Tag = "bg" };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        // Нажатие на пустое место закрывает панель.
        root.Tapped += (_, e) => { if ((e.OriginalSource as FrameworkElement)?.Tag as string == "bg") HidePopup(); };
        // Колесо мыши листает по странице; жест тачпада обрабатывает сама прокрутка.
        root.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, e) =>
        {
            var props = e.GetCurrentPoint(root).Properties;
            int delta = props.MouseWheelDelta;
            // Двумя пальцами вниз по тачпаду — свернуть (мелкие шаги; колесо мыши листает страницы).
            if (delta % 120 != 0 && !props.IsHorizontalMouseWheel)
            {
                if ((DateTime.Now - _swipeAt).TotalMilliseconds > 300) _swipeSum = 0;
                _swipeAt = DateTime.Now;
                _swipeSum += delta;
                if (_swipeSum >= 240 && (DateTime.Now - _openedAt).TotalMilliseconds > 700) { _swipeSum = 0; HidePopup(); }
                return;
            }
            if (delta == 0 || delta % 120 != 0) return;
            _wheelAt = DateTime.Now;
            e.Handled = true;
            if ((DateTime.Now - _lastWheel).TotalMilliseconds < 200) return;
            _lastWheel = DateTime.Now;
            Turn(props.IsHorizontalMouseWheel ? (delta > 0 ? 1 : -1) : (delta < 0 ? 1 : -1));
        }), true);

        var search = new Grid { Width = 420, Height = 46, ColumnSpacing = 10, Background = Ui.Press, CornerRadius = new CornerRadius(23), Padding = new Thickness(18, 0, 10, 0), HorizontalAlignment = HorizontalAlignment.Center };
        search.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        search.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        FontIcon glass = Ui.Icon("\uE721", 16);
        glass.VerticalAlignment = VerticalAlignment.Center;
        search.Children.Add(glass);
        _searchHost?.Children.Remove(_input);
        if (_input.Parent is Panel old) old.Children.Remove(_input);
        Grid.SetColumn(_input, 1);
        search.Children.Add(_input);
        _searchHost = search;
        root.Children.Add(search);

        _rootHost?.Children.Remove(_scroll);
        _rootHost?.Children.Remove(_dots);
        _rootHost = root;
        if (_scroll.Parent is Panel oldHost) oldHost.Children.Remove(_scroll);
        _scroll.Width = _pageWidth;
        _scroll.Height = _rows * 164;
        _scroll.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetRow(_scroll, 1);
        root.Children.Add(_scroll);
        if (_dots.Parent is Panel oldDots) oldDots.Children.Remove(_dots);
        Grid.SetRow(_dots, 2);
        root.Children.Add(_dots);

        _input.PlaceholderText = L.T("Поиск");
        _input.Text = "";
        Fill();
        PresentFixed(root, screen, dark);
        Ui.Slide(root, 0, 26, 0, 0, 0, 1, 300); // плавное появление
        _input.DispatcherQueue.TryEnqueue(() => _input.Focus(FocusState.Programmatic));

        // Лента ставится в начало уже после показа: пока окно не разложено, прокрутка команду не принимает
        // (из-за этого после закрытия на дальней странице панель открывалась пустой).
        _pullReady = false;
        _input.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _scroll.UpdateLayout();
            _scroll.ChangeView(0, Pull, null, true);
            var arm = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            arm.Tick += (_, _) =>
            {
                arm.Stop();
                if (!IsOpen) return;
                if (_scroll.HorizontalOffset > 1 || Math.Abs(_scroll.VerticalOffset - Pull) > 1) _scroll.ChangeView(0, Pull, null, true);
                int page = Math.Clamp((int)Math.Round(_scroll.HorizontalOffset / _pageWidth), 0, Math.Max(0, _pages.Count - 1));
                Ensure(page); Ensure(page + 1);
                _pullReady = true;
            };
            arm.Start();
        });
    }

    internal void DebugType(string text) => _input.Text = text;

    internal void Turn(int step)
    {
        int page = Math.Clamp(_page + step, 0, PageCount - 1);
        Ensure(page);
        _scroll.ChangeView(page * _pageWidth, null, null, false); // с плавной прокруткой
    }

    private void Fill()
    {
        string text = _input.Text.Trim();
        IEnumerable<AppEntry> apps = Apps.All;
        if (text.Length > 0)
            apps = apps.Where(a => a.Name.Contains(text, StringComparison.OrdinalIgnoreCase))
                       .OrderByDescending(a => a.Name.StartsWith(text, StringComparison.OrdinalIgnoreCase));
        _shown = apps.ToList();

        // Страницы — пустые заготовки; значки создаются, когда страница рядом с показанной.
        _strip.Children.Clear();
        _pages.Clear();
        for (int p = 0; p < PageCount; p++)
        {
            var page = new Grid { Width = _pageWidth, Height = _rows * 164, Background = Ui.Clear, Tag = "bg" };
            _pages.Add(page);
            _strip.Children.Add(page);
        }
        _page = 0;
        Ensure(0); Ensure(1);
        _scroll.ChangeView(0, null, null, true);
        Dots();
    }

    private void Ensure(int index)
    {
        if (index < 0 || index >= _pages.Count || _pages[index].Children.Count > 0) return;
        Ui.Dark = _dark;
        var grid = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        for (int c = 0; c < _cols; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        for (int r = 0; r < _rows; r++) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(164) });
        int start = index * PageSize;
        for (int i = 0; i < PageSize && start + i < _shown.Count; i++)
        {
            AppEntry app = _shown[start + i];
            Button tile = Ui.AppTile(app.Name, app.Parsing, 88, 156, () => { HidePopup(); Apps.Launch(app); }, null, e =>
            {
                bool pinned = StartPins.Find(app) != null;
                string? place = Apps.LocationOf(app);
                var items = new List<MenuEntry>
                {
                    new("\uE8E5", L.T("Открыть"), () => { HidePopup(); Apps.Launch(app); }),
                    new("\uE7EF", L.T("Запуск от имени администратора"), () => { HidePopup(); Launcher.OpenAsAdmin(app.Parsing); }),
                    MenuEntry.Rule,
                    new(pinned ? "\uE77A" : "\uE718", pinned ? L.T("Открепить от «Пуска»") : L.T("Закрепить в «Пуске»"), () =>
                    {
                        if (StartPins.Find(app) is { } pin) { StartPins.Remove(pin); Osd.Note(app.Name, L.T("откреплено")); }
                        else Osd.Note(app.Name, StartPins.AddApp(app) ? L.T("закреплено") : L.T("уже закреплено"));
                    }),
                };
                if (place != null)
                {
                    items.Add(MenuEntry.Rule);
                    items.Add(new("\uE838", L.T("Открыть расположение"), () => { HidePopup(); Launcher.Reveal(place); }));
                    items.Add(new("\uE8C8", L.T("Копировать путь"), () => Launcher.CopyText(place)));
                    items.Add(new("\uE946", L.T("Свойства"), () => { HidePopup(); Launcher.Properties(place); }));
                }
                MenuInside(e, new MenuHeader(app.Name, pinned ? L.T("закреплено") : "", app.Parsing), items);
            });
            tile.HorizontalAlignment = HorizontalAlignment.Center;
            Grid.SetColumn(tile, i % _cols);
            Grid.SetRow(tile, i / _cols);
            grid.Children.Add(tile);
        }
        _pages[index].Children.Add(grid);
    }

    private void Dots()
    {
        _dots.Children.Clear();
        int pages = PageCount;
        for (int p = 0; p < pages && pages > 1; p++)
        {
            int index = p;
            var dot = new Ellipse { Width = 8, Height = 8, Fill = Ui.Ink(_dark), Opacity = p == _page ? 1 : 0.35 };
            _dots.Children.Add(Ui.Flat(dot, () => Turn(index - _page), 10, 6, 6));
        }
    }
}

/// <summary>Компактный «Пуск»: поиск, закреплённые, недавние, питание.</summary>
internal sealed class StartPopup : GlassPopup
{
    private const double Width = 372;
    private readonly SearchBox _search = new(() => L.T("Поиск"));
    private readonly StackPanel _panel = new() { Spacing = 10, Padding = new Thickness(14) };
    private readonly StackPanel _home = new() { Spacing = 10 };
    private RECT _dock;

    public StartPopup()
    {
        Radius = 26;
        _search.Max = 7;
        _search.Close = HidePopup;
        _search.Updated = Refit;
        _search.Input.FontSize = 16;
    }

    private RECT Place(int w, int h)
    {
        int gap = (int)(10 * Scale);
        int x = Math.Max(Screen.Left + gap, _dock.Left);
        int bottom = _dock.Top - gap;
        return new RECT { Left = x, Top = bottom - h, Right = x + w, Bottom = bottom };
    }

    public void Toggle(RECT dockRect, bool dark)
    {
        bool wasOpen = IsOpen, justClosed = JustClosed;
        if (!BeginToggle(dark)) { Log.Write($"Поиск: вызов — {(wasOpen ? "закрыт" : justClosed ? "пропущен (только что закрылся)" : "не открыт")}"); return; }
        Log.Write("Поиск: вызов — открывается");
        _search.Dark = dark;
        _dock = dockRect;
        _search.Reset();
        _panel.Children.Clear();
        _home.Children.Clear();

        Grid row = _search.InputRow(44);
        var field = new Border { Background = Ui.Press, CornerRadius = new CornerRadius(14), Padding = new Thickness(14, 0, 6, 0), Child = row };
        _panel.Children.Add(field);
        if (_search.Results.Parent is Panel old) old.Children.Remove(_search.Results);
        _panel.Children.Add(_search.Results);
        _panel.Children.Add(_home);

        // Закреплённые
        List<PinnedApp> pinned = App.Settings.Pinned.Take(12).ToList();
        if (pinned.Count > 0)
        {
            _home.Children.Add(Section(L.T("Закреплённые")));
            var grid = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 86, ItemHeight = 92, MaximumRowsOrColumns = 4 };
            foreach (PinnedApp app in pinned)
            {
                Button? tile = null;
                tile = Ui.AppTile(app.Name, app.Icon, 40, 78, () => { HidePopup(); Launcher.OpenLaunchString(app.Launch); }, null, e =>
                {
                    bool file = File.Exists(app.Launch);
                    var items = new List<MenuEntry> { new("\uE8E5", L.T("Открыть"), () => { HidePopup(); Launcher.OpenLaunchString(app.Launch); }) };
                    if (file) items.Add(new("\uE7EF", L.T("Запуск от имени администратора"), () => { HidePopup(); Launcher.OpenAsAdmin(app.Launch); }));
                    if (file) items.Add(new("\uE838", L.T("Открыть расположение"), () => { HidePopup(); Launcher.Reveal(app.Launch); }));
                    items.Add(MenuEntry.Rule);
                    items.Add(new("\uE75B", L.T("Показывать в доке"), () => { app.StartOnly = !app.StartOnly; App.Settings.Save(); App.ReloadDocks(); }) { Checked = !app.StartOnly });
                    items.Add(new("\uE77A", L.T("Открепить от «Пуска»"), () =>
                    {
                        App.Settings.Pinned.RemoveAll(p => p.Key == app.Key);
                        App.Settings.Save();
                        if (tile != null) grid.Children.Remove(tile);
                        App.ReloadDocks();
                        Log.Write("Пуск: откреплено — " + app.Name);
                    }));
                    MenuInside(e, new MenuHeader(app.Name, "", app.Icon), items);
                });
                grid.Children.Add(tile);
            }
            _home.Children.Add(grid);
        }

        // Недавние файлы
        var recent = RecentFiles(5);
        if (recent.Count > 0)
        {
            _home.Children.Add(Section(L.T("Недавние")));
            var list = new StackPanel();
            foreach (var (name, link, time) in recent)
            {
                var result = new SearchResult { Name = name, Detail = time, IconSource = link };
                list.Children.Add(Ui.ResultRow(result, false, () => { HidePopup(); Launcher.Open(link); }));
            }
            _home.Children.Add(list);
        }

        // Низ: все приложения и питание
        _home.Children.Add(Ui.Divider());
        var foot = new Grid { ColumnSpacing = 4 };
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 3; i++) foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Button all = Ui.Pill(L.T("Все приложения"), false, dark, () => { HidePopup(); App.Launchpad.Toggle(); }, 36);
        all.HorizontalAlignment = HorizontalAlignment.Left;
        foot.Children.Add(all);
        AddPower(foot, 1, "\uE708", L.T("Сон"), () => Launcher.Open("rundll32.exe", "powrprof.dll,SetSuspendState 0,1,0"));
        AddPower(foot, 2, "\uE72C", L.T("Перезагрузка"), () => Launcher.Open("shutdown.exe", "/r /t 0"));
        AddPower(foot, 3, "\uE7E8", L.T("Выключение"), () => Launcher.Open("shutdown.exe", "/s /t 0"));
        _home.Children.Add(foot);

        _home.Visibility = Visibility.Visible;
        Present(_panel, Width, 460, Place, dark);
        _search.Focus();
    }

    private static TextBlock Section(string title)
    {
        TextBlock text = Ui.Text(title, 13, false, 0.65);
        text.Margin = new Thickness(6, 2, 0, 0);
        return text;
    }

    /// <summary>Кнопка питания: первое нажатие спрашивает, второе выполняет.</summary>
    private void AddPower(Grid foot, int column, string glyph, string title, Action action)
    {
        bool armed = false;
        Button? button = null;
        button = Ui.Flat(Ui.Icon(glyph, 16), () =>
        {
            if (armed) { HidePopup(); action(); return; }
            armed = true;
            button!.Content = Ui.Text(title + "?", 13, true);
        }, 18, 11, 9);
        ToolTipService.SetToolTip(button, title);
        Grid.SetColumn(button, column);
        foot.Children.Add(button);
    }

    internal void DebugType(string text) => _search.Input.Text = text;

    private void Refit()
    {
        bool searching = _search.Items.Count > 0 || _search.Input.Text.Trim().Length > 0;
        _home.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        _panel.UpdateLayout();
        _panel.Measure(new Windows.Foundation.Size(Width, double.PositiveInfinity));
        ResizeTo(Width, Math.Max(80, _panel.DesiredSize.Height), Place);
    }

    private static List<(string name, string link, string time)> RecentFiles(int count)
    {
        var list = new List<(string, string, string)>();
        try
        {
            string dir = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
            if (dir.Length == 0 || !Directory.Exists(dir))
                dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Recent");
            foreach (FileInfo file in new DirectoryInfo(dir).EnumerateFiles("*.lnk").OrderByDescending(f => f.LastWriteTime).Take(40))
            {
                string name = System.IO.Path.GetFileNameWithoutExtension(file.Name);
                string ext = System.IO.Path.GetExtension(name);
                if (ext.Length < 2 || ext.Length > 6) continue; // папки и служебные записи пропускаем: у файлов есть расширение
                string stamp = file.LastWriteTime.Date == DateTime.Today ? file.LastWriteTime.ToString("HH:mm") : file.LastWriteTime.ToString("d MMM");
                list.Add((name, file.FullName, stamp));
                if (list.Count >= count) break;
            }
        }
        catch (Exception ex) { Log.Write("Недавние файлы: " + ex.Message); }
        return list;
    }
}
