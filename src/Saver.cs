using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>
/// Заставка: фотографии из выбранной папки на весь экран, без полей. Включается после заданного времени без ввода,
/// закрывается от любого нажатия или движения мыши; по желанию после неё блокируется компьютер.
/// </summary>
internal static class Saver
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize, dwTime; }

    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
    [DllImport("user32.dll")] private static extern int ShowCursor(bool show);

    private static readonly List<SaverWindow> Shown = new();
    private static readonly Random Random = new();
    private static List<string> _photos = new();
    private static string _photosFor = "";
    private static int _next;
    private static DispatcherTimer? _watch;
    private static long _startedAt;
    private static POINT _cursorAtStart;
    private static DispatcherTimer? _slides;
    private static bool _preview;

    public static bool Running => Shown.Count > 0;

    private static uint LastInput()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref info) ? info.dwTime : (uint)Environment.TickCount;
    }

    /// <summary>Сколько секунд не было ни клавиш, ни мыши.</summary>
    public static double IdleSeconds => unchecked((uint)Environment.TickCount - LastInput()) / 1000.0;

    /// <summary>Вызывается раз в несколько секунд: пора ли показывать заставку.</summary>
    public static void Tick()
    {
        Settings s = App.Settings;
        if (!s.SaverOn || Running || s.SaverFolder.Length == 0) return;
        double wait = Math.Max(1, s.SaverIdleMinutes) * 60;
        if (IdleSeconds < wait) return;
        string reason = Watching();
        if (reason.Length > 0)
        {
            if (_watchedAt == DateTime.MinValue || (DateTime.Now - _watchedAt).TotalSeconds > 30) Log.Write("Заставка отложена: " + reason);
            _watchedAt = DateTime.Now;
            return;
        }
        if ((DateTime.Now - _watchedAt).TotalSeconds < wait) return; // видео кончилось: отсчёт начинается заново
        Start(preview: false);
    }

    private static DateTime _watchedAt = DateTime.MinValue;

    /// <summary>На экране что-то смотрят: видео в браузере или плеере, полноэкранное окно на любом мониторе. Пусто — нет.</summary>
    private static string Watching()
    {
        if (Media.Watching) return "играет видео";
        // Плееры и браузеры просят не гасить экран, пока идёт видео. Наш собственный запрос («Не засыпать») не в счёт.
        if (!(Caffeine.Active && App.Settings.CaffeineDisplay) && PowerPlan.ScreenHeld) return "программа просит не гасить экран";
        if (Foreground.IsFullscreen) return "полный экран";
        var seen = new HashSet<IntPtr>();
        foreach (WinInfo w in WindowTracker.Snapshot())
        {
            if (IsIconic(w.Hwnd)) continue;
            IntPtr monitor = MonitorFromWindow(w.Hwnd, 2);
            if (seen.Add(monitor) && Tiler.IsFullscreen(w.Hwnd, BoundsOf(w.Hwnd), InfoOf(monitor).rcMonitor)) return "полный экран"; // верхнее окно монитора
        }
        return "";
    }

    private static void LoadPhotos()
    {
        string folder = App.Settings.SaverFolder;
        if (folder == _photosFor && _photos.Count > 0) return;
        _photosFor = folder;
        _photos = new();
        try
        {
            var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp", ".webp", ".heic", ".tif", ".tiff" };
            _photos = Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Where(f => extensions.Contains(Path.GetExtension(f))).Take(20000).OrderBy(_ => Random.Next()).ToList();
        }
        catch (Exception ex) { Log.Write("Заставка, папка: " + ex.Message); }
        _next = 0;
    }

    internal static string? NextPhoto()
    {
        if (_photos.Count == 0) return null;
        if (_next >= _photos.Count) { _photos = _photos.OrderBy(_ => Random.Next()).ToList(); _next = 0; }
        return _photos[_next++];
    }

    public static void Start(bool preview)
    {
        if (Running) return;
        LoadPhotos();
        if (_photos.Count == 0) { Log.Write("Заставка: в папке нет фотографий"); return; }
        _preview = preview;
        App.CloseAllPopups();
        foreach (IntPtr monitor in Monitors())
        {
            var window = new SaverWindow(InfoOf(monitor).rcMonitor);
            Shown.Add(window);
        }
        ShowCursor(false);
        // Первые мгновения ввод не считается: иначе заставку закрыло бы то же движение, которым её включили.
        _startedAt = Environment.TickCount64 + (preview ? 1500 : 400);
        GetCursorPos(out _cursorAtStart);

        // Фотографии листает один общий таймер: на всех мониторах показывается одна и та же.
        _slides ??= new DispatcherTimer();
        _slides.Interval = TimeSpan.FromSeconds(Math.Clamp(App.Settings.SaverSeconds, 3, 600));
        _slides.Tick -= NextSlide;
        _slides.Tick += NextSlide;
        _slides.Start();
        NextSlide(null, new object());
        _watch ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _watch.Tick -= Watch;
        _watch.Tick += Watch;
        _watch.Start();
        Log.Write($"Заставка: показ начат, фотографий {_photos.Count}, мониторов {Shown.Count}");
    }

    private static void NextSlide(object? sender, object e)
    {
        string? path = NextPhoto();
        if (path == null) return;
        foreach (SaverWindow window in Shown) window.ShowPhoto(path);
    }

    /// <summary>
    /// Показ прекращают только настоящие действия: нажатие клавиши, кнопки мыши или заметное движение мыши.
    /// Общий счётчик ввода Windows не годится — его сбрасывают и устройства, которые человек не трогал.
    /// </summary>
    private static void Watch(object? sender, object e)
    {
        if (!Running) { _watch?.Stop(); return; }
        long now = Environment.TickCount64;
        GetCursorPos(out POINT p);
        if (now < _startedAt) { _cursorAtStart = p; return; }
        bool moved = Math.Abs(p.X - _cursorAtStart.X) + Math.Abs(p.Y - _cursorAtStart.Y) > 24;
        bool button = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0 || (GetAsyncKeyState(0x04) & 0x8000) != 0;
        bool key = Hotkey.LastKeyTick > _startedAt;
        if (moved || button || key) Stop();
    }

    public static void Stop()
    {
        if (!Running) return;
        _watch?.Stop();
        _slides?.Stop();
        foreach (SaverWindow window in Shown.ToList()) window.End();
        Shown.Clear();
        ShowCursor(true);
        Log.Write("Заставка: показ закончен");
        if (App.Settings.SaverLock && !_preview) LockWorkStation();
    }

    public static async Task<string?> PickFolderAsync(IntPtr owner)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.PicturesLibrary };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, owner);
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception ex) { Log.Write("Заставка, выбор папки: " + ex.Message); return null; }
    }
}

