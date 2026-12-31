using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using static SpaceDesk.Native;

namespace SpaceDesk;

internal enum ClipKind { Text, Files, Image }

/// <summary>Одна запись истории буфера обмена.</summary>
internal sealed class ClipItem
{
    public ClipKind Kind;
    public string Text = "";
    public string[] Files = Array.Empty<string>();
    public byte[] Dib = Array.Empty<byte>();
    public int Width, Height;
    public DateTime Time = DateTime.Now;

    public bool Same(ClipItem other) => Kind == other.Kind && Kind switch
    {
        ClipKind.Text => Text == other.Text,
        ClipKind.Files => Files.SequenceEqual(other.Files, StringComparer.OrdinalIgnoreCase),
        _ => Dib.Length == other.Dib.Length && Dib.AsSpan().SequenceEqual(other.Dib),
    };

    public string Title => Kind switch
    {
        ClipKind.Text => string.Join(" ", Text.Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0).Take(4)) is { Length: > 0 } t ? (t.Length > 220 ? t.Substring(0, 220) : t) : "␣",
        ClipKind.Files => Files.Length == 1 ? Path.GetFileName(Files[0].TrimEnd('\\')) : Path.GetFileName(Files[0].TrimEnd('\\')) + L.T(" и ещё ") + (Files.Length - 1),
        _ => L.T("Изображение") + $" {Width}×{Height}",
    };
}

