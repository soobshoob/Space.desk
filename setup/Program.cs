using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace SpaceDeskSetup
{
    /// <summary>
    /// Установщик Space.desk: распаковывает программу в папку пользователя (права администратора не нужны),
    /// создаёт ярлык в меню «Пуск», запись автозапуска и запись для удаления в «Параметрах» Windows.
    /// </summary>
    internal static class Program
    {
        private const string AppName = "Space.desk";
        private const string Version = "1.13.0";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Space.desk";

        private static bool Ukrainian
        {
            get { return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "uk"; }
        }

        private static string T(string en, string uk) { return Ukrainian ? uk : en; }

        private static string InstallDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppName); }
        }

        private static string ShortcutPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk"); }
        }

        private static string Exe { get { return Path.Combine(InstallDir, "Space.desk.exe"); } }

        private static bool Running { get { return Process.GetProcessesByName("Space.desk").Length > 0; } }

        private static void StartShell()
        {
            try { if (File.Exists(Exe) && !Running) Process.Start(new ProcessStartInfo(Exe, "--guard") { UseShellExecute = false, WorkingDirectory = InstallDir }); }
            catch { }
        }

        /// <summary>Просит работающую оболочку закрыться: она сама возвращает панель задач Windows и выходит.</summary>
        private static void AskToQuit()
        {
            try
            {
                EventWaitHandle quit;
                if (EventWaitHandle.TryOpenExisting("Space.desk.Quit", out quit)) { quit.Set(); quit.Dispose(); }
            }
            catch { }
        }

        private static bool Free()
        {
            try { using (new FileStream(Exe, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return true; }
            catch { return false; }
        }

        private static void Note(string text)
        {
            try
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName);
                Directory.CreateDirectory(folder);
                File.AppendAllText(Path.Combine(folder, "log.txt"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " Установщик " + Version + ": " + text + Environment.NewLine);
            }
            catch { }
        }

        /// <summary>
        /// Обновление из самой программы (/S /UPDATE), без окон и вопросов: подождать, пока оболочка закроется, поставить версию поверх
        /// и открыть её снова. Оболочку просим закрыться, но никогда не обрываем силой. Не закрылась за две минуты — ничего не меняем.
        /// </summary>
        private static void Update()
        {
            if (File.Exists(Exe))
            {
                bool free = false;
                for (int i = 0; i < 240 && !free; i++)
                {
                    Thread.Sleep(500);
                    free = Free();
                    if (!free && i == 5) AskToQuit();
                }
                if (!free)
                {
                    Note("оболочка не закрылась за две минуты, ничего не изменено");
                    StartShell();
                    return;
                }
            }
            try { Install(percent => { }, true); Note("версия установлена"); }
            catch (Exception ex) { Note("не удалось: " + ex.Message); }
            // Что бы ни случилось, оболочку открываем снова; панель задач Windows она вернула сама, когда закрывалась.
            StartShell();
        }

        [STAThread]
        private static void Main(string[] args)
        {
            bool update = Array.Exists(args, a => string.Equals(a, "/UPDATE", StringComparison.OrdinalIgnoreCase));
            bool silent = update || Array.Exists(args, a => string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase));
            if (update) { Update(); return; }
            if (silent)
            {
                try { Install(percent => { }, false); StartShell(); }
                catch (Exception ex) { Note("тихая установка не удалась: " + ex.Message); Environment.ExitCode = 1; }
                return;
            }
            Application.EnableVisualStyles();
            DialogResult answer = MessageBox.Show(
                T("Install Space.desk " + Version + " for the current user?\n\nFolder: ", "Встановити Space.desk " + Version + " для поточного користувача?\n\nПапка: ") + InstallDir +
                T("\n\nThe shell will start with Windows. You can turn this off in its settings.", "\n\nОболонка запускатиметься разом із Windows. Це можна вимкнути в її параметрах.") +
                T("\n\nFree to use, not for sale. By installing you accept the license: LICENSE.md in that folder and at github.com/soobshoob/Space.desk.",
                  "\n\nКористуватися можна безкоштовно, продавати не можна. Встановлюючи, ви приймаєте ліцензію: LICENSE.uk.md у цій папці та на github.com/soobshoob/Space.desk."),
                AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if (answer != DialogResult.OK) return;

            var form = new Form
            {
                Text = AppName, Width = 420, Height = 130, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                StartPosition = FormStartPosition.CenterScreen, ControlBox = false,
            };
            var label = new Label { Left = 16, Top = 16, Width = 380, Text = T("Installing…", "Встановлення…") };
            var bar = new ProgressBar { Left = 16, Top = 44, Width = 372, Height = 18, Minimum = 0, Maximum = 100 };
            form.Controls.Add(label);
            form.Controls.Add(bar);

            Exception error = null;
            var worker = new Thread(() =>
            {
                try { Install(percent => form.BeginInvoke((Action)(() => bar.Value = Math.Max(0, Math.Min(100, percent)))), false); }
                catch (Exception ex) { error = ex; }
                form.BeginInvoke((Action)form.Close);
            });
            form.Shown += (s, e) => worker.Start();
            Application.Run(form);

            if (error != null)
            {
                MessageBox.Show(T("Installation failed:\n", "Не вдалося встановити:\n") + error.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            try { Process.Start(new ProcessStartInfo(Path.Combine(InstallDir, "Space.desk.exe"), "--guard") { UseShellExecute = false, WorkingDirectory = InstallDir }); }
            catch { }
            MessageBox.Show(T("Space.desk is installed and running.\n\nTo remove it: Windows Settings → Apps → Installed apps → Space.desk.",
                              "Space.desk встановлено й запущено.\n\nЩоб видалити: Параметри Windows → Програми → Установлені програми → Space.desk."),
                AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private static void Install(Action<int> progress, bool update)
        {
            bool autostart;
            using (RegistryKey run = Registry.CurrentUser.OpenSubKey(RunKey)) autostart = run != null && run.GetValue(AppName) != null;
            if (!update)
            {
                // Работающую оболочку нужно закрыть: её файлы заняты. Сначала просим по-хорошему, чтобы она вернула панель задач.
                AskToQuit();
                for (int i = 0; i < 16 && Running; i++) Thread.Sleep(500);
                Run("taskkill", "/im Space.desk.exe /f");
                Thread.Sleep(800);
            }

            Directory.CreateDirectory(InstallDir);
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
            {
                if (stream == null) throw new InvalidOperationException("payload.zip is missing from the installer");
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    int done = 0, total = Math.Max(1, zip.Entries.Count);
                    string root = Path.GetFullPath(InstallDir) + Path.DirectorySeparatorChar;
                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        done++;
                        string target = Path.GetFullPath(Path.Combine(InstallDir, entry.FullName));
                        if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // запись не выходит за папку установки
                        if (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\")) { Directory.CreateDirectory(target); continue; }
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        using (Stream from = entry.Open())
                        using (FileStream to = new FileStream(target, FileMode.Create, FileAccess.Write))
                            from.CopyTo(to);
                        if (done % 8 == 0) progress(done * 100 / total);
                    }
                }
            }
            progress(100);

            string exe = Path.Combine(InstallDir, "Space.desk.exe");
            File.WriteAllText(Path.Combine(InstallDir, "uninstall.cmd"), UninstallScript(), System.Text.Encoding.ASCII);

            CreateShortcut(ShortcutPath, exe, "--guard", InstallDir);

            // При обновлении автозапуск остаётся таким, каким его оставил человек: включён — включён, выключен — выключен.
            if (!update || autostart)
                using (RegistryKey run = Registry.CurrentUser.CreateSubKey(RunKey))
                    run.SetValue(AppName, "\"" + exe + "\" --guard");

            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                key.SetValue("DisplayName", AppName);
                key.SetValue("DisplayVersion", Version);
                key.SetValue("Publisher", "soobshoob");
                key.SetValue("DisplayIcon", exe);
                key.SetValue("InstallLocation", InstallDir);
                key.SetValue("UninstallString", "cmd.exe /c \"\"" + Path.Combine(InstallDir, "uninstall.cmd") + "\"\"");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                key.SetValue("URLInfoAbout", "https://github.com/soobshoob/Space.desk");
            }
        }

        /// <summary>Удаление — простой сценарий рядом с программой: его видно и можно прочитать.</summary>
        private static string UninstallScript()
        {
            return string.Join("\r\n", new[]
            {
                "@echo off",
                "rem Removes Space.desk: stops it, brings the Windows taskbar back, deletes its files, shortcut and registry entries.",
                "rem Your settings and notes stay in %LocalAppData%\\Space.desk - delete that folder by hand if you do not need them.",
                "taskkill /im Space.desk.exe /f >nul 2>&1",
                "timeout /t 1 /nobreak >nul",
                "start \"\" /wait \"%~dp0Space.desk.exe\" --restore",
                "timeout /t 2 /nobreak >nul",
                "taskkill /im Space.desk.exe /f >nul 2>&1",
                "reg delete \"HKCU\\" + RunKey + "\" /v Space.desk /f >nul 2>&1",
                "reg delete \"HKCU\\" + UninstallKey + "\" /f >nul 2>&1",
                "reg delete \"HKCU\\Software\\Classes\\exefile\\shell\\SpaceDesk.Pin\" /f >nul 2>&1",
                "rmdir /s /q \"%LOCALAPPDATA%\\Space.desk-update\" >nul 2>&1",
                "schtasks /Delete /TN \"Space.desk\" /F >nul 2>&1",
                "del \"%APPDATA%\\Microsoft\\Windows\\Start Menu\\Programs\\Space.desk.lnk\" >nul 2>&1",
                "cd /d \"%TEMP%\"",
                "start \"\" /min cmd /c \"timeout /t 2 /nobreak >nul & rmdir /s /q \"%~dp0\"\"",
                "",
            });
        }

        private static void CreateShortcut(string path, string target, string arguments, string folder)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(shellType);
                object link = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                Type linkType = link.GetType();
                linkType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, link, new object[] { target });
                linkType.InvokeMember("Arguments", BindingFlags.SetProperty, null, link, new object[] { arguments });
                linkType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, link, new object[] { folder });
                linkType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, link, new object[] { target + ",0" });
                linkType.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
            }
            catch { } // без ярлыка программа всё равно установлена
        }

        private static void Run(string file, string arguments)
        {
            try
            {
                using (Process p = Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false, CreateNoWindow = true }))
                    if (p != null) p.WaitForExit(5000);
            }
            catch { }
        }
    }
}
