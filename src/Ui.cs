using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace SpaceDesk;

/// <summary>Мелкие строительные блоки интерфейса в одном стиле.</summary>
internal static class Ui
{
    // Полупрозрачный серый одинаково читается и на светлом, и на тёмном стекле.
    /// <summary>Для какой темы сейчас строится интерфейс. Выставляется перед построением каждой панели.</summary>
    public static bool Dark;

    // Подложка «нажатого»: на светлом стекле затемняет, на тёмном высветляет.
    /// <summary>Масштаб текста из параметров.</summary>
    public static double Scale => Math.Clamp(App.Settings.TextScale, 0.8, 1.5);

    public static SolidColorBrush Press => new(Dark ? Color.FromArgb(0x24, 255, 255, 255) : Color.FromArgb(0x1C, 20, 22, 26));
    public static SolidColorBrush Line => new(Dark ? Color.FromArgb(0x30, 255, 255, 255) : Color.FromArgb(0x26, 20, 22, 26));
    public static SolidColorBrush Clear => new(Colors.Transparent);
    private static readonly Color[] Accents =
    {
        Color.FromArgb(255, 0x4D, 0xA3, 0xFF), Color.FromArgb(255, 0xB9, 0x7B, 0xFF), Color.FromArgb(255, 0x3D, 0xDC, 0x84), Color.FromArgb(255, 0xFF, 0xB0, 0x2E),
        Color.FromArgb(255, 0xFF, 0x6B, 0x6B), Color.FromArgb(255, 0x2E, 0xD3, 0xC6), Color.FromArgb(255, 0xFF, 0x7A, 0xC6), Color.FromArgb(255, 0xFF, 0xD6, 0x4D),
    };

    /// <summary>Цветной акцент по имени (у одного имени цвет всегда один). null — цвета в настройках выключены.</summary>
    public static SolidColorBrush? Accent(string key)
    {
        if (!App.Settings.Colorful) return null;
        int index = key switch { "cpu" => 0, "ram" => 1, "down" => 2, "up" => 3, "calendar" => 4, "clipboard" => 5, "notify" => 6, "weather" => 7, "music" => 2, "shelf" => 3, "network" => 2, "system" => 0, _ => -1 };
        if (index < 0) { int hash = 0; foreach (char c in key) hash = hash * 31 + c; index = (hash & 0x7FFFFFFF) % Accents.Length; }
        return new SolidColorBrush(Accents[index]);
    }

    public static SolidColorBrush Ink(bool dark) => new(dark ? Color.FromArgb(255, 0xEC, 0xED, 0xED) : Color.FromArgb(255, 0x17, 0x18, 0x1A));
    public static SolidColorBrush Paper(bool dark) => new(dark ? Color.FromArgb(255, 0x1B, 0x1C, 0x1F) : Color.FromArgb(255, 0xFF, 0xFF, 0xFF));
    public static SolidColorBrush Warn(bool dark) => new(dark ? Color.FromArgb(255, 0xF2, 0xA2, 0x5C) : Color.FromArgb(255, 0xB4, 0x50, 0x0A));
    public static SolidColorBrush Good(bool dark) => new(dark ? Color.FromArgb(255, 0x45, 0xC8, 0x91) : Color.FromArgb(255, 0x1C, 0x8A, 0x5E));

