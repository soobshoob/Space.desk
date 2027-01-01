using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace SpaceDesk;

/// <summary>Состояние одного ИИ-агента, работающего на этом компьютере.</summary>
internal sealed class AgentInfo
{
    public string Name = "";
    public string Project = "";
    public string Short = "";
    public string State = "";
    public bool Working;
    public string Now = "";
    public string Meta = "";
    public string Folder = "";
    public IntPtr Window;
    public List<(string at, string text)> Log = new();
}

/// <summary>
/// Читает журналы сеансов Claude Code и Codex в домашней папке пользователя и показывает, чем занят каждый агент.
/// Данные никуда не отправляются и на диск не копируются.
/// </summary>
internal static class AiStatus
{
    private static volatile List<AgentInfo> _current = new();
    public static List<AgentInfo> Current => _current;
    public static event Action? Changed;

    public static void StartBackground()
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    List<AgentInfo> list = Scan();
                    string before = Signature(_current), after = Signature(list);
                    _current = list;
                    if (before != after) Changed?.Invoke();
                }
                catch (Exception ex) { Log.Write("Состояние ИИ: " + ex.Message); }
                await Task.Delay(3000);
            }
        });
    }

    /// <summary>Только сведения о наличии журналов (без их содержимого) — для проверки, что агенты находятся.</summary>
    public static string Diagnostics()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string One(string dir, string pattern)
        {
            if (!Directory.Exists(dir)) return "папки нет";
            try
            {
                var files = new DirectoryInfo(dir).EnumerateFiles(pattern, SearchOption.AllDirectories).ToList();
                if (files.Count == 0) return "журналов нет";
                double minutes = (DateTime.Now - files.Max(f => f.LastWriteTime)).TotalMinutes;
                return "журналов " + files.Count + ", последняя запись " + (int)minutes + " мин назад";
            }
            catch (Exception ex) { return "ошибка: " + ex.Message; }
        }
        return "Состояние ИИ: Claude Code — " + One(Path.Combine(home, ".claude", "projects"), "*.jsonl") +
               "; Codex — " + One(Path.Combine(home, ".codex", "sessions"), "rollout-*.jsonl");
    }

    private static string Signature(List<AgentInfo> list) => string.Join("|", list.Select(a => a.Name + a.Project + a.Short + a.State));

    private static List<AgentInfo> Scan()
    {
        var list = new List<AgentInfo>();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Collect(list, Path.Combine(home, ".claude", "projects"), "*.jsonl", "Claude Code");
        Collect(list, Path.Combine(home, ".codex", "sessions"), "rollout-*.jsonl", "Codex");
        CollectApps(list);
        return list;
    }

    // Настольные приложения ИИ не сообщают наружу, чем занят агент. Для них показываем только,
    // что приложение открыто и есть ли у него заметная нагрузка на процессор.
    private static readonly (string process, string name)[] DesktopApps = { ("claude", "Claude"), ("ChatGPT", "ChatGPT"), ("Codex", "Codex") };
    private static readonly Dictionary<string, (TimeSpan cpu, DateTime at, int hot)> Load = new();

    private static void CollectApps(List<AgentInfo> list)
    {
        List<WinInfo> windows = WindowTracker.Snapshot();
        foreach (var (process, name) in DesktopApps)
        {
            Process[] all;
            try { all = Process.GetProcessesByName(process); } catch { continue; }
            if (all.Length == 0) { Load.Remove(process); continue; }
            TimeSpan total = TimeSpan.Zero;
            foreach (Process p in all)
            {
                try { total += p.TotalProcessorTime; } catch { }
                p.Dispose();
            }

            DateTime now = DateTime.Now;
            int hot = 0;
            double share = 0;
            if (Load.TryGetValue(process, out var last))
            {
                double seconds = (now - last.at).TotalSeconds;
                if (seconds > 0.5) share = (total - last.cpu).TotalSeconds / seconds; // доля одного ядра
                // Нагрузка выше 8 % ядра считается работой; состояние держится несколько замеров, чтобы не мигало.
                hot = share > 0.08 ? Math.Min(last.hot + 2, 4) : Math.Max(last.hot - 1, 0);
            }
            Load[process] = (total, now, hot);

            WinInfo? window = windows.FirstOrDefault(w => string.Equals(Path.GetFileNameWithoutExtension(w.ExePath), process, StringComparison.OrdinalIgnoreCase));
            bool working = hot >= 2;
            list.Add(new AgentInfo
            {
                Name = name,
                Project = L.T("приложение"),
                Working = working,
                State = working ? L.T("Работает") : L.T("Ожидает"),
                Short = working ? L.T("идёт работа") : L.T("ожидает"),
                Now = working ? L.T("Приложение сейчас активно работает.") : L.T("Заметной активности нет."),
                Meta = string.Format(L.T("Оценка по нагрузке на процессор ({0} % ядра): приложение не сообщает, что именно делает агент."), (share * 100).ToString("0")),
                Window = window?.Hwnd ?? IntPtr.Zero,
            });
        }
    }

    private static void Collect(List<AgentInfo> list, string dir, string pattern, string name)
    {
        if (!Directory.Exists(dir)) return;
        DateTime limit = DateTime.Now.AddMinutes(-30);
        IEnumerable<FileInfo> files;
        try
        {
            files = new DirectoryInfo(dir).EnumerateFiles(pattern, SearchOption.AllDirectories)
                .Where(f => f.LastWriteTime > limit).OrderByDescending(f => f.LastWriteTime).Take(4).ToList();
        }
        catch { return; }
        foreach (FileInfo file in files)
        {
            try
            {
                AgentInfo? info = Parse(file, name);
                if (info != null) list.Add(info);
            }
            catch { /* файл в этот момент пишется: в следующий раз прочитаем */ }
        }
    }

    private static string Tail(FileInfo file, int bytes)
    {
        using var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long start = Math.Max(0, fs.Length - bytes);
        fs.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[fs.Length - start];
        int read = 0;
        while (read < buffer.Length)
        {
            int n = fs.Read(buffer, read, buffer.Length - read);
            if (n <= 0) break;
            read += n;
        }
        string text = Encoding.UTF8.GetString(buffer, 0, read);
        if (start > 0)
        {
            int nl = text.IndexOf('\n');
            if (nl >= 0) text = text.Substring(nl + 1); // первая строка обрезана
        }
        return text;
    }

    private static AgentInfo? Parse(FileInfo file, string name)
    {
        var info = new AgentInfo { Name = name };
        string lastKind = "";
        bool endTurn = false;
        foreach (string line in Tail(file, 128 * 1024).Split('\n'))
        {
            if (line.Length < 2 || line[0] != '{') continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); } catch { continue; }
            using (doc)
            {
                JsonElement root = doc.RootElement;
                string at = Time(Str(root, "timestamp"));
                string cwd = Str(root, "cwd");
                JsonElement payload = default;
                bool hasPayload = root.TryGetProperty("payload", out payload) && payload.ValueKind == JsonValueKind.Object;
                if (cwd.Length == 0 && hasPayload) cwd = Str(payload, "cwd");
                if (cwd.Length > 0) info.Folder = cwd;

                string type = Str(root, "type");
                if (type == "assistant" && root.TryGetProperty("message", out JsonElement message))
                {
                    // Claude Code
                    lastKind = "assistant";
                    endTurn = Str(message, "stop_reason") == "end_turn";
                    if (message.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement part in content.EnumerateArray())
                        {
                            string partType = Str(part, "type");
                            if (partType == "tool_use")
                            {
                                JsonElement input = default;
                                part.TryGetProperty("input", out input);
                                Step(info, at, Describe(Str(part, "name"), input));
                            }
                            else if (partType == "text")
                            {
                                string text = Clean(Str(part, "text"), 110);
                                if (text.Length > 0) info.Now = text;
                            }
                        }
                    }
                }
                else if (type == "user") { lastKind = "user"; endTurn = false; }
                else if (hasPayload)
                {
                    // Codex
                    string payloadType = Str(payload, "type");
                    if (payloadType is "function_call" or "local_shell_call" or "custom_tool_call")
                    {
                        lastKind = "assistant"; endTurn = false;
                        string args = Str(payload, "arguments");
                        string detail = "";
                        if (args.Length > 0)
                        {
                            try
                            {
                                using JsonDocument a = JsonDocument.Parse(args);
                                detail = a.RootElement.TryGetProperty("command", out JsonElement c) ? Clean(c.ToString(), 70) : "";
                            }
                            catch { }
                        }
                        Step(info, at, detail.Length > 0 ? L.T("Команда: ") + detail : L.T("Вызов: ") + Str(payload, "name"));
                    }
                    else if (payloadType == "agent_message")
                    {
                        lastKind = "assistant"; endTurn = true;
                        string text = Clean(Str(payload, "message"), 110);
                        if (text.Length > 0) info.Now = text;
                    }
                    else if (payloadType == "message" && Str(payload, "role") == "assistant")
                    {
                        lastKind = "assistant"; endTurn = true;
                        if (payload.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.Array)
                            foreach (JsonElement part in content.EnumerateArray())
                            {
                                string text = Clean(Str(part, "text"), 110);
                                if (text.Length > 0) info.Now = text;
                            }
                    }
                    else if (payloadType is "user_message" || (payloadType == "message" && Str(payload, "role") == "user")) { lastKind = "user"; endTurn = false; }
                }
            }
        }

        double idle = (DateTime.Now - file.LastWriteTime).TotalSeconds;
        info.Working = idle < 25;
        info.Project = info.Folder.Length > 0 ? Path.GetFileName(info.Folder.TrimEnd('\\', '/')) : (file.Directory?.Name ?? "");
        if (info.Log.Count > 0 && (info.Working || info.Now.Length == 0)) info.Now = info.Log[^1].text;
        if (info.Working) { info.State = L.T("Работает"); info.Short = info.Log.Count > 0 ? Clean(info.Log[^1].text, 34) : L.T("работает"); }
        else if (lastKind == "assistant" && endTurn) { info.State = L.T("Ждёт ответа"); info.Short = L.T("ждёт ответа"); }
        else { info.State = L.T("Пауза"); info.Short = L.T("нет активности ") + Math.Max(1, (int)(idle / 60)) + L.T(" мин"); }
        info.Meta = L.T("Последняя запись в ") + file.LastWriteTime.ToString("HH:mm");
        if (info.Log.Count > 3) info.Log = info.Log.GetRange(info.Log.Count - 3, 3);
        return info;
    }

    private static void Step(AgentInfo info, string at, string text)
    {
        if (text.Length == 0) return;
        info.Log.Add((at, text));
        if (info.Log.Count > 12) info.Log.RemoveAt(0);
    }

    private static string Describe(string tool, JsonElement input)
    {
        string file = input.ValueKind == JsonValueKind.Object ? Str(input, "file_path") : "";
        if (file.Length == 0 && input.ValueKind == JsonValueKind.Object) file = Str(input, "path");
        string fileName = file.Length > 0 ? Path.GetFileName(file) : "";
        string Arg(string key) => input.ValueKind == JsonValueKind.Object ? Clean(Str(input, key), 70) : "";
        return tool switch
        {
            "Edit" or "MultiEdit" or "Write" or "NotebookEdit" => L.T("Правит ") + fileName,
            "Read" => L.T("Читает ") + fileName,
            "Bash" or "PowerShell" => L.T("Команда: ") + (Arg("description").Length > 0 ? Arg("description") : Arg("command")),
            "Grep" or "Glob" => L.T("Ищет: ") + Arg("pattern"),
            "Task" or "Agent" => L.T("Запускает помощника: ") + Arg("description"),
            "WebSearch" => L.T("Ищет в сети: ") + Arg("query"),
            "WebFetch" => L.T("Читает страницу"),
            "TodoWrite" or "TaskCreate" or "TaskUpdate" => L.T("Обновляет список задач"),
            "" => "",
            _ => tool,
        };
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string Time(string iso) => DateTime.TryParse(iso, out DateTime t) ? t.ToLocalTime().ToString("HH:mm") : "";

    private static string Clean(string text, int max)
    {
        text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (text.Contains("  ")) text = text.Replace("  ", " ");
        return text.Length > max ? text.Substring(0, max - 1) + "…" : text;
    }
}

