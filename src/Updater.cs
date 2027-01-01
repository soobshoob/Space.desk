using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>Что нужно знать о релизе. Адрес и сумму берём только из ответа GitHub и только для своего репозитория.</summary>
internal sealed record Release(string Version, string Url, string Sha, long Size);

/// <summary>
/// Обновление через GitHub: раз в сутки узнать номер последнего релиза, по кнопке скачать установщик, сверить размер и сумму, запустить.
/// Установщик всегда один и лежит в своей папке; после обновления новая версия удаляет его при запуске.
/// О человеке и его файлах ничего не отправляется: это обычный запрос страницы.
/// </summary>
internal static class Updater
{
    private const string Page = "https://github.com/soobshoob/Space.desk/releases/latest";
    private const string FileName = "Space.desk-Setup.exe";
    private const long Limit = 400L << 20;
    private const string Api = "https://api.github.com/repos/soobshoob/Space.desk/releases/latest";
    // То же самое маленьким файлом самого релиза: у этого адреса нет лимита запросов в час, у API он есть (60 на один IP-адрес, общий для всех программ).
    private const string Note = "https://github.com/soobshoob/Space.desk/releases/latest/download/update.json";
    /// <summary>Где спрашивать, по порядку. Проверочная сборка с SPACE_TEST обращается только к проверочному серверу.</summary>
    private static string[] Places = { Note, Api };
    private static string From = "https://github.com/soobshoob/Space.desk/releases/download/";
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

#if UPDATE_TEST
    // Проверка полного круга: первая копия считает себя старой версией, а запущенная после обновления — уже настоящей.
    private static readonly string? Pretend = App.Settings.UpdateTry.Length == 0 ? Environment.GetEnvironmentVariable("SPACE_TEST_NOW") : null;
    public static string Now => Pretend ?? App.VersionText;
#else
    public static string Now => App.VersionText;
#endif

    // ---------- номера версий и ответ GitHub ----------

    public static int[]? Parts(string version)
    {
        string[] parts = version.Trim().TrimStart('v').Split('.');
        if (parts.Length is < 2 or > 3) return null;
        var numbers = new int[3];
        for (int i = 0; i < parts.Length; i++)
            if (parts[i].Length == 0 || parts[i].Length > 6 || !parts[i].All(char.IsAsciiDigit)) return null; else numbers[i] = int.Parse(parts[i]);
        return numbers;
    }

    /// <summary>Версии сравниваются как числа: 0.10.0 новее, чем 0.9.0.</summary>
    public static bool Newer(string a, string b)
    {
        int[]? x = Parts(a), y = Parts(b);
        if (x == null || y == null) return false;
        for (int i = 0; i < 3; i++) if (x[i] != y[i]) return x[i] > y[i];
        return false;
    }

    public static string Short(string version) => version.EndsWith(".0") && version.Count(c => c == '.') == 2 ? version.Substring(0, version.Length - 2) : version;

    public static Release? Read(JsonElement json, string from)
    {
        try
        {
            string version = (json.GetProperty("tag_name").GetString() ?? "").TrimStart('v');
            if (Parts(version) == null) return null;
            foreach (JsonElement asset in json.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() != FileName) continue;
                string url = asset.GetProperty("browser_download_url").GetString() ?? "";
                string digest = asset.TryGetProperty("digest", out JsonElement d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : "";
                long size = asset.GetProperty("size").GetInt64();
                if (!digest.StartsWith("sha256:")) return null;
                string sha = digest.Substring(7).ToLowerInvariant();
                bool ok = url.StartsWith(from, StringComparison.Ordinal) && sha.Length == 64 && sha.All(Uri.IsHexDigit) && size > 0 && size < Limit;
                return ok ? new Release(version, url, sha, size) : null;
            }
        }
        catch { }
        return null;
    }

    // ---------- где мы запущены ----------

    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Space.desk-update");