/// <summary>
/// Своя история буфера обмена: последние тексты, файлы и картинки. Хранится только в памяти, на диск не пишется и после
/// перезапуска оболочки пуста. То, что программы (менеджеры паролей) помечают «не для истории», сюда не попадает.
/// </summary>
internal static class ClipHistory
{
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr handle);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFileW(IntPtr drop, uint index, StringBuilder? name, uint size);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);

    private const uint CF_UNICODETEXT = 13, CF_HDROP = 15, CF_DIB = 8;
    private const int MaxItems = 30, MaxImages = 6, MaxImageBytes = 48 << 20, MaxText = 400_000;

    public static readonly List<ClipItem> Items = new();
    public static event Action? Changed;
    /// <summary>Человек что-то скопировал (не оболочка вернула запись в буфер).</summary>
    public static event Action<ClipItem>? Copied;
    private static uint _sequence;
    private static IntPtr _foreign;
    private static DispatcherTimer? _timer;
    private static readonly uint Exclude = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint CanHistory = RegisterClipboardFormatW("CanIncludeInClipboardHistory");

    public static void Start()
    {
        _sequence = GetClipboardSequenceNumber(); // то, что уже лежит в буфере, берём сразу: с него история начинается
        Read();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _timer.Tick += (_, _) =>
        {
            IntPtr front = GetForegroundWindow();
            if (front != IntPtr.Zero) { GetWindowThreadProcessId(front, out uint pid); if (pid != Environment.ProcessId) _foreign = front; }
            uint now = GetClipboardSequenceNumber();
            if (now == _sequence) return;
            _sequence = now;
            Read();
        };
        _timer.Start();
    }

    public static string Short => Items.Count == 0 ? L.T("Буфер пуст") : Items[0].Title;

    private static bool Open()
    {
        for (int i = 0; i < 6; i++) { if (OpenClipboard(IntPtr.Zero)) return true; System.Threading.Thread.Sleep(15); }
        return false;
    }

    private static byte[] Bytes(IntPtr handle, int limit)
    {
        long size = (long)GlobalSize(handle).ToUInt64();
        if (size <= 0 || size > limit) return Array.Empty<byte>();
        IntPtr p = GlobalLock(handle);
        if (p == IntPtr.Zero) return Array.Empty<byte>();
        try { var data = new byte[size]; Marshal.Copy(p, data, 0, data.Length); return data; }
        finally { GlobalUnlock(handle); }
    }

    private static void Read()
    {
        ClipItem? item = null;
        try
        {
            if (!Open()) return;
            try
            {
                if (IsClipboardFormatAvailable(Exclude)) return;
                if (IsClipboardFormatAvailable(CanHistory))
                {
                    byte[] flag = Bytes(GetClipboardData(CanHistory), 16);
                    if (flag.Length >= 4 && BitConverter.ToInt32(flag, 0) == 0) return;
                }
                if (IsClipboardFormatAvailable(CF_HDROP))
                {
                    IntPtr drop = GetClipboardData(CF_HDROP);
                    uint count = drop == IntPtr.Zero ? 0 : DragQueryFileW(drop, 0xFFFFFFFF, null, 0);
                    var files = new List<string>();
                    for (uint i = 0; i < count && i < 500; i++)
                    {
                        var name = new StringBuilder((int)DragQueryFileW(drop, i, null, 0) + 1);
                        DragQueryFileW(drop, i, name, (uint)name.Capacity);
                        files.Add(name.ToString());
                    }
                    if (files.Count > 0) item = new ClipItem { Kind = ClipKind.Files, Files = files.ToArray() };
                }
                else if (IsClipboardFormatAvailable(CF_UNICODETEXT))
                {
                    IntPtr handle = GetClipboardData(CF_UNICODETEXT);
                    IntPtr p = handle == IntPtr.Zero ? IntPtr.Zero : GlobalLock(handle);
                    if (p != IntPtr.Zero)
                    {
                        try
                        {
                            int most = (int)Math.Min((long)GlobalSize(handle).ToUInt64() / 2, MaxText + 1);
                            string text = Marshal.PtrToStringUni(p, most) ?? "";
                            int end = text.IndexOf('\0');
                            if (end >= 0) text = text.Substring(0, end);
                            if (text.Length > 0 && text.Length <= MaxText) item = new ClipItem { Kind = ClipKind.Text, Text = text };
                        }
                        finally { GlobalUnlock(handle); }
                    }
                }
                else if (IsClipboardFormatAvailable(CF_DIB))
                {
                    byte[] dib = Bytes(GetClipboardData(CF_DIB), MaxImageBytes);
                    if (dib.Length > 40) item = new ClipItem { Kind = ClipKind.Image, Dib = dib, Width = BitConverter.ToInt32(dib, 4), Height = Math.Abs(BitConverter.ToInt32(dib, 8)) };
                }
            }
            finally { CloseClipboard(); }
        }
        catch (Exception ex) { Log.Write("Буфер: " + ex.Message); }
        if (item == null) return;
        Items.RemoveAll(i => i.Same(item));
        Items.Insert(0, item);
        foreach (ClipItem extra in Items.Where(i => i.Kind == ClipKind.Image).Skip(MaxImages).ToList()) Items.Remove(extra);
        if (Items.Count > MaxItems) Items.RemoveRange(MaxItems, Items.Count - MaxItems);
        Changed?.Invoke();
        if (_timer != null) Copied?.Invoke(item);
    }

    public static void Remove(ClipItem item) { Items.Remove(item); Changed?.Invoke(); }
    public static void Clear() { Items.Clear(); Changed?.Invoke(); }

    private static IntPtr Global(byte[] data)
    {
        IntPtr handle = GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, (UIntPtr)(uint)data.Length);
        if (handle == IntPtr.Zero) return IntPtr.Zero;
        IntPtr p = GlobalLock(handle);
        Marshal.Copy(data, 0, p, data.Length);
        GlobalUnlock(handle);
        return handle;
    }

    /// <summary>Возвращает запись в буфер обмена и вставляет её в окно, с которым человек работал, — как Win+V.</summary>
    public static async void Use(ClipItem item)
    {
        try
        {
            byte[] data;
            uint format;
            if (item.Kind == ClipKind.Text) { format = CF_UNICODETEXT; data = Encoding.Unicode.GetBytes(item.Text + "\0"); }
            else if (item.Kind == ClipKind.Image) { format = CF_DIB; data = item.Dib; }
            else
            {
                format = CF_HDROP;
                byte[] names = Encoding.Unicode.GetBytes(string.Join("\0", item.Files) + "\0\0");
                data = new byte[20 + names.Length];
                BitConverter.GetBytes(20).CopyTo(data, 0);  // DROPFILES.pFiles
                BitConverter.GetBytes(1).CopyTo(data, 16);  // fWide
                names.CopyTo(data, 20);
            }
            if (!Open()) return;
            bool set = false;
            try
            {
                EmptyClipboard();
                IntPtr handle = Global(data);
                set = handle != IntPtr.Zero && SetClipboardData(format, handle) != IntPtr.Zero;
                if (!set && handle != IntPtr.Zero) GlobalFree(handle);
            }
            finally { CloseClipboard(); }
            if (!set) return;
            _sequence = GetClipboardSequenceNumber();
            Items.Remove(item);
            item.Time = DateTime.Now;
            Items.Insert(0, item);
            Changed?.Invoke();

            // Вставка: клик по полосе мог забрать ввод у программы — возвращаем его и нажимаем Ctrl+V.
            IntPtr front = GetForegroundWindow();
            GetWindowThreadProcessId(front, out uint pid);
            if (pid == Environment.ProcessId)
            {
                if (_foreign == IntPtr.Zero || !IsWindowVisible(_foreign)) return;
                SetForegroundWindow(_foreign);
                await Task.Delay(140);
            }
            else await Task.Delay(60);
            keybd_event(0x11, 0, 0, UIntPtr.Zero);
            keybd_event(0x56, 0, 0, UIntPtr.Zero);
            keybd_event(0x56, 0, 2, UIntPtr.Zero);
            keybd_event(0x11, 0, 2, UIntPtr.Zero);
        }
        catch (Exception ex) { Log.Write("Буфер, вставка: " + ex.Message); }
    }

    /// <summary>Картинка из буфера (DIB) как файл BMP в памяти: так её умеет показать XAML.</summary>
    public static byte[] Bmp(byte[] dib)
    {
        int header = BitConverter.ToInt32(dib, 0), bits = BitConverter.ToInt16(dib, 14), compression = BitConverter.ToInt32(dib, 16), used = BitConverter.ToInt32(dib, 32);
        int palette = bits <= 8 ? (used > 0 ? used : 1 << bits) * 4 : used * 4;
        int masks = header == 40 && compression == 3 ? 12 : 0;
        var file = new byte[14 + dib.Length];
        file[0] = (byte)'B'; file[1] = (byte)'M';
        BitConverter.GetBytes(file.Length).CopyTo(file, 2);
        BitConverter.GetBytes(14 + header + masks + palette).CopyTo(file, 10);
        dib.CopyTo(file, 14);
        return file;
    }
}