    public static TextBlock Text(string text, double size = 14, bool bold = false, double opacity = 1) => new()
    {
        Text = text,
        FontSize = size * Scale,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        Opacity = opacity,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    /// <summary>Плавное появление: элемент приезжает со сдвигом и проявляется. toOpacity = 0 — наоборот, уезжает.</summary>
    public static void Slide(UIElement element, double fromX, double fromY, double toX, double toY, double fromOpacity, double toOpacity, int ms = 280, int delayMs = 0, Action? done = null)
    {
        var move = new TranslateTransform { X = fromX, Y = fromY };
        element.RenderTransform = move;
        element.Opacity = fromOpacity;
        var story = new Storyboard();
        void Add(DependencyObject target, string property, double to)
        {
            var animation = new DoubleAnimation
            {
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                BeginTime = TimeSpan.FromMilliseconds(delayMs),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            story.Children.Add(animation);
        }
        Add(move, "X", toX);
        Add(move, "Y", toY);
        Add(element, "Opacity", toOpacity);
        if (done != null) story.Completed += (_, _) => done();
        story.Begin();
    }

    /// <summary>Значок батареи: контур, заполнение по заряду и, если нужно, число внутри.</summary>
    public static FrameworkElement Battery(int percent, bool charging, bool numberInside, bool dark)
    {
        SolidColorBrush ink = Ink(dark);
        var body = new Grid { Width = 27, Height = 14 };
        body.Children.Add(new Border { BorderBrush = ink, BorderThickness = new Thickness(1.2), CornerRadius = new CornerRadius(4), Opacity = 0.75 });
        body.Children.Add(new Border
        {
            Width = Math.Max(2, (27 - 5) * Math.Clamp(percent, 0, 100) / 100.0),
            Margin = new Thickness(2.5),
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = percent <= 20 && !charging ? Warn(dark) : charging ? Good(dark) : ink,
            Opacity = numberInside ? 0.38 : 0.9,
        });
        if (numberInside)
            body.Children.Add(new TextBlock
            {
                Text = percent.ToString(),
                FontSize = 9.5,
                FontWeight = FontWeights.Bold,
                Foreground = ink,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(body);
        row.Children.Add(new Border { Width = 2, Height = 5, CornerRadius = new CornerRadius(0, 1, 1, 0), Background = ink, Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(1, 0, 0, 0) });
        return row;
    }

    /// <summary>Поле ввода без собственной рамки и фона: его оформляет панель вокруг.</summary>
    public static TextBox Plain(TextBox box)
    {
        foreach (string key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused",
                                       "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused" })
            box.Resources[key] = Clear;
        box.BorderThickness = new Thickness(0);
        box.Background = Clear;
        return box;
    }

    public static FontIcon Icon(string glyph, double size = 16) => new() { Glyph = glyph, FontSize = size };

    /// <summary>Wi-Fi: дуги по силе сигнала (1…4), остальные бледные.</summary>
    public static Grid Wifi(int bars, double size, bool dark)
    {
        var grid = new Grid { VerticalAlignment = VerticalAlignment.Center, Width = size, Height = size };
        FontIcon all = Icon("\uE701", size), part = Icon(bars <= 1 ? "\uE872" : bars == 2 ? "\uE873" : bars == 3 ? "\uE874" : "\uE701", size);
        all.Opacity = 0.28;
        all.Foreground = part.Foreground = Ink(dark);
        grid.Children.Add(all);
        grid.Children.Add(part);
        return grid;
    }

    /// <summary>Значок сети: кабель, Wi-Fi с силой сигнала или перечёркнутый — связи нет.</summary>
    public static FrameworkElement Net(NetState.Link kind, int bars, double size, bool dark)
    {
        if (kind == NetState.Link.Cable) return Icon("\uE839", size);
        if (kind == NetState.Link.Wifi) return Wifi(bars, size, dark);
        var grid = new Grid { VerticalAlignment = VerticalAlignment.Center, Width = size, Height = size };
        FontIcon faint = Icon("\uE701", size);
        faint.Opacity = 0.45;
        grid.Children.Add(faint);
        grid.Children.Add(new Line { X1 = 1, Y1 = 1, X2 = size - 1, Y2 = size - 1, Stroke = Ink(dark), StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        return grid;
    }

    public static Button Flat(object content, Action click, double radius = 12, double padH = 10, double padV = 6)
    {
        var button = new Button
        {
            Content = content,
            Background = Clear,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(padH, padV, padH, padV),
            CornerRadius = new CornerRadius(radius),
            MinWidth = 0,
            MinHeight = 0,
        };
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>Строка меню во всю ширину: значок, подпись, пояснение справа.</summary>
    public static Button Row(string glyph, string text, string right, Action click)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(Icon(glyph, 16));
        TextBlock label = Text(text);
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        if (right.Length > 0)
        {
            TextBlock note = Text(right, 13, false, 0.65);
            Grid.SetColumn(note, 2);
            grid.Children.Add(note);
        }
        Button button = Flat(grid, click, 12, 10, 10);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        return button;
    }

    /// <summary>Строка, которая срабатывает только со второго нажатия (для выхода, выключения и т. п.).</summary>
    public static Button ConfirmRow(string glyph, string text, Action action)
    {
        bool armed = false;
        Button? button = null;
        button = Row(glyph, text, "", () =>
        {
            if (armed) { action(); return; }
            armed = true;
            button!.Content = Text(L.T("Нажмите ещё раз: ") + text, 14, true);
        });
        return button;
    }

    public static Button Pill(string text, bool selected, bool dark, Action click, double height = 34)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = text, FontSize = 13.5 * Scale, FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal },
            Background = selected ? Ink(dark) : Press,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(14, 0, 14, 0),
            Height = height,
            MinWidth = 0,
            CornerRadius = new CornerRadius(height / 2),
        };
        if (selected) button.Foreground = Paper(dark);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>Компактный переключатель: варианты в одной общей плашке.</summary>
    public static FrameworkElement Seg<T>((string label, T value)[] options, T current, bool dark, Action<T> pick, bool stretch = false, double height = 28)
    {
        var grid = new Grid { ColumnSpacing = 2 };
        for (int i = 0; i < options.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = stretch ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            var (label, value) = options[i];
            bool selected = EqualityComparer<T>.Default.Equals(value, current);
            var button = new Button
            {
                Content = new TextBlock { Text = label, FontSize = 12.5 * Scale, FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis },
                Background = selected ? Ink(dark) : Clear,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(stretch ? 6 : 10, 0, stretch ? 6 : 10, 0),
                Height = height,
                MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(height / 2),
            };
            if (selected) button.Foreground = Paper(dark);
            button.Click += (_, _) => pick(value);
            Grid.SetColumn(button, i);
            grid.Children.Add(button);
        }
        return new Border { Background = Press, CornerRadius = new CornerRadius(height / 2 + 2), Padding = new Thickness(2), Child = grid };
    }

    /// <summary>Подпись и ряд взаимоисключающих кнопок.</summary>
    public static StackPanel Segments<T>(string title, (string label, T value)[] options, T current, bool dark, Action<T> pick)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(Text(title, 13, false, 0.65));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var (label, value) in options)
            row.Children.Add(Pill(label, Equals(value, current), dark, () => pick(value)));
        panel.Children.Add(row);
        return panel;
    }

    public static Rectangle Divider() => new() { Height = 1, Fill = Line, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 2, 0, 2) };

