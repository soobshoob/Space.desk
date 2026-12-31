using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>Одно уведомление программы.</summary>
internal sealed record ToastData(uint Id, string Aumid, string App, string Title, string Body, DateTime Time, Action? Click = null);

/// <summary>
/// Уведомления Windows в стиле оболочки: стеклянные карточки справа под полосой. Берём их из центра уведомлений Windows,
/// поэтому там они должны быть включены, а стандартные баннеры прячет режим «Не беспокоить».
/// </summary>
internal static class Toasts
{
    private const int MaxCards = 4;
    private static readonly List<ToastCard> Cards = new();     // сверху вниз, новые первыми
    private static readonly Stack<ToastCard> Spare = new();    // спрятанные окна для повторного использования
    private static readonly HashSet<uint> Seen = new();
    private static DispatcherTimer? _poll, _frame;
    private static UserNotificationListener? _listener;
    private static bool _busy, _first = true, _database, _denied;
    private static int _failures;

    public static void Start()
    {
        _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _poll.Tick += async (_, _) => { ToastMode.Tick(); Hint(); TelegramHint.Tick(); await PollAsync(); };
        _poll.Start();
        Touchpad.OverToast = SwipeAt;
    }

    /// <summary>Один раз подсказать, что в самой Windows уведомления выключены.</summary>
    private static void Hint()
    {
        if (!ToastMode.Off && !WindowsEnabled && !App.Settings.ToastsHinted)
        {
            App.Settings.ToastsHinted = true;
            App.Settings.Save();
            Show(new ToastData(0, "", "Space.desk", L.T("Уведомления Windows выключены"),
                L.T("Нажмите и включите «Уведомления»: сообщения появятся здесь, а баннеры Windows оболочка спрячет."), DateTime.Now, OpenSettings));
        }
    }

    private static DateTime _readAt = DateTime.MinValue;

    /// <summary>Уведомления читаются (или выключены в оболочке нарочно), значит баннеры Windows не нужны.</summary>
    public static bool Healthy => ToastMode.Off || (DateTime.Now - _readAt).TotalSeconds < 10;

    /// <summary>Включены ли уведомления в Windows вообще. Если нет, программы их просто не присылают.</summary>
    public static bool WindowsEnabled
    {
        get
        {
            try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled", 1) is not int v || v != 0; }
            catch { return true; }
        }
    }

    public static void OpenSettings() => Launcher.Open(_denied ? "ms-settings:privacy-notifications" : "ms-settings:notifications");

    public static void Example()
    {
        Sounds.Play("notify");
        Show(new ToastData(0, "", "Space.desk", L.T("Пример уведомления"),
        L.T("Смахните в любую сторону, чтобы убрать, или нажмите, чтобы открыть программу."), DateTime.Now, () => { }));
    }

    // ---------- получение ----------

    private static async Task PollAsync()
    {
        if (_busy || ToastMode.Off) return;
        _busy = true;
        try
        {
            List<ToastData> now = _database ? await Task.Run(ToastBase.Read) : await ListenAsync();
            _failures = 0;
            _readAt = DateTime.Now;
            // При запуске старые уведомления не показываем, только запоминаем.
            List<ToastData> fresh = now.Where(t => Seen.Add(t.Id)).ToList();
            if (_first) { _first = false; Log.Write($"Уведомления: источник — {(_database ? "база Windows" : "служба Windows")}, уже есть {now.Count}, в Windows {(WindowsEnabled ? "включены" : "выключены")}"); return; }
            foreach (ToastData t in fresh.OrderBy(t => t.Time))
            {
                if (DateTime.Now - t.Time > TimeSpan.FromMinutes(2)) continue;
                if (ToastMode.Quiet) { ToastMode.Missed(t.App); continue; }
                // Фильм или игра на весь экран: не мешаем, уведомление останется в центре уведомлений.
                if (Saver.Running || (Foreground.IsFullscreen && !RemoteDesk.Active)) { Log.Write("Уведомления: пропущено, полный экран — " + t.App); continue; }
                Show(t);
            }
        }
        catch (Exception ex)
        {
            if (!_database)
            {
                _database = true;
                _first = true; // номера в базе свои: уже лежащие там снова только запоминаем
                Log.Write("Уведомления: служба Windows не отдаёт список (" + ex.Message.Trim() + "), читаю базу");
            }
            else if (++_failures == 1) Log.Write("Уведомления, база: " + ex.Message.Trim());
            else if (_failures > 30 && _poll != null) _poll.Interval = TimeSpan.FromSeconds(30);
        }
        finally { _busy = false; }
    }