/// <summary>Страница «Буфер» в раскрытой центральной панели.</summary>
internal sealed class ClipPage
{
    private readonly Grid _root = new() { Background = Ui.Clear };
    private readonly bool _dark;
    public FrameworkElement Root => _root;

    private readonly Action? _picked;

    /// <summary>picked вызывается, когда человек выбрал запись (окну у курсора пора закрыться).</summary>
    public ClipPage(bool dark, Action? picked = null) { _dark = dark; _picked = picked; Update(); }

    public void Update()
    {
        Ui.Dark = _dark;
        _root.Children.Clear();
        _root.RowDefinitions.Clear();
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var head = new Grid { Height = 28, Margin = new Thickness(0, 0, 0, 4) };
        TextBlock hint = Ui.Text(ClipHistory.Items.Count == 0 ? L.T("Скопируйте что-нибудь — оно появится здесь") : L.T("Нажмите или наберите номер — вставится в активное окно"), 11.5, false, 0.55);
        head.Children.Add(hint);
        if (ClipHistory.Items.Count > 0)
        {
            Button clear = Ui.Flat(Ui.Text(L.T("Очистить"), 11.5, false, 0.8), ClipHistory.Clear, 10, 10, 4);
            clear.HorizontalAlignment = HorizontalAlignment.Right;
            head.Children.Add(clear);
        }
        _root.Children.Add(head);

        var list = new StackPanel { Spacing = 2 };
        int number = 0;
        foreach (ClipItem item in ClipHistory.Items.ToList())
        {
            number++;
            var row = new Grid { ColumnSpacing = 10, MinHeight = 40, Width = 366 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            if (item.Kind == ClipKind.Image)
            {
                var picture = new Image { Width = 34, Height = 28, Stretch = Stretch.UniformToFill };
                _ = LoadAsync(picture, item);
                row.Children.Add(new Border { Width = 34, Height = 28, CornerRadius = new CornerRadius(5), Child = picture, VerticalAlignment = VerticalAlignment.Center });
            }
            else if (item.Kind == ClipKind.Files)
            {
                var icon = new Image { Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Center };
                _ = Ui.LoadIconAsync(icon, item.Files[0], 48);
                row.Children.Add(icon);
            }
            else row.Children.Add(Ui.Icon("\uE8D2", 15));
            TextBlock title = Ui.Text(item.Title, 12.5);
            title.TextWrapping = TextWrapping.Wrap;
            title.MaxLines = 2;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(title, 1);
            row.Children.Add(title);
            TextBlock time = Ui.Text((number <= 9 ? number + "  ·  " : "") + item.Time.ToString("HH:mm"), 11, false, 0.45); // номер — клавиша для вставки
            Grid.SetColumn(time, 2);
            row.Children.Add(time);

            var line = new Grid();
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Button use = Ui.Flat(row, () => { _picked?.Invoke(); ClipHistory.Use(item); }, 10, 8, 4);
            use.HorizontalAlignment = HorizontalAlignment.Stretch;
            use.HorizontalContentAlignment = HorizontalAlignment.Left;
            line.Children.Add(use);
            Button remove = Ui.Flat(Ui.Icon("\uE711", 10), () => ClipHistory.Remove(item), 9, 7, 7);
            remove.Opacity = 0.6;
            remove.VerticalAlignment = VerticalAlignment.Center;
            ToolTipService.SetToolTip(remove, L.T("Убрать из истории"));
            Grid.SetColumn(remove, 1);
            line.Children.Add(remove);
            list.Children.Add(line);
        }
        var scroll = new ScrollList(list, 230, _dark);
        Grid.SetRow(scroll, 1);
        _root.Children.Add(scroll);
    }

    private static async Task LoadAsync(Image image, ClipItem item)
    {
        try
        {
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await stream.WriteAsync(ClipHistory.Bmp(item.Dib).AsBuffer());
            stream.Seek(0);
            var bitmap = new BitmapImage { DecodePixelWidth = 96 };
            await bitmap.SetSourceAsync(stream);
            image.Source = bitmap;
        }
        catch { }
    }
}

/// <summary>
/// История буфера отдельным окном у курсора, как Win + V в Windows, но в виде оболочки. Окно не забирает ввод:
/// программа, в которую вставляют, остаётся активной; цифры, Enter и Esc окну передаёт перехват клавиш.
/// </summary>
internal sealed class ClipPopup : GlassPopup
{
    private static ClipPopup? _one;
    public static ClipPopup One => _one ??= new ClipPopup();
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private RECT _rect;
    private ClipPage? _page;

