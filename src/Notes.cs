using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>Одна заметка на рабочем столе: что хранится в файле.</summary>
public sealed class NoteData
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public int X { get; set; }
    public int Y { get; set; }
    public int Color { get; set; }
    public string Rtf { get; set; } = "";
    public string? Place { get; set; }
    public List<string> Links { get; set; } = new();
}

/// <summary>Заметки на рабочем столе: список, хранение, создание и удаление.</summary>
internal static class Notes
{
    private static readonly List<NoteWindow> Windows = new();
    private static List<NoteData> _data = new();
    private static DispatcherTimer? _saveTimer;

    private static string FilePath => System.IO.Path.Combine(Settings.Folder, "notes.json");

    public static IEnumerable<NoteWindow> All => Windows;

    public static RECT WorkOf(IntPtr monitor)
    {
        var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(monitor, ref info);
        return info.rcWork;
    }

    public static void Load()
    {
        try
        {
            if (File.Exists(FilePath))
                _data = JsonSerializer.Deserialize<List<NoteData>>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (Exception ex) { Log.Write("Заметки: не прочитан файл — " + ex.Message); }
        foreach (NoteData d in _data) Open(d, false);
        Log.Write("Заметки: загружено " + _data.Count);
    }

    private static void Open(NoteData d, bool focus)
    {
        try
        {
            var window = new NoteWindow(d);
            Windows.Add(window);
            window.Present(focus);
        }
        catch (Exception ex) { Log.Write("Заметки: окно не создано — " + ex); }
    }

    /// <summary>Новая заметка на мониторе с курсором.</summary>
    public static void New()
    {
        GetCursorPos(out POINT cursor);
        RECT area = WorkOf(MonitorFromPoint(cursor, 2));
        int step = (_data.Count % 8) * 34;
        var d = new NoteData { X = area.Left + 90 + step, Y = area.Top + 70 + step, Color = _data.Count % NoteWindow.PaperColors.Length };
        _data.Add(d);
        Open(d, true);
        SaveSoon();
    }

    public static void Remove(NoteWindow window)
    {
        _data.Remove(window.Data);
        Windows.Remove(window);
        try { window.Close(); } catch { }
        SaveNow();
    }

    /// <summary>Поднять все заметки поверх окон (сами они живут на уровне рабочего стола).</summary>
    public static void ShowAll()
    {
        foreach (NoteWindow w in Windows) w.Raise();
    }

    /// <summary>Пересоздать окна, например после смены стиля.</summary>
    public static void Reload()
    {
        foreach (NoteWindow w in Windows.ToList()) { w.Flush(); try { w.Close(); } catch { } }
        Windows.Clear();
        SaveNow();
        foreach (NoteData d in _data) Open(d, false);
    }

    public static void SaveSoon()
    {
        if (_saveTimer == null)
        {
            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            _saveTimer.Tick += (_, _) => { _saveTimer!.Stop(); SaveNow(); };
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public static void SaveNow()
    {
        try
        {
            foreach (NoteWindow w in Windows) w.Flush();
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_data, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Log.Write("Заметки: не сохранено — " + ex.Message); }
    }

    public static async Task<string?> PickFileAsync(IntPtr owner)
    {
        try
        {
            var picker = new global::Windows.Storage.Pickers.FileOpenPicker { SuggestedStartLocation = global::Windows.Storage.Pickers.PickerLocationId.Desktop };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, owner);
            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        }
        catch (Exception ex) { Log.Write("Заметки, выбор файла: " + ex.Message); return null; }
    }
}

/// <summary>
/// Окно одной заметки. Лежит на уровне рабочего стола (под обычными окнами), размер подстраивается под текст.
/// Два вида: «бумажный» (листок со скотчем и рваным краем) и «системный» (стекло, как у панелей оболочки).
/// </summary>
internal sealed class NoteWindow : Window
{
    public static readonly Color[] PaperColors =
    {
        Color.FromArgb(255, 0xFA, 0xF6, 0xD0), // жёлтый
        Color.FromArgb(255, 0xFF, 0xFF, 0xFF), // белый
        Color.FromArgb(255, 0xF2, 0xE8, 0xD5), // кремовый
        Color.FromArgb(255, 0xE6, 0xE0, 0xEE), // сиреневый
        Color.FromArgb(255, 0xFB, 0xED, 0xE4), // розовый
        Color.FromArgb(255, 0xEE, 0xEF, 0xEF), // серый
    };
    private static readonly Color[] TapeColors =
    {
        Color.FromArgb(0xB0, 0xE8, 0xA0, 0x90), Color.FromArgb(0xB0, 0x8F, 0xBF, 0xD8), Color.FromArgb(0xB0, 0xC8, 0xA8, 0xD0), Color.FromArgb(0xB0, 0x9D, 0xB8, 0x8A),
    };

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern IntPtr SendNote(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);

    public NoteData Data { get; }
    public IntPtr Hwnd { get; }

    private readonly bool _paper;
    private readonly bool _dark;
    private readonly double _pad;
    private readonly Canvas _canvas = new();
    private readonly Grid _frame = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly Border _card = new();
    private readonly Polygon _torn = new();
    private readonly RichEditBox _box = new();
    private readonly StackPanel _footer = new() { Spacing = 2 };
    private readonly StackPanel _tools = new() { Spacing = 0, Visibility = Visibility.Collapsed };
    private readonly SolidColorBrush _ink;
    private bool _loaded, _dirty;
    private double _width = 230;

    public NoteWindow(NoteData data)
    {
        Data = data;
        _paper = App.Settings.NotesStyle != "system";
        _dark = !_paper && (App.Dock?.IsDark ?? true);
        _pad = _paper ? 16 : 0;
        _ink = new SolidColorBrush(_dark ? Color.FromArgb(255, 0xEC, 0xED, 0xED) : Color.FromArgb(255, 0x24, 0x25, 0x28));

        Hwnd = PanelWindow.Setup(this, rounded: false);
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p) p.IsAlwaysOnTop = false;
        if (_paper) SystemBackdrop = new TransparentBackdrop(Hwnd);
        else
        {
            var glass = new GlassBackdrop();
            SystemBackdrop = glass;
            glass.SetDark(_dark);
        }

        Build();
        _canvas.Children.Add(_frame);
        Content = _canvas;
        _canvas.RequestedTheme = _dark ? ElementTheme.Dark : ElementTheme.Light;

        _frame.SizeChanged += (_, _) => Resize();
        Activated += (_, e) =>
        {
            bool active = e.WindowActivationState != WindowActivationState.Deactivated;
            _tools.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            if (!active) { Sink(); Flush(); Notes.SaveSoon(); }
        };
        Closed += (_, _) => _loaded = false;
    }

    // ---------- построение ----------

    private void Build()
    {
        var sheet = new Grid();
        sheet.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        sheet.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var stack = new StackPanel();

        // Верхняя полоска: за неё заметку перетаскивают.
        var grip = new Grid { Height = _paper ? 26 : 22, Background = new SolidColorBrush(Colors.Transparent) };
        if (!_paper)
            grip.Children.Add(new Rectangle { Width = 34, Height = 4, RadiusX = 2, RadiusY = 2, Fill = _ink, Opacity = 0.25, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        Draggable(grip);
        ToolTipService.SetToolTip(grip, L.T("Перетащить заметку"));
        stack.Children.Add(grip);

        // Текст
        var clear = new SolidColorBrush(Colors.Transparent);
        foreach (string key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBackgroundDisabled",
                     "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused", "TextControlBorderBrushDisabled" })
        {
            _box.Resources[key] = clear;
        }
        foreach (string key in new[] { "TextControlForeground", "TextControlForegroundPointerOver", "TextControlForegroundFocused" })
            _box.Resources[key] = _ink;
        _box.Resources["TextControlBorderThemeThickness"] = new Thickness(0);
        _box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        _box.BorderThickness = new Thickness(0);
        _box.Background = clear;
        _box.Foreground = _ink;
        _box.FontSize = 14 * Ui.Scale;
        _box.TextWrapping = TextWrapping.Wrap;
        _box.AcceptsReturn = true;
        _box.IsSpellCheckEnabled = false;
        _box.MinHeight = 96;
        _box.Padding = new Thickness(14, 2, 14, 8);
        _box.PlaceholderText = L.T("Заметка…");
        _box.SelectionFlyout = null;
        _box.ContextFlyout = null;
        _box.TextChanged += (_, _) =>
        {
            if (!_loaded) return;
            _dirty = true;
            Fit();
            Notes.SaveSoon();
        };
        stack.Children.Add(_box);

        _footer.Margin = new Thickness(10, 0, 10, 6);
        stack.Children.Add(_footer);

        BuildTools();
        stack.Children.Add(_tools);

        _card.Child = stack;
        if (_paper)
        {
            _card.Background = new SolidColorBrush(PaperColor);
            _card.CornerRadius = new CornerRadius(2, 2, 0, 0);
            // Рваный нижний край.
            _torn.Fill = new SolidColorBrush(PaperColor);
            _torn.Height = 7;
            _torn.Stretch = Stretch.Fill;
            _torn.HorizontalAlignment = HorizontalAlignment.Stretch;
            _torn.Margin = new Thickness(0, -0.5, 0, 0);
            var random = new Random(Data.Id.GetHashCode());
            var points = new PointCollection { new global::Windows.Foundation.Point(0, 0), new global::Windows.Foundation.Point(100, 0) };
            for (double x = 100; x >= 0; x -= 1.6 + random.NextDouble() * 2.2)
                points.Add(new global::Windows.Foundation.Point(x, 2.5 + random.NextDouble() * 4));
            points.Add(new global::Windows.Foundation.Point(0, 4));
            _torn.Points = points;
            Grid.SetRow(_torn, 1);
            sheet.Children.Add(_torn);

            // Тень листка.
            try
            {
                sheet.Shadow = new ThemeShadow();
                sheet.Translation = new System.Numerics.Vector3(0, 0, 14);
            }
            catch { }
        }
        else
        {
            _card.CornerRadius = new CornerRadius(16);
            _card.BorderThickness = new Thickness(1);
            _card.BorderBrush = new SolidColorBrush(_dark ? Color.FromArgb(0x30, 255, 255, 255) : Color.FromArgb(0x26, 20, 22, 26));
        }
        sheet.Children.Add(_card);
        sheet.Margin = new Thickness(_pad, _paper ? _pad + 4 : 0, _pad, _pad);
        _frame.Children.Add(sheet);

        if (_paper)
        {
            // Кусочек скотча сверху; за него тоже можно перетаскивать.
            var random = new Random(Data.Id.GetHashCode() ^ 0x5F3759);
            var tape = new Rectangle
            {
                Width = 62, Height = 20,
                Fill = new SolidColorBrush(TapeColors[random.Next(TapeColors.Length)]),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(random.Next(-30, 31), _pad - 6, 0, 0),
                RenderTransformOrigin = new global::Windows.Foundation.Point(0.5, 0.5),
                RenderTransform = new RotateTransform { Angle = random.Next(-9, 10) },
            };
            Draggable(tape);
            _frame.Children.Add(tape);
        }

        BuildFooter();
    }

    private Color PaperColor => PaperColors[Math.Abs(Data.Color) % PaperColors.Length];

    private Button Tool(FrameworkElement content, string tip, Action click)
    {
        Button b = Ui.Flat(content, click, 8, 0, 0);
        b.Width = 30;
        b.Height = 28;
        b.IsTabStop = false;
        b.AllowFocusOnInteraction = false; // текст не теряет ни курсор, ни выделение
        b.Foreground = _ink;
        ToolTipService.SetToolTip(b, tip);
        return b;
    }

    private TextBlock Letter(string text) => new() { Text = text, FontSize = 14, Foreground = _ink, HorizontalAlignment = HorizontalAlignment.Center };

    private FontIcon Glyph(string glyph) => new() { Glyph = glyph, FontSize = 13, Foreground = _ink };

    private void BuildTools()
    {
        ITextSelection Sel() => _box.Document.Selection;
        var format = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        TextBlock bold = Letter("B"); bold.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        TextBlock italic = Letter("I"); italic.FontStyle = global::Windows.UI.Text.FontStyle.Italic;
        TextBlock under = Letter("U"); under.TextDecorations = global::Windows.UI.Text.TextDecorations.Underline;
        TextBlock strike = Letter("S"); strike.TextDecorations = global::Windows.UI.Text.TextDecorations.Strikethrough;
        TextBlock head = Letter("H"); head.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; head.FontSize = 16;
        TextBlock body = Letter("T"); body.FontSize = 12;
        format.Children.Add(Tool(bold, L.T("Жирный"), () => Sel().CharacterFormat.Bold = FormatEffect.Toggle));
        format.Children.Add(Tool(italic, L.T("Курсив"), () => Sel().CharacterFormat.Italic = FormatEffect.Toggle));
        format.Children.Add(Tool(under, L.T("Подчёркнутый"), () =>
            Sel().CharacterFormat.Underline = Sel().CharacterFormat.Underline == UnderlineType.Single ? UnderlineType.None : UnderlineType.Single));
        format.Children.Add(Tool(strike, L.T("Зачёркнутый"), () => Sel().CharacterFormat.Strikethrough = FormatEffect.Toggle));
        format.Children.Add(Tool(head, L.T("Заголовок"), () => Paragraph(true)));
        format.Children.Add(Tool(body, L.T("Основной текст"), () => Paragraph(false)));

        var insert = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        insert.Children.Add(Tool(Glyph("\uE823"), L.T("Метка времени"), () => Sel().TypeText(DateTime.Now.ToString("dd.MM.yyyy HH:mm"))));
        insert.Children.Add(Tool(Glyph("\uE707"), L.T("Место"), TogglePlace));
        insert.Children.Add(Tool(Glyph("\uE71B"), L.T("Ярлык на файл"), () => _ = AddLinkAsync()));
        if (_paper) insert.Children.Add(Tool(Glyph("\uE790"), L.T("Цвет листка"), NextColor));
        insert.Children.Add(Tool(Glyph("\uE710"), L.T("Новая заметка"), Notes.New));
        insert.Children.Add(Tool(Glyph("\uE74D"), L.T("Удалить заметку"), () => Notes.Remove(this)));

        _tools.Children.Add(new Rectangle { Height = 1, Fill = _ink, Opacity = 0.12, Margin = new Thickness(10, 0, 10, 2) });
        _tools.Children.Add(format);
        _tools.Children.Add(insert);
        _tools.Margin = new Thickness(0, 0, 0, 4);
    }

    /// <summary>Абзац с курсором становится заголовком или основным текстом.</summary>
    private void Paragraph(bool title)
    {
        ITextSelection sel = _box.Document.Selection;
        ITextRange range = _box.Document.GetRange(sel.StartPosition, sel.EndPosition);
        range.Expand(TextRangeUnit.Paragraph);
        range.CharacterFormat.Size = (float)((title ? 15.5 : 10.5) * Ui.Scale);
        range.CharacterFormat.Bold = title ? FormatEffect.On : FormatEffect.Off;
        // Тем же видом продолжается набор с места курсора.
        sel.CharacterFormat.Size = range.CharacterFormat.Size;
        sel.CharacterFormat.Bold = range.CharacterFormat.Bold;
    }

    private void NextColor()
    {
        Data.Color = (Data.Color + 1) % PaperColors.Length;
        var brush = new SolidColorBrush(PaperColor);
        _card.Background = brush;
        _torn.Fill = brush;
        Notes.SaveSoon();
    }

    private void TogglePlace()
    {
        if (Data.Place == null)
        {
            string place = App.Settings.WeatherPlace;
            Data.Place = place.Length > 0 ? place : "";
        }
        else Data.Place = null;
        BuildFooter();
        Notes.SaveSoon();
    }

    private async Task AddLinkAsync()
    {
        string? path = await Notes.PickFileAsync(Hwnd);
        if (path == null) return;
        if (!Data.Links.Contains(path)) Data.Links.Add(path);
        BuildFooter();
        Notes.SaveSoon();
    }

    private void BuildFooter()
    {
        _footer.Children.Clear();
        var clear = new SolidColorBrush(Colors.Transparent);
        if (Data.Place != null)
        {
            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            FontIcon pin = Glyph("\uE707");
            pin.Opacity = 0.7;
            pin.Margin = new Thickness(4, 0, 0, 0);
            row.Children.Add(pin);
            var place = new TextBox
            {
                Text = Data.Place, PlaceholderText = L.T("Место"), FontSize = 12 * Ui.Scale, BorderThickness = new Thickness(0), Background = clear,
                Foreground = _ink, MinHeight = 0, Padding = new Thickness(4, 3, 4, 3), IsSpellCheckEnabled = false,
            };
            foreach (string key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused",
                         "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused" })
            {
                place.Resources[key] = clear;
            }
            foreach (string key in new[] { "TextControlForeground", "TextControlForegroundPointerOver", "TextControlForegroundFocused" })
                place.Resources[key] = _ink;
            place.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
            place.TextChanged += (_, _) => { Data.Place = place.Text; Notes.SaveSoon(); };
            Grid.SetColumn(place, 1);
            row.Children.Add(place);
            _footer.Children.Add(row);
        }
        foreach (string link in Data.Links.ToList())
        {
            var image = new Image { Width = 16, Height = 16 };
            var name = new TextBlock
            {
                Text = System.IO.Path.GetFileName(link), FontSize = 12 * Ui.Scale, Foreground = _ink, TextTrimming = TextTrimming.CharacterEllipsis,
                TextDecorations = global::Windows.UI.Text.TextDecorations.Underline, VerticalAlignment = VerticalAlignment.Center,
            };
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            content.Children.Add(image);
            content.Children.Add(name);
            Button open = Ui.Flat(content, () => Launcher.Open(link), 8, 4, 3);
            open.IsTabStop = false;
            open.HorizontalAlignment = HorizontalAlignment.Left;
            open.MaxWidth = 380;
            ToolTipService.SetToolTip(open, link);
            open.RightTapped += (_, e) =>
            {
                e.Handled = true;
                Menu.Show(Menu.Cursor(), App.TopBar?.IsDark ?? true, new MenuHeader(System.IO.Path.GetFileName(link), "", link), new List<MenuEntry>
                {
                    new("\uE8E5", L.T("Открыть"), () => Launcher.Open(link)),
                    new("\uE838", L.T("Открыть расположение"), () => Launcher.Reveal(link)),
                    new("\uE8C8", L.T("Копировать путь"), () => Launcher.CopyText(link)),
                    MenuEntry.Rule,
                    new("\uE711", L.T("Убрать ярлык из заметки"), () => { Data.Links.Remove(link); BuildFooter(); Notes.SaveSoon(); }),
                });
            };
            _ = Ui.LoadIconAsync(image, link, 32);
            _footer.Children.Add(open);
        }
        _footer.Visibility = _footer.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Fit();
    }

    // ---------- размер и место ----------

    /// <summary>Ширина листка по самой длинной строке: короткая заметка — маленький листок, длинная строка — широкая полоска.</summary>
    private void Fit()
    {
        string text = "";
        try { _box.Document.GetText(TextGetOptions.None, out text); } catch { }
        int longest = 0;
        foreach (string line in text.Split('\r', '\n')) longest = Math.Max(longest, line.Length);
        double want = Math.Clamp(longest * 8.2 * Ui.Scale + 44, 230, 460);
        foreach (string link in Data.Links) want = Math.Max(want, Math.Min(460, System.IO.Path.GetFileName(link).Length * 7.4 + 70));
        if (Math.Abs(want - _width) < 6 && !double.IsNaN(_frame.Width)) return;
        _width = want;
        _frame.Width = _width + _pad * 2;
    }

    private void Resize()
    {
        if (_frame.ActualWidth < 10 || _frame.ActualHeight < 10) return;
        double scale = PanelWindow.ScaleOf(Hwnd);
        int w = (int)Math.Ceiling(_frame.ActualWidth * scale), h = (int)Math.Ceiling(_frame.ActualHeight * scale);
        AppWindow.MoveAndResize(new global::Windows.Graphics.RectInt32(Data.X, Data.Y, w, h));
        if (!_paper) PanelWindow.Round(Hwnd, w, h, 16 * scale);
    }

    public void Present(bool focus)
    {
        // Заметка не должна оказаться за пределами мониторов (например, второй монитор отключили).
        RECT area = Notes.WorkOf(MonitorFromPoint(new POINT { X = Data.X + 40, Y = Data.Y + 20 }, 2));
        Data.X = Math.Clamp(Data.X, area.Left, Math.Max(area.Left, area.Right - 120));
        Data.Y = Math.Clamp(Data.Y, area.Top, Math.Max(area.Top, area.Bottom - 80));

        AppWindow.MoveAndResize(new global::Windows.Graphics.RectInt32(Data.X, Data.Y, 300, 220));
        ShowWindow(Hwnd, 4 /* SW_SHOWNOACTIVATE */);
        try
        {
            if (Data.Rtf.Length > 0)
            {
                _box.Document.SetText(TextSetOptions.FormatRtf, Data.Rtf);
                // Цвет текста — по текущему стилю: заметка могла быть написана в другом.
                ITextRange all = _box.Document.GetRange(0, TextConstants.MaxUnitCount);
                all.CharacterFormat.ForegroundColor = _ink.Color;
            }
        }
        catch (Exception ex) { Log.Write("Заметки: текст не загружен — " + ex.Message); }
        _loaded = true;
        _frame.Width = double.NaN;
        Fit();
        if (focus)
        {
            Activate();
            StartTyping();
        }
        else Sink();
    }

    /// <summary>
    /// Новая заметка сразу готова к набору. Поле принимает фокус только после того, как появилось на экране,
    /// а окно — после закрытия поиска, из которого его вызвали, поэтому пробуем несколько раз подряд.
    /// </summary>
    private async void StartTyping()
    {
        try
        {
            GlassPopup.SyncLayout(); // язык ввода — тот же, что был в активном окне
            for (int i = 0; i < 10 && _loaded; i++)
            {
                if (GetForegroundWindow() != Hwnd) GlassPopup.ForceForeground(Hwnd);
                if (_box.IsLoaded)
                {
                    _box.Focus(FocusState.Programmatic);
                    if (i > 0 && _box.FocusState != FocusState.Unfocused && GetForegroundWindow() == Hwnd) return;
                }
                await Task.Delay(40);
            }
            Log.Write("Заметки: поле не получило фокус");
        }
        catch (Exception ex) { Log.Write("Заметки, фокус: " + ex.Message); }
    }

    /// <summary>Записать текст окна в данные.</summary>
    public void Flush()
    {
        if (!_dirty || !_loaded) return;
        try
        {
            _box.Document.GetText(TextGetOptions.None, out string plain);
            if (plain.Trim('\r', '\n', ' ').Length == 0) Data.Rtf = "";
            else { _box.Document.GetText(TextGetOptions.FormatRtf, out string rtf); Data.Rtf = rtf; }
            _dirty = false;
        }
        catch (Exception ex) { Log.Write("Заметки: текст не прочитан — " + ex.Message); }
    }

    /// <summary>
    /// Перетаскивание за элемент: окно идёт за курсором сразу, с первого движения
    /// (системное перетаскивание за заголовок начиналось с заметной задержкой).
    /// </summary>
    private void Draggable(UIElement handle)
    {
        bool dragging = false;
        POINT from = default;
        int startX = 0, startY = 0;
        handle.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            dragging = handle.CapturePointer(e.Pointer);
            GetCursorPos(out from);
            startX = Data.X; startY = Data.Y;
            e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            if (!dragging) return;
            GetCursorPos(out POINT now);
            Data.X = startX + now.X - from.X;
            Data.Y = startY + now.Y - from.Y;
            SetWindowPos(Hwnd, IntPtr.Zero, Data.X, Data.Y, 0, 0, 0x0015 /* NOSIZE | NOZORDER | NOACTIVATE */);
        };
        void End(Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (!dragging) return;
            dragging = false;
            handle.ReleasePointerCapture(e.Pointer);
            Notes.SaveSoon();
        }
        handle.PointerReleased += (_, e) => End(e);
        handle.PointerCanceled += (_, e) => End(e);
        handle.PointerCaptureLost += (_, _) => { if (dragging) { dragging = false; Notes.SaveSoon(); } };
    }

    /// <summary>На уровень рабочего стола: под все обычные окна.</summary>
    private void Sink() => SetWindowPos(Hwnd, new IntPtr(1) /* HWND_BOTTOM */, 0, 0, 0, 0, 0x0013 /* NOSIZE | NOMOVE | NOACTIVATE */);

    public void Raise() => SetWindowPos(Hwnd, IntPtr.Zero /* HWND_TOP */, 0, 0, 0, 0, 0x0013);
}