    private static async Task<List<ToastData>> ListenAsync()
    {
        if (_listener == null)
        {
            UserNotificationListener listener = UserNotificationListener.Current;
            UserNotificationListenerAccessStatus access = await listener.RequestAccessAsync();
            _denied = access == UserNotificationListenerAccessStatus.Denied;
            if (access != UserNotificationListenerAccessStatus.Allowed) throw new InvalidOperationException("доступ: " + access);
            _listener = listener;
        }
        var list = new List<ToastData>();
        foreach (UserNotification n in await _listener.GetNotificationsAsync(NotificationKinds.Toast))
        {
            if (Seen.Contains(n.Id)) { list.Add(new ToastData(n.Id, "", "", "", "", default)); continue; }
            string aumid = "", app = "";
            try { aumid = n.AppInfo?.AppUserModelId ?? ""; app = n.AppInfo?.DisplayInfo?.DisplayName ?? ""; } catch { } // у обычных программ сведений может не быть
            IReadOnlyList<AdaptiveNotificationText>? texts = null;
            try { texts = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric)?.GetTextElements(); } catch { }
            List<string> lines = texts?.Select(t => t.Text ?? "").Where(t => t.Trim().Length > 0).ToList() ?? new();
            list.Add(Make(n.Id, aumid, app, lines, n.CreationTime.LocalDateTime));
        }
        return list;
    }

    internal static ToastData Make(uint id, string aumid, string app, List<string> lines, DateTime time)
    {
        if (app.Length == 0) app = Apps.All.FirstOrDefault(a => a.Id.Equals(aumid, StringComparison.OrdinalIgnoreCase))?.Name ?? "";
        if (app.Length == 0 && aumid.Length > 0) app = aumid.Substring(aumid.LastIndexOf('!') + 1);
        string title = lines.Count > 0 ? lines[0].Trim() : app;
        return new ToastData(id, aumid, app, title, string.Join("\n", lines.Skip(1)).Trim(), time);
    }

    /// <summary>После «выключены»: всё, что накопилось, только запомнить, не показывать.</summary>
    internal static void Forgive() => _first = true;

    internal static void ClearAll()
    {
        foreach (ToastCard card in Cards.ToList()) card.Leave(1, 0);
    }

    // ---------- показ ----------

    public static void Show(ToastData toast)
    {
        // «Ножницы» присылают уведомление о снимке без звука: звук играет оболочка (настраивается в «Звуках», как остальные).
        if (toast.Aumid.Contains("ScreenSketch", StringComparison.OrdinalIgnoreCase)) Sounds.Play("shot");
        NotifyLog.Add(toast);
        // Где показывать, выбирает человек: в центральном поле (оно вырастает под размер уведомления) или карточками справа.
        if (App.Settings.ToastsInField && App.TopBar?.ShowToast(toast) == true) return;
        try
        {
            foreach (ToastCard extra in Cards.Where(c => !c.Leaving).Skip(MaxCards - 1).ToList()) extra.Leave(1, 0);
            ToastCard card = Spare.Count > 0 ? Spare.Pop() : new ToastCard();
            Cards.Insert(0, card);
            card.Open(toast);
            Arrange();
            if (_frame == null)
            {
                _frame = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
                _frame.Tick += (_, _) => Frame();
            }
            _frame.Start();
            Log.Write("Уведомление: " + toast.App); // текст сообщений в журнал не пишем
        }
        catch (Exception ex) { Log.Write("Уведомления, показ: " + ex); }
    }

    /// <summary>Карточки стоят столбиком от полосы вниз.</summary>
    internal static void Arrange()
    {
        if (App.TopBar == null) return;
        RECT bar = App.TopBar.BarRect;
        int y = bar.Bottom;
        foreach (ToastCard card in Cards.Where(c => !c.Leaving))
        {
            y += card.Gap;
            card.HomeX = bar.Right - card.PixelWidth - card.Gap;
            card.HomeY = y;
            y += card.PixelHeight;
        }
    }

    private static void Frame()
    {
        foreach (ToastCard card in Cards.ToList())
        {
            if (!card.Step()) continue;
            Cards.Remove(card);
            card.HidePopup();
            Spare.Push(card);
            Arrange();
        }
        if (Cards.Count == 0) _frame?.Stop();
    }

    /// <summary>Двумя пальцами по тачпаду над карточкой: смахнуть в ту же сторону.</summary>
    private static bool SwipeAt(POINT p, int dx, int dy)
    {
        ToastCard? card = Cards.FirstOrDefault(c => !c.Leaving && c.Contains(p));
        if (card == null) return false;
        card.Dismiss(dx, dy);
        return true;
    }

    /// <summary>Убрать и из центра уведомлений Windows: его уже видели.</summary>
    internal static void Forget(ToastData toast)
    {
        if (toast.Id == 0 || _database || _listener == null) return;
        try { _listener.RemoveNotification(toast.Id); } catch { } // могло исчезнуть само
    }

    /// <summary>Открыть программу, от которой пришло уведомление: показать её окно или запустить.</summary>
    internal static void Launch(ToastData toast)
    {
        if (toast.Click != null) { toast.Click(); return; }
        if (toast.Aumid.Length == 0) return;
        WinInfo? window = WindowTracker.Snapshot().FirstOrDefault(w =>
            w.Aumid.Equals(toast.Aumid, StringComparison.OrdinalIgnoreCase) || w.Key.Equals(toast.Aumid, StringComparison.OrdinalIgnoreCase)
            || System.IO.Path.GetFileNameWithoutExtension(w.ExePath).Equals(toast.Aumid, StringComparison.OrdinalIgnoreCase));
        if (window != null) WindowTracker.Activate(window.Hwnd);
        else Launcher.Open("explorer.exe", @"shell:AppsFolder\" + toast.Aumid);
    }
}

