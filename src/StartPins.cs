using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.Win32;

namespace SpaceDesk;

/// <summary>
/// Программы, закреплённые в «Пуске» оболочки. Пункт Windows «Закрепить на начальном экране» пишет в свой, стандартный «Пуск»;
/// здесь мы замечаем это и добавляем программу к себе. Список Windows отдаёт штатная команда Export-StartLayout.
/// </summary>
internal static class StartPins
{
    private static readonly string LayoutFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        @"Packages\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\LocalState\start2.bin");

    private static DispatcherTimer? _timer;
    private static DateTime _done = DateTime.MinValue, _seen = DateTime.MinValue;
    private static bool _busy;

    // ---------- свой пункт в меню правой кнопки ----------

    private const string VerbKey = @"Software\Classes\exefile\shell\SpaceDesk.Pin";
    private static string RequestFile => Path.Combine(Settings.Folder, "pin-request.txt");

    /// <summary>
    /// Пункт «Закрепить в «Пуске» Space.desk» у exe-файлов. Штатный пункт Windows работает только внутри Проводника,
    /// а в других файловых менеджерах молча ничего не делает; наш работает везде, где видно системное меню.
    /// </summary>
    private static void RegisterVerb()
    {
        try
        {
            string exe = Environment.ProcessPath ?? "";
            if (exe.Length == 0) return;
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(VerbKey);
            key.SetValue("MUIVerb", L.T("Закрепить в «Пуске» Space.desk"));
            key.SetValue("Icon", exe);
            using RegistryKey command = key.CreateSubKey("command");
            command.SetValue("", "\"" + exe + "\" --pin \"%1\"");
        }
        catch (Exception ex) { Log.Write("Пункт «Закрепить»: " + ex.Message); }
    }

    /// <summary>Вызвано из меню отдельным процессом: оставляем просьбу работающей оболочке.</summary>
    public static void Request(string path)
    {
        try { File.AppendAllText(RequestFile, path + Environment.NewLine); }
        catch (Exception ex) { Log.Write("Просьба закрепить: " + ex.Message); }
    }

    private static void TakeRequests()
    {
        if (!File.Exists(RequestFile)) return;
        string[] paths = File.ReadAllLines(RequestFile);
        File.Delete(RequestFile);
        foreach (string path in paths.Where(p => p.Length > 0 && File.Exists(p)))
        {
            string name = Path.GetFileNameWithoutExtension(path);
            bool added = AddFile(path);
            Osd.Note(name, added ? L.T("закреплено") : L.T("уже закреплено"));
        }
    }

    /// <summary>Закреплена ли программа в нашем «Пуске».</summary>
    public static PinnedApp? Find(AppEntry app) => App.Settings.Pinned.FirstOrDefault(p =>
        p.Launch.Equals(app.Parsing, StringComparison.OrdinalIgnoreCase) || p.Key.Equals(app.Id, StringComparison.OrdinalIgnoreCase));

    public static bool AddApp(AppEntry app)
    {
        // Ключ — файл программы: так «Пуск» и док узнают одну и ту же программу.
        string? place = app.Id.Contains('!') ? null : Apps.LocationOf(app);
        return Add(new PinnedApp { Key = place != null && File.Exists(place) ? place.ToLowerInvariant() : app.Id, Name = app.Name, Launch = app.Parsing, Icon = app.Parsing });
    }

    public static void Remove(PinnedApp pin)
    {
        App.Settings.Pinned.RemoveAll(p => p.Key == pin.Key);
        App.Settings.Save();
        App.ReloadDocks();
        Log.Write("Пуск: откреплено — " + pin.Name);
    }

    public static void Start()
    {
        RegisterVerb();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _timer.Tick += async (_, _) => await TickAsync();
        _timer.Start();
    }

    private static async Task TickAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            TakeRequests();
            if (Apps.All.Count == 0) return; // имена программ ещё не прочитаны
            if (!File.Exists(LayoutFile)) return; // Windows 10: там список устроен иначе
            DateTime changed = File.GetLastWriteTimeUtc(LayoutFile);
            // Ждём, пока файл перестанет меняться: Windows пишет его в несколько приёмов.
            if (changed == _done) return;
            if (changed != _seen) { _seen = changed; return; }
            _done = changed;
            List<string>? now = await Task.Run(Export);
            if (now == null || now.Count == 0) return;
            Apply(now);
        }
        catch (Exception ex) { Log.Write("«Пуск» Windows: " + ex.Message); }
        finally { _busy = false; }
    }

    /// <summary>Список закреплённого в Windows: «link:путь к ярлыку» или «app:идентификатор». null — получить не удалось.</summary>
    private static List<string>? Export()
    {
        string file = Path.Combine(Path.GetTempPath(), "space-desk-start.json");
        try
        {
            File.Delete(file);
            var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "Export-StartLayout -Path '" + file.Replace("'", "''") + "'" }) info.ArgumentList.Add(arg);
            using Process? process = Process.Start(info);
            if (process == null) return null;
            if (!process.WaitForExit(20000)) { process.Kill(); Log.Write("«Пуск» Windows: список не получен вовремя"); return null; }
            if (!File.Exists(file)) { Log.Write("«Пуск» Windows: список не выгружен, код " + process.ExitCode); return null; }

            var list = new List<string>();
            using JsonDocument json = JsonDocument.Parse(File.ReadAllText(file));
            if (!json.RootElement.TryGetProperty("pinnedList", out JsonElement pins)) { Log.Write("«Пуск» Windows: незнакомый вид списка"); return null; }
            foreach (JsonElement pin in pins.EnumerateArray())
            {
                if (pin.ValueKind != JsonValueKind.Object) continue;
                foreach (JsonProperty p in pin.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.String) continue;
                    string value = p.Value.GetString() ?? "";
                    if (value.Length == 0) continue;
                    if (p.Name.Equals("desktopAppLink", StringComparison.OrdinalIgnoreCase)) list.Add("link:" + Environment.ExpandEnvironmentVariables(value));
                    else if (p.Name.Equals("desktopAppId", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("packagedAppId", StringComparison.OrdinalIgnoreCase)) list.Add("app:" + value);
                }
            }
            return list;
        }
        catch (Exception ex) { Log.Write("«Пуск» Windows, список: " + ex.Message); return null; }
        finally { try { File.Delete(file); } catch { } }
    }

    private static void Apply(List<string> now)
    {
        Settings s = App.Settings;
        List<string>? before = s.WindowsStartPins;
        // Первый раз не переносим всё подряд (там Edge, Store и прочее от Windows), а только закреплённое за последние сутки.
        IEnumerable<string> added = before != null
            ? now.Except(before, StringComparer.OrdinalIgnoreCase)
            : now.Where(id => id.StartsWith("link:") && File.Exists(id.Substring(5)) && DateTime.UtcNow - File.GetCreationTimeUtc(id.Substring(5)) < TimeSpan.FromDays(1));
        List<string> removed = before == null ? new() : before.Except(now, StringComparer.OrdinalIgnoreCase).ToList();

        foreach (string id in added.ToList())
        {
            if (id.StartsWith("link:")) AddFile(id.Substring(5), id);
            else
            {
                string app = id.Substring(4);
                string name = Apps.All.FirstOrDefault(a => a.Id.Equals(app, StringComparison.OrdinalIgnoreCase))?.Name ?? app;
                Add(new PinnedApp { Key = app, Name = name, Launch = @"shell:AppsFolder\" + app, Icon = @"shell:AppsFolder\" + app, WindowsId = id });
            }
        }
        // Открепили в Windows — убираем и у себя, но только то, что оттуда и пришло.
        foreach (string id in removed)
            if (s.Pinned.RemoveAll(p => p.StartOnly && p.WindowsId.Equals(id, StringComparison.OrdinalIgnoreCase)) > 0) Log.Write("Пуск: откреплено вслед за Windows — " + id);
        s.WindowsStartPins = now;
        s.Save();
        Log.Write($"«Пуск» Windows: закреплено {now.Count}, новых {added.Count()}, убрано {removed.Count}");
    }

    /// <summary>Закрепить файл программы или ярлык. Вызывать из потока интерфейса.</summary>
    public static bool AddFile(string path, string windowsId = "")
    {
        string target = path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShellIcons.ResolveLink(path) : path;
        return Add(new PinnedApp
        {
            Key = (target.Length > 0 ? target : path).ToLowerInvariant(), Name = Path.GetFileNameWithoutExtension(path),
            Launch = path, Icon = path, WindowsId = windowsId,
        });
    }

    /// <summary>false — такая программа уже закреплена.</summary>
    public static bool Add(PinnedApp pin)
    {
        Settings s = App.Settings;
        if (s.Pinned.Any(p => p.Key.Equals(pin.Key, StringComparison.OrdinalIgnoreCase))) return false;
        pin.StartOnly = true;
        s.Pinned.Add(pin);
        s.Save();
        Log.Write("Пуск: закреплено — " + pin.Name);
        return true;
    }
}
