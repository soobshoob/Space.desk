using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using RepeatMode = Windows.Media.MediaPlaybackAutoRepeatMode;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using SessionManager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using SessionStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace SpaceDesk;

/// <summary>
/// То, что сейчас играет, — по системному списку медиа Windows. Источников может быть несколько (YouTube на паузе, Spotify играет):
/// показываем один, остальные можно листать. Всё вызывается из потока интерфейса.
/// </summary>
internal static class Media
{
    public sealed record Source(string Key, string Name, bool Playing);

    private static SessionManager? _manager;
    private static Session? _session;
    private static string _shown = "";      // ключ показанного источника
    private static bool _busy, _again;
    private static string _coverKey = "";
    private static int _coverTry;
    private static DateTime _coverAt = DateTime.MinValue;

    public static string Title { get; private set; } = "";
    public static string Artist { get; private set; } = "";
    public static bool Playing { get; private set; }
    public static BitmapImage? Cover { get; private set; }
    public static bool CanShuffle { get; private set; }
    public static bool Shuffle { get; private set; }
    public static bool CanRepeat { get; private set; }
    public static RepeatMode Repeat { get; private set; }
    public static bool CanNext { get; private set; }
    public static bool CanPrevious { get; private set; }
    public static List<Source> Sources { get; private set; } = new();
    public static int Index { get; private set; }
    /// <summary>Куда листали источники в последний раз: 1 — вперёд, -1 — назад.</summary>
    public static int Direction { get; private set; } = 1;
    public static string Text => Artist.Length > 0 && Title.Length > 0 ? Title + " · " + Artist : Title;
    public static string SourceKey => _shown;

    /// <summary>Сейчас идёт видео (музыкальные программы не в счёт; браузер — в счёт, он не отличает одно от другого).</summary>
    public static bool Watching { get; private set; }
    private static readonly string[] Browsers = { "chrome", "msedge", "firefox", "opera", "brave", "vivaldi", "yandex", "arc" };

    private static bool IsVideo(Session s)
    {
        var info = s.GetPlaybackInfo();
        if (info?.PlaybackStatus != SessionStatus.Playing) return false;
        string id = (s.SourceAppUserModelId ?? "").ToLowerInvariant();
        return Browsers.Any(id.Contains) || info.PlaybackType != Windows.Media.MediaPlaybackType.Music && !id.Contains("spotify");
    }

    public static event Action? Changed;
    public static void Notify() => Changed?.Invoke();

    /// <summary>Где сейчас песня и сколько она длится — как это сообщает Windows сам плеер.</summary>
    public static (TimeSpan position, TimeSpan length) Timeline()
    {
        try
        {
            var t = _session?.GetTimelineProperties();
            if (t == null) return default;
            TimeSpan position = t.Position, since = DateTimeOffset.Now - t.LastUpdatedTime, length = t.EndTime - t.StartTime;
            if (Playing && since > TimeSpan.Zero && since < TimeSpan.FromHours(3)) position += since; // плеер сообщает позицию изредка
            if (position < TimeSpan.Zero) position = TimeSpan.Zero;
            if (length > TimeSpan.Zero && position > length) position = length;
            return (position, length);
        }
        catch { return default; }
    }

    public static async Task UpdateAsync()
    {
        if (_busy) { _again = true; return; }
        _busy = true;
        try
        {
            do { _again = false; await ReadAsync(); } while (_again);
        }
        catch { Clear(); }
        finally { _busy = false; }
        Changed?.Invoke();
    }

    private static void Clear()
    {
        _session = null;
        Title = Artist = "";
        Watching = false;
        Playing = CanShuffle = Shuffle = CanRepeat = CanNext = CanPrevious = false;
        Repeat = RepeatMode.None;
        Cover = null;
        _coverKey = "";
        Sources = new();
        Index = 0;
    }

    private static bool IsPlaying(Session s) => s.GetPlaybackInfo()?.PlaybackStatus == SessionStatus.Playing;