/// <summary>Карточка уведомления: выезжает справа, её можно схватить и смахнуть в любую сторону.</summary>
internal sealed class ToastCard : GlassPopup
{
    private const double CardWidth = 360, CardRadius = 20;
    private const int LifeMs = 7000;
    private ToastData _toast = new(0, "", "", "", "", default);
    private double _x, _y;              // где окно сейчас, в пикселях
    private int _w, _h, _screenRight;
    private bool _dragging, _moved;
    private POINT _from;
    private double _fromX, _fromY;
    private int _leaveX, _leaveY;       // куда улетает
    private double _leave;              // 0…1 — насколько улетела
    private DateTime _hideAt;
    private (int, int, int, int, int) _last;
    private bool _behindDark = true;

    public int HomeX, HomeY;
    public bool Leaving { get; private set; }
    public int PixelWidth => _w;
    public int PixelHeight => _h;
    public int Gap => (int)Math.Round(12 * Scale);

    public ToastCard()
    {
        Radius = CardRadius;
        // Щелчок по карточке не забирает ввод у программы, где сейчас печатают.
        long ex = GetWindowLongPtr(Hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(Hwnd, GWL_EXSTYLE, new IntPtr(ex | 0x08000000 /* WS_EX_NOACTIVATE */));

        Host.PointerPressed += (_, e) =>
        {
            if (Leaving || !e.GetCurrentPoint(Host).Properties.IsLeftButtonPressed) return;
            _dragging = Host.CapturePointer(e.Pointer);
            _moved = false;
            GetCursorPos(out _from);
            _fromX = _x; _fromY = _y;
        };
        Host.PointerMoved += (_, _) =>
        {
            if (!_dragging) return;
            GetCursorPos(out POINT p);
            int dx = p.X - _from.X, dy = p.Y - _from.Y;
            if (!_moved && Math.Abs(dx) + Math.Abs(dy) < 6 * Scale) return;
            _moved = true;
            _x = _fromX + dx; _y = _fromY + dy;
            Place();
        };
        Host.PointerReleased += (_, e) => { Drop(true); Host.ReleasePointerCapture(e.Pointer); }; // сначала решаем, потом отпускаем: потеря захвата тоже вызывает Drop
        Host.PointerCanceled += (_, _) => Drop(false);
        Host.PointerCaptureLost += (_, _) => Drop(false);
    }

    /// <summary>Отпустили: далеко утащили — улетает туда же, не двигали — это нажатие, иначе возвращается на место.</summary>
    private void Drop(bool released)
    {
        if (!_dragging) return;
        _dragging = false;
        double dx = _x - _fromX, dy = _y - _fromY;
        if (_moved)
        {
            if (Math.Max(Math.Abs(dx), Math.Abs(dy)) > 60 * Scale)
                Dismiss(Math.Abs(dx) >= Math.Abs(dy) ? Math.Sign(dx) : 0, Math.Abs(dy) > Math.Abs(dx) ? Math.Sign(dy) : 0);
            else _hideAt = DateTime.Now.AddMilliseconds(LifeMs);
        }
        else if (released)
        {
            Toasts.Launch(_toast);
            Dismiss(1, 0);
        }
    }

    public void Dismiss(int dx, int dy)
    {
        Toasts.Forget(_toast);
        Leave(dx, dy);
    }

    public void Leave(int dx, int dy)
    {
        if (Leaving) return;
        Leaving = true;
        _dragging = false;
        _leaveX = dx; _leaveY = dy;
        _leave = 0;
        Toasts.Arrange();
    }

    public bool Contains(POINT p) => p.X >= _x && p.X < _x + _w && p.Y >= _y && p.Y < _y + _h;

    public void Open(ToastData toast)
    {
        _toast = toast;
        Leaving = false;
        _dragging = false;
        _leave = 0;
        _last = default;
        RECT bar = App.TopBar!.BarRect;
        _screenRight = bar.Right;
        SetWindowPos(Hwnd, IntPtr.Zero, bar.Left + 40, bar.Bottom + 40, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE); // масштаб — от монитора с полосой
        double scale = Scale;

        // Высота по числу строк: до трёх строк текста.
        int lines = toast.Body.Length == 0 ? 0 : Math.Clamp(toast.Body.Split('\n').Sum(l => Math.Max(1, (int)Math.Ceiling(l.Length / 42.0))), 1, 3);
        double height = (14 + 17 + 3 + 20 + (lines > 0 ? 2 + lines * 18.5 : 0) + 14) * Math.Max(1, Ui.Scale);
        _w = (int)Math.Ceiling(CardWidth * scale);
        _h = (int)Math.Ceiling(height * scale);

        var home = new RECT { Left = bar.Right - _w - Gap, Top = bar.Bottom + Gap, Right = bar.Right - Gap, Bottom = bar.Bottom + Gap + _h };
        bool dark = ThemeSampler.Resolve(App.Settings.CenterTheme, home, ref _behindDark, App.TopBar.IsDark);
        _x = bar.Right; // выезжает из-за правого края
        _y = home.Top;
        HoldUntil = DateTime.MaxValue; // закрывается своим сценарием, а не уходом курсора
        PresentPassive(Build(toast, lines, dark), new RECT { Left = (int)_x, Top = (int)_y, Right = (int)_x + _w, Bottom = (int)_y + _h }, dark);
        PanelWindow.KeepOnTop(Hwnd, "уведомление");
        _hideAt = DateTime.Now.AddMilliseconds(LifeMs);
    }

    private static FrameworkElement Build(ToastData toast, int lines, bool dark)
    {
        Ui.Dark = dark;
        var grid = new Grid { Padding = new Thickness(14), ColumnSpacing = 12, Background = Ui.Clear };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (toast.Aumid.Length > 0)
        {
            var icon = new Image { Width = 36, Height = 36, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
            _ = Ui.LoadIconAsync(icon, @"shell:AppsFolder\" + toast.Aumid, 96);
            grid.Children.Add(icon);
        }
        else
        {
            FontIcon bell = Ui.Icon("\uEA8F", 22);
            bell.Width = 36;
            bell.VerticalAlignment = VerticalAlignment.Top;
            bell.Margin = new Thickness(0, 6, 0, 0);
            grid.Children.Add(bell);
        }

        var text = new StackPanel { Spacing = 2 };
        var head = new Grid();
        TextBlock app = Ui.Text(toast.App, 11.5, false, 0.6);
        app.TextTrimming = TextTrimming.CharacterEllipsis;
        app.Margin = new Thickness(0, 0, 44, 0);
        TextBlock time = Ui.Text(toast.Time.ToString("HH:mm"), 11.5, false, 0.6);
        time.HorizontalAlignment = HorizontalAlignment.Right;
        head.Children.Add(app);
        head.Children.Add(time);
        text.Children.Add(head);
        TextBlock title = Ui.Text(toast.Title, 14, true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        text.Children.Add(title);
        if (lines > 0)
        {
            TextBlock body = Ui.Text(toast.Body, 13, false, 0.85);
            body.TextWrapping = TextWrapping.Wrap;
            body.MaxLines = lines;
            body.TextTrimming = TextTrimming.CharacterEllipsis;
            text.Children.Add(body);
        }
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    /// <summary>Один кадр движения. true — карточка улетела, окно свободно.</summary>
    public bool Step()
    {
        if (Leaving)
        {
            _leave = Math.Min(1, _leave + 15 / 190.0);
            _x += _leaveX * _w * 0.07;
            _y += _leaveY * _h * 0.10;
            Place();
            return _leave >= 1;
        }
        if (_dragging) return false;

        double dx = HomeX - _x, dy = HomeY - _y;
        if (Math.Abs(dx) > 0.6 || Math.Abs(dy) > 0.6)
        {
            _x = Math.Abs(dx) < 1 ? HomeX : _x + dx * 0.2;
            _y = Math.Abs(dy) < 1 ? HomeY : _y + dy * 0.2;
            Place();
        }
        // Пока курсор на карточке, она не уходит.
        GetCursorPos(out POINT p);
        if (Contains(p)) _hideAt = DateTime.Now.AddMilliseconds(2500) > _hideAt ? DateTime.Now.AddMilliseconds(2500) : _hideAt;
        else if (DateTime.Now > _hideAt) Leave(1, 0);
        return false;
    }

    private void Place()
    {
        int x = (int)Math.Round(_x), y = (int)Math.Round(_y);
        // Видимая часть: за правым краем экрана карточки нет (там может быть другой монитор), при уходе она тает с переднего края.
        int l = Leaving && _leaveX < 0 ? (int)(_leave * _w) : 0;
        int r = Leaving && _leaveX > 0 ? (int)((1 - _leave) * _w) : _w;
        int t = Leaving && _leaveY < 0 ? (int)(_leave * _h) : 0;
        int b = Leaving && _leaveY > 0 ? (int)((1 - _leave) * _h) : _h;
        r = Math.Min(r, Math.Max(0, _screenRight - x));
        var shape = (l, t, r, b, _w * 10000 + _h);
        if (shape != _last)
        {
            _last = shape;
            int d = (int)Math.Round(CardRadius * Scale * 2);
            IntPtr region = CreateRoundRectRgn(0, 0, _w + 1, _h + 1, d, d);
            IntPtr part = CreateRectRgn(l, t, Math.Max(l, r), Math.Max(t, b));
            CombineRgn(region, region, part, 1 /* RGN_AND */);
            DeleteObject(part);
            SetWindowRgn(Hwnd, region, true);
        }
        SetWindowPos(Hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    protected override void Shape(RECT r) => Place(); // форму задаём сами
}

/// <summary>Запасной путь: база уведомлений Windows, только чтение. Библиотека SQLite входит в саму Windows.</summary>
internal static class ToastBase
{
    private const string Lib = "winsqlite3.dll";
    [DllImport(Lib)] private static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Lib)] private static extern int sqlite3_close(IntPtr db);
    [DllImport(Lib)] private static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Lib)] private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int length, out IntPtr statement, IntPtr tail);
    [DllImport(Lib)] private static extern int sqlite3_step(IntPtr statement);
    [DllImport(Lib)] private static extern int sqlite3_finalize(IntPtr statement);
    [DllImport(Lib)] private static extern long sqlite3_column_int64(IntPtr statement, int column);
    [DllImport(Lib)] private static extern IntPtr sqlite3_column_blob(IntPtr statement, int column);
    [DllImport(Lib)] private static extern int sqlite3_column_bytes(IntPtr statement, int column);

    private static byte[] Z(string s) => Encoding.UTF8.GetBytes(s + "\0");

    private static string Text(IntPtr statement, int column)
    {
        IntPtr data = sqlite3_column_blob(statement, column);
        int size = sqlite3_column_bytes(statement, column);
        if (data == IntPtr.Zero || size <= 0) return "";
        var bytes = new byte[size];
        Marshal.Copy(data, bytes, 0, size);
        return Encoding.UTF8.GetString(bytes);
    }

    public static List<ToastData> Read()
    {
        string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Windows\Notifications\wpndatabase.db");
        var list = new List<ToastData>();
        int code = sqlite3_open_v2(Z(file), out IntPtr db, 1 /* только чтение */, IntPtr.Zero);
        try
        {
            if (code != 0) throw new InvalidOperationException("не открылась, код " + code);
            sqlite3_busy_timeout(db, 300);
            code = sqlite3_prepare_v2(db, Z("SELECT n.Id, h.PrimaryId, n.Payload, n.ArrivalTime FROM Notification n JOIN NotificationHandler h ON h.RecordId = n.HandlerId WHERE n.Type = 'toast' ORDER BY n.ArrivalTime DESC LIMIT 20"), -1, out IntPtr rows, IntPtr.Zero);
            if (code != 0) throw new InvalidOperationException("запрос не принят, код " + code);
            try
            {
                while (sqlite3_step(rows) == 100 /* есть строка */)
                {
                    DateTime time;
                    try { time = DateTime.FromFileTime(sqlite3_column_int64(rows, 3)); } catch { time = DateTime.Now; }
                    list.Add(Toasts.Make((uint)sqlite3_column_int64(rows, 0), Text(rows, 1), "", Lines(Text(rows, 2)), time));
                }
            }
            finally { sqlite3_finalize(rows); }
        }
        finally { if (db != IntPtr.Zero) sqlite3_close(db); }
        return list;
    }

    private static List<string> Lines(string payload)
    {
        var lines = new List<string>();
        try
        {
            using XmlReader reader = XmlReader.Create(new StringReader(payload.TrimStart('\uFEFF').TrimEnd('\0')), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            bool visual = false;
            while (!reader.EOF)
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "visual") visual = true;
                else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "visual") break;
                if (visual && reader.NodeType == XmlNodeType.Element && reader.LocalName == "text")
                {
                    bool attribution = reader.GetAttribute("placement") == "attribution";
                    string text = reader.ReadElementContentAsString(); // сам переходит к следующему узлу
                    if (!attribution && text.Trim().Length > 0) lines.Add(text);
                    continue;
                }
                reader.Read();
            }
        }
        catch { } // незнакомый вид — покажем хотя бы название программы
        return lines;
    }
}