/// <summary>Используется ли сейчас микрофон какой-нибудь программой.</summary>
internal static class Microphone
{
    private const string Root = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

    public static bool InUse()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(Root);
            if (key == null) return false;
            if (AnyActive(key)) return true;
            using RegistryKey? nonPackaged = key.OpenSubKey("NonPackaged");
            return nonPackaged != null && AnyActive(nonPackaged);
        }
        catch { return false; }
    }

    private static bool AnyActive(RegistryKey parent)
    {
        foreach (string name in parent.GetSubKeyNames())
        {
            if (name == "NonPackaged") continue;
            using RegistryKey? sub = parent.OpenSubKey(name);
            object? start = sub?.GetValue("LastUsedTimeStart"), stop = sub?.GetValue("LastUsedTimeStop");
            if (start is long s && s != 0 && stop is long e && e == 0) return true;
        }
        return false;
    }
}

/// <summary>Запуск оболочки вместе с Windows.</summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    // Запись «GlassShell» в автозапуске принадлежит сторонней программе с таким же названием: её не трогаем.
    private const string ValueName = "Space.desk";
    private const string OldValueName = "GlassShell-Own"; // прежнее название этой же программы

    /// <summary>После переименования программы переносит свою запись автозапуска на новое имя.</summary>
    public static void Migrate()
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (key.GetValue(OldValueName) == null) return;
            key.DeleteValue(OldValueName, false);
            key.SetValue(ValueName, "\"" + Environment.ProcessPath + "\" --guard");
            Log.Write("Автозапуск перенесён на новое имя программы");
        }
        catch (Exception ex) { Log.Write("Автозапуск, перенос: " + ex.Message); }
    }

    public static string RawValue
    {
        get
        {
            try { using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey); return key?.GetValue(ValueName)?.ToString() ?? "нет"; }
            catch { return "ошибка"; }
        }
    }

    // Программы из обычного автозапуска Windows запускает не сразу после входа, а с задержкой и по очереди — оболочка появлялась
    // на полминуты позже рабочего стола. Задание планировщика «при входе в систему» запускается сразу, поэтому автозапуск
    // держим там; запись в реестре остаётся запасным способом, если задание создать не удалось.

    private const string TaskName = "Space.desk";

    private static bool RunValue
    {
        get
        {
            try { using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey); return key?.GetValue(ValueName) != null; }
            catch { return false; }
        }
        set
        {
            try
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey);
                if (value) key.SetValue(ValueName, "\"" + Environment.ProcessPath + "\" --guard");
                else key.DeleteValue(ValueName, false);
            }
            catch (Exception ex) { Log.Write("Автозапуск: " + ex.Message); }
        }
    }

    private static int Schtasks(string arguments)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("schtasks.exe", arguments)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
        if (process == null) return -1;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit(15000);
        return process.ExitCode;
    }

    private static bool CreateTask()
    {
        string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Space.desk-task.xml");
        try
        {
            string user = System.Security.SecurityElement.Escape(System.Security.Principal.WindowsIdentity.GetCurrent().Name)!;
            string exe = System.Security.SecurityElement.Escape(Environment.ProcessPath ?? "")!;
            string xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\n" +
                "<RegistrationInfo><Description>Space.desk: start right after sign-in</Description></RegistrationInfo>\n" +
                $"<Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>\n" +
                $"<Principals><Principal id=\"Author\"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>\n" +
                "<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
                "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowHardTerminate>false</AllowHardTerminate><StartWhenAvailable>true</StartWhenAvailable>" +
                "<ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>4</Priority><Enabled>true</Enabled></Settings>\n" +
                $"<Actions Context=\"Author\"><Exec><Command>{exe}</Command><Arguments>--guard</Arguments></Exec></Actions>\n</Task>";
            System.IO.File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
            int code = Schtasks($"/Create /TN \"{TaskName}\" /XML \"{file}\" /F");
            Log.Write("Автозапуск: задание при входе в систему " + (code == 0 ? "создано" : "создать не удалось, код " + code));
            return code == 0;
        }
        catch (Exception ex) { Log.Write("Автозапуск, задание: " + ex.Message); return false; }
        finally { try { System.IO.File.Delete(file); } catch { } }
    }

    /// <summary>Автозапуск из реестра переносится в задание планировщика: оно срабатывает сразу после входа, без задержки.</summary>
    public static void Upgrade()
    {
        try
        {
            if (RunValue && App.Settings.AutostartTask) { RunValue = false; return; } // установщик снова добавил запись, а задание уже есть
            if (!RunValue || App.Settings.AutostartTask || !RawValue.Contains(Environment.ProcessPath ?? "?", StringComparison.OrdinalIgnoreCase)) return;
            if (System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..")), "dev.cmd"))) return; // пробная сборка
            System.Threading.Tasks.Task.Run(() =>
            {
                if (!CreateTask()) return;
                App.Settings.AutostartTask = true;
                App.Settings.Save();
                RunValue = false; // иначе Windows запустит оболочку второй раз, уже с задержкой
            });
        }
        catch (Exception ex) { Log.Write("Автозапуск, перенос в задание: " + ex.Message); }
    }

    public static bool Enabled
    {
        get => RunValue || App.Settings.AutostartTask;
        set
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (value)
                    {
                        bool task = CreateTask();
                        App.Settings.AutostartTask = task;
                        RunValue = !task; // задание создать не дали — остаётся обычный автозапуск
                    }
                    else
                    {
                        if (App.Settings.AutostartTask) Schtasks($"/Delete /TN \"{TaskName}\" /F");
                        App.Settings.AutostartTask = false;
                        RunValue = false;
                    }
                    App.Settings.Save();
                }
                catch (Exception ex) { Log.Write("Автозапуск: " + ex.Message); }
            });
        }
    }
}

