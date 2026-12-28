using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace SpaceDesk;

/// <summary>
/// Предпросмотр файла в быстром поиске. PDF рисует встроенный в Windows движок (Windows.Data.Pdf),
/// картинки — сама система, из Word, Excel и PowerPoint берётся вложенная миниатюра или текст первой страницы.
/// </summary>
internal static class FilePreview
{
    private static readonly HashSet<string> Images = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".ico" };
    private static readonly HashSet<string> Texts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".log", ".json", ".xml", ".csv", ".ini", ".cfg", ".conf", ".yml", ".yaml", ".toml", ".cs", ".js", ".ts", ".py", ".rs",
        ".html", ".htm", ".css", ".cmd", ".bat", ".ps1", ".sql", ".gcode", ".nc", ".c", ".cpp", ".h", ".java", ".go", ".sh", ".tex",
    };
    private static readonly HashSet<string> Office = new(StringComparer.OrdinalIgnoreCase) { ".docx", ".docm", ".xlsx", ".xlsm", ".pptx", ".pptm" };

    public static bool Supports(string path)
    {
        string ext = Path.GetExtension(path);
        return ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) || Images.Contains(ext) || Texts.Contains(ext) || Office.Contains(ext);
    }

    /// <summary>Что удалось достать из файла вне потока интерфейса.</summary>
    private sealed class Loaded
    {
        public byte[]? Picture;
        public string? Text;
        public List<string[]>? Table;
        public string Note = "";
    }

    public static async Task<FrameworkElement?> BuildAsync(string path, bool dark)
    {
        try
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            var file = new FileInfo(path);
            if (!file.Exists) return null;
            FrameworkElement? body = null;
            string note = "";

            if (ext == ".pdf")
            {
                var (image, pages) = await PdfAsync(path);
                if (image != null) body = Sheet(new Image { Source = image, Stretch = Stretch.Uniform });
                note = pages > 0 ? pages + " " + L.T("стр.") : "";
            }
            else if (Images.Contains(ext))
            {
                var bitmap = new BitmapImage { DecodePixelWidth = 760, UriSource = new Uri(path) };
                body = new Image { Source = bitmap, Stretch = Stretch.Uniform };
            }
            else
            {
                Loaded loaded = await Task.Run(() => Texts.Contains(ext) ? ReadText(path) : ReadOffice(path, ext));
                note = loaded.Note;
                if (loaded.Picture != null)
                {
                    var bitmap = new BitmapImage();
                    using var memory = new MemoryStream(loaded.Picture);
                    await bitmap.SetSourceAsync(memory.AsRandomAccessStream());
                    body = new Image { Source = bitmap, Stretch = Stretch.Uniform };
                }
                else if (loaded.Table != null && loaded.Table.Count > 0) body = Sheet(TableView(loaded.Table));
                else if (!string.IsNullOrWhiteSpace(loaded.Text))
                {
                    bool code = Texts.Contains(ext);
                    body = Sheet(new TextBlock
                    {
                        Text = loaded.Text, TextWrapping = TextWrapping.Wrap, FontSize = code ? 11 : 12, MaxLines = code ? 26 : 22, TextTrimming = TextTrimming.CharacterEllipsis,
                        FontFamily = new FontFamily(code ? "Cascadia Mono, Consolas" : "Segoe UI Variable Text"),
                        Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x22, 0x23, 0x26)), LineHeight = code ? 15 : 17,
                    });
                }
            }
            if (body == null) return null;

            var panel = new Grid { RowSpacing = 8 };
            panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.VerticalAlignment = VerticalAlignment.Center;
            body.HorizontalAlignment = HorizontalAlignment.Center;
            panel.Children.Add(body);

            var caption = new StackPanel { Spacing = 1 };
            TextBlock name = Ui.Text(file.Name, 13, true);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.HorizontalAlignment = HorizontalAlignment.Center;
            caption.Children.Add(name);
            string info = string.Join("  ·  ", new[] { ext.TrimStart('.').ToUpperInvariant(), note, Size(file.Length), file.LastWriteTime.ToString("dd.MM.yyyy HH:mm") }.Where(s => s.Length > 0));
            TextBlock details = Ui.Text(info, 12, false, 0.6);
            details.HorizontalAlignment = HorizontalAlignment.Center;
            details.TextTrimming = TextTrimming.CharacterEllipsis;
            caption.Children.Add(details);
            Grid.SetRow(caption, 1);
            panel.Children.Add(caption);
            return panel;
        }
        catch (Exception ex)
        {
            Log.Write("Предпросмотр " + path + ": " + ex.Message);
            return null;
        }
    }

    /// <summary>Белый лист со скруглением: на нём страница документа или текст.</summary>
    private static Border Sheet(FrameworkElement content) => new()
    {
        Child = content, Background = new SolidColorBrush(Colors.White), CornerRadius = new CornerRadius(8),
        Padding = content is Image ? new Thickness(0) : new Thickness(14, 12, 14, 12),
    };

    private static string Size(long bytes)
    {
        string[] units = { L.T("Б"), L.T("КБ"), L.T("МБ"), L.T("ГБ") };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return (unit == 0 ? value.ToString("0") : value.ToString("0.#")) + " " + units[unit];
    }

    // ---------- PDF ----------

    private static async Task<(BitmapImage? image, int pages)> PdfAsync(string path)
    {
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
        var document = await Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file);
        if (document.PageCount == 0) return (null, 0);
        using var page = document.GetPage(0);
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream, new Windows.Data.Pdf.PdfPageRenderOptions { DestinationWidth = 760 });
        stream.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        return (bitmap, (int)document.PageCount);
    }

    // ---------- текст ----------

    private static Loaded ReadText(string path)
    {
        var loaded = new Loaded();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        var buffer = new char[5000];
        int read = reader.Read(buffer, 0, buffer.Length);
        var text = new string(buffer, 0, read);
        // Двоичный файл с текстовым расширением не показываем.
        if (text.Count(c => c == '\0') > 4) return loaded;
        loaded.Text = string.Join("\n", text.Replace("\r\n", "\n").Split('\n').Take(60));
        return loaded;
    }

    // ---------- Word, Excel, PowerPoint ----------

    private static Loaded ReadOffice(string path, string ext)
    {
        var loaded = new Loaded();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

        if (ext.StartsWith(".doc"))
        {
            loaded.Text = WordText(zip);
            if (string.IsNullOrWhiteSpace(loaded.Text)) loaded.Picture = Thumbnail(zip);
        }
        else if (ext.StartsWith(".xls"))
        {
            loaded.Table = ExcelTable(zip);
            if (loaded.Table.Count == 0) loaded.Picture = Thumbnail(zip);
        }
        else
        {
            int slides = zip.Entries.Count(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
            if (slides > 0) loaded.Note = slides + " " + L.T("сл.");
            loaded.Picture = Thumbnail(zip);
            if (loaded.Picture == null) loaded.Text = SlideText(zip);
        }
        return loaded;
    }

    /// <summary>Миниатюра, которую программа сохранила внутри файла (есть не всегда).</summary>
    private static byte[]? Thumbnail(ZipArchive zip)
    {
        ZipArchiveEntry? entry = zip.Entries.FirstOrDefault(e => e.FullName.StartsWith("docProps/thumbnail.", StringComparison.OrdinalIgnoreCase)
            && (e.FullName.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)));
        if (entry == null || entry.Length > 8_000_000) return null;
        using Stream source = entry.Open();
        using var memory = new MemoryStream();
        source.CopyTo(memory);
        return memory.ToArray();
    }

    private static string WordText(ZipArchive zip)
    {
        ZipArchiveEntry? entry = zip.GetEntry("word/document.xml");
        if (entry == null) return "";
        var text = new StringBuilder();
        using Stream source = entry.Open();
        using XmlReader reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = false });
        while (reader.Read() && text.Length < 2600)
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                if (reader.LocalName == "t") text.Append(reader.ReadElementContentAsString());
                else if (reader.LocalName == "tab") text.Append('\t');
                else if (reader.LocalName == "br") text.Append('\n');
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "p") text.Append('\n');
        }
        return Regex.Replace(text.ToString(), "\n{3,}", "\n\n").Trim();
    }

    private static string SlideText(ZipArchive zip)
    {
        ZipArchiveEntry? entry = zip.GetEntry("ppt/slides/slide1.xml");
        if (entry == null) return "";
        var text = new StringBuilder();
        using Stream source = entry.Open();
        using XmlReader reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        while (reader.Read() && text.Length < 1500)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "t") text.Append(reader.ReadElementContentAsString());
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "p") text.Append('\n');
        }
        return text.ToString().Trim();
    }

    /// <summary>Левый верхний угол первого листа: до 16 строк и 6 столбцов.</summary>
    private static List<string[]> ExcelTable(ZipArchive zip)
    {
        const int MaxRows = 16, MaxCols = 6;
        var rows = new List<string[]>();
        ZipArchiveEntry? sheet = zip.GetEntry("xl/worksheets/sheet1.xml")
            ?? zip.Entries.FirstOrDefault(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase));
        if (sheet == null) return rows;

        var cells = new List<(int row, int col, string value, bool shared)>();
        using (Stream source = sheet.Open())
        using (XmlReader reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit }))
        {
            int rowIndex = -1, col = -1;
            bool shared = false, take = false;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.LocalName == "row")
                {
                    rowIndex++;
                    if (rowIndex >= MaxRows) break;
                }
                else if (reader.LocalName == "c")
                {
                    string reference = reader.GetAttribute("r") ?? "";
                    col = 0;
                    foreach (char ch in reference) { if (char.IsLetter(ch)) col = col * 26 + (char.ToUpperInvariant(ch) - 'A' + 1); else break; }
                    col--;
                    shared = reader.GetAttribute("t") == "s";
                    take = col >= 0 && col < MaxCols && rowIndex >= 0;
                }
                else if ((reader.LocalName == "v" || reader.LocalName == "t") && take)
                {
                    bool fromShared = shared && reader.LocalName == "v";
                    string content = reader.ReadElementContentAsString();
                    cells.Add((rowIndex, col, content, fromShared));
                }
            }
        }
        if (cells.Count == 0) return rows;

        // Общие строки книги: читаем только до самой дальней нужной.
        var wanted = new HashSet<int>();
        foreach (var cell in cells) if (cell.shared && int.TryParse(cell.value, out int index)) wanted.Add(index);
        var strings = new Dictionary<int, string>();
        ZipArchiveEntry? table = zip.GetEntry("xl/sharedStrings.xml");
        if (table != null && wanted.Count > 0)
        {
            int last = wanted.Max(), current = -1;
            using Stream source = table.Open();
            using XmlReader reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var item = new StringBuilder();
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "si") { current++; item.Clear(); if (current > last) break; }
                else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "t") item.Append(reader.ReadElementContentAsString());
                if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "si" && wanted.Contains(current)) strings[current] = item.ToString();
            }
        }

        int height = cells.Max(c => c.row) + 1, width = cells.Max(c => c.col) + 1;
        for (int r = 0; r < height; r++) rows.Add(Enumerable.Repeat("", width).ToArray());
        foreach (var cell in cells)
        {
            string value = cell.value;
            if (cell.shared) value = int.TryParse(value, out int index) && strings.TryGetValue(index, out string? s) ? s : "";
            rows[cell.row][cell.col] = value.Length > 40 ? value.Substring(0, 40) + "…" : value;
        }
        return rows;
    }

    private static FrameworkElement TableView(List<string[]> rows)
    {
        var grid = new Grid();
        int width = rows.Max(r => r.Length);
        for (int c = 0; c < width; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var line = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xD8, 0xDA, 0xDE));
        var ink = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x22, 0x23, 0x26));
        for (int r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int c = 0; c < width; c++)
            {
                var cell = new Border
                {
                    BorderBrush = line, BorderThickness = new Thickness(0, 0, c < width - 1 ? 1 : 0, r < rows.Count - 1 ? 1 : 0), Padding = new Thickness(5, 3, 5, 3),
                    Child = new TextBlock
                    {
                        Text = c < rows[r].Length ? rows[r][c] : "", FontSize = 10.5, Foreground = ink, TextTrimming = TextTrimming.CharacterEllipsis,
                        FontWeight = r == 0 ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                    },
                };
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
        return grid;
    }
}