/// <summary>
/// Показывать уведомления, не беспокоить или выключить — на время или без срока. Выбор переживает перезапуск.
/// «Не беспокоить»: карточек нет, но пропущенное считается и потом приходит одной сводкой. «Выключены»: оболочка их не смотрит вовсе.
/// </summary>
internal static class ToastMode
{
    public const int Morning = -2, Forever = -1;
    private const int MorningHour = 8;
    private static readonly Dictionary<string, int> _missed = new();

    public static bool Quiet => App.Settings.ToastMode == "dnd";
    public static bool Off => App.Settings.ToastMode == "off";
    public static bool On => !Quiet && !Off;

    public static void Set(string mode, int minutes = Forever)
    {
        Settings s = App.Settings;
        bool wasOff = Off;
        s.ToastMode = mode;
        s.ToastChoice = mode == "on" ? 0 : minutes;
        s.ToastUntil = mode == "on" || minutes == Forever ? null
            : minutes == Morning ? (DateTime.Now.Hour < MorningHour ? DateTime.Today : DateTime.Today.AddDays(1)).AddHours(MorningHour)
            : DateTime.Now.AddMinutes(minutes);
        s.Save();
        Log.Write("Уведомления: режим " + mode + (s.ToastUntil is DateTime until ? " до " + until.ToString("dd.MM HH:mm") : ""));
        Sounds.Start(); // в режиме «не беспокоить» молчит и звук
        if (wasOff && mode != "off") Toasts.Forgive();
        if (mode == "off") _missed.Clear();
        if (mode != "on") Toasts.ClearAll();
        else Summary();
    }