    private static async Task ReadAsync()
    {
        _manager ??= await SessionManager.RequestAsync();
        List<Session> sessions = _manager.GetSessions().ToList();
        if (sessions.Count == 0) { Clear(); return; }
        Watching = sessions.Any(IsVideo);

        // Ключ — программа и её номер по порядку: у одной программы может быть два источника.
        var seen = new Dictionary<string, int>();
        var sources = new List<Source>();
        foreach (Session s in sessions)
        {
            string id = s.SourceAppUserModelId ?? "";
            seen[id] = seen.GetValueOrDefault(id) + 1;
            sources.Add(new Source(id + "#" + seen[id], NameOf(id), IsPlaying(s)));
        }

        // Пока панель раскрыта, остаёмся на том, что показано: пауза не должна перебрасывать на другую программу.
        // Панель закрыта — важнее то, что действительно играет.
        int index = sources.FindIndex(s => s.Key == _shown);
        if (index < 0 || (!sources[index].Playing && App.TopBar?.NotchOpen != true))
        {
            string current = (_manager.GetCurrentSession()?.SourceAppUserModelId ?? "") + "#1";
            int now = sources.FindIndex(s => s.Key == current && s.Playing);
            if (now < 0) now = sources.FindIndex(s => s.Playing);
            if (now < 0) now = index >= 0 ? index : sources.FindIndex(s => s.Key == current);
            index = Math.Max(0, now);
        }
        Session session = sessions[index];
        var props = await session.TryGetMediaPropertiesAsync();
        var info = session.GetPlaybackInfo();

        _session = session;
        Sources = sources;
        Index = index;
        _shown = sources[index].Key;
        Title = props?.Title ?? "";
        Artist = props?.Artist ?? "";
        if (Title.Length == 0) Title = sources[index].Name;
        Playing = info?.PlaybackStatus == SessionStatus.Playing;
        var controls = info?.Controls;
        CanShuffle = controls?.IsShuffleEnabled == true;
        CanRepeat = controls?.IsRepeatEnabled == true;
        CanNext = controls?.IsNextEnabled == true;
        CanPrevious = controls?.IsPreviousEnabled == true;
        Shuffle = info?.IsShuffleActive == true;
        Repeat = info?.AutoRepeatMode ?? RepeatMode.None;

        // Обложка. Сразу после смены песни программы часто отдают прежнюю, поэтому чуть позже читаем ещё раз.
        string key = _shown + "|" + Title + "|" + Artist;
        if (key != _coverKey) { _coverKey = key; _coverTry = 0; Cover = null; }
        bool again = _coverTry > 0 && _coverTry < 3 && (Cover == null || _coverTry == 1) && (DateTime.Now - _coverAt).TotalSeconds > 1.5;
        if (_coverTry == 0 || again)
        {
            _coverTry++;
            _coverAt = DateTime.Now;
            try
            {
                if (props?.Thumbnail != null)
                {
                    using var stream = await props.Thumbnail.OpenReadAsync();
                    var bitmap = new BitmapImage { DecodePixelHeight = 220 };
                    await bitmap.SetSourceAsync(stream);
                    if (key == _coverKey) Cover = bitmap;
                }
            }
            catch { } // обложка необязательна
        }
    }

    private static string NameOf(string id)
    {
        string? known = Apps.All.FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.Name;
        if (known != null) return known;
        int bang = id.LastIndexOf('!');
        string name = bang >= 0 ? id.Substring(bang + 1) : id.Substring(id.LastIndexOf('\\') + 1);
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 4) : name;
    }

    private static async Task DoAsync(Func<Session, Task> action)
    {
        Session? session = _session;
        if (session == null) return;
        try { await action(session); } catch (Exception ex) { Log.Write("Плеер: " + ex.Message); }
        await UpdateAsync();
        await Task.Delay(300); // программа сообщает новое состояние с небольшой задержкой
        await UpdateAsync();
    }

    public static Task ToggleAsync() => DoAsync(async s => await s.TryTogglePlayPauseAsync());
    public static Task SkipAsync(bool next) => DoAsync(async s => { if (next) await s.TrySkipNextAsync(); else await s.TrySkipPreviousAsync(); });
    public static Task ShuffleAsync() => DoAsync(async s => await s.TryChangeShuffleActiveAsync(!Shuffle));

    /// <summary>По кругу: без повтора → весь список → один трек.</summary>
    public static Task RepeatAsync() => DoAsync(async s => await s.TryChangeAutoRepeatModeAsync(
        Repeat == RepeatMode.None ? RepeatMode.List : Repeat == RepeatMode.List ? RepeatMode.Track : RepeatMode.None));

    public static void Select(int index)
    {
        if (index < 0 || index >= Sources.Count || index == Index) return;
        Direction = index > Index ? 1 : -1;
        _shown = Sources[index].Key;
        _ = UpdateAsync();
    }

    /// <summary>Следующий или предыдущий источник, по кругу.</summary>
    public static void Cycle(int step)
    {
        if (Sources.Count < 2) return;
        int next = ((Index + step) % Sources.Count + Sources.Count) % Sources.Count;
        Direction = step;
        _shown = Sources[next].Key;
        _ = UpdateAsync();
    }
}