/// <summary>
/// Сторож: запускает оболочку отдельным процессом и поднимает её заново, если она упала.
/// После нескольких падений подряд возвращает панель задач Windows и останавливается.
/// </summary>
internal static class Guard
{
    public static void Run()
    {
        _ = Task.Run(() =>
        {
            var crashes = new List<DateTime>();
            while (true)
            {
                int code;
                try
                {
                    using Process child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--child") { UseShellExecute = false })!;
                    child.WaitForExit();
                    code = child.ExitCode;
                }
                catch (Exception ex) { Log.Write("Сторож: " + ex.Message); code = -1; }

                if (code == 0) break; // оболочку закрыли обычным способом
                crashes.Add(DateTime.Now);
                crashes.RemoveAll(t => (DateTime.Now - t).TotalMinutes > 2);
                Log.Write("Сторож: оболочка завершилась с кодом " + code + ", перезапуск");
                if (crashes.Count >= 4)
                {
                    Log.Write("Сторож: слишком много падений подряд, останавливаюсь");
                    break;
                }
            }
            App.LoadSettings();
            Taskbar.Restore();
            DeskColors.Restore();
            Environment.Exit(0);
        });
    }
}

/// <summary>
/// Следит, что поток интерфейса отвечает. Если он застрял, записывает в журнал, на чём именно, и завершает процесс:
/// сторож тут же запускает оболочку заново.
/// </summary>
internal static class Alive
{
    private const int Limit = 15000;
    private static volatile string _stage = "";
    private static long _answered, _asked;
    private static uint _uiThread;