    /// <summary>Срок вышел — возвращаем уведомления.</summary>
    public static void Tick()
    {
        if (!On && App.Settings.ToastUntil is DateTime until && DateTime.Now >= until) Set("on");
    }

    public static void Missed(string app)
    {
        _missed.TryGetValue(app, out int count);
        _missed[app] = count + 1;
    }

    private static void Summary()
    {
        if (_missed.Count == 0) return;
        string apps = string.Join(", ", _missed.OrderByDescending(m => m.Value).Select(m => m.Key + " " + m.Value));
        int total = _missed.Values.Sum();
        _missed.Clear();
        Toasts.Show(new ToastData(0, "", "Space.desk", L.T("Пропущено уведомлений: ") + total, apps, DateTime.Now, () => Launcher.Open("ms-actioncenter:")));
    }

    public static string Describe()
    {
        if (On) return Toasts.WindowsEnabled ? L.T("включены") : L.T("выключены в Windows");
        string mode = Quiet ? L.T("не беспокоить") : L.T("выключены");
        return mode + ", " + (App.Settings.ToastUntil is DateTime until ? L.T("до ") + until.ToString("HH:mm") : L.T("без срока"));
    }

    public static string Glyph => On ? "\uEA8F" : "\uE7ED";
}

/// <summary>Меню уведомлений: открывается с плитки в быстрой панели.</summary>
internal sealed class ToastPopup : GlassPopup
{
    private RECT _anchor;

