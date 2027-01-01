using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>Простой калькулятор для быстрого поиска: + - * / ^ %, скобки, sqrt, sin, cos, tan, ln, log, abs, pi, e.</summary>
internal static class Calculator
{
    public static bool TryEvaluate(string text, out double value)
    {
        value = 0;
        string s = text.Trim().TrimStart('=').Replace(',', '.').Replace("×", "*").Replace("÷", "/").Replace("π", "pi");
        if (s.Length < 2 || !s.Any(char.IsDigit)) return false;
        bool hasOperator = s.IndexOfAny(new[] { '+', '-', '*', '/', '^', '%', '(' }) >= 0;
        if (!hasOperator) return false;
        foreach (char c in s)
            if (!(char.IsLetterOrDigit(c) || " .+-*/^%()".IndexOf(c) >= 0)) return false;
        try
        {
            int pos = 0;
            value = Sum(s, ref pos);
            Skip(s, ref pos);
            return pos == s.Length && !double.IsNaN(value) && !double.IsInfinity(value);
        }
        catch { return false; }
    }

    public static string Format(double value) =>
        Math.Abs(value - Math.Round(value)) < 1e-12 && Math.Abs(value) < 1e15
            ? Math.Round(value).ToString("#,0", CultureInfo.InvariantCulture).Replace(',', ' ')
            : value.ToString("0.##########", CultureInfo.InvariantCulture);

    private static void Skip(string s, ref int p) { while (p < s.Length && s[p] == ' ') p++; }

    private static double Sum(string s, ref int p)
    {
        double v = Product(s, ref p);
        while (true)
        {
            Skip(s, ref p);
            if (p < s.Length && s[p] == '+') { p++; v += Product(s, ref p); }
            else if (p < s.Length && s[p] == '-') { p++; v -= Product(s, ref p); }
            else return v;
        }
    }

    private static double Product(string s, ref int p)
    {
        double v = Power(s, ref p);
        while (true)
        {
            Skip(s, ref p);
            if (p < s.Length && s[p] == '*') { p++; v *= Power(s, ref p); }
            else if (p < s.Length && s[p] == '/') { p++; v /= Power(s, ref p); }
            else if (p < s.Length && s[p] == '%') { p++; Skip(s, ref p); if (p < s.Length && (char.IsDigit(s[p]) || s[p] == '(')) v %= Power(s, ref p); else v /= 100; }
            else return v;
        }
    }

    private static double Power(string s, ref int p)
    {
        double v = Unary(s, ref p);
        Skip(s, ref p);
        if (p < s.Length && s[p] == '^') { p++; return Math.Pow(v, Power(s, ref p)); }
        return v;
    }

    private static double Unary(string s, ref int p)
    {
        Skip(s, ref p);
        if (p < s.Length && s[p] == '-') { p++; return -Unary(s, ref p); }
        if (p < s.Length && s[p] == '+') { p++; return Unary(s, ref p); }
        return Atom(s, ref p);
    }

    private static double Atom(string s, ref int p)
    {
        Skip(s, ref p);
        if (p >= s.Length) throw new FormatException();
        if (s[p] == '(')
        {
            p++;
            double v = Sum(s, ref p);
            Skip(s, ref p);
            if (p >= s.Length || s[p] != ')') throw new FormatException();
            p++;
            return v;
        }
        if (char.IsDigit(s[p]) || s[p] == '.')
        {
            int start = p;
            while (p < s.Length && (char.IsDigit(s[p]) || s[p] == '.')) p++;
            return double.Parse(s.Substring(start, p - start), CultureInfo.InvariantCulture);
        }
        if (char.IsLetter(s[p]))
        {
            int start = p;
            while (p < s.Length && char.IsLetter(s[p])) p++;
            string name = s.Substring(start, p - start).ToLowerInvariant();
            if (name == "pi") return Math.PI;
            if (name == "e") return Math.E;
            double x = Atom(s, ref p);
            return name switch
            {
                "sqrt" => Math.Sqrt(x),
                "sin" => Math.Sin(x),
                "cos" => Math.Cos(x),
                "tan" or "tg" => Math.Tan(x),
                "ln" => Math.Log(x),
                "log" or "lg" => Math.Log10(x),
                "abs" => Math.Abs(x),
                "exp" => Math.Exp(x),
                _ => throw new FormatException(),
            };
        }
        throw new FormatException();
    }
}

/// <summary>Дополнения быстрого поиска: калькулятор, поиск в сети, вопрос ИИ, команды оболочки.</summary>
internal static class SearchPlugins
{
    private const string GlobeIcon = @"C:\Windows\System32\inetcpl.cpl";

    private static SearchResult Web(string title, string detail, string url) =>
        new() { Name = title, Detail = detail, IconSource = "", Open = () => Launcher.Open(url) };