    private delegate bool EnumProc(IntPtr hwnd, IntPtr data);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, IntPtr data);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    /// <summary>Выполнить, запомнив название: если работа застрянет, оно попадёт в журнал.</summary>
    public static void Do(string stage, Action work)
    {
        string before = _stage;
        _stage = stage;
        try { work(); }
        finally { _stage = before; }
    }

    /// <summary>Вызывать из потока интерфейса.</summary>
    public static void Start()
    {
        bool guarded = Environment.GetCommandLineArgs().Contains("--child"); // без сторожа перезапустить некому
        var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _uiThread = GetCurrentThreadId();
        _asked = _answered = Environment.TickCount64;
        new System.Threading.Thread(() =>
        {
            long last = Environment.TickCount64;
            bool told = false;
            while (true)
            {
                System.Threading.Thread.Sleep(1000);
                long now = Environment.TickCount64;
                bool slept = now - last > 5000; // компьютер спал: отсчёт заново
                last = now;
                long answered = System.Threading.Interlocked.Read(ref _answered);
                if (slept || answered >= _asked)
                {
                    if (told) Log.Write("Интерфейс снова отвечает");
                    told = false;
                    _asked = now;
                    if (!queue.TryEnqueue(() => System.Threading.Interlocked.Exchange(ref _answered, Environment.TickCount64))) return; // оболочка закрывается
                    continue;
                }
                if (now - _asked < Limit || told) continue;
                told = true;
                Report();
                if (guarded) Process.GetCurrentProcess().Kill();
            }
        }) { IsBackground = true, Name = "Alive" }.Start();
    }

    private static void Report()
    {
        try
        {
            string state = "";
            foreach (ProcessThread thread in Process.GetCurrentProcess().Threads)
                if (thread.Id == _uiThread) state = thread.ThreadState == System.Diagnostics.ThreadState.Wait ? "ждёт (" + thread.WaitReason + ")" : thread.ThreadState.ToString();
            var hung = new List<string>();
            EnumWindows((hwnd, _) =>
            {
                if (Native.IsWindowVisible(hwnd) && IsHungAppWindow(hwnd)) hung.Add(Native.ClassOf(hwnd));
                return true;
            }, IntPtr.Zero);
            Log.Write($"ЗАВИСАНИЕ: интерфейс не отвечает {Limit / 1000} с; занятие: {(_stage.Length > 0 ? _stage : "неизвестно")}; поток {state}; " +
                      $"не отвечают окна: {(hung.Count > 0 ? string.Join(", ", hung) : "нет")}; активно {Native.ClassOf(Native.GetForegroundWindow())}");
        }
        catch (Exception ex) { Log.Write("ЗАВИСАНИЕ: занятие " + _stage + "; " + ex.Message); }
    }
}