    public void Toggle(RECT anchor, bool dark)
    {
        if (!BeginToggle(dark)) return;
        _anchor = anchor;
        Build(dark);
    }

    private void Build(bool dark)
    {
        Ui.Dark = dark;
        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(14) };
        var head = new Grid { ColumnSpacing = 10 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.Children.Add(Ui.Icon(ToastMode.Glyph, 18));
        var names = new StackPanel();
        names.Children.Add(Ui.Text(L.T("Уведомления"), 16, true));
        names.Children.Add(Ui.Text(ToastMode.Describe(), 13, false, 0.65));
        Grid.SetColumn(names, 1);
        head.Children.Add(names);
        panel.Children.Add(head);

        // Одна кнопка на оба случая: всё включено — выключает сразу и без срока, иначе — включает обратно.
        bool shown = ToastMode.On;
        Button main = Ui.Pill(shown ? L.T("Отключить уведомления") : L.T("Включить уведомления"), !shown, dark, () => { ToastMode.Set(shown ? "off" : "on"); Build(dark); });
        main.HorizontalAlignment = HorizontalAlignment.Stretch;
        panel.Children.Add(main);

        Section(panel, "dnd", L.T("Не беспокоить"), L.T("Карточек не будет, потом придёт сводка пропущенного."), dark);
        Section(panel, "off", L.T("Выключить"), L.T("Оболочка их не показывает и не считает."), dark);

        panel.Children.Add(Ui.Divider());
        if (!Toasts.WindowsEnabled)
        {
            TextBlock note = Ui.Text(L.T("В самой Windows уведомления выключены, поэтому программы их не присылают."), 13, false, 0.65);
            note.TextWrapping = TextWrapping.Wrap;
            panel.Children.Add(note);
        }
        panel.Children.Add(Sounds.VolumeRow(dark));
        panel.Children.Add(Ui.Row("\uE713", L.T("Уведомления в Windows"), L.T("открыть"), () => { HidePopup(); Toasts.OpenSettings(); }));
        Present(panel, 330, 470, (w, h) => Below(_anchor, w, h, alignRight: true), dark);
    }