    /// <summary>Ставить поверх можно только программу, поставленную установщиком. Копия из архива открывает страницу релиза.</summary>
    private static bool Installed
    {
        get
        {
#if UPDATE_TEST
            if (Environment.GetEnvironmentVariable("SPACE_TEST_OWN") == "1") return true;
#endif
            string want = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Space.desk", "Space.desk.exe");
            return string.Equals(Environment.ProcessPath, want, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Сборка для проб (запущена из папки разработки) сама ничего не проверяет.</summary>
    private static bool Dev
    {
        get
        {
#if UPDATE_TEST
            if (Environment.GetEnvironmentVariable("SPACE_TEST") != null) return false;
#endif
            try { return File.Exists(Path.Combine(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")), "dev.cmd")); } catch { return false; }
        }
    }

    // ---------- сеть ----------

    private static HttpClient Client(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Space.desk/" + Now);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    /// <summary>Сервер ответил, но кодом ошибки HTTP.</summary>
    internal sealed class Refused : Exception
    {
        public readonly int Code;
        public Refused(int code) : base("HTTP " + code) { Code = code; }
        /// <summary>GitHub просит подождать: исчерпан лимит запросов.</summary>
        public bool Wait => Code is 403 or 429;
    }

    /// <summary>Один адрес. null — ответ получен, но подходящего релиза в нём нет (нет суммы, чужой адрес, не тот файл).</summary>
    private static async Task<Release?> LatestAtAsync(string place)
    {
        using HttpClient client = Client(TimeSpan.FromSeconds(20));
        using HttpResponseMessage response = await client.GetAsync(place, HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode) throw new Refused((int)response.StatusCode);
        if (response.Content.Headers.ContentLength > 4 << 20) return null;
        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return Read(json.RootElement, From);
    }

    /// <summary>
    /// Адреса спрашиваются по очереди: сначала файл update.json последнего релиза, потом API. Если ответа не было совсем, тот же адрес
    /// спрашивается ещё раз через секунду (сеть могла только что проснуться); при ответе с кодом ошибки сразу идём к следующему.
    /// null — GitHub ответил, но подходящего релиза нет (ещё не выпущен, нет суммы, чужой адрес). Иначе исключение последнего адреса.
    /// </summary>
    private static async Task<Release?> LatestAsync()
    {
        Exception? why = null;
        bool none = false;
        foreach (string place in Places)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (await LatestAtAsync(place) is { } release) return release;
                    // В старых релизах файла нет, а в этом ответе нет нужного: спрашиваем следующий адрес.
                    Log.Write("Обновление: в ответе нет подходящего релиза, " + place);
                    none = true; why = null;
                    break;
                }
                catch (Refused ex)
                {
                    // 404 на update.json не значит, что релиза нет. 404 от API значит: релизов ещё не было.
                    Log.Write("Обновление: адрес ответил ошибкой, " + place + ", " + ex.Message);
                    if (ex.Code == 404 && place != Note) { none = true; why = null; } else why = ex;
                    break;
                }
                catch (Exception ex)
                {
                    Log.Write("Обновление: адрес не ответил, " + place + ", " + ex.Message + (attempt == 0 ? ", повтор" : ""));
                    why = ex;
                    if (attempt == 0) await Task.Delay(1200);
                }
            }
        }
        if (why != null) throw why;
        return none ? null : throw new InvalidDataException("url");
    }

    /// <summary>
    /// Проверка с настоящим GitHub для сборки на GitHub Actions: Space.desk.exe --update-check файл. Находит релиз, скачивает установщик,
    /// сверяет размер и сумму и удаляет его, не запуская. Ответы 403 и 429 от API ошибкой не считаются: адрес сборочной машины общий.
    /// </summary>
    public static int SelfCheck(string report)
    {
        var lines = new List<string>();
        int code = 0;
        try
        {
            string folder = Path.Combine(Path.GetTempPath(), "Space.desk-check-" + Environment.ProcessId);
            async Task<int> RunAsync()
            {
                Release? api = null;
                bool wait = false;
                foreach (string place in Places)
                {
                    try
                    {
                        Release? r = await LatestAtAsync(place);
                        lines.Add(place + " -> " + (r == null ? "no suitable release" : r.Version + ", " + r.Size + " bytes, sha256 " + r.Sha));
                        if (place != Note) api = r;
                    }
                    catch (Refused ex) { lines.Add(place + " -> " + ex.Message); if (place != Note && ex.Wait) wait = true; }
                }
                Release? both = null;
                try { both = await LatestAsync(); lines.Add("both -> " + (both == null ? "no suitable release" : both.Version)); }
                catch (Refused ex) when (ex.Wait) { lines.Add("both -> " + ex.Message); }
                if (wait) { lines.Add("the API asks to wait (shared address): not an error"); if (both == null) return 0; }
                Release release = both ?? api ?? throw new InvalidDataException("no release found");
                await LoadAsync(release, _ => { }, folder);
                lines.Add("downloaded and checked: " + _ready!.Length + " bytes, the sum matches; not started");
                _ready.Dispose();
                _ready = null;
                Directory.Delete(folder, true);
                return 0;
            }
            code = Task.Run(RunAsync).GetAwaiter().GetResult();
        }
        catch (Exception ex) { lines.Add("FAILED: " + ex.GetType().Name + " " + ex.Message); code = 1; }
        try { File.WriteAllLines(report, lines); } catch { }
        return code;
    }

    /// <summary>Скачанный и проверенный установщик. Файл держим открытым: до запуска его никто не подменит и не удалит.</summary>
    private static FileStream? _ready;

    private static async Task LoadAsync(Release release, Action<int> progress, string? folder = null)
    {
        _ready?.Dispose();
        _ready = null;
        folder ??= Folder;
        string path = Path.Combine(folder, FileName);
        try
        {
            Directory.CreateDirectory(folder);
            // Пока файл пишется или ждёт запуска, другая программа не сможет его изменить.
            using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                using HttpClient client = Client(TimeSpan.FromMinutes(30));
                using HttpResponseMessage response = await client.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                using Stream from = await response.Content.ReadAsStreamAsync();
                var buffer = new byte[64 << 10];
                long all = 0;
                int shown = -1;
                while (true)
                {
                    using var slow = new CancellationTokenSource(TimeSpan.FromSeconds(45)); // сеть замерла — не ждём вечно
                    int n = await from.ReadAsync(buffer, slow.Token);
                    if (n == 0) break;
                    all += n;
                    if (all > release.Size) throw new InvalidDataException("size");
                    await file.WriteAsync(buffer.AsMemory(0, n));
                    int percent = (int)(all * 100 / release.Size);
                    if (percent != shown) progress(shown = percent);
                }
                file.Flush(true);
            }
            var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            string sum = held.Length == release.Size ? Convert.ToHexString(await SHA256.HashDataAsync(held)).ToLowerInvariant() : "";
            if (sum != release.Sha) { held.Dispose(); throw new InvalidDataException("sum"); }
            _ready = held;
        }
        catch
        {
            try { File.Delete(path); Directory.Delete(folder); } catch { }
            throw;
        }
    }

    /// <summary>Убрать установщик после обновления. Он закрывается чуть позже, чем открывается программа, поэтому попыток несколько.</summary>
    private static void Clean()
    {
        foreach (int seconds in new[] { 2, 5, 20, 60 })
        {
            if (!Directory.Exists(Folder)) return;
            Thread.Sleep(seconds * 1000);
            if (_ready != null) return;
            try { File.Delete(Path.Combine(Folder, FileName)); Directory.Delete(Folder); Log.Write("Обновление: установщик убран"); } catch { }
        }
        if (Directory.Exists(Folder)) Log.Write("Обновление: папку с установщиком убрать не удалось");
    }

    // ---------- плашка ----------

    private enum Phase { None, Offer, Busy, Failed }
    private static Phase _phase;
    private static string _text = "", _shown = "";
    private static UpdateBanner? _banner;
    private static DispatcherTimer? _timer;
    private static DispatcherQueue? _ui;
    private static DateTime _lookAt = DateTime.MinValue, _retryAt = DateTime.MinValue;
    private static EventWaitHandle? _quit;

    private static bool _quitting;

    public static void Start()
    {
        _ui = DispatcherQueue.GetForCurrentThread();
#if UPDATE_TEST
        if (Environment.GetEnvironmentVariable("SPACE_TEST") is { Length: > 0 } test) { Places = new[] { test + "/latest" }; From = test; Log.Write("Обновление: проверочный адрес " + test); }
#endif
        // Установщик новой версии просит закрыться этим сигналом: оболочка сама возвращает панель задач и выходит.
        try
        {
            _quit = new EventWaitHandle(false, EventResetMode.AutoReset, "Space.desk.Quit");
            new Thread(() => { while (true) { _quit.WaitOne(); _ui.TryEnqueue(() => { if (_quitting) return; _quitting = true; _timer?.Stop(); _banner?.Close(); Log.Write("Обновление: установщик просит закрыться"); App.Quit(); }); } }) { IsBackground = true }.Start();
        }
        catch (Exception ex) { Log.Write("Обновление, сигнал: " + ex.Message); }

        _ = Task.Run(Clean);
        _lookAt = DateTime.Now.AddSeconds(8);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) =>
        {
            if (_quitting) return;
            if (DateTime.Now >= _lookAt) { _lookAt = DateTime.Now.AddHours(1); Done(); _ = LookAsync(); }
            Render();
        };
        _timer.Start();
    }

    private static void Say(string title, string body = "", Action? click = null) => Toasts.Show(new ToastData(0, "", "Space.desk", title, body, DateTime.Now, click));

    /// <summary>Первый запуск после обновления: сказать, что получилось.</summary>
    private static void Done()
    {
        Settings s = App.Settings;
        if (s.UpdateTry.Length == 0) return;
        bool ok = !Newer(s.UpdateTry, Now);
        Log.Write("Обновление: " + (ok ? "установлена версия " + Now : "не удалось, осталась версия " + Now));
        s.UpdateTry = "";
        if (ok) s.UpdateNew = "";
        s.Save();
        if (ok) Say(L.T("Программа обновлена до версии ") + Short(Now)); else Say(L.T("Не удалось обновить"), "", () => Launcher.Open(Page));
    }

    /// <summary>Раз в час: прошли ли сутки с последней проверки.</summary>
    private static async Task LookAsync()
    {
        Settings s = App.Settings;
        if (!s.UpdateNotify || Dev) return;
        if (s.UpdateNew.Length > 0 && !Newer(s.UpdateNew, Now)) { s.UpdateNew = ""; s.Save(); }
        if (s.UpdateNew.Length > 0 && DateTime.Now > s.UpdateLater && _phase == Phase.None) Offer(); // плашка появляется и без сети
        if (DateTime.Now < s.UpdateAt || DateTime.Now < _retryAt) return;
        await CheckAsync(false);
    }

    public static async Task CheckAsync(bool asked)
    {
        if (_phase == Phase.Busy) return;
        Settings s = App.Settings;
        try
        {
            Release? release = await LatestAsync();
            s.UpdateAt = DateTime.Now + Day;
            s.UpdateNew = release != null && Newer(release.Version, Now) ? release.Version : "";
            s.Save();
            Log.Write("Обновление: проверка, " + (release == null ? "подходящего релиза нет" : "на GitHub версия " + release.Version));
            if (s.UpdateNew.Length > 0)
            {
                if (asked || DateTime.Now > s.UpdateLater) Offer();
                // Сообщения об обновлениях выключены, плашки не будет: на ручную проверку всё равно отвечаем.
                if (asked && !s.UpdateNotify) Say(L.T("Вышла версия ") + Short(s.UpdateNew), "", () => Launcher.Open(Page));
            }
            else { _phase = Phase.None; if (asked) Say(L.T("У вас новейшая версия: ") + Short(Now)); }
        }
        catch (Exception ex)
        {
            // Сети нет: молчим и повторяем через час.
            _retryAt = DateTime.Now.AddHours(1);
            Log.Write("Обновление: проверка не удалась, " + ex.Message);
            // Автоматическая проверка молчит; на ручную отвечаем, в чём дело.
            if (asked)
            {
                if (ex is Refused { Wait: true }) Say(L.T("GitHub просит подождать, слишком много запросов"));
                else Say(L.T("Не удалось проверить обновления"), ex is TaskCanceledException ? L.T("сервер не ответил вовремя") : ex.Message);
            }
        }
    }

    private static void Offer()
    {
        if (_phase == Phase.Busy || App.Settings.UpdateNew.Length == 0) return;
        _phase = Phase.Offer;
        _text = L.T("Вышла версия ") + Short(App.Settings.UpdateNew);
    }

    /// <summary>«Позже» и смахивание убирают плашку на сутки.</summary>
    private static void Later()
    {
        App.Settings.UpdateLater = DateTime.Now + Day;
        App.Settings.Save();
        _phase = Phase.None;
        _shown = "";
    }

    private static void OpenPage()
    {
        Later();
        _banner?.Close();
        Launcher.Open(Page);
    }

    private static async void Go()
    {
        if (_phase == Phase.Busy) return;
        if (!Installed) { OpenPage(); return; }
        _phase = Phase.Busy;
        _text = L.T("Загружается");
        Render();
        Settings s = App.Settings;
        try
        {
            Release release = await LatestAsync() ?? throw new InvalidDataException("release");
            if (!Newer(release.Version, Now)) throw new InvalidDataException("old");
            await LoadAsync(release, percent => _ui?.TryEnqueue(() => { if (_phase == Phase.Busy) { _text = L.T("Загружается") + " " + percent + " %"; Render(); } }));
            // Установщик уже здесь и проверен. Несохранённого в оболочке не бывает: заметки и настройки записываются при выходе.
            _text = L.T("Установка");
            Render();
            s.UpdateTry = release.Version;
            s.Save();
            Process.Start(new ProcessStartInfo(_ready!.Name, "/S /UPDATE") { UseShellExecute = false })?.Dispose();
            Log.Write("Обновление: установщик версии " + release.Version + " запущен, оболочка закрывается");
            await Task.Delay(600);
            _quitting = true;
            _timer?.Stop();
            _banner?.Close();
            App.Quit(); // возвращает панель задач, рабочую область и клавиши; автозапуск установщик не трогает
        }
        catch (Exception ex)
        {
            Log.Write("Обновление: не удалось, " + ex.Message);
            _ready?.Dispose();
            _ready = null;
            s.UpdateTry = "";
            s.Save();
            _phase = Phase.Failed;
            _text = L.T("Не удалось обновить");
        }
    }

    /// <summary>Показывает то, что сейчас положено. Поверх полноэкранных программ плашки нет: она ждёт, пока человек из них выйдет.</summary>
    private static void Render()
    {
        if (_phase == Phase.Offer && !App.Settings.UpdateNotify) _phase = Phase.None;
        bool blocked = Saver.Running || (Foreground.IsFullscreen && !RemoteDesk.Active) || App.TopBar == null;
        string key = _phase == Phase.None || (blocked && _phase != Phase.Busy) ? "" : _phase + "|" + _text + "|" + L.English;
        if (key == _shown && (key.Length == 0 || _banner?.IsOpen == true)) return; // плашку могло закрыть вместе с другими панелями
        _shown = key;
        if (key.Length == 0) { _banner?.Close(); return; }
        _banner ??= new UpdateBanner { Shut = Later };
        var later = (L.T("Позже"), false, (Action)(() => _banner.Leave(0, -1)));
        _banner.Show(_text, _phase switch
        {
            Phase.Offer => new[] { later, Installed ? (L.T("Обновить"), true, (Action)Go) : (L.T("Загрузить"), true, OpenPage) },
            Phase.Failed => new[] { later, (L.T("Загрузить"), false, OpenPage), (L.T("Ещё раз"), true, Go) },
            _ => Array.Empty<(string, bool, Action)>(),
        }, _phase == Phase.Busy);
    }
}

/// <summary>
/// Плашка обновления вверху по центру. Выглядит как уведомления оболочки, ввод не забирает, сама не гаснет.
/// Смахивается мышью в любую сторону; малый сдвиг возвращает её на место. Пока идёт загрузка, убрать её нельзя.
/// </summary>
internal sealed class UpdateBanner : GlassPopup
{
    public Action? Shut;
    private double _x, _y, _homeX, _homeY, _fromX, _fromY, _stepX, _stepY;
    private int _w, _h, _frames;
    private bool _dragging, _moved, _leaving, _busy, _behindDark = true;
    private POINT _from;
    private readonly DispatcherTimer _frame = new() { Interval = TimeSpan.FromMilliseconds(15) };

    public UpdateBanner()
    {
        Radius = 20;
        Sticky = true;
        long ex = GetWindowLongPtr(Hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(Hwnd, GWL_EXSTYLE, new IntPtr(ex | 0x08000000 /* WS_EX_NOACTIVATE */));
        _frame.Tick += (_, _) => Step();
        Host.PointerPressed += (_, e) =>
        {
            if (_leaving || _busy || !e.GetCurrentPoint(Host).Properties.IsLeftButtonPressed) return;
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
        Host.PointerReleased += (_, e) => { Drop(); Host.ReleasePointerCapture(e.Pointer); };
        Host.PointerCanceled += (_, _) => Drop();
        Host.PointerCaptureLost += (_, _) => Drop();
    }

    private void Drop()
    {
        if (!_dragging) return;
        _dragging = false;
        double dx = _x - _fromX, dy = _y - _fromY;
        if (_moved && Math.Sqrt(dx * dx + dy * dy) > 50 * Scale) Leave(dx, dy);
        else _frame.Start(); // возвращается на место
    }

    /// <summary>Улетает в сторону (dx, dy) и считается отложенной.</summary>
    public void Leave(double dx, double dy)
    {
        if (_leaving || !IsOpen) return;
        double length = Math.Max(1, Math.Sqrt(dx * dx + dy * dy)), speed = 26 * Scale;
        _stepX = dx / length * speed; _stepY = dy / length * speed;
        _leaving = true;
        _dragging = false;
        _frames = 0;
        Shut?.Invoke();
        _frame.Start();
    }

    public void Close()
    {
        _frame.Stop();
        _leaving = _dragging = false;
        if (IsOpen) HidePopup();
    }

    public void Show(string text, (string title, bool solid, Action run)[] buttons, bool busy)
    {
        RECT bar = App.TopBar!.BarRect;
        bool fresh = !IsOpen || _leaving;
        _leaving = _dragging = false;
        _busy = busy;
        if (fresh) SetWindowPos(Hwnd, IntPtr.Zero, bar.Left + 40, bar.Bottom + 40, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE); // масштаб — от монитора с полосой
        double scale = Scale;
        int gap = (int)Math.Round(12 * scale);
        var probe = new RECT { Left = (bar.Left + bar.Right) / 2 - 150, Top = bar.Bottom + gap, Right = (bar.Left + bar.Right) / 2 + 150, Bottom = bar.Bottom + gap + 50 };
        bool dark = ThemeSampler.Resolve(App.Settings.CenterTheme, probe, ref _behindDark, App.TopBar.IsDark);
        Ui.Dark = dark;

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Padding = new Thickness(18, 9, buttons.Length > 0 ? 9 : 18, 9), Background = Ui.Clear };
        FontIcon icon = Ui.Icon(busy ? "\uE896" : "\uE895", 15);
        icon.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(icon);
        TextBlock label = Ui.Text(text, 13.5, true);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.Margin = new Thickness(2, 0, buttons.Length > 0 ? 8 : 0, 0);
        label.MinWidth = busy ? 150 * Ui.Scale : 0; // проценты меняются, а плашка не дёргается
        row.Children.Add(label);
        foreach (var (title, solid, run) in buttons)
        {
            // До показа кнопка ещё без шаблона и сообщает ширину меньше настоящей: задаём её по тексту сами.
            Button pill = Ui.Pill(title, solid, dark, run, 30);
            var caption = (TextBlock)pill.Content;
            caption.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            pill.Width = Math.Ceiling(caption.DesiredSize.Width) + 30;
            row.Children.Add(pill);
        }
        row.MinHeight = 48 * Ui.Scale;

        row.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        _w = (int)Math.Ceiling(row.DesiredSize.Width * scale) + 2;
        _h = (int)Math.Ceiling(row.DesiredSize.Height * scale);
        _homeX = (bar.Left + bar.Right - _w) / 2;
        _homeY = bar.Bottom + gap;
        if (fresh) { _x = _homeX; _y = _homeY - 18 * scale; } else _x = _homeX; // выезжает сверху
        HoldUntil = DateTime.MaxValue; // закрывается своим сценарием, а не уходом курсора
        PresentPassive(row, new RECT { Left = (int)_x, Top = (int)_y, Right = (int)_x + _w, Bottom = (int)_y + _h }, dark);
        PanelWindow.KeepOnTop(Hwnd, "обновление");
        _frame.Start();
    }

    private void Step()
    {
        if (_leaving)
        {
            _x += _stepX; _y += _stepY;
            Place();
            if (++_frames > 40 || OffScreen()) { _frame.Stop(); _leaving = false; HidePopup(); }
            return;
        }
        if (_dragging) return;
        double dx = _homeX - _x, dy = _homeY - _y;
        if (Math.Abs(dx) < 0.6 && Math.Abs(dy) < 0.6) { _frame.Stop(); return; }
        _x = Math.Abs(dx) < 1 ? _homeX : _x + dx * 0.22;
        _y = Math.Abs(dy) < 1 ? _homeY : _y + dy * 0.22;
        Place();
    }

    /// <summary>Ушла за край своего монитора: дальше она показалась бы на соседнем.</summary>
    private bool OffScreen()
    {
        RECT bar = App.TopBar!.BarRect;
        RECT screen = InfoOf(MonitorFromPoint(new POINT { X = (bar.Left + bar.Right) / 2, Y = bar.Top + 2 }, 2)).rcMonitor;
        return _x + _w * 0.5 < screen.Left || _x + _w * 0.5 > screen.Right || _y + _h * 0.5 < screen.Top || _y + _h * 0.5 > screen.Bottom;
    }

    private void Place() => SetWindowPos(Hwnd, IntPtr.Zero, (int)Math.Round(_x), (int)Math.Round(_y), 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
}

/// <summary>
/// Telegram по умолчанию рисует уведомления сам, своими окнами: Windows о них не знает, и оболочка не может показать их в своём виде.
/// Заметив такое окно, один раз подсказываем, где в Telegram включить уведомления Windows.
/// </summary>
internal static class TelegramHint
{
    private static int _tick;

    public static void Tick()
    {
        if (App.Settings.TelegramHinted || ToastMode.Off || ++_tick % 3 != 0) return;
        try
        {
            bool found = false;
            EnumWindows((hwnd, _) =>
            {
                long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                if ((ex & 0x8 /* поверх всех */) == 0 || (ex & WS_EX_TOOLWINDOW) == 0 || !IsWindowVisible(hwnd) || !ClassOf(hwnd).StartsWith("Qt")) return true;
                GetWindowRect(hwnd, out RECT r);
                if (r.Width < 200 || r.Width > 620 || r.Height < 40 || r.Height > 260) return true;
                GetWindowThreadProcessId(hwnd, out uint pid);
                try { using Process p = Process.GetProcessById((int)pid); if (!p.ProcessName.Equals("Telegram", StringComparison.OrdinalIgnoreCase)) return true; } catch { return true; }
                // Уведомления Telegram стоят в углу экрана; меню и подсказки — где угодно.
                RECT screen = InfoOf(MonitorFromWindow(hwnd, 2)).rcMonitor;
                bool corner = (r.Left - screen.Left < 80 || screen.Right - r.Right < 80) && (r.Top - screen.Top < 140 || screen.Bottom - r.Bottom < 140);
                if (corner) found = true;
                return !found;
            }, IntPtr.Zero);
            if (!found) return;
            App.Settings.TelegramHinted = true;
            App.Settings.Save();
            Log.Write("Telegram показывает уведомления своими окнами — показана подсказка");
            Toasts.Show(new ToastData(0, "", "Space.desk", L.T("Telegram показывает уведомления сам"),
                L.T("Чтобы они были в виде оболочки, включите в Telegram: Settings → Notifications and Sounds → Use Windows notifications. Нажмите, чтобы открыть настройки Telegram."),
                DateTime.Now, () => Launcher.Open("tg://settings")));
        }
        catch (Exception ex) { Log.Write("Telegram, подсказка: " + ex.Message); }
    }
}
