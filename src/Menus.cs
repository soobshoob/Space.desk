using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>Строка меню. Line — разделитель, Caption — подпись раздела, Checked — пункт с отметкой, Confirm — срабатывает со второго нажатия.</summary>
internal sealed record MenuEntry(string Glyph, string Text, Action? Run = null)
{
    public string Right { get; init; } = "";
    public bool Danger { get; init; }
    public bool Confirm { get; init; }
    public bool? Checked { get; init; }
    public bool Enabled { get; init; } = true;
    public bool Line { get; init; }
    public bool Caption { get; init; }
    public static MenuEntry Rule => new("", "") { Line = true };
    public static MenuEntry Title(string text) => new("", text) { Caption = true };
}

/// <summary>Шапка меню: значок, название и строка о том, к чему меню относится.</summary>
internal sealed record MenuHeader(string Title, string Detail = "", string IconSource = "", ImageSource? Image = null, string Glyph = "");

/// <summary>
/// Контекстные меню оболочки в одном виде: шапка, значок у каждой строки, отметки, опасные действия красным и со второго нажатия.
/// Одно и то же содержимое показывается отдельным стеклянным окном (док, полоса, заметки) или поверх открытой панели («Пуск», все программы).
/// </summary>
internal static class Menu
{
    public const double Width = 292;

    public static SolidColorBrush Danger(bool dark) => new(dark ? Windows.UI.Color.FromArgb(255, 0xFF, 0x7B, 0x72) : Windows.UI.Color.FromArgb(255, 0xC4, 0x2B, 0x1C));

    /// <summary>Точка под курсором — якорь для меню, которое открывается не от кнопки.</summary>
    public static RECT Cursor()
    {
        GetCursorPos(out POINT p);
        return new RECT { Left = p.X, Top = p.Y, Right = p.X + 1, Bottom = p.Y + 1 };
    }

    public static void Show(RECT anchor, bool dark, MenuHeader? header, List<MenuEntry> items, bool center = false) => App.Menu.Show(anchor, dark, header, items, center);

    public static FrameworkElement Build(MenuHeader? header, List<MenuEntry> items, bool dark, Action close, bool rising)
    {
        Ui.Dark = dark;
        var panel = new StackPanel { Padding = new Thickness(6) };
        if (header != null)
        {
            var head = new Grid { ColumnSpacing = 11, Margin = new Thickness(8, 6, 8, 8) };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (header.Glyph.Length > 0)
            {
                head.Children.Add(new Border
                {
                    Width = 30, Height = 30, CornerRadius = new CornerRadius(9), Background = Ui.Press,
                    Child = new FontIcon { Glyph = header.Glyph, FontSize = 15 },
                });
            }
            else
            {
                var image = new Image { Width = 30, Height = 30, Source = header.Image };
                if (header.Image == null && header.IconSource.Length > 0) _ = Ui.LoadIconAsync(image, header.IconSource, 64);
                head.Children.Add(image);
            }
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(Ui.Text(header.Title, 14, true));
            if (header.Detail.Length > 0) text.Children.Add(Ui.Text(header.Detail, 12, false, 0.6));
            Grid.SetColumn(text, 1);
            head.Children.Add(text);
            panel.Children.Add(head);
            panel.Children.Add(Rule());
        }

        int shown = 0;
        foreach (MenuEntry item in items)
        {
            FrameworkElement row = item.Line ? Rule() : item.Caption ? Caption(item.Text) : Row(item, dark, close);
            panel.Children.Add(row);
            // Строки появляются одна за другой, со стороны того, от чего открыто меню.
            if (!item.Line) Ui.Slide(row, 0, rising ? 8 : -8, 0, 0, 0, 1, 170, 14 * (rising ? items.Count - shown : shown));
            shown++;
        }
        return panel;
    }

    private static FrameworkElement Rule() => new Microsoft.UI.Xaml.Shapes.Rectangle { Height = 1, Fill = Ui.Line, Margin = new Thickness(8, 5, 8, 5) };

    private static FrameworkElement Caption(string text)
    {
        TextBlock label = Ui.Text(text.ToUpper(L.Culture), 10.5, true, 0.5);
        label.CharacterSpacing = 60;
        label.Margin = new Thickness(11, 7, 10, 3);
        return label;
    }