    private ClipPopup()
    {
        Radius = 22;
        Sticky = true;
        long ex = GetWindowLongPtr(Hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(Hwnd, GWL_EXSTYLE, new IntPtr(ex | 0x08000000 /* WS_EX_NOACTIVATE */));
        // Щелчок мимо окна закрывает его.
        _watch.Tick += (_, _) =>
        {
            if (!IsOpen) { _watch.Stop(); Hotkey.ClipKeys = false; return; }
            if ((GetAsyncKeyState(0x01) & 0x8000) == 0 && (GetAsyncKeyState(0x02) & 0x8000) == 0) return;
            GetCursorPos(out POINT p);
            if (p.X < _rect.Left || p.X > _rect.Right || p.Y < _rect.Top || p.Y > _rect.Bottom) Close();
        };
        ClipHistory.Changed += () => { if (IsOpen) _page?.Update(); };
    }

    public void Close()
    {
        Hotkey.ClipKeys = false;
        _watch.Stop();
        if (IsOpen) HidePopup();
    }

    public void Toggle()
    {
        if (IsOpen) { Close(); return; }
        GetCursorPos(out POINT p);
        SetWindowPos(Hwnd, IntPtr.Zero, p.X, p.Y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE); // масштаб — от монитора с курсором
        double scale = Scale;
        bool dark = App.TopBar?.IsDark ?? true;
        Ui.Dark = dark;
        _page = new ClipPage(dark, Close);
        var frame = new Border { Padding = new Thickness(18, 12, 14, 14), Child = _page.Root, Background = Ui.Clear };
        int w = (int)(446 * scale), h = (int)(300 * scale), gap = (int)(14 * scale);
        RECT work = InfoOf(MonitorFromPoint(p, 2)).rcWork;
        int left = Math.Clamp(p.X + gap, work.Left + gap, Math.Max(work.Left + gap, work.Right - w - gap));
        int top = p.Y + gap + h <= work.Bottom ? p.Y + gap : Math.Max(work.Top + gap, p.Y - gap - h); // не помещается ниже курсора — выше
        _rect = new RECT { Left = left, Top = top, Right = left + w, Bottom = top + h };
        HoldUntil = DateTime.MaxValue; // закрывается выбором, Esc или щелчком мимо, а не уходом курсора
        PresentPassive(frame, _rect, dark);
        PanelWindow.KeepOnTop(Hwnd, "буфер");
        Hotkey.ClipKeys = true;
        _watch.Start();
    }

    /// <summary>Клавиша из перехвата: номер записи, 0 — первая, -1 — закрыть.</summary>
    public void Pick(int index)
    {
        Close();
        if (index >= 0 && index < ClipHistory.Items.Count) ClipHistory.Use(ClipHistory.Items[index]);
    }
}

/// <summary>
/// Полка: файлы и папки, которые человек перетащил в центральную панель. Они остаются на своих местах — полка только помнит пути;
/// с неё их можно перетащить в любую программу так же, как из окна проводника.
/// </summary>
internal static class Shelf
{
    public static event Action? Changed;
    public static bool Dragging;
    private static readonly Dictionary<string, IStorageItem> Known = new(StringComparer.OrdinalIgnoreCase);