    public static Border Card(UIElement child) => new()
    {
        Background = Press,
        CornerRadius = new CornerRadius(16),
        Padding = new Thickness(12),
        Child = child,
    };

    /// <summary>Плитка программы: значок и подпись под ним.</summary>
    public static Button AppTile(string name, string iconSource, double icon, double width, Action click, string? iconKey = null, Action<Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs>? menu = null)
    {
        var image = new Image { Width = icon, Height = icon };
        var panel = new StackPanel { Spacing = 6, Width = width };
        panel.Children.Add(image);
        var label = new TextBlock
        {
            Text = name,
            FontSize = (icon >= 80 ? 14 : icon >= 56 ? 13 : 12) * Scale,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        panel.Children.Add(label);
        Button button = Flat(panel, click, 16, 4, 8);
        if (menu != null) button.RightTapped += (_, e) => menu(e);
        button.VerticalAlignment = VerticalAlignment.Top;
        _ = LoadIconAsync(image, iconSource, icon >= 80 ? 256 : icon >= 56 ? 96 : 64, iconKey);
        return button;
    }

    public static async Task LoadIconAsync(Image image, string source, int size = 64, string? key = null)
    {
        if (source.Length == 0) return;
        ImageSource? icon = await ShellIcons.GetAsync(source, size, key);
        if (icon != null) image.Source = icon;
    }

    /// <summary>Строка результата поиска.</summary>
    public static Button ResultRow(SearchResult result, bool selected, Action click, double nameMax = 380)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var image = new Image { Width = 28, Height = 28 };
        if (result.Glyph.Length > 0)
        {
            FontIcon icon = Icon(result.Glyph, 18);
            icon.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(icon);
        }
        else grid.Children.Add(image);
        TextBlock name = Text(result.Name, 15);
        name.MaxWidth = nameMax;
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);
        TextBlock detail = Text(result.Detail, 13, false, 0.6);
        detail.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(detail, 2);
        grid.Children.Add(detail);
        Button button = Flat(grid, click, 14, 12, 9);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        if (selected) button.Background = Press;
        _ = LoadIconAsync(image, result.IconSource, 64, result.IconKey);
        return button;
    }
}
