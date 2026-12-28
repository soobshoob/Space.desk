using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SpaceDesk;

/// <summary>
/// Команды PowerShell и CMD прямо из быстрого поиска. Команда, которая просто что-то делает (reboot, mkdir, taskkill), выполняется без окна;
/// команда, которая что-то показывает (tree, ipconfig, ping), открывается в Терминале Windows.
/// «&gt; команда» — любая команда; самые известные узнаются и без знака.
/// </summary>
internal static class ShellCommands
{
    private const string NoWindow = "quiet", Window = "terminal";

    // Одно слово, которое выполняется сразу. Только точное совпадение, чтобы не сработать на недописанном слове.
    private static readonly Dictionary<string, (string title, Action run)> Instant = new(StringComparer.OrdinalIgnoreCase)
    {
        ["reboot"] = ("shutdown /r /t 0", () => Direct("shutdown.exe", "/r /t 0")),
        ["restart"] = ("shutdown /r /t 0", () => Direct("shutdown.exe", "/r /t 0")),
        ["shutdown"] = ("shutdown /s /t 0", () => Direct("shutdown.exe", "/s /t 0")),
        ["poweroff"] = ("shutdown /s /t 0", () => Direct("shutdown.exe", "/s /t 0")),
        ["logoff"] = ("shutdown /l", () => Direct("shutdown.exe", "/l")),
        ["logout"] = ("shutdown /l", () => Direct("shutdown.exe", "/l")),
        ["hibernate"] = ("shutdown /h", () => Direct("shutdown.exe", "/h")),
        ["sleep"] = ("sleep", () => Task.Run(() => SetSuspendState(false, false, false))),
    };

