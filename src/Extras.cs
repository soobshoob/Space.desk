using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static GlassShell.Native;

namespace GlassShell;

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
            ("не засыпать не засинати кофеин кофеїн awake caffeine keep awake", L.T("Не засыпать: 2 часа"), () => Caffeine.Set(120, App.Settings.CaffeineDisplay)),
            ("не засыпать выключить не засинати вимкнути кофеїн awake off", L.T("Не засыпать: выключить"), () => Caffeine.Set(0, false)),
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
/// </summary>
internal static class Tiler
{
    private static readonly Dictionary<IntPtr, List<IntPtr>> Order = new();   // монитор → окна в порядке появления
    private static readonly Dictionary<IntPtr, string> Applied = new();
    private static readonly Dictionary<IntPtr, RECT> Cell = new();     // окно → его ячейка
    private static readonly Dictionary<IntPtr, RECT> Placed = new();   // окно → где оно оказалось после расстановки

    private static bool Far(RECT a, RECT b) =>
        Math.Abs(a.Left - b.Left) > 10 || Math.Abs(a.Top - b.Top) > 10 || Math.Abs(a.Right - b.Right) > 10 || Math.Abs(a.Bottom - b.Bottom) > 10;
    private static bool _force;

    public static void ArrangeNow() { _force = true; Tick(); }

    public static void Tick()
    {
        string mode = App.Settings.Tiling;
        if (mode == "off" && !_force) { Applied.Clear(); return; }
        if (mode == "off") mode = "auto";
        // Пока окно тащат мышью, расстановку не трогаем.
        if (!_force && (GetAsyncKeyState(0x01) & 0x8000) != 0) return;
        try
        {
            var byMonitor = new Dictionary<IntPtr, List<IntPtr>>();
            foreach (WinInfo w in WindowTracker.Snapshot())
            {
                if (IsIconic(w.Hwnd)) continue;
                long style = GetWindowLongPtr(w.Hwnd, GWL_STYLE).ToInt64();
                if ((style & WS_THICKFRAME) == 0) continue;            // окна с неизменяемым размером не трогаем
                IntPtr monitor = MonitorFromWindow(w.Hwnd, 2);
                if (!byMonitor.TryGetValue(monitor, out var list)) byMonitor[monitor] = list = new List<IntPtr>();
                list.Add(w.Hwnd);
            }

            foreach (var (monitor, present) in byMonitor)
            {
                if (!Order.TryGetValue(monitor, out var order)) Order[monitor] = order = new List<IntPtr>();
                order.RemoveAll(h => !present.Contains(h));
                foreach (IntPtr h in present) if (!order.Contains(h)) order.Add(h);

                // Окно перетащили: если его бросили на место другого окна, они меняются местами; иначе оно возвращается в свою ячейку.
                IntPtr moved = order.FirstOrDefault(h => Placed.TryGetValue(h, out RECT was) && !IsZoomed(h) && Far(BoundsOf(h), was));
                if (moved != IntPtr.Zero)
                {
                    GetCursorPos(out POINT drop);
                    RECT now = BoundsOf(moved);
                    if (MonitorFromPoint(drop, 2) != monitor) drop = new POINT { X = (now.Left + now.Right) / 2, Y = (now.Top + now.Bottom) / 2 };
                    IntPtr target = order.FirstOrDefault(h => h != moved && Cell.TryGetValue(h, out RECT c) && drop.X >= c.Left && drop.X < c.Right && drop.Y >= c.Top && drop.Y < c.Bottom);
                    if (target != IntPtr.Zero)
                    {
                        int a = order.IndexOf(moved), b = order.IndexOf(target);
                        (order[a], order[b]) = (order[b], order[a]);
                    }
                    Applied.Remove(monitor);
                }

                string signature = mode + "/" + App.Settings.TileGap + "/" + string.Join(",", order);
                if (!_force && Applied.TryGetValue(monitor, out string? last) && last == signature) continue;
                Applied[monitor] = signature;
                Arrange(monitor, order, mode);
            }
            foreach (IntPtr gone in Order.Keys.Where(m => !byMonitor.ContainsKey(m)).ToList()) { Order.Remove(gone); Applied.Remove(gone); }
        }
        catch (Exception ex) { Log.Write("Плитки: " + ex.Message); }
        finally { _force = false; }
    }

    private static List<RECT> Cells(IntPtr monitor, int count, string mode)
    {
        var info = new MONITORINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info) || count == 0) return new List<RECT>();
        RECT area = info.rcWork;
        int gap = Math.Clamp(App.Settings.TileGap, 0, 40);
        area = new RECT { Left = area.Left + gap, Top = area.Top + gap, Right = area.Right - gap, Bottom = area.Bottom - gap };
        bool portrait = area.Height > area.Width;
        if (mode == "auto") mode = portrait ? "rows" : "spiral";
        return mode switch
        {
            "columns" => Split(area, count, true, gap),
            "rows" => Split(area, count, false, gap),
            "master" => Master(area, count, gap, portrait),
            _ => Spiral(area, count, gap),
        };
    }

    /// <summary>Отладка: что получилось бы при расстановке, без перемещения окон.</summary>
    public static string Plan()
    {
        var sb = new StringBuilder("План плиток (окна не двигаются):");
        var byMonitor = new Dictionary<IntPtr, int>();
        foreach (WinInfo w in WindowTracker.Snapshot())
        {
            if (IsIconic(w.Hwnd) || (GetWindowLongPtr(w.Hwnd, GWL_STYLE).ToInt64() & WS_THICKFRAME) == 0) continue;
            IntPtr m = MonitorFromWindow(w.Hwnd, 2);
            byMonitor[m] = byMonitor.TryGetValue(m, out int n) ? n + 1 : 1;
        }
        foreach (var (m, n) in byMonitor)
            foreach (string mode in new[] { "auto", "columns", "rows", "master", "spiral" })
                sb.Append($" | монитор {m}, окон {n}, {mode}: " + string.Join(" ", Cells(m, n, mode).Select(r => $"[{r.Left},{r.Top},{r.Right},{r.Bottom}]")));
        return sb.ToString();
    }

    private static void Arrange(IntPtr monitor, List<IntPtr> windows, string mode)
    {
        List<RECT> cells = Cells(monitor, windows.Count, mode);
        if (cells.Count != windows.Count) return;

        for (int i = 0; i < windows.Count; i++)
        {
            IntPtr hwnd = windows[i];
            RECT c = cells[i];
            if (IsZoomed(hwnd)) ShowWindow(hwnd, SW_RESTORE);
            // У окон Windows есть невидимая рамка: учитываем её, чтобы видимые края встали точно в ячейку.
            GetWindowRect(hwnd, out RECT outer);
            RECT visible = BoundsOf(hwnd);
            int dl = visible.Left - outer.Left, dt = visible.Top - outer.Top, dr = outer.Right - visible.Right, db = outer.Bottom - visible.Bottom;
            SetWindowPos(hwnd, IntPtr.Zero, c.Left - dl, c.Top - dt, c.Width + dl + dr, c.Height + dt + db, SWP_NOZORDER | SWP_NOACTIVATE);
            Cell[hwnd] = c;
            Placed[hwnd] = BoundsOf(hwnd);
        }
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