    public static List<string> Items => App.Settings.Shelf;

    public static string Short => Items.Count == 0 ? L.T("Полка пуста") : L.T("Полка") + " · " + Items.Count;

    public static void Start()
    {
        Prune();
        foreach (string path in Items.ToList()) _ = ResolveAsync(path);
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>Убирает с полки то, чего больше нет на диске (файл перенесли или удалили).</summary>
    public static void Prune()
    {
        if (Items.RemoveAll(p => !Exists(p)) == 0) return;
        App.Settings.Save();
        Changed?.Invoke();
    }

    public static void Add(IEnumerable<string> paths)
    {
        bool any = false;
        foreach (string path in paths)
        {
            if (path.Length == 0 || !Exists(path) || Items.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
            Items.Add(path);
            _ = ResolveAsync(path);
            any = true;
        }
        if (!any) return;
        if (Items.Count > 60) Items.RemoveRange(0, Items.Count - 60);
        App.Settings.Save();
        Changed?.Invoke();
    }

    public static void Remove(string path)
    {
        Items.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
        Known.Remove(path);
        App.Settings.Save();
        Changed?.Invoke();
    }

    public static void Clear()
    {
        Items.Clear();
        Known.Clear();
        App.Settings.Save();
        Changed?.Invoke();
    }

    /// <summary>Объект файла для перетаскивания готовим заранее: в самом начале перетаскивания ждать его уже некогда.</summary>
    private static async Task<IStorageItem?> ResolveAsync(string path)
    {
        if (Known.TryGetValue(path, out IStorageItem? known)) return known;
        try
        {
            IStorageItem item = Directory.Exists(path) ? await StorageFolder.GetFolderFromPathAsync(path) : await StorageFile.GetFileFromPathAsync(path);
            Known[path] = item;
            return item;
        }
        catch (Exception ex) { Log.Write("Полка: " + Path.GetFileName(path) + ": " + ex.Message); return null; }
    }

    /// <summary>Делает элемент источником перетаскивания для этих путей.</summary>
    public static void MakeSource(UIElement element, Func<IReadOnlyList<string>> paths)
    {
        element.CanDrag = true;
        element.DragStarting += async (_, e) =>
        {
            IReadOnlyList<string> list = paths().Where(Exists).ToList();
            if (list.Count == 0) { e.Cancel = true; Prune(); return; }
            Dragging = true;
            e.AllowedOperations = DataPackageOperation.Copy | DataPackageOperation.Move | DataPackageOperation.Link;
            e.Data.RequestedOperation = DataPackageOperation.Copy;
            if (list.All(Known.ContainsKey)) { e.Data.SetStorageItems(list.Select(p => Known[p]).ToList()); return; }
            var deferral = e.GetDeferral();
            try
            {
                var items = new List<IStorageItem>();
                foreach (string path in list) if (await ResolveAsync(path) is { } item) items.Add(item);
                if (items.Count > 0) e.Data.SetStorageItems(items); else e.Cancel = true;
            }
            finally { deferral.Complete(); }
        };
        element.DropCompleted += (_, e) =>
        {
            Dragging = false;
            Log.Write("Полка: перетаскивание завершено, " + e.DropResult);
            Prune(); // файл перенесли, а не скопировали — на полке его больше нет
        };
    }

    // ---------- приём файлов ----------
    // Перетаскивание в окно полосы принимаем сами, средствами Windows (IDropTarget): так оно не зависит от того,
    // как окно устроено внутри, и работает одинаково в любой сборке.

    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropTarget
    {
        [PreserveSig] int DragEnter([In, MarshalAs(UnmanagedType.Interface)] System.Runtime.InteropServices.ComTypes.IDataObject data, uint keys, long point, ref uint effect);
        [PreserveSig] int DragOver(uint keys, long point, ref uint effect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop([In, MarshalAs(UnmanagedType.Interface)] System.Runtime.InteropServices.ComTypes.IDataObject data, uint keys, long point, ref uint effect);
    }

    [DllImport("ole32.dll")] private static extern int RegisterDragDrop(IntPtr hwnd, IDropTarget target);
    [DllImport("ole32.dll")] private static extern int RevokeDragDrop(IntPtr hwnd);
    [DllImport("ole32.dll")] private static extern int OleInitialize(IntPtr reserved);
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref System.Runtime.InteropServices.ComTypes.STGMEDIUM medium);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFileW(IntPtr drop, uint index, StringBuilder? name, uint size);
    private delegate bool ChildProc(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, ChildProc proc, IntPtr data);

    private sealed class Catcher : IDropTarget
    {
        public Func<int, int, bool> Hit = (_, _) => false;
        private bool _files;

        private static System.Runtime.InteropServices.ComTypes.FORMATETC Format => new()
        {
            cfFormat = 15 /* CF_HDROP */, dwAspect = System.Runtime.InteropServices.ComTypes.DVASPECT.DVASPECT_CONTENT, lindex = -1,
            tymed = System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL,
        };

        private uint Effect(long point, uint allowed)
        {
            if (!_files || Dragging) return 0;
            int x = unchecked((int)(point & 0xFFFFFFFF)), y = unchecked((int)(point >> 32));
            if (!Hit(x, y)) return 0;
            return (allowed & 4) != 0 ? 4u : allowed & 1; // «ссылка»: файл остаётся на месте, полка только запоминает его
        }

        public int DragEnter(System.Runtime.InteropServices.ComTypes.IDataObject data, uint keys, long point, ref uint effect)
        {
            try { var format = Format; _files = data.QueryGetData(ref format) == 0; } catch { _files = false; }
            effect = Effect(point, effect);
            return 0;
        }

        public int DragOver(uint keys, long point, ref uint effect) { effect = Effect(point, effect); return 0; }
        public int DragLeave() { _files = false; return 0; }

        public int Drop(System.Runtime.InteropServices.ComTypes.IDataObject data, uint keys, long point, ref uint effect)
        {
            effect = Effect(point, effect);
            _files = false;
            if (effect == 0) return 0;
            try
            {
                var format = Format;
                data.GetData(ref format, out var medium);
                var paths = new List<string>();
                try
                {
                    uint count = DragQueryFileW(medium.unionmember, 0xFFFFFFFF, null, 0);
                    for (uint i = 0; i < count && i < 200; i++)
                    {
                        var name = new StringBuilder((int)DragQueryFileW(medium.unionmember, i, null, 0) + 1);
                        DragQueryFileW(medium.unionmember, i, name, (uint)name.Capacity);
                        paths.Add(name.ToString());
                    }
                }
                finally { ReleaseStgMedium(ref medium); }
                Add(paths);
                Log.Write($"Полка: брошено {paths.Count}, всего на полке {Items.Count}");
            }
            catch (Exception ex) { Log.Write("Полка, приём: " + ex.Message); }
            return 0;
        }
    }

    private static readonly Dictionary<IntPtr, Catcher> Catchers = new(); // держим ссылки: Windows помнит только указатель
    private static bool _ole;

    /// <summary>
    /// Окно и все его внутренние окна начинают принимать файлы там, где hit(x, y) — экранные точки — отвечает «да».
    /// Вызывается повторно: окна, которые уже наши, не трогаются, новые и перехваченные XAML — забираются.
    /// </summary>
    public static void Catch(IntPtr hwnd, Func<int, int, bool> hit)
    {
        try
        {
            if (!_ole) { _ole = true; int ole = OleInitialize(IntPtr.Zero); if (ole < 0) Log.Write("Полка: OleInitialize, код 0x" + ole.ToString("X")); } // без этого Windows не даёт окну принимать перетаскивание
            var windows = new List<IntPtr> { hwnd };
            EnumChildWindows(hwnd, (child, _) => { windows.Add(child); return true; }, IntPtr.Zero);
            int taken = 0;
            foreach (IntPtr window in windows)
            {
                if (!Catchers.TryGetValue(window, out Catcher? catcher)) catcher = new Catcher { Hit = hit };
                int result = RegisterDragDrop(window, catcher);
                if (result == unchecked((int)0x80040101) && !Catchers.ContainsKey(window))
                {
                    // Приём уже занят (его поставил XAML и отвечает «нельзя»): снимаем и ставим свой.
                    RevokeDragDrop(window);
                    result = RegisterDragDrop(window, catcher);
                }
                if (result == 0) { Catchers[window] = catcher; taken++; }
            }
            if (taken > 0) Log.Write($"Полка: приём файлов включён, окон {taken} из {windows.Count}");
        }
        catch (Exception ex) { Log.Write("Полка, приём: " + ex.Message); }
    }
}

/// <summary>Страница «Полка» в раскрытой центральной панели.</summary>
internal sealed class ShelfPage
{
    private readonly Grid _root = new() { Background = Ui.Clear };
    private readonly bool _dark;
    public FrameworkElement Root => _root;

    public ShelfPage(bool dark)
    {
        _dark = dark;
        Update();
    }

    public void Update()
    {
        Ui.Dark = _dark;
        _root.Children.Clear();
        _root.RowDefinitions.Clear();
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        List<string> items = Shelf.Items.ToList();

        var head = new Grid { Height = 28, Margin = new Thickness(0, 0, 0, 4) };
        head.Children.Add(Ui.Text(items.Count == 0 ? L.T("Перетащите сюда файлы или папки") : L.T("Тяните отсюда в любую программу"), 11.5, false, 0.55));
        if (items.Count > 0)
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right };
            if (items.Count > 1)
            {
                var all = new Border
                {
                    CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 4, 10, 4), Background = Ui.Press, VerticalAlignment = VerticalAlignment.Center,
                    Child = Ui.Text(L.T("Все сразу") + " · " + items.Count, 11.5, false, 0.9),
                };
                ToolTipService.SetToolTip(all, L.T("Потяните, чтобы перенести все файлы с полки"));
                Shelf.MakeSource(all, () => Shelf.Items.ToList());
                buttons.Children.Add(all);
            }
            buttons.Children.Add(Ui.Flat(Ui.Text(L.T("Очистить"), 11.5, false, 0.8), Shelf.Clear, 10, 10, 4));
            head.Children.Add(buttons);
        }
        _root.Children.Add(head);