    // Узнаются без знака «>»: слово вряд ли окажется названием программы или файла.
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        "ipconfig", "ping", "tracert", "pathping", "nslookup", "netstat", "tree", "systeminfo", "tasklist", "taskkill", "whoami", "hostname", "getmac",
        "arp", "netsh", "sfc", "dism", "chkdsk", "driverquery", "gpupdate", "gpresult", "shutdown", "powercfg", "schtasks", "winget", "robocopy", "xcopy",
        "nvidia-smi", "mkdir", "rmdir", "mklink",
    };

    // Короткие слова, похожие на обычные: узнаются только вместе со своим вторым словом.
    private static readonly Dictionary<string, string[]> WithVerb = new(StringComparer.OrdinalIgnoreCase)
    {
        ["net"] = new[] { "start", "stop", "use", "user", "view", "share", "localgroup", "session", "accounts", "statistics", "time" },
        ["sc"] = new[] { "query", "queryex", "start", "stop", "config", "qc", "create", "delete" },
        ["reg"] = new[] { "query", "add", "delete", "export", "import" },
        ["route"] = new[] { "print", "add", "delete" },
        ["wsl"] = new[] { "--list", "-l", "--status", "--shutdown", "--update" },
        ["git"] = new[] { "status", "log", "pull", "push", "clone", "diff", "branch", "fetch" },
        ["docker"] = new[] { "ps", "images", "start", "stop", "logs", "compose" },
    };

    private const string Verbs = "Get|Set|New|Remove|Start|Stop|Restart|Enable|Disable|Test|Invoke|Add|Clear|Copy|Move|Rename|Out|Select|Measure|Find|Install|Uninstall|Update|Import|Export|Resolve|Mount|Dismount|Suspend|Resume|Wait|Show|Expand|Compress";
    // Эти глаголы PowerShell что-то делают и ничего не показывают.
    private const string QuietVerbs = "Set|New|Remove|Start|Stop|Restart|Enable|Disable|Add|Clear|Copy|Move|Rename|Mount|Dismount|Suspend|Resume|Expand|Compress";
    private static readonly Regex Cmdlet = new("^(" + Verbs + ")-[A-Za-z]+$", RegexOptions.IgnoreCase);
    private static readonly Regex QuietCmdlet = new("^(" + QuietVerbs + ")-[A-Za-z]+$", RegexOptions.IgnoreCase);

    // Делают дело молча.
    private static readonly HashSet<string> Quiet = new(StringComparer.OrdinalIgnoreCase)
    {
        "shutdown", "taskkill", "kill", "spps", "saps", "mkdir", "md", "rmdir", "rd", "del", "erase", "rm", "ri", "copy", "cp", "cpi", "move", "mv", "mi", "ren", "rename", "rni",
        "ni", "mklink", "start", "setx", "msg", "rundll32", "attrib", "touch",
    };

    // Встроены в cmd и в PowerShell либо отсутствуют, либо понимают другие ключи.
    private static readonly HashSet<string> CmdOnly = new(StringComparer.OrdinalIgnoreCase) { "mklink", "assoc", "ftype", "ver", "vol", "title" };
    private static readonly HashSet<string> CmdBuiltins = new(StringComparer.OrdinalIgnoreCase) { "dir", "del", "erase", "rd", "rmdir", "md", "mkdir", "copy", "move", "ren", "rename", "type", "start", "set", "for", "if" };

    [DllImport("powrprof.dll")] private static extern bool SetSuspendState(bool hibernate, bool force, bool noWake);

    // ---------- строки в поиске ----------

    /// <summary>«&gt;» в начале: показываем только команду, без программ и файлов.</summary>
    public static bool Explicit(string text) => text.TrimStart().StartsWith('>');

    /// <summary>Строки для набранного текста: первая — как команда выполнится по Enter, вторая — другой способ.</summary>
    public static List<SearchResult> Rows(string text)
    {
        var rows = new List<SearchResult>();
        string line = text.Trim();
        bool sign = line.StartsWith('>');
        if (sign) line = line.Substring(1).Trim();
        if (line.Length == 0)
        {
            if (sign) rows.Add(new SearchResult { Name = L.T("Команда PowerShell или CMD"), Detail = L.T("например: > tree  или  > ipconfig /all"), IconSource = ShellPath });
            return rows;
        }
        bool admin = line.StartsWith("sudo ", StringComparison.OrdinalIgnoreCase);
        if (admin) line = line.Substring(5).Trim();
        if (line.Length == 0) return rows;

        if (!admin && Instant.TryGetValue(line, out var instant))
        {
            rows.Add(new SearchResult { Name = line.ToLowerInvariant(), Detail = L.T("выполнить сразу, без окна") + "  ·  " + instant.title, IconSource = ShellPath, Open = () => { Log.Write("Команда: " + line); instant.run(); } });
            return rows;
        }
        if (!sign && !admin && !Recognized(line)) return rows;

        string mode = ModeOf(line);
        rows.Add(Row(line, mode, admin));
        rows.Add(Row(line, mode == Window ? NoWindow : Window, admin));
        return rows;
    }

    private static SearchResult Row(string line, string mode, bool admin) => new()
    {
        Name = line,
        Detail = (mode == Window ? L.T("выполнить в терминале") : L.T("выполнить без окна")) + (admin ? L.T(", от имени администратора") : ""),
        IconSource = ShellPath,
        Open = () => { if (mode == Window) InTerminal(line, admin); else Silently(line, admin); },
        Menu = new List<(string, string, Action)>
        {
            ("\uE756", L.T("выполнить в терминале"), () => InTerminal(line, admin)),
            ("\uE7EF", L.T("Терминал (администратор)"), () => InTerminal(line, true)),
            ("\uE768", L.T("выполнить без окна"), () => Silently(line, admin)),
            ("\uE8C8", L.T("Копировать"), () => Launcher.CopyText(line)),
        },
    };

    private static string[] Split(string line) => line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static string First(string line)
    {
        string word = line.StartsWith('"') && line.IndexOf('"', 1) is int end and > 0 ? line.Substring(1, end - 1) : Split(line).FirstOrDefault() ?? "";
        return word.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? word.Substring(0, word.Length - 4) : word;
    }

    private static bool Recognized(string line)
    {
        string[] words = Split(line);
        string first = First(line);
        if (Known.Contains(first))
            return first.ToLowerInvariant() is not ("mkdir" or "rmdir" or "mklink" or "ping" or "tracert" or "robocopy" or "xcopy") || words.Length > 1; // без имени они бессмысленны
        if (WithVerb.TryGetValue(first, out string[]? verbs)) return words.Length > 1 && verbs.Contains(words[1], StringComparer.OrdinalIgnoreCase);
        return Cmdlet.IsMatch(first);
    }

    /// <summary>Нужно ли окно. Если непонятно, открываем терминал: вывод лучше показать, чем потерять.</summary>
    private static string ModeOf(string line)
    {
        // В конвейере или при записи нескольких команд судим по последней: именно она выводит результат.
        string last = Regex.Split(line, @"\|\||&&|[|;]").Select(p => p.Trim()).LastOrDefault(p => p.Length > 0) ?? line;
        string[] words = Split(last);
        string first = First(last);
        string second = words.Length > 1 ? words[1].ToLowerInvariant() : "";
        if (words.Any(w => w is "/?" or "-?" or "--help" or "-WhatIf")) return Window;
        if (Quiet.Contains(first) || QuietCmdlet.IsMatch(first)) return NoWindow;
        if (first.Equals("ipconfig", StringComparison.OrdinalIgnoreCase)) return second is "/flushdns" or "/registerdns" ? NoWindow : Window;
        if (first.ToLowerInvariant() is "net" or "sc" && second is "start" or "stop" && words.Length > 2) return NoWindow;
        if (first.Equals("reg", StringComparison.OrdinalIgnoreCase) && second is "add" or "delete" or "import" or "export") return NoWindow;
        if (first.Equals("wsl", StringComparison.OrdinalIgnoreCase) && second == "--shutdown") return NoWindow;
        if (first.EndsWith(".msc", StringComparison.OrdinalIgnoreCase) || first.EndsWith(".cpl", StringComparison.OrdinalIgnoreCase)) return NoWindow;
        return IsWindowed(first) ? NoWindow : Window;
    }

    /// <summary>Обычная программа с окном (notepad, code): терминал ей не нужен. Узнаём по заголовку файла.</summary>
    private static bool IsWindowed(string command)
    {
        try
        {
            string? path = Find(command);
            if (path == null || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
            using FileStream file = File.OpenRead(path);
            using var reader = new BinaryReader(file);
            if (reader.ReadUInt16() != 0x5A4D) return false; // MZ
            file.Position = 0x3C;
            file.Position = reader.ReadInt32() + 24 + 68;    // заголовок PE → поле Subsystem
            return reader.ReadUInt16() == 2;                 // 2 — программа с окном, 3 — консольная
        }
        catch { return false; }
    }

    private static string? Find(string command)
    {
        if (command.Length == 0 || command.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
        if (Path.IsPathRooted(command)) return File.Exists(command) ? command : File.Exists(command + ".exe") ? command + ".exe" : null;
        foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            foreach (string ext in new[] { ".exe", ".cmd", ".bat" })
                try
                {
                    string path = Path.Combine(folder.Trim('"'), command + ext);
                    if (File.Exists(path)) return path;
                }
                catch { }
        return null;
    }

    // ---------- запуск ----------

    private static string? _shell;

    /// <summary>PowerShell 7, если он установлен, иначе встроенный в Windows.</summary>
    public static string ShellPath
    {
        get
        {
            if (_shell != null) return _shell;
            string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
            _shell = File.Exists(installed) ? installed : Find("pwsh")
                ?? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            return _shell;
        }
    }

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Команду в синтаксисе CMD передаём самому cmd, остальное понимает PowerShell.</summary>
    private static string Translate(string line)
    {
        string first = First(line);
        bool cmd = CmdOnly.Contains(first) || Regex.IsMatch(line, @"%[A-Za-z_][A-Za-z0-9_()]*%")
            || (CmdBuiltins.Contains(first) && Regex.IsMatch(line, @"\s/[A-Za-z?]"));
        return cmd ? "cmd.exe /d /c '" + line.Replace("'", "''") + "'" : line;
    }

    // Через -EncodedCommand: кавычки, точки с запятой и прочие знаки доходят до PowerShell без искажений.
    private static string Encode(string script) => Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

    private static void InTerminal(string line, bool admin)
    {
        Log.Write("Команда в терминале" + (admin ? " (администратор)" : "") + ": " + First(line)); // сами аргументы не пишем: в них бывают пароли
        string script = "Write-Host 'PS> " + line.Replace("'", "''") + "' -ForegroundColor DarkGray\n" + Translate(line);
        string shell = "\"" + ShellPath + "\" -NoLogo -NoExit -EncodedCommand " + Encode(script);
        _ = Task.Run(() =>
        {
            try { Start("wt.exe", "-d \"" + Home + "\" " + shell); }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode != 1223 /* отказались дать права */)
            {
                // Терминала Windows нет: PowerShell откроется в той консоли, которая выбрана в системе.
                try { Start(ShellPath, "-NoLogo -NoExit -EncodedCommand " + Encode(script)); }
                catch (Exception again) { Log.Write("Команда: " + again.Message); }
            }
            catch (Exception ex) { Log.Write("Команда: " + ex.Message); }
        });

        void Start(string file, string arguments)
        {
            var info = new ProcessStartInfo(file, arguments) { UseShellExecute = true, WorkingDirectory = Home };
            if (admin) info.Verb = "runas";
            Process.Start(info)?.Dispose();
        }
    }

    private static void Direct(string file, string arguments)
    {
        _ = Task.Run(() =>
        {
            try { Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false, CreateNoWindow = true })?.Dispose(); }
            catch (Exception ex) { Log.Write("Команда " + file + ": " + ex.Message); }
        });
    }

    /// <summary>Выполняет без окна и сообщает, чем кончилось: короткая отметка или карточка с ошибкой.</summary>
    private static void Silently(string line, bool admin)
    {
        Log.Write("Команда без окна" + (admin ? " (администратор)" : "") + ": " + First(line));
        var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        string script = "$ProgressPreference = 'SilentlyContinue'\n$ErrorActionPreference = 'Stop'\n[Console]::OutputEncoding = [Text.Encoding]::UTF8\ntry {\n"
            + Translate(line) + "\nif ($LASTEXITCODE) { exit $LASTEXITCODE }\n} catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }";
        string arguments = "-NoLogo -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand " + Encode(script);
        _ = Task.Run(async () =>
        {
            int code = -1;
            string problem = "";
            try
            {
                var info = new ProcessStartInfo(ShellPath, arguments) { WorkingDirectory = Home };
                if (admin) { info.UseShellExecute = true; info.Verb = "runas"; info.WindowStyle = ProcessWindowStyle.Hidden; } // вывод такого запуска прочитать нельзя
                else
                {
                    info.UseShellExecute = false; info.CreateNoWindow = true;
                    info.RedirectStandardError = info.RedirectStandardOutput = true;
                    info.StandardErrorEncoding = info.StandardOutputEncoding = Encoding.UTF8;
                }
                using Process? process = Process.Start(info);
                if (process == null) return;
                if (!admin)
                {
                    Task<string> output = process.StandardOutput.ReadToEndAsync(), error = process.StandardError.ReadToEndAsync();
                    await process.WaitForExitAsync();
                    // Программа, запущенная командой, может держать вывод открытым: дольше секунды не ждём.
                    if (await Task.WhenAny(Task.WhenAll(output, error), Task.Delay(1000)) is { } done && output.IsCompleted && error.IsCompleted)
                        problem = (error.Result.Trim().Length > 0 ? error.Result : output.Result).Trim();
                }
                else await process.WaitForExitAsync();
                code = process.ExitCode;
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { return; } // отказались дать права
            catch (Exception ex) { problem = ex.Message; }
            queue?.TryEnqueue(() =>
            {
                if (code == 0) { Osd.Note(First(line), L.T("выполнено")); return; }
                string text = problem.Length > 0 ? problem : L.T("код ") + code;
                Toasts.Show(new ToastData(0, "", "Space.desk", L.T("Команда не выполнена: ") + First(line), text.Length > 300 ? text.Substring(0, 300) : text, DateTime.Now, () => InTerminal(line, admin)));
            });
        });
    }
}