    private void Section(StackPanel panel, string mode, string title, string hint, bool dark)
    {
        var box = new StackPanel { Spacing = 6 };
        box.Children.Add(Ui.Text(title, 14, true));
        TextBlock small = Ui.Text(hint, 12.5, false, 0.65);
        small.TextWrapping = TextWrapping.Wrap;
        box.Children.Add(small);

        (string label, int minutes)[] options = { (L.T("30 мин"), 30), (L.T("1 час"), 60), (L.T("2 часа"), 120), (L.T("4 часа"), 240), (L.T("До утра"), ToastMode.Morning), (L.T("Без срока"), ToastMode.Forever) };
        var grid = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
        for (int i = 0; i < 3; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition());
        for (int i = 0; i < options.Length; i++)
        {
            int minutes = options[i].minutes;
            bool selected = App.Settings.ToastMode == mode && App.Settings.ToastChoice == minutes;
            // Повторное нажатие на выбранный срок возвращает уведомления.
            Button pill = Ui.Pill(options[i].label, selected, dark, () => { ToastMode.Set(selected ? "on" : mode, minutes); Build(dark); });
            pill.HorizontalAlignment = HorizontalAlignment.Stretch;
            pill.Padding = new Thickness(4, 0, 4, 0);
            if (minutes == ToastMode.Morning) ToolTipService.SetToolTip(pill, L.T("до ") + "08:00");
            Grid.SetColumn(pill, i % 3);
            Grid.SetRow(pill, i / 3);
            grid.Children.Add(pill);
        }
        box.Children.Add(grid);
        panel.Children.Add(box);
    }
}