    private static Button Row(MenuEntry item, bool dark, Action close)
    {
        var grid = new Grid { ColumnSpacing = 11 };
        foreach (GridLength width in new[] { new GridLength(18), new GridLength(1, GridUnitType.Star), GridLength.Auto }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        FontIcon icon = Ui.Icon(item.Glyph, 15);
        icon.VerticalAlignment = VerticalAlignment.Center;
        TextBlock label = Ui.Text(item.Text, 13.5);
        Grid.SetColumn(label, 1);
        if (item.Danger) { icon.Foreground = Danger(dark); label.Foreground = Danger(dark); }
        else icon.Opacity = 0.85;
        grid.Children.Add(icon);
        grid.Children.Add(label);

        if (item.Checked is bool on)
        {
            // Отметка — как маленький флажок: заполнен, когда включено.
            var mark = new Border
            {
                Width = 18, Height = 18, CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Center,
                Background = on ? Ui.Ink(dark) : Ui.Clear, BorderBrush = on ? Ui.Clear : Ui.Line, BorderThickness = new Thickness(on ? 0 : 1.5),
            };
            if (on) mark.Child = new FontIcon { Glyph = "\uE73E", FontSize = 11, Foreground = Ui.Paper(dark) };
            Grid.SetColumn(mark, 2);
            grid.Children.Add(mark);
        }
        else if (item.Right.Length > 0)
        {
            TextBlock right = Ui.Text(item.Right, 12, false, 0.55);
            Grid.SetColumn(right, 2);
            grid.Children.Add(right);
        }

        bool armed = false;
        Button? button = null;
        var plate = new Border { Child = grid, Padding = new Thickness(11, 8, 11, 8), CornerRadius = new CornerRadius(10) };
        button = Ui.Flat(plate, () =>
        {
            if (item.Confirm && !armed)
            {
                armed = true;
                plate.Background = Danger(dark); // подложка своя: фон самой кнопки при наведении перекрашивает Windows
                icon.Foreground = label.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
                label.Text = L.T("Нажмите ещё раз");
                label.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                return;
            }
            close();
            item.Run?.Invoke();
        }, 10, 0, 0);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.UseSystemFocusVisuals = false; // рамка фокуса на первой строке выглядела как выбранный пункт
        button.IsEnabled = item.Enabled && item.Run != null;
        if (!button.IsEnabled) button.Opacity = 0.4;
        return button;
    }
}

/// <summary>Меню отдельным стеклянным окном: у значка дока, кнопки полосы или под курсором.</summary>
internal sealed class MenuPopup : GlassPopup
{
    public void Show(RECT anchor, bool dark, MenuHeader? header, List<MenuEntry> items, bool center)
    {
        if (IsOpen) HidePopup();
        Radius = 18;
        RECT screen = InfoOf(MonitorFromPoint(new POINT { X = (anchor.Left + anchor.Right) / 2, Y = (anchor.Top + anchor.Bottom) / 2 }, 2)).rcMonitor;
        bool rising = (anchor.Top + anchor.Bottom) / 2 > (screen.Top + screen.Bottom) / 2; // якорь внизу экрана — меню растёт вверх
        FrameworkElement body = Menu.Build(header, items, dark, HidePopup, rising);
        Present(body, Menu.Width, 60 + items.Count * 36, (w, h) =>
        {
            int gap = (int)(10 * Scale), edge = (int)(8 * Scale);
            int x = center ? (anchor.Left + anchor.Right - w) / 2 : anchor.Left;
            x = Math.Clamp(x, screen.Left + edge, Math.Max(screen.Left + edge, screen.Right - w - edge));
            int y = rising ? anchor.Top - gap - h : anchor.Bottom + gap;
            y = Math.Clamp(y, screen.Top + edge, Math.Max(screen.Top + edge, screen.Bottom - h - edge));
            return new RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
        }, dark);
    }
}

/// <summary>Корзина: сколько в ней лежит и очистка.</summary>
internal static class RecycleBin
{
    [StructLayout(LayoutKind.Sequential)] private struct SHQUERYRBINFO { public int cbSize; public long Size; public long Count; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHQueryRecycleBinW(string? root, ref SHQUERYRBINFO info);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHEmptyRecycleBinW(IntPtr owner, string? root, uint flags);

    public static (long count, long bytes) Query()
    {
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        return SHQueryRecycleBinW(null, ref info) == 0 ? (info.Count, info.Size) : (-1, 0);
    }

    /// <summary>Подтверждение уже получено в меню (второе нажатие), поэтому вопрос Windows не показываем.</summary>
    public static void Empty() => _ = Task.Run(() =>
    {
        int code = SHEmptyRecycleBinW(IntPtr.Zero, null, 1 /* без вопроса */ | 2 /* без окна хода */);
        Log.Write("Корзина: очистка, код " + code);
    });

    public static string Describe()
    {
        var (count, bytes) = Query();
        if (count < 0) return "";
        if (count == 0) return L.T("пусто");
        string size = bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.#") + L.T(" ГБ") : bytes >= 1 << 20 ? (bytes >> 20) + " " + L.T("МБ") : Math.Max(1, bytes >> 10) + " " + L.T("КБ");
        return L.T("объектов: ") + count + "  ·  " + size;
    }
}