/// <summary>Окно заставки на одном мониторе: два слоя, новая фотография появляется поверх прежней.</summary>
internal sealed class SaverWindow : Window
{
    private readonly Grid _root = new() { Background = new SolidColorBrush(Colors.Black) };
    private readonly IntPtr _hwnd;
    private readonly RECT _rect;
    private Grid? _layer;
    private int _count;

    public SaverWindow(RECT monitor)
    {
        _rect = monitor;
        Content = _root;
        _hwnd = PanelWindow.Setup(this, rounded: false);
        SetWindowPos(_hwnd, new IntPtr(-1), monitor.Left, monitor.Top, monitor.Width, monitor.Height, SWP_NOACTIVATE);
        AppWindow.Show(false);
        SetWindowPos(_hwnd, new IntPtr(-1), monitor.Left, monitor.Top, monitor.Width, monitor.Height, SWP_NOACTIVATE);

    }

    public void End()
    {
        try { Close(); } catch { }
    }

    public void ShowPhoto(string path)
    {
        Settings s = App.Settings;
        double seconds = Math.Clamp(s.SaverSeconds, 3, 600);
        double scale = PanelWindow.ScaleOf(_hwnd);
        double width = _rect.Width / scale;

        var bitmap = new BitmapImage { DecodePixelWidth = Math.Min(_rect.Width + _rect.Width / 6, 4096) };
        try { bitmap.UriSource = new Uri(path); } catch { return; }
        // Фотография заполняет экран целиком (лишнее по краям обрезается), полей нет.
        var move = new CompositeTransform();
        var image = new Image { Source = bitmap, Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                                RenderTransform = move, RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5) };
        var layer = new Grid();
        layer.Children.Add(image);
        _root.Children.Add(layer);

        // Движение: приближение или медленное «плавание» в сторону.
        bool odd = _count++ % 2 == 1;
        var story = new Storyboard();
        void Animate(string property, double from, double to)
        {
            var animation = new DoubleAnimation { From = from, To = to, Duration = TimeSpan.FromSeconds(seconds + 2), EnableDependentAnimation = true };
            Storyboard.SetTarget(animation, move);
            Storyboard.SetTargetProperty(animation, property);
            story.Children.Add(animation);
        }
        if (s.SaverMotion == "zoom")
        {
            Animate("ScaleX", odd ? 1.12 : 1.0, odd ? 1.0 : 1.12);
            Animate("ScaleY", odd ? 1.12 : 1.0, odd ? 1.0 : 1.12);
        }
        else if (s.SaverMotion == "pan")
        {
            move.ScaleX = move.ScaleY = 1.12;
            Animate("TranslateX", (odd ? 1 : -1) * width * 0.05, (odd ? -1 : 1) * width * 0.05);
        }
        if (story.Children.Count > 0) story.Begin();

        // Переход
        Grid? old = _layer;
        _layer = layer;
        void Drop() { if (old != null) _root.Children.Remove(old); }
        if (old == null || s.SaverTransition == "none") Drop();
        else if (s.SaverTransition == "slide") Ui.Slide(layer, width, 0, 0, 0, 1, 1, 900, 0, Drop);
        else Ui.Slide(layer, 0, 0, 0, 0, 0, 1, 1200, 0, Drop);
    }
}