    /// <summary>Результаты, которые идут первыми (точные команды).</summary>
    public static List<SearchResult> Before(string text)
    {
        var list = new List<SearchResult>();
        string trimmed = text.Trim();

        list.AddRange(ShellCommands.Rows(text));
        if (Calculator.TryEvaluate(trimmed, out double value))
        {
            string result = Calculator.Format(value);
            list.Add(new SearchResult { Name = "= " + result, Detail = L.T("Enter: скопировать"), Open = () => Copy(result.Replace(" ", "")) });
        }

        // Короткие приставки: «g запрос», «? запрос», «ai запрос», «ии запрос», «gpt запрос»
        (string prefix, Func<string, SearchResult> make)[] prefixes =
        {
            ("g ", q => Web("Google: " + q, L.T("Поиск в браузере"), "https://www.google.com/search?q=" + Uri.EscapeDataString(q))),
            ("? ", q => Web("Google: " + q, L.T("Поиск в браузере"), "https://www.google.com/search?q=" + Uri.EscapeDataString(q))),
            ("yt ", q => Web("YouTube: " + q, L.T("Поиск в браузере"), "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(q))),
            ("ai ", q => Web(L.T("Спросить Claude: ") + q, L.T("Откроется новый чат"), "https://claude.ai/new?q=" + Uri.EscapeDataString(q))),
            ("ші ", q => Web(L.T("Спросить Claude: ") + q, L.T("Откроется новый чат"), "https://claude.ai/new?q=" + Uri.EscapeDataString(q))),
            ("gpt ", q => Web(L.T("Спросить ChatGPT: ") + q, L.T("Откроется новый чат"), "https://chatgpt.com/?q=" + Uri.EscapeDataString(q))),
        };
        foreach (var (prefix, make) in prefixes)
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && trimmed.Length > prefix.Length)
                list.Add(make(trimmed.Substring(prefix.Length).Trim()));

        // Адрес сайта
        if (!trimmed.Contains(' ') && trimmed.Contains('.') && Uri.TryCreate(trimmed.Contains("://") ? trimmed : "https://" + trimmed, UriKind.Absolute, out Uri? uri)
            && uri.Host.Contains('.') && !trimmed.EndsWith('.') && char.IsLetter(trimmed[^1]) && list.Count == 0 && !Calculator.TryEvaluate(trimmed, out _))
            list.Add(Web(L.T("Открыть ") + uri.Host, L.T("Сайт"), uri.ToString()));

        // Команды оболочки
        (string words, string title, Action run)[] commands =
        {
            ("не засыпать не засинати keep awake", L.T("Не засыпать: 2 часа"), () => Caffeine.Set(120, App.Settings.CaffeineDisplay)),
            ("не беспокоить не турбувати тишина тиша do not disturb", L.T("Не беспокоить: 1 час"), () => ToastMode.Set("dnd", 60)),
            ("заблокировать заблокувати блокування блокировка lock", L.T("Заблокировать компьютер"), () => LockWorkStation()),
            ("параметры параметри налаштування настройки windows settings", L.T("Параметры Windows"), () => Launcher.Open("ms-settings:")),
            ("плитки окна вікна расставить розставити tile", L.T("Расставить окна плитками сейчас"), () => Tiler.ArrangeNow()),
            ("все приложения усі програми all apps launchpad", L.T("Все приложения"), () => App.Launchpad.Toggle()),
            ("заметка нотатка стикер стікер note sticky notes", L.T("Новая заметка"), () => Notes.New()),
            ("заметки нотатки показать показати notes show", L.T("Показать все заметки"), () => Notes.ShowAll()),
        };
        if (trimmed.Length >= 3)
            foreach (var (words, title, run) in commands)
                if (words.Contains(trimmed, StringComparison.OrdinalIgnoreCase) || title.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                    list.Add(new SearchResult { Name = title, Detail = L.T("Команда"), Open = run });
        return list;
    }

    /// <summary>Результаты, которые идут последними: то же самое можно спросить в сети или у ИИ.</summary>
    public static List<SearchResult> After(string text)
    {
        string q = text.Trim();
        var list = new List<SearchResult>();
        if (q.Length < 2) return list;
        foreach (string prefix in new[] { "g ", "? ", "yt ", "ai ", "ші ", "gpt " })
            if (q.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return list; // приставка уже дала свою строку
        list.Add(Web(L.T("Искать в Google: ") + q, L.T("Новая вкладка браузера"), "https://www.google.com/search?q=" + Uri.EscapeDataString(q)));
        list.Add(Web(L.T("Спросить Claude: ") + q, L.T("Новый чат"), "https://claude.ai/new?q=" + Uri.EscapeDataString(q)));
        return list;
    }

    private static void Copy(string text)
    {
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
        }
        catch (Exception ex) { Log.Write("Буфер обмена: " + ex.Message); }
    }
}

/// <summary>
/// Расстановка окон плитками. На каждом мониторе окна делят рабочую область по выбранной схеме;
/// расстановка пересчитывается, когда на мониторе появляется или исчезает окно.
/// Плитка не бывает мельче удобного размера: лишние окна ложатся стопкой в последнюю, их достают доком или Alt+Tab.
/// Развёрнутые окна не трогаем. Программам для 3D нужна вся ширина: на горизонтальном экране они сами по себе,
/// на вертикальном получают полосу во всю ширину с пропорциями обычного экрана.
/// </summary>
internal static class Tiler
{
    private const double MinWidth = 560, MinHeight = 330; // удобный минимум плитки, без учёта масштаба
    private const int Slack = 24;                         // терминал округляет размер до строки: это не «не поместилось»

    // Начала имён программ, которым нечего делать на половине экрана.
    private static readonly string[] WidePrograms =
    {
        "trace", "inventor", "acad", "sldworks", "fusion360", "freecad", "blender", "rhino", "ugraf", "cnext", "kompas", "3dsmax", "maya",
        "sketchup", "mastercam", "powermill", "hypermill", "netfabb", "ansys", "orca-slicer", "orcaslicer", "prusa-slicer", "bambu-studio", "ultimaker-cura", "cura", "simplify3d",
    };

    private static readonly Dictionary<IntPtr, List<IntPtr>> Order = new();   // монитор → окна в порядке появления
    private static readonly Dictionary<IntPtr, string> Applied = new();
    private static readonly Dictionary<IntPtr, RECT> Cell = new();     // окно → его ячейка
    private static readonly Dictionary<IntPtr, RECT> Placed = new();   // окно → где оно оказалось после расстановки
    private static readonly Dictionary<IntPtr, (int W, int H, IntPtr Monitor, bool Sure)> Least = new(); // окно → меньше чего оно не сжимается; Sure — так сказала сама программа
    private static readonly Dictionary<IntPtr, (DateTime At, int Tries)> Check = new(); // только что поставленные окна: через миг проверяем, встали ли
    private static readonly HashSet<IntPtr> ZoomedWide = new();
    private static readonly Dictionary<IntPtr, string> Described = new(); // монитор → последняя запись о раскладке в журнале
    private static readonly HashSet<IntPtr> Wide = new();
    private static readonly Dictionary<IntPtr, List<IntPtr>> Zoomed = new(); // монитор → развёрнутые окна, которых плитки не касаются
    private static readonly Dictionary<IntPtr, IntPtr> Loose = new();        // широкое окно на горизонтальном экране → монитор
    private static readonly Dictionary<IntPtr, int> Crowd = new();           // монитор → сколько на нём видимых окон
    private static readonly Dictionary<IntPtr, IntPtr> Home = new();         // окно → монитор, где его видели в прошлый раз
    private static bool _known;
    private static DateTime _mouseAt = DateTime.MinValue;

    [System.Runtime.InteropServices.DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    private static double ScaleOf(IntPtr monitor) => GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MINMAXINFO { public POINT Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack; }
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr AskMinMax(IntPtr hwnd, uint message, IntPtr wParam, ref MINMAXINFO info, uint flags, uint timeout, out IntPtr result);

    /// <summary>Наименьший размер, который объявляет сама программа. Измерять его на глаз ненадёжно: во время анимации окно ещё прежнего размера.</summary>
    private static void AskLeast(IntPtr hwnd, IntPtr monitor)
    {
        if (Least.TryGetValue(hwnd, out var old) && old.Monitor == monitor && !old.Sure) return;
        var info = new MINMAXINFO();
        bool answered = AskMinMax(hwnd, 0x0024 /* WM_GETMINMAXINFO */, IntPtr.Zero, ref info, 2 /* SMTO_ABORTIFHUNG */, 80, out _) != IntPtr.Zero;
        RECT work = InfoOf(monitor).rcWork;
        if (answered && info.MinTrack.X > 0 && info.MinTrack.X <= work.Width && info.MinTrack.Y <= work.Height) Least[hwnd] = (info.MinTrack.X, info.MinTrack.Y, monitor, true);
        else Least.Remove(hwnd);
    }

    private static bool Far(RECT a, RECT b) =>
        Math.Abs(a.Left - b.Left) > 10 || Math.Abs(a.Top - b.Top) > 10 || Math.Abs(a.Right - b.Right) > 10 || Math.Abs(a.Bottom - b.Bottom) > 10;
    private static bool _force;

    public static void ArrangeNow() { _force = true; Tick(); }

    private static readonly HashSet<IntPtr> Fitted = new();
    public static void RefitAll() => Fitted.Clear();

    /// <summary>
    /// У дока своя полоса: окно, которое впервые показалось и заходит на неё, один раз поднимаем и укорачиваем.
    /// Если потом пользователь сам сдвинет окно ниже, не спорим.
    /// </summary>
    public static void FitAbove(IntPtr monitor)
    {
        MONITORINFO info = InfoOf(monitor);
        RECT work = info.rcWork;
        if ((GetAsyncKeyState(0x01) & 0x8000) != 0) return;
        foreach (WinInfo w in WindowTracker.Snapshot())
        {
            if (Fitted.Contains(w.Hwnd) || IsIconic(w.Hwnd) || IsZoomed(w.Hwnd) || MonitorFromWindow(w.Hwnd, 2) != monitor) continue;
            RECT b = BoundsOf(w.Hwnd);
            if (IsFullscreen(w.Hwnd, b, info.rcMonitor)) continue;
            Fitted.Add(w.Hwnd);
            if (b.Bottom <= work.Bottom + 4 || b.Top >= work.Bottom) continue;
            bool sizable = (GetWindowLongPtr(w.Hwnd, GWL_STYLE).ToInt64() & WS_THICKFRAME) != 0;
            GetWindowRect(w.Hwnd, out RECT outer);
            int height = sizable ? Math.Min(b.Height, work.Height) : b.Height, top = Math.Max(work.Top, Math.Min(b.Top, work.Bottom - height));
            if (sizable && b.Top >= work.Top && work.Bottom - b.Top >= 300) { top = b.Top; height = work.Bottom - b.Top; }
            SetWindowPos(w.Hwnd, IntPtr.Zero, outer.Left, top - (b.Top - outer.Top), outer.Width, height + (outer.Height - b.Height), SWP_NOZORDER | SWP_NOACTIVATE | 0x4000 /* SWP_ASYNCWINDOWPOS */);
        }
    }

    /// <summary>Нужна ли программе вся ширина экрана: выбор пользователя важнее списка.</summary>
    public static bool IsWide(string key, string exe)
    {
        if (App.Settings.WideApps.TryGetValue(key, out bool chosen)) return chosen;
        string name = System.IO.Path.GetFileNameWithoutExtension(exe);
        return WidePrograms.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    public static void SetWide(string key, bool wide)
    {
        App.Settings.WideApps[key] = wide;
        App.Settings.Save();
        Applied.Clear();
    }

    /// <summary>
    /// Настоящий полный экран (видео, F11, удалённый стол): окно без рамки закрывает весь монитор.
    /// Обычное окно тоже может занять монитор целиком — там, где нет ни полосы, ни панели задач.
    /// </summary>
    public static bool IsFullscreen(IntPtr hwnd, RECT bounds, RECT screen) =>
        (GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64() & WS_THICKFRAME) == 0 && !IsZoomed(hwnd)
        && bounds.Left <= screen.Left && bounds.Top <= screen.Top && bounds.Right >= screen.Right && bounds.Bottom >= screen.Bottom;

    /// <summary>Окна, которые участвуют в расстановке, по мониторам. Заодно отмечает те, которым нужна вся ширина.</summary>
    private static Dictionary<IntPtr, List<IntPtr>> Collect(bool zoomed)
    {
        Wide.Clear(); Zoomed.Clear(); ZoomedWide.Clear(); Loose.Clear(); Crowd.Clear();
        var byMonitor = new Dictionary<IntPtr, List<IntPtr>>();
        foreach (WinInfo w in WindowTracker.Snapshot())
        {
            if (IsIconic(w.Hwnd)) continue;
            bool big = IsZoomed(w.Hwnd);
            long style = GetWindowLongPtr(w.Hwnd, GWL_STYLE).ToInt64();
            IntPtr monitor = MonitorFromWindow(w.Hwnd, 2);
            if ((style & (WS_THICKFRAME | WS_MAXIMIZEBOX)) != 0) Crowd[monitor] = Crowd.GetValueOrDefault(monitor) + 1; // мелкие служебные окошки не в счёт
            if (big && !zoomed) // развернул сам — значит, так и нужно
            {
                if (!Zoomed.TryGetValue(monitor, out var full)) Zoomed[monitor] = full = new List<IntPtr>();
                full.Add(w.Hwnd);
                if ((style & WS_THICKFRAME) == 0 || IsWide(w.Key, w.ExePath)) ZoomedWide.Add(w.Hwnd);
                continue;
            }
            MONITORINFO info = InfoOf(monitor);
            RECT bounds = BoundsOf(w.Hwnd);
            if (IsFullscreen(w.Hwnd, bounds, info.rcMonitor)) continue;
            bool portrait = info.rcWork.Height > info.rcWork.Width;

            // Окно без изменяемой рамки, но с кнопкой «развернуть»: программа сама держит пропорции (так делает TRACE).
            bool rigid = (style & WS_THICKFRAME) == 0;
            if (rigid && ((style & WS_MAXIMIZEBOX) == 0 || bounds.Width < 700 * ScaleOf(monitor))) continue;
            bool wide = rigid || IsWide(w.Key, w.ExePath);
            // Свободными остаются только программы, которым нужна вся ширина. Окно, которому просто тесно в половине экрана,
            // раскладывается со всеми: ему достаётся ячейка пошире (см. Shift), иначе оно повисало где попало, даже за краем экрана.
            if (!portrait && wide)
            {
                Loose[w.Hwnd] = monitor;
                continue;
            }
            if (wide) Wide.Add(w.Hwnd);
            if (!byMonitor.TryGetValue(monitor, out var list)) byMonitor[monitor] = list = new List<IntPtr>();
            list.Add(w.Hwnd);
        }
        return byMonitor;
    }

    public static void Tick()
    {
        string mode = App.Settings.Tiling;
        if (mode == "off" && !_force) { Applied.Clear(); return; }
        if (mode == "off") mode = "auto";
        // Пока окно тащат мышью, расстановку не трогаем.
        short button = GetAsyncKeyState(0x01);
        if (button != 0) _mouseAt = DateTime.Now;
        if (!_force && (button & 0x8000) != 0) return;
        bool dragged = (DateTime.Now - _mouseAt).TotalMilliseconds < 1300;
        try
        {
            Dictionary<IntPtr, List<IntPtr>> byMonitor = Collect(_force);
            Settle(byMonitor);
            var alive = new HashSet<IntPtr>(byMonitor.Values.SelectMany(l => l));
            foreach (IntPtr gone in Cell.Keys.Where(h => !alive.Contains(h)).ToList()) { Cell.Remove(gone); Placed.Remove(gone); }
            foreach (IntPtr gone in Check.Keys.Where(h => !alive.Contains(h)).ToList()) Check.Remove(gone);
            foreach (IntPtr gone in Least.Keys.Where(h => !IsWindowVisible(h)).ToList()) Least.Remove(gone);

            foreach (var (monitor, present) in byMonitor)
            {
                if (!Order.TryGetValue(monitor, out var order)) Order[monitor] = order = new List<IntPtr>();
                int left = order.RemoveAll(h => !present.Contains(h));
                foreach (IntPtr h in present) if (!order.Contains(h)) { order.Add(h); left++; }
                // Состав окон другой: то, что мы сами предположили о размерах, проверяем заново.
                if (left > 0) foreach (IntPtr h in Least.Where(l => !l.Value.Sure && l.Value.Monitor == monitor).Select(l => l.Key).ToList()) Least.Remove(h);
                if (!dragged && Verify(monitor, order)) Applied.Remove(monitor);

                foreach (IntPtr moved in order.Where(h => (dragged || !Check.ContainsKey(h)) && Placed.TryGetValue(h, out RECT was) && !IsZoomed(h) && Far(BoundsOf(h), was)).ToList())
                {
                    RECT now = BoundsOf(moved);
                    if (!dragged)
                    {
                        // Размер или место изменила сама программа (или Win+стрелка): не спорим с ней, только запоминаем.
                        Placed[moved] = now;
                        continue;
                    }
                    // Окно перетащили: если его бросили на место другого окна, они меняются местами; иначе оно возвращается в свою ячейку.
                    GetCursorPos(out POINT drop);
                    if (MonitorFromPoint(drop, 2) != monitor) drop = new POINT { X = (now.Left + now.Right) / 2, Y = (now.Top + now.Bottom) / 2 };
                    IntPtr target = order.FirstOrDefault(h => h != moved && Cell.TryGetValue(h, out RECT c) && drop.X >= c.Left && drop.X < c.Right && drop.Y >= c.Top && drop.Y < c.Bottom);
                    if (target != IntPtr.Zero)
                    {
                        int a = order.IndexOf(moved), b = order.IndexOf(target);
                        (order[a], order[b]) = (order[b], order[a]);
                    }
                    Applied.Remove(monitor);
                    break;
                }

                RECT place = InfoOf(monitor).rcWork; // док занял или освободил место — раскладываем заново
                string signature = mode + "/" + App.Settings.TileGap + "/" + place.Left + "," + place.Top + "," + place.Right + "," + place.Bottom + "/" + string.Join(",", order.Select(h => h + (Wide.Contains(h) ? "w" : "")));
                if (!_force && Applied.TryGetValue(monitor, out string? last) && last == signature) continue;
                Applied[monitor] = signature;
                foreach (IntPtr h in order) if (!Wide.Contains(h)) AskLeast(h, monitor);
                Arrange(monitor, order, mode);
            }
            foreach (IntPtr gone in Order.Keys.Where(m => !byMonitor.ContainsKey(m)).ToList()) { Order.Remove(gone); Applied.Remove(gone); }
        }
        catch (Exception ex) { Log.Write("Плитки: " + ex.Message); }
        finally { _force = false; }
    }

    /// <summary>
    /// Окна, которые только что появились на мониторе (открыли или перетащили). Широкое окно на пустом горизонтальном экране разворачиваем,
    /// а на вертикальном под него подвигаются и развёрнутые окна. Дальше размер выбирает пользователь.
    /// </summary>
    private static void Settle(Dictionary<IntPtr, List<IntPtr>> byMonitor)
    {
        bool Arrived(IntPtr hwnd, IntPtr monitor) => _known && (!Home.TryGetValue(hwnd, out IntPtr was) || was != monitor);

        foreach (var (hwnd, monitor) in Loose)
            if (Arrived(hwnd, monitor) && Crowd.GetValueOrDefault(monitor) == 1)
            {
                ShowWindowAsync(hwnd, 3 /* SW_MAXIMIZE */);
                Log.Write("Плитки: окно одно на экране, развёрнуто: " + ClassOf(hwnd));
            }
        foreach (var (monitor, full) in Zoomed)
        {
            if (!byMonitor.TryGetValue(monitor, out var list)) list = new List<IntPtr>();
            // Появилось новое окно — делим экран на всех, даже если остальные были развёрнуты. Программы, которым нужна вся ширина, остаются как есть.
            // Пока новых окон нет, развёрнутое пользователем окно не трогаем. При запуске оболочки раскладываем всё, что открыто.
            bool wide = list.Any(h => Wide.Contains(h) && Arrived(h, monitor));
            List<IntPtr> join = wide ? full : full.Where(h => !ZoomedWide.Contains(h)).ToList();
            bool fresh = !_known || list.Concat(join).Any(h => Arrived(h, monitor));
            if (!fresh || join.Count == 0 || list.Count + join.Count < 2) continue;
            list.AddRange(join);
            byMonitor[monitor] = list;
        }

        foreach (IntPtr gone in Home.Keys.Where(h => !IsWindowVisible(h)).ToList()) Home.Remove(gone);
        foreach (var (hwnd, monitor) in Loose) Home[hwnd] = monitor;
        foreach (var (monitor, list) in byMonitor.Concat(Zoomed)) foreach (IntPtr h in list) Home[h] = monitor;
        _known = true;
    }

    /// <summary>
    /// Проверяет окна через полсекунды после расстановки. Не на месте — ставим ещё раз (программа могла вернуть себе прежний размер).
    /// Не помогло и окно больше ячейки — значит, меньше оно не бывает. true — узнали новое, нужна другая раскладка.
    /// </summary>
    private static bool Verify(IntPtr monitor, List<IntPtr> windows)
    {
        bool learned = false;
        foreach (IntPtr hwnd in windows)
        {
            if (!Check.TryGetValue(hwnd, out var check) || (DateTime.Now - check.At).TotalMilliseconds < 500) continue;
            if (IsZoomed(hwnd) || !Cell.TryGetValue(hwnd, out RECT cell)) { Check.Remove(hwnd); continue; }
            RECT now = BoundsOf(hwnd);
            if (Far(now, cell) && check.Tries < 2 && Responds(hwnd)) { Check[hwnd] = (DateTime.Now, check.Tries + 1); Put(hwnd, cell); continue; }
            Check.Remove(hwnd);
            Placed[hwnd] = now;
            if (Wide.Contains(hwnd) || (now.Width <= cell.Width + Slack && now.Height <= cell.Height + Slack)) continue;
            Least.TryGetValue(hwnd, out var old);
            var size = (Math.Max(old.W, now.Width > cell.Width + Slack ? now.Width : 0), Math.Max(old.H, now.Height > cell.Height + Slack ? now.Height : 0));
            if (old.Monitor == monitor && size == (old.W, old.H)) continue;
            Least[hwnd] = (size.Item1, size.Item2, monitor, false);
            Log.Write($"Плитки: {ClassOf(hwnd)} не сжимается меньше {now.Width}×{now.Height}, ячейка {cell.Width}×{cell.Height}");
            learned = true;
        }
        return learned;
    }

    private static void Put(IntPtr hwnd, RECT c)
    {
        // У окон Windows есть невидимая рамка: учитываем её, чтобы видимые края встали точно в ячейку.
        GetWindowRect(hwnd, out RECT outer);
        RECT visible = BoundsOf(hwnd);
        int dl = visible.Left - outer.Left, dt = visible.Top - outer.Top, dr = outer.Right - visible.Right, db = outer.Bottom - visible.Bottom;
        // Окно ещё движется после «развернуть»: видимые границы пока старые. Точнее встанет при проверке.
        if (new[] { dl, dt, dr, db }.Any(d => d < -2 || d > 40)) dl = dt = dr = db = 0;
        SetWindowPos(hwnd, IntPtr.Zero, c.Left - dl, c.Top - dt, c.Width + dl + dr, c.Height + dt + db, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>Пропорции горизонтального экрана (ширина к высоте): по ним подбирается высота полосы на вертикальном.</summary>
    private static double ScreenRatio()
    {
        foreach (IntPtr monitor in Monitors())
        {
            RECT work = InfoOf(monitor).rcWork;
            if (work.Width > work.Height * 1.2) return Math.Min(2.4, (double)work.Width / work.Height);
        }
        return 1.6;
    }

    /// <summary>Ячейка для каждого окна, в том же порядке. У нескольких окон ячейка может быть общей.</summary>
    private static List<RECT> Cells(IntPtr monitor, List<IntPtr> windows, string mode)
    {
        RECT area = InfoOf(monitor).rcWork;
        int gap = Math.Clamp(App.Settings.TileGap, 0, 40);
        double scale = ScaleOf(monitor);
        area = new RECT { Left = area.Left + gap, Top = area.Top + gap, Right = area.Right - gap, Bottom = area.Bottom - gap };
        bool portrait = area.Height > area.Width;
        int minW = (int)Math.Min(MinWidth * scale, area.Width), minH = (int)(MinHeight * scale);
        if (portrait) minH = Math.Max(minH, (int)(area.Width * 0.4));

        List<IntPtr> wide = windows.Where(Wide.Contains).ToList(), plain = windows.Where(h => !Wide.Contains(h)).ToList();
        var result = new Dictionary<IntPtr, RECT>();
        RECT rest = area;
        if (wide.Count > 0)
        {
            // Полосы во всю ширину. Стоят сверху или снизу — смотря какое окно в порядке первое.
            int height = Math.Min(area.Height, (int)Math.Round(area.Width / ScreenRatio()));
            int room = plain.Count > 0 ? area.Height - minH - gap : area.Height;
            int bands = Math.Clamp((room + gap) / (height + gap), 1, wide.Count);
            bool top = Wide.Contains(windows[0]);
            int taken = bands * (height + gap);
            for (int i = 0; i < wide.Count; i++)
            {
                int y = (top ? area.Top : area.Bottom - taken + gap) + Math.Min(i, bands - 1) * (height + gap);
                result[wide[i]] = new RECT { Left = area.Left, Top = y, Right = area.Right, Bottom = y + height };
            }
            if (area.Height - taken >= minH)
                rest = top ? new RECT { Left = area.Left, Top = area.Top + taken, Right = area.Right, Bottom = area.Bottom }
                           : new RECT { Left = area.Left, Top = area.Top, Right = area.Right, Bottom = area.Bottom - taken };
        }

        for (int count = plain.Count; count >= 1; count--)
        {
            List<RECT> cells = Scheme(rest, count, mode, gap, portrait);
            if (!portrait) Shift(cells, plain, rest, gap, monitor);
            bool fits = cells.All(c => c.Width >= minW - 1 && c.Height >= minH - 1);
            for (int i = 0; fits && i < plain.Count; i++)
                if (Least.TryGetValue(plain[i], out var least))
                {
                    RECT c = cells[Math.Min(i, count - 1)];
                    fits = c.Width + Slack >= least.W && c.Height + Slack >= least.H;
                }
            if (!fits && count > 1) continue;
            for (int i = 0; i < plain.Count; i++) result[plain[i]] = cells[Math.Min(i, count - 1)];
            break;
        }
        return windows.Select(h => result[h]).ToList();
    }

    /// <summary>
    /// Раскладка из двух колонок, а одному из окон половины мало (у него большой минимальный размер): двигаем границу между
    /// колонками, если при этом хватает места и окнам второй колонки. Не хватает — ничего не меняем, решит общий расчёт.
    /// </summary>
    private static void Shift(List<RECT> cells, List<IntPtr> plain, RECT area, int gap, IntPtr monitor)
    {
        int split = cells.Where(c => c.Left > area.Left).Select(c => c.Left).DefaultIfEmpty(0).Min();
        if (split == 0) return;
        bool IsLeft(RECT c) => c.Left == area.Left && c.Right == split - gap;
        bool IsRight(RECT c) => c.Left == split && c.Right == area.Right;
        if (cells.Any(c => !IsLeft(c) && !IsRight(c))) return;
        int needLeft = 0, needRight = 0;
        for (int i = 0; i < plain.Count; i++)
        {
            if (!Least.TryGetValue(plain[i], out var least) || least.Monitor != monitor) continue;
            if (IsLeft(cells[Math.Min(i, cells.Count - 1)])) needLeft = Math.Max(needLeft, least.W); else needRight = Math.Max(needRight, least.W);
        }
        int left = split - gap - area.Left, right = area.Right - split;
        if ((needLeft <= left && needRight <= right) || needLeft + needRight + gap > area.Width) return;
        int delta = needLeft > left ? needLeft - left : -(needRight - right);
        for (int i = 0; i < cells.Count; i++)
        {
            RECT c = cells[i];
            if (IsLeft(c)) c.Right += delta; else c.Left += delta;
            cells[i] = c;
        }
    }

    private static List<RECT> Scheme(RECT area, int count, string mode, int gap, bool portrait)
    {
        if (mode == "auto") mode = portrait ? "rows" : count <= 3 ? "spiral" : "grid";
        return mode switch
        {
            "columns" => Split(area, count, true, gap),
            "rows" => Split(area, count, false, gap),
            "master" => Master(area, count, gap, portrait),
            "grid" => Table(area, count, gap),
            _ => Spiral(area, count, gap),
        };
    }

    /// <summary>Сетка из равных ячеек; в последнем ряду их может быть меньше, тогда они шире.</summary>
    private static List<RECT> Table(RECT area, int count, int gap)
    {
        int columns = (int)Math.Ceiling(Math.Sqrt(count)), rows = (count + columns - 1) / columns;
        var cells = new List<RECT>();
        List<RECT> lines = Split(area, rows, false, gap);
        for (int i = 0; i < rows; i++) cells.AddRange(Split(lines[i], Math.Min(columns, count - i * columns), true, gap));
        return cells;
    }

    /// <summary>Отладка: что получилось бы при расстановке, без перемещения окон.</summary>
    public static string Plan()
    {
        var sb = new StringBuilder("План плиток (окна не двигаются):");
        foreach (var (m, windows) in Collect(zoomed: true))
            foreach (string mode in new[] { "auto", "columns", "rows", "master", "spiral" })
                sb.Append($" | монитор {m}, окон {windows.Count}, {mode}: " + string.Join(" ", Cells(m, windows, mode).Select(r => $"[{r.Left},{r.Top},{r.Right},{r.Bottom}]")));
        return sb.ToString();
    }

    /// <summary>Ставит окна в ячейки.</summary>
    private static void Arrange(IntPtr monitor, List<IntPtr> windows, string mode)
    {
        List<RECT> cells = Cells(monitor, windows, mode);
        for (int i = 0; i < windows.Count; i++)
        {
            IntPtr hwnd = windows[i];
            if (!Responds(hwnd)) { Applied.Remove(monitor); Home.Remove(hwnd); continue; } // программа занята: поставим на место, когда ответит
            if (IsZoomed(hwnd)) ShowWindow(hwnd, SW_RESTORE);
            Put(hwnd, cells[i]);
            Cell[hwnd] = cells[i];
            Placed[hwnd] = BoundsOf(hwnd);
            Check[hwnd] = (DateTime.Now, 0);
        }
        int places = cells.Select(c => (c.Left, c.Top, c.Right, c.Bottom)).Distinct().Count();
        RECT work = InfoOf(monitor).rcWork;
        string line = ($"Плитки: окон {windows.Count}, мест {places}, экран {work.Width}×{work.Height}, развёрнуто {(Zoomed.TryGetValue(monitor, out var full) ? full.Count(IsZoomed) : 0)}, широких {Loose.Count(l => l.Value == monitor)}: "
            + string.Join(" ", windows.Zip(cells, (h, c) => $"{ClassOf(h)} {c.Width}×{c.Height}" + (Least.TryGetValue(h, out var l) && l.W > 200 ? $" (мин. {l.W}×{l.H})" : ""))));
        if (line == Described.GetValueOrDefault(monitor)) return;
        Described[monitor] = line;
        Log.Write(line);
    }

    /// <summary>Равные колонки (vertical = true) или ряды.</summary>
    private static List<RECT> Split(RECT a, int n, bool vertical, int gap)
    {
        var cells = new List<RECT>();
        int total = (vertical ? a.Width : a.Height) - gap * (n - 1);
        for (int i = 0; i < n; i++)
        {
            int from = (vertical ? a.Left : a.Top) + i * (total / n + gap);
            int to = i == n - 1 ? (vertical ? a.Right : a.Bottom) : from + total / n;
            cells.Add(vertical ? new RECT { Left = from, Top = a.Top, Right = to, Bottom = a.Bottom } : new RECT { Left = a.Left, Top = from, Right = a.Right, Bottom = to });
        }
        return cells;
    }

    /// <summary>Главное окно занимает 60 %, остальные стопкой рядом (на вертикальном мониторе — главное сверху).</summary>
    private static List<RECT> Master(RECT a, int n, int gap, bool portrait)
    {
        if (n == 1) return new List<RECT> { a };
        var cells = new List<RECT>();
        if (portrait)
        {
            int h = (int)((a.Height - gap) * 0.5);
            cells.Add(new RECT { Left = a.Left, Top = a.Top, Right = a.Right, Bottom = a.Top + h });
            cells.AddRange(Split(new RECT { Left = a.Left, Top = a.Top + h + gap, Right = a.Right, Bottom = a.Bottom }, n - 1, false, gap));
        }
        else
        {
            int w = (int)((a.Width - gap) * 0.6);
            cells.Add(new RECT { Left = a.Left, Top = a.Top, Right = a.Left + w, Bottom = a.Bottom });
            cells.AddRange(Split(new RECT { Left = a.Left + w + gap, Top = a.Top, Right = a.Right, Bottom = a.Bottom }, n - 1, false, gap));
        }
        return cells;
    }

    /// <summary>Спираль: каждое следующее окно делит оставшееся место пополам, по длинной стороне.</summary>
    private static List<RECT> Spiral(RECT a, int n, int gap)
    {
        var cells = new List<RECT>();
        RECT rest = a;
        for (int i = 0; i < n; i++)
        {
            if (i == n - 1) { cells.Add(rest); break; }
            if (rest.Width >= rest.Height)
            {
                int w = (rest.Width - gap) / 2;
                cells.Add(new RECT { Left = rest.Left, Top = rest.Top, Right = rest.Left + w, Bottom = rest.Bottom });
                rest = new RECT { Left = rest.Left + w + gap, Top = rest.Top, Right = rest.Right, Bottom = rest.Bottom };
            }
            else
            {
                int h = (rest.Height - gap) / 2;
                cells.Add(new RECT { Left = rest.Left, Top = rest.Top, Right = rest.Right, Bottom = rest.Top + h });
                rest = new RECT { Left = rest.Left, Top = rest.Top + h + gap, Right = rest.Right, Bottom = rest.Bottom };
            }
        }
        return cells;
    }

    public static string DebugState()
    {
        var sb = new StringBuilder("Плитки: режим " + App.Settings.Tiling);
        foreach (var (monitor, order) in Order)
            sb.Append("; монитор " + monitor + ": " + string.Join(" ", order.Select(h => { RECT r = BoundsOf(h); return $"[{r.Left},{r.Top},{r.Right},{r.Bottom}]"; })));
        return sb.ToString();
    }
}

/// <summary>
/// Большое обычное окно не должно висеть «поверх всех»: оно закрывает док, а Alt+Tab открывает окна под ним.
/// Маленькие окна с такой пометкой (калькулятор, плеер, заметка) и полноэкранные не трогаем.
/// </summary>
internal static class TopGuard
{
    private static readonly Dictionary<IntPtr, DateTime> Logged = new();

    public static void Tick()
    {
        try
        {
            foreach (WinInfo w in WindowTracker.Snapshot())
            {
                if ((GetWindowLongPtr(w.Hwnd, GWL_EXSTYLE).ToInt64() & 0x8 /* WS_EX_TOPMOST */) == 0 || IsIconic(w.Hwnd)) continue;
                MONITORINFO info = InfoOf(MonitorFromWindow(w.Hwnd, 2));
                RECT b = BoundsOf(w.Hwnd), work = info.rcWork;
                bool zoomed = IsZoomed(w.Hwnd);
                if (Tiler.IsFullscreen(w.Hwnd, b, info.rcMonitor)) continue;
                if (!zoomed && (double)b.Width * b.Height < 0.5 * work.Width * work.Height) continue;
                const uint Keep = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | 0x4000 /* SWP_ASYNCWINDOWPOS */;
                SetWindowPos(w.Hwnd, new IntPtr(-2) /* HWND_NOTOPMOST */, 0, 0, 0, 0, Keep);
                IntPtr active = GetForegroundWindow();
                if (active != w.Hwnd && active != IntPtr.Zero && WindowTracker.IsOrdinary(active)) SetWindowPos(w.Hwnd, active, 0, 0, 0, 0, Keep); // под активное окно
                if (!Logged.TryGetValue(w.Hwnd, out DateTime at) || (DateTime.Now - at).TotalSeconds > 60)
                {
                    Logged[w.Hwnd] = DateTime.Now;
                    Log.Write("Окна: с большого окна снята пометка «поверх всех»: " + System.IO.Path.GetFileName(w.ExePath));
                }
            }
        }
        catch (Exception ex) { Log.Write("Окна поверх всех: " + ex.Message); }
    }
}

/// <summary>
/// Скрытые значки трея: открывает системную панель скрытых значков Windows и переносит её под стрелку в верхней полосе.
/// </summary>
internal static class TrayOverflow
{
    private static IntPtr Find() => FindWindow("TopLevelWindowForOverflowXamlIsland", null);

    private static bool Shown(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && IsWindowVisible(hwnd) && !(DwmGetWindowAttributeInt(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0);

    private static DateTime _lastSeen = DateTime.MinValue;
    private static bool _busy;

    private static void Place(IntPtr hwnd, RECT anchor)
    {
        GetWindowRect(hwnd, out RECT r);
        RECT visible = BoundsOf(hwnd);
        int x = anchor.Right - visible.Width - (visible.Left - r.Left);
        int y = anchor.Bottom + 8 - (visible.Top - r.Top);
        if (r.Left != x || r.Top != y) SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>Возвращает true, если панель значков показана под стрелкой или только что закрыта этим же нажатием.</summary>
    public static async Task<bool> ToggleAsync(RECT anchor)
    {
        if (_busy) return true;
        IntPtr hwnd = Find();
        if (Shown(hwnd)) { keybd_event(0x1B, 0, 0, UIntPtr.Zero); keybd_event(0x1B, 0, 2, UIntPtr.Zero); _lastSeen = DateTime.Now; return true; }
        // Панель закрылась сама от нажатия на стрелку: второй раз не открываем.
        if ((DateTime.Now - _lastSeen).TotalMilliseconds < 700) return true;

        _busy = true;
        try
        {
            // Win + B переводит фокус на стрелку скрытых значков на панели задач, Enter раскрывает её.
            PressWin(0x42);
            await Task.Delay(180);
            keybd_event(0x0D, 0, 0, UIntPtr.Zero);
            keybd_event(0x0D, 0, 2, UIntPtr.Zero);

            // Ловим появление окна как можно раньше и сразу переносим его под стрелку.
            bool moved = false;
            for (int i = 0; i < 150; i++)
            {
                await Task.Delay(8);
                hwnd = Find();
                if (!Shown(hwnd)) { if (moved) break; continue; }
                Place(hwnd, anchor);
                moved = true;
                _lastSeen = DateTime.Now;
                if (i > 60) break;
            }
            Log.Write("Скрытые значки: " + (moved ? "показаны под стрелкой" : "системное окно не появилось"));
            if (moved) _ = WatchAsync(anchor);
            return moved;
        }
        finally { _busy = false; }
    }

    /// <summary>Пока панель открыта, держим её под стрелкой и запоминаем, когда её видели в последний раз.</summary>
    private static async Task WatchAsync(RECT anchor)
    {
        for (int i = 0; i < 2400; i++)
        {
            await Task.Delay(50);
            IntPtr hwnd = Find();
            if (!Shown(hwnd)) return;
            _lastSeen = DateTime.Now;
            Place(hwnd, anchor);
        }
    }
}

/// <summary>
/// Рамка выделения на рабочем столе (когда тянут мышью по пустому месту) в цвет оболочки: нейтральная серая вместо голубой.
/// Рамку рисует Проводник двумя системными цветами: границу цветом выделения, заливку цветом ссылок. Они меняются только на время
/// работы оболочки и в реестр не пишутся: при выходе возвращаются значения Windows. Закруглить эту рамку Windows не даёт.
/// </summary>
internal static class DeskColors
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetSysColors(int count, int[] elements, uint[] colors);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetSysColor(int index);

    private const int Highlight = 13, HotLight = 26;
    // Достаточно тёмные, чтобы белый выделенный текст и ссылки в старых программах, которые берут эти же цвета, остались читаемыми.
    private static readonly uint Edge = Rgb(118, 118, 128), Fill = Rgb(134, 134, 146);

    private static uint Rgb(int r, int g, int b) => (uint)(r | (g << 8) | (b << 16));

    private static bool Ours => GetSysColor(Highlight) == Edge && GetSysColor(HotLight) == Fill;

    public static void Apply()
    {
        try
        {
            if (!App.Settings.DeskFrame) { Restore(); return; }
            if (Ours || Microsoft.UI.Xaml.Application.Current == null) return;
            if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) return; // в контрастной теме цвета выбирает человек
            SetSysColors(2, new[] { Highlight, HotLight }, new[] { Edge, Fill });
            Log.Write("Рамка выделения: цвета оболочки включены");
        }
        catch (Exception ex) { Log.Write("Рамка выделения: " + ex.Message); }
    }

    /// <summary>Возвращает цвета Windows, если сейчас стоят наши.</summary>
    public static void Restore()
    {
        try
        {
            if (!Ours) return;
            SetSysColors(2, new[] { Highlight, HotLight }, new[] { Saved("Hilight", Rgb(0, 120, 215)), Saved("HotTrackingColor", Rgb(0, 102, 204)) });
            Log.Write("Рамка выделения: возвращены цвета Windows");
        }
        catch (Exception ex) { Log.Write("Рамка выделения, возврат: " + ex.Message); }
    }

    private static uint Saved(string name, uint fallback)
    {
        using Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors");
        string[] parts = (key?.GetValue(name) as string ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 3 && int.TryParse(parts[0], out int r) && int.TryParse(parts[1], out int g) && int.TryParse(parts[2], out int b) ? Rgb(r, g, b) : fallback;
    }
}