/// <summary>Страница «Музыка» раскрытого центрального поля. Строится один раз на показ, дальше обновляются только значения.</summary>
internal sealed class MusicPage
{
    private const double CoverHeight = 104;
    private readonly bool _dark;
    private readonly Grid _root = new() { ColumnSpacing = 16, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _cover = new() { Width = CoverHeight, Height = CoverHeight, CornerRadius = new CornerRadius(12), VerticalAlignment = VerticalAlignment.Center };
    private readonly FontIcon _noCover = Ui.Icon("\uE8D6", 30);
    private readonly TextBlock _title, _details, _volumeText;
    private readonly FontIcon _playIcon = Ui.Icon("\uE768", 18), _repeatIcon = Ui.Icon("\uE8EE", 14), _muteIcon = Ui.Icon("\uE767", 14);
    private readonly Button _shuffle, _previous, _play, _next, _repeat;
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 100, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _dots = new() { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
    private string _source = "", _dotsKey = "";
    private ImageSource? _shownCover;
    private bool _sync;
    private DateTime _movedAt = DateTime.MinValue;

    public FrameworkElement Root => _root;

    public MusicPage(bool dark)
    {
        _dark = dark;
        Ui.Dark = dark;
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _cover.Background = Ui.Press;
        _noCover.Opacity = 0.5;
        _cover.Child = _noCover;
        _root.Children.Add(_cover);

        _title = Ui.Text("", 14.5, true);
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        _details = Ui.Text("", 12.5, false, 0.7);
        _details.TextTrimming = TextTrimming.CharacterEllipsis;

        _shuffle = Control(Ui.Icon("\uE8B1", 14), L.T("Перемешать очередь"), () => _ = Media.ShuffleAsync());
        _previous = Control(Ui.Icon("\uE892", 15), L.T("Предыдущий"), () => _ = Media.SkipAsync(false));
        _play = Control(_playIcon, L.T("Воспроизведение или пауза (пробел)"), () => _ = Media.ToggleAsync());
        _next = Control(Ui.Icon("\uE893", 15), L.T("Следующий"), () => _ = Media.SkipAsync(true));
        _repeat = Control(_repeatIcon, L.T("Повтор"), () => _ = Media.RepeatAsync());
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(-9, 0, 0, 0) };
        foreach (Button b in new[] { _shuffle, _previous, _play, _next, _repeat }) buttons.Children.Add(b);

        var sound = new Grid { ColumnSpacing = 6, Height = 32, Margin = new Thickness(-9, 0, 0, 0) };
        sound.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        sound.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sound.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        sound.Children.Add(Control(_muteIcon, L.T("Выключить или включить звук"), () => { Audio.Muted = !Audio.Muted; Update(); }));
        _volume.ValueChanged += (_, e) =>
        {
            if (_sync) return;
            _movedAt = DateTime.Now;
            Audio.Volume = (int)e.NewValue;
            if (Audio.Muted && e.NewValue > 0) Audio.Muted = false;
            _volumeText!.Text = ((int)e.NewValue).ToString();
        };
        Grid.SetColumn(_volume, 1);
        sound.Children.Add(_volume);
        _volumeText = Ui.Text("", 12, false, 0.7);
        _volumeText.VerticalAlignment = VerticalAlignment.Center;
        _volumeText.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(_volumeText, 2);
        sound.Children.Add(_volumeText);

        var right = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(_title);
        right.Children.Add(_details);
        right.Children.Add(buttons);
        right.Children.Add(sound);
        Grid.SetColumn(right, 1);
        _root.Children.Add(right);
        Grid.SetColumn(_dots, 2);
        _root.Children.Add(_dots);

        _source = Media.SourceKey;
        Update();
    }

    private static Button Control(FontIcon icon, string tip, Action click)
    {
        Button b = Ui.Flat(icon, click, 14, 9, 7);
        b.IsTabStop = false;
        ToolTipService.SetToolTip(b, tip);
        return b;
    }

    private static void State(Button button, bool enabled, double opacity)
    {
        button.IsEnabled = enabled;
        button.Opacity = enabled ? opacity : 0.25;
    }

    public void Update()
    {
        Ui.Dark = _dark;
        bool any = Media.Title.Length > 0;
        _title.Text = any ? Media.Title : L.T("Сейчас ничего не играет");
        string name = Media.Sources.Count > 0 ? Media.Sources[Math.Clamp(Media.Index, 0, Media.Sources.Count - 1)].Name : "";
        _details.Text = string.Join("  ·  ", new[] { Media.Artist, name }.Where(s => s.Length > 0 && s != Media.Title));
        _details.Visibility = _details.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        _playIcon.Glyph = Media.Playing ? "\uE769" : "\uE768";
        State(_play, any, 1);
        State(_previous, any && Media.CanPrevious, 1);
        State(_next, any && Media.CanNext, 1);
        State(_shuffle, any && Media.CanShuffle, Media.Shuffle ? 1 : 0.55);
        State(_repeat, any && Media.CanRepeat, Media.Repeat != RepeatMode.None ? 1 : 0.55);
        _shuffle.Background = Media.CanShuffle && Media.Shuffle ? Ui.Press : Ui.Clear;
        _repeat.Background = Media.CanRepeat && Media.Repeat != RepeatMode.None ? Ui.Press : Ui.Clear;
        _repeatIcon.Glyph = Media.Repeat == RepeatMode.Track ? "\uE8ED" : "\uE8EE";

        if (!ReferenceEquals(_shownCover, Media.Cover))
        {
            bool appeared = _shownCover == null;
            _shownCover = Media.Cover;
            if (Media.Cover == null) { _cover.Background = Ui.Press; _cover.Child = _noCover; _cover.Width = CoverHeight; }
            else
            {
                // У роликов картинка широкая, у песен квадратная.
                double ratio = Media.Cover.PixelHeight > 0 ? (double)Media.Cover.PixelWidth / Media.Cover.PixelHeight : 1;
                _cover.Width = Math.Clamp(CoverHeight * ratio, CoverHeight, 150);
                _cover.Child = null;
                _cover.Background = new ImageBrush { ImageSource = Media.Cover, Stretch = Stretch.UniformToFill };
                if (appeared) Ui.Slide(_cover, 0, 0, 0, 0, 0.2, 1, 220);
            }
        }

        bool muted = Audio.Muted;
        int volume = Audio.Volume;
        _muteIcon.Glyph = muted || volume == 0 ? "\uE74F" : "\uE767";
        if ((DateTime.Now - _movedAt).TotalMilliseconds > 700 && volume >= 0)
        {
            _sync = true;
            _volume.Value = volume;
            _sync = false;
            _volumeText.Text = volume.ToString();
        }
        _volume.Opacity = muted ? 0.45 : 1;

        // Точки источников справа: столбик, потому что листаются вверх и вниз.
        string key = Media.Index + "|" + string.Join(",", Media.Sources.Select(s => s.Key + s.Playing));
        if (key != _dotsKey)
        {
            _dotsKey = key;
            _dots.Children.Clear();
            _dots.Visibility = Media.Sources.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            for (int i = 0; i < Media.Sources.Count; i++)
            {
                int index = i;
                var dot = new Ellipse { Width = 7, Height = 7, Fill = Ui.Ink(_dark), Opacity = i == Media.Index ? 1 : 0.35 };
                Button b = Ui.Flat(dot, () => Media.Select(index), 8, 5, 4);
                b.IsTabStop = false;
                ToolTipService.SetToolTip(b, Media.Sources[i].Name + (Media.Sources[i].Playing ? " · " + L.T("играет") : " · " + L.T("пауза")));
                _dots.Children.Add(b);
            }
        }

        // Сменился источник — страница въезжает с той стороны, куда листали.
        if (_source != Media.SourceKey)
        {
            _source = Media.SourceKey;
            Ui.Slide(_root, 0, 26 * Media.Direction, 0, 0, 0, 1, 220);
        }
    }
}