        if (items.Count == 0)
        {
            var empty = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0.5 };
            FontIcon icon = Ui.Icon("\uE7B8", 34);
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            empty.Children.Add(icon);
            TextBlock note = Ui.Text(L.T("Файлы остаются на своих местах: полка только держит их под рукой"), 12);
            note.TextWrapping = TextWrapping.Wrap;
            note.TextAlignment = TextAlignment.Center;
            note.MaxWidth = 300;
            empty.Children.Add(note);
            Grid.SetRow(empty, 1);
            _root.Children.Add(empty);
            return;
        }

        const int perRow = 4;
        var rows = new StackPanel { Spacing = 4 };
        for (int i = 0; i < items.Count; i += perRow)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            foreach (string path in items.Skip(i).Take(perRow)) row.Children.Add(Tile(path));
            rows.Children.Add(row);
        }
        var scroll = new ScrollList(rows, 230, _dark);
        Grid.SetRow(scroll, 1);
        _root.Children.Add(scroll);
    }

    private static UIElement Tile(string path)
    {
        string name = Path.GetFileName(path.TrimEnd('\\'));
        if (name.Length == 0) name = path;
        var tile = new Grid { Width = 98, Height = 92, Background = Ui.Clear, CornerRadius = new CornerRadius(12) };
        var plate = new Border { CornerRadius = new CornerRadius(12), Background = Ui.Press, Opacity = 0 };
        tile.Children.Add(plate);
        var body = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 8, 6, 4), IsHitTestVisible = false };
        var icon = new Image { Width = 40, Height = 40, HorizontalAlignment = HorizontalAlignment.Center };
        _ = Ui.LoadIconAsync(icon, path, 96);
        body.Children.Add(icon);
        TextBlock label = Ui.Text(name, 11);
        label.TextAlignment = TextAlignment.Center;
        label.TextWrapping = TextWrapping.Wrap;
        label.MaxLines = 2;
        label.HorizontalAlignment = HorizontalAlignment.Center;
        body.Children.Add(label);
        tile.Children.Add(body);
        Button remove = Ui.Flat(Ui.Icon("\uE711", 8), () => Shelf.Remove(path), 9, 5, 5);
        remove.HorizontalAlignment = HorizontalAlignment.Right;
        remove.VerticalAlignment = VerticalAlignment.Top;
        remove.Opacity = 0;
        ToolTipService.SetToolTip(remove, L.T("Убрать с полки"));
        tile.Children.Add(remove);
        tile.PointerEntered += (_, _) => { plate.Opacity = 1; remove.Opacity = 0.75; };
        tile.PointerExited += (_, _) => { plate.Opacity = 0; remove.Opacity = 0; };
        tile.DoubleTapped += (_, _) => Launcher.Open(path);
        ToolTipService.SetToolTip(tile, path);
        Shelf.MakeSource(tile, () => new[] { path });
        return tile;
    }
}
