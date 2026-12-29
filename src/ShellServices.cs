using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using static SpaceDesk.Native;

namespace SpaceDesk;

/// <summary>Значки файлов, ярлыков и приложений — те же, что показывает Проводник.</summary>
internal static class ShellIcons
{
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim Gate = new(2);

    /// <summary>Значок по пути или по имени вида shell:AppsFolder\…; вызывать из основного потока.</summary>
    public static async Task<ImageSource?> GetAsync(string parsingName, int size = 64, string? cacheKey = null)
    {
        string key = (cacheKey ?? parsingName) + "|" + size;
        if (Cache.TryGetValue(key, out ImageSource? cached)) return cached;

        (byte[]? pixels, int w, int h) = (null, 0, 0);
        await Gate.WaitAsync();
        try { (pixels, w, h) = await Task.Run(() => Fit(Pixels(parsingName, 256), Math.Max(size, 128))); }
        catch (Exception ex) { Log.Write("Значок " + parsingName + ": " + ex.Message); }
        finally { Gate.Release(); }

        ImageSource? result = null;
        if (pixels != null && w > 0 && h > 0)
        {
            try
            {
                var bitmap = new WriteableBitmap(w, h);
                using (Stream stream = bitmap.PixelBuffer.AsStream()) stream.Write(pixels, 0, pixels.Length);
                bitmap.Invalidate();
                result = bitmap;
            }
            catch (Exception ex) { Log.Write("Значок (растр) " + parsingName + ": " + ex.Message); }
        }
        Cache[key] = result;
        return result;
    }

    /// <summary>
    /// Приводит значок к нужному размеру. В малых размерах Windows отдаёт часть значков обрезанными, поэтому берём
    /// крупный (256) и уменьшаем сами; если сам рисунок занимает лишь середину кадра, сначала вырезаем его.
    /// </summary>
    internal static (byte[]?, int, int) Fit((byte[]? pixels, int w, int h) source, int target)
    {
        var (src, w, h) = source;
        if (src == null || w <= 0 || h <= 0) return (null, 0, 0);
        int left = w, top = h, right = -1, bottom = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (src[(y * w + x) * 4 + 3] > 8)
                {
                    if (x < left) left = x;
                    if (x > right) right = x;
                    if (y < top) top = y;
                    if (y > bottom) bottom = y;
                }
        int cx = 0, cy = 0, side = Math.Min(w, h);
        if (right >= left && bottom >= top)
        {
            int content = Math.Max(right - left + 1, bottom - top + 1);
            if (content < 0.6 * side)
            {
                side = Math.Min(side, content + 2);
                cx = Math.Clamp((left + right + 1 - side) / 2, 0, w - side);
                cy = Math.Clamp((top + bottom + 1 - side) / 2, 0, h - side);
            }
        }
        if (side == target && cx == 0 && cy == 0 && w == h) return (src, w, h);

        // Уменьшение усреднением по площади (цвета уже умножены на прозрачность), увеличение — ближайшей точкой.
        byte[] result = new byte[target * target * 4];
        double step = (double)side / target;
        for (int y = 0; y < target; y++)
        {
            int y0 = cy + (int)(y * step), y1 = Math.Max(y0 + 1, cy + (int)((y + 1) * step));
            for (int x = 0; x < target; x++)
            {
                int x0 = cx + (int)(x * step), x1 = Math.Max(x0 + 1, cx + (int)((x + 1) * step));
                int b = 0, g = 0, r = 0, al = 0, n = 0;
                for (int yy = y0; yy < y1 && yy < h; yy++)
                    for (int xx = x0; xx < x1 && xx < w; xx++)
                    {
                        int i = (yy * w + xx) * 4;
                        b += src[i]; g += src[i + 1]; r += src[i + 2]; al += src[i + 3]; n++;
                    }
                if (n == 0) continue;
                int o = (y * target + x) * 4;
                result[o] = (byte)(b / n); result[o + 1] = (byte)(g / n); result[o + 2] = (byte)(r / n); result[o + 3] = (byte)(al / n);
            }
        }
        return (result, target, target);
    }

    internal static (byte[]?, int, int) Pixels(string parsingName, int size)
    {
        Guid iid = typeof(IShellItem).GUID;
        if (SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref iid, out IShellItem item) != 0 || item == null) return (null, 0, 0);
        IntPtr hbmp = IntPtr.Zero;
        try
        {
            var factory = (IShellItemImageFactory)item;
            // BIGGERSIZEOK | ICONONLY
            if (factory.GetImage(new SIZE { cx = size, cy = size }, 0x1 | 0x4, out hbmp) != 0 || hbmp == IntPtr.Zero) return (null, 0, 0);
            if (GetObject(hbmp, Marshal.SizeOf<BITMAP>(), out BITMAP bm) == 0) return (null, 0, 0);
            int w = bm.bmWidth, h = Math.Abs(bm.bmHeight);
            if (w <= 0 || h <= 0 || w > 1024 || h > 1024) return (null, 0, 0);

            var header = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h, // сверху вниз
                biPlanes = 1,
                biBitCount = 32,
            };
            byte[] bits = new byte[w * h * 4];
            IntPtr dc = GetDC(IntPtr.Zero);
            int lines = GetDIBits(dc, hbmp, 0, (uint)h, bits, ref header, 0);
            ReleaseDC(IntPtr.Zero, dc);
            if (lines == 0) return (null, 0, 0);

            // У старых значков нет прозрачности: альфа везде 0. Делаем их непрозрачными.
            bool anyAlpha = false;
            for (int i = 3; i < bits.Length; i += 4) if (bits[i] != 0) { anyAlpha = true; break; }
            if (!anyAlpha) for (int i = 3; i < bits.Length; i += 4) bits[i] = 255;
            return (bits, w, h);
        }
        finally
        {
            if (hbmp != IntPtr.Zero) DeleteObject(hbmp);
            Marshal.ReleaseComObject(item);
        }
    }

    /// <summary>Отладка: сохраняет значки закреплённых программ как есть, чтобы увидеть, что отдаёт Windows.</summary>
    public static async Task DumpAsync()
    {
        int n = 0;
        foreach (AppEntry app in Apps.All.Where(a => App.Settings.Pinned.Any(p => p.Name == a.Name)).Take(6))
        {
            foreach (int size in new[] { 64, 256 })
            {
                var (pixels, w, h) = await Task.Run(() => Pixels(app.Parsing, size));
                Log.Write($"Значок «{app.Name}» [{app.Parsing}] запрос {size}: {(pixels == null ? "нет" : w + "×" + h)}");
                if (pixels == null) continue;
                using var file = new FileStream(System.IO.Path.Combine(Log.Folder, $"icon{n}-{size}.bmp"), FileMode.Create);
                using var writer = new BinaryWriter(file);
                writer.Write((ushort)0x4D42); writer.Write(54 + pixels.Length); writer.Write(0); writer.Write(54);
                writer.Write(40); writer.Write(w); writer.Write(-h); writer.Write((ushort)1); writer.Write((ushort)32);
                writer.Write(0); writer.Write(pixels.Length); writer.Write(0); writer.Write(0); writer.Write(0); writer.Write(0);
                writer.Write(pixels);
            }
            n++;
        }
    }

    /// <summary>Куда ведёт ярлык .lnk (пустая строка, если узнать не удалось).</summary>
    public static string ResolveLink(string lnkPath)
    {
        try
        {
            object link = new ShellLinkObject();
            try
            {
                if (((IPersistFile)link).Load(lnkPath, 0) != 0) return "";
                var sb = new StringBuilder(1024);
                ((IShellLinkW)link).GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
                return sb.ToString();
            }
            finally { Marshal.ReleaseComObject(link); }
        }
        catch (Exception ex) { Log.Write("Ярлык " + lnkPath + ": " + ex.Message); return ""; }
    }
}

/// <summary>Одно установленное приложение (и классическое, и из Магазина).</summary>
internal sealed record AppEntry(string Name, string Id)
{
    /// <summary>Имя для оболочки Windows: по нему берётся значок и запускается программа.</summary>
    public string Parsing => @"shell:AppsFolder\" + Id;
}

/// <summary>Список всех приложений из системной папки приложений.</summary>
internal static class Apps
{
    private static volatile List<AppEntry> _all = new();
    public static List<AppEntry> All => _all;
    public static event Action? Changed;

    public static Task RefreshAsync() => Task.Run(() =>
    {
        try
        {
            List<AppEntry> list = Enumerate();
            if (list.Count > 0) _all = list;
            Changed?.Invoke();
        }
        catch (Exception ex) { Log.Write("Список приложений: " + ex); }
    });

    private static List<AppEntry> Enumerate()
    {
        var result = new List<AppEntry>();
        Guid iidItem = typeof(IShellItem).GUID;
        if (SHCreateItemFromParsingName("shell:AppsFolder", IntPtr.Zero, ref iidItem, out IShellItem folder) != 0 || folder == null)
        {
            Log.Write("Папка приложений недоступна");
            return result;
        }
        Guid enumItems = new("94f60519-2850-4924-aa5a-d15e84868039");
        Guid iidEnum = typeof(IEnumShellItems).GUID;
        if (folder.BindToHandler(IntPtr.Zero, ref enumItems, ref iidEnum, out object enumObject) != 0 || enumObject == null)
        {
            Log.Write("Перечисление приложений недоступно");
            return result;
        }
        var items = (IEnumShellItems)enumObject;
        while (items.Next(1, out IShellItem item, out uint fetched) == 0 && fetched == 1 && item != null)
        {
            try
            {
                string name = NameOf(item, 0);                 // SIGDN_NORMALDISPLAY
                string id = NameOf(item, 0x80018001);          // SIGDN_PARENTRELATIVEPARSING
                if (name.Length == 0 || id.Length == 0) continue;
                string lower = id.ToLowerInvariant();
                if (lower.EndsWith(".url") || lower.EndsWith(".chm") || lower.EndsWith(".txt") || lower.EndsWith(".html") || lower.EndsWith(".pdf")) continue;
                if (name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Удалить ", StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(new AppEntry(name, id));
            }
            finally { Marshal.ReleaseComObject(item); }
        }
        Marshal.ReleaseComObject(items);
        Marshal.ReleaseComObject(folder);
        return result.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static string NameOf(IShellItem item, uint kind)
    {
        if (item.GetDisplayName(kind, out IntPtr p) != 0 || p == IntPtr.Zero) return "";
        try { return Marshal.PtrToStringUni(p) ?? ""; }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    public static AppEntry? ById(string id) => _all.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));

    public static void Launch(AppEntry app) => Launcher.Open("explorer.exe", app.Parsing);

    /// <summary>
    /// Где программа лежит на диске: файл, на который указывает её ярлык, либо папка установки (для программ из Магазина).
    /// Вызывать из потока интерфейса. Если узнать не удалось — null.
    /// </summary>
    public static string? LocationOf(AppEntry app)
    {
        try
        {
            Type? type = Type.GetTypeFromProgID("Shell.Application");
            if (type != null)
            {
                const System.Reflection.BindingFlags Call = System.Reflection.BindingFlags.InvokeMethod;
                object? shell = Activator.CreateInstance(type);
                object? folder = type.InvokeMember("NameSpace", Call, null, shell, new object[] { "shell:AppsFolder" });
                object? item = folder?.GetType().InvokeMember("ParseName", Call, null, folder, new object[] { app.Id });
                string? target = item?.GetType().InvokeMember("ExtendedProperty", Call, null, item, new object[] { "System.Link.TargetParsingPath" }) as string;
                if (!string.IsNullOrEmpty(target) && (File.Exists(target) || Directory.Exists(target))) return target;
            }
        }
        catch (Exception ex) { Log.Write("Расположение программы " + app.Name + ": " + ex.Message); }
        try
        {
            // Программа из Магазина: идентификатор вида «Семейство!Приложение».
            int bang = app.Id.IndexOf('!');
            if (bang > 0)
            {
                var manager = new Windows.Management.Deployment.PackageManager();
                foreach (var package in manager.FindPackagesForUser("", app.Id.Substring(0, bang)))
                    return package.InstalledLocation.Path;
            }
        }
        catch (Exception ex) { Log.Write("Расположение программы " + app.Name + ": " + ex.Message); }
        Log.Write("Расположение программы " + app.Name + " узнать не удалось [" + app.Id + "]");
        return null;
    }
}

internal static class Launcher
{
    public static void Open(string target, string arguments = "")
    {
        // В фоне: сетевой диск или запрос прав администратора могут задержать запуск надолго.
        _ = Task.Run(() =>
        {
            try { Process.Start(new ProcessStartInfo(target, arguments) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Write("Запуск " + target + " " + arguments + ": " + ex.Message); }
        });
    }

    /// <summary>Запуск по строке из настроек: shell:… открывается через Проводник, остальное — напрямую.</summary>
    public static void OpenLaunchString(string launch)
    {
        if (launch.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) Open("explorer.exe", launch);
        else Open(launch);
    }

    public const string OneCommander = @"C:\Program Files\OneCommander\OneCommander.exe";

    private static string? _spaceExplore;
    private static readonly string InstalledSpaceExplore =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SpaceExplore", "SpaceExplore.exe");

    /// <summary>Путь ведёт к Space.Explore: SpaceExplore.exe или сборка с номером, SpaceExplore_0.3.9.exe (но не установщик).</summary>
    public static bool IsSpaceExplore(string path)
    {
        int slash = path.LastIndexOf('\\');
        return System.Text.RegularExpressions.Regex.IsMatch(slash < 0 ? path : path.Substring(slash + 1), @"^SpaceExplore(_[\d.]+)?\.exe$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// Space.Explore — свой файловый менеджер. Ищется рядом с папкой проекта (SpaceExplore*\dist) и среди установленных программ;
    /// если он уже выбран в параметрах, берётся выбранный путь. Пустая строка — не найден.
    /// </summary>
    public static string SpaceExplore
    {
        get
        {
            // Установленная копия важнее той, что лежит в папке проекта и была выбрана раньше.
            if (File.Exists(InstalledSpaceExplore)) return InstalledSpaceExplore;
            string chosen = App.Settings.FileManager;
            if (chosen.EndsWith("SpaceExplore.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(chosen)) return chosen;
            if (_spaceExplore != null) return _spaceExplore;
            var places = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Space.explore", "SpaceExplore.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Space.explore", "SpaceExplore.exe"),
            };
            try
            {
                // Соседние папки проекта: ...\DEV\<проект>\dist\Space.desk.exe → ...\DEV\SpaceExplore*\dist\SpaceExplore.exe
                DirectoryInfo? dev = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd('\\')).Parent?.Parent;
                if (dev != null && dev.Exists)
                    foreach (DirectoryInfo dir in dev.GetDirectories("SpaceExplore*"))
                        places.Add(Path.Combine(dir.FullName, "dist", "SpaceExplore.exe"));
            }
            catch { }
            _spaceExplore = places.FirstOrDefault(File.Exists) ?? "";
            return _spaceExplore;
        }
    }

    public static bool HasOneCommander => File.Exists(OneCommander);

    /// <summary>Файловый менеджер из настроек: по умолчанию OneCommander, если он установлен.</summary>
    public static string FileManager
    {
        get
        {
            string chosen = App.Settings.FileManager;
            if (IsSpaceExplore(chosen) && SpaceExplore.Length > 0) return SpaceExplore;
            if (chosen.Length > 0 && (chosen == "explorer.exe" || File.Exists(chosen))) return chosen;
            return HasOneCommander ? OneCommander : "explorer.exe";
        }
    }

    public static string DownloadsFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    public static void OpenFolder(string folder) => Open(FileManager, "\"" + folder + "\"");

    public static void OpenFileManager() => Open(FileManager);

    /// <summary>Запуск с повышением прав: Windows покажет свой запрос подтверждения.</summary>
    public static void OpenAsAdmin(string target)
    {
        _ = Task.Run(() =>
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true, Verb = "runas" }); }
            catch (Exception ex) { Log.Write("Запуск от имени администратора " + target + ": " + ex.Message); }
        });
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public int cbSize; public uint fMask; public IntPtr hwnd;
        public string lpVerb; public string lpFile; public string? lpParameters; public string? lpDirectory;
        public int nShow; public IntPtr hInstApp; public IntPtr lpIDList; public string? lpClass;
        public IntPtr hkeyClass; public uint dwHotKey; public IntPtr hIcon; public IntPtr hProcess;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO info);

    /// <summary>Системное окно «Свойства» файла или папки.</summary>
    public static void Properties(string path)
    {
        var info = new SHELLEXECUTEINFO { lpVerb = "properties", lpFile = path, nShow = 1, fMask = 0x0000000C /* SEE_MASK_INVOKEIDLIST */ };
        info.cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>();
        if (!ShellExecuteEx(ref info)) Log.Write("Свойства " + path + ": код " + Marshal.GetLastWin32Error());
    }

    public static void CopyText(string text)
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

    /// <summary>Корзина — в выбранном файловом менеджере: ему передаётся системный адрес корзины.</summary>
    public static void OpenRecycleBin()
    {
        Log.Write("Корзина: открывается в " + Path.GetFileName(FileManager));
        Open(FileManager, "shell:RecycleBinFolder");
    }

    public static void Reveal(string path)
    {
        if (FileManager == "explorer.exe") Open("explorer.exe", "/select,\"" + path + "\"");
        else OpenFolder(Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path);
    }
}

/// <summary>Открытое окно программы.</summary>
internal sealed record WinInfo(IntPtr Hwnd, string Key, string Title, string ExePath, string Aumid);

/// <summary>Следит за открытыми окнами, чтобы док показывал запущенные программы.</summary>
internal static class WindowTracker
{
    private static readonly uint OwnPid = (uint)Environment.ProcessId;
    private static readonly Dictionary<uint, (string exe, string aumid)> ProcessCache = new();

    public static List<WinInfo> Snapshot()
    {
        var list = new List<WinInfo>();
        EnumWindows((hwnd, _) =>
        {
            try
            {
                WinInfo? info = Describe(hwnd);
                if (info != null) list.Add(info);
            }
            catch { }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    private static WinInfo? Describe(IntPtr hwnd)
    {
        if (!IsWindowVisible(hwnd)) return null;
        if (GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return null;
        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        if ((ex & WS_EX_TOOLWINDOW) != 0 && (ex & WS_EX_APPWINDOW) == 0) return null;
        int length = GetWindowTextLength(hwnd);
        if (length == 0) return null;
        if (DwmGetWindowAttributeInt(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return null;

        string cls = ClassOf(hwnd);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow" or "XamlExplorerHostIslandWindow") return null;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == OwnPid || pid == 0) return null;

        // Окна приложений из Магазина принадлежат общему процессу-рамке: настоящий процесс у вложенного окна.
        if (cls == "ApplicationFrameWindow")
        {
            IntPtr core = FindWindowEx(hwnd, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
            if (core == IntPtr.Zero) return null;
            GetWindowThreadProcessId(core, out uint corePid);
            if (corePid != 0) pid = corePid;
        }

        var (exe, aumid) = ProcessInfo(pid);
        if (exe.Length == 0 && aumid.Length == 0) return null;
        var title = new StringBuilder(length + 2);
        GetWindowText(hwnd, title, title.Capacity);
        string key = aumid.Length > 0 ? aumid : exe.ToLowerInvariant();
        return new WinInfo(hwnd, key, title.ToString(), exe, aumid);
    }

    private static (string exe, string aumid) ProcessInfo(uint pid)
    {
        if (ProcessCache.TryGetValue(pid, out var cached)) return cached;
        string exe = "", aumid = "";
        IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle != IntPtr.Zero)
        {
            try
            {
                var sb = new StringBuilder(1024);
                uint size = (uint)sb.Capacity;
                if (QueryFullProcessImageName(handle, 0, sb, ref size)) exe = sb.ToString();
                var id = new StringBuilder(512);
                uint idLength = (uint)id.Capacity;
                if (GetApplicationUserModelId(handle, ref idLength, id) == 0) aumid = id.ToString();
            }
            finally { CloseHandle(handle); }
        }
        if (ProcessCache.Count > 400) ProcessCache.Clear();
        ProcessCache[pid] = (exe, aumid);
        return (exe, aumid);
    }

    public static void Activate(IntPtr hwnd) => Alive.Do("показ окна " + ClassOf(hwnd), () => Show(hwnd));

    private static void Show(IntPtr hwnd)
    {
        if (!Responds(hwnd))
        {
            // Программа зависла: просим показать окно, но не ждём ответа.
            ShowWindowAsync(hwnd, IsIconic(hwnd) ? SW_RESTORE : SW_SHOW);
            SetForegroundWindow(hwnd);
            Log.Write("Окна: программа не отвечает, " + ClassOf(hwnd));
            return;
        }
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        GlassPopup.ForceForeground(hwnd);
        Raise(hwnd);
    }

    /// <summary>Обычное окно программы, не «поверх всех».</summary>
    public static bool IsOrdinary(IntPtr hwnd)
    {
        try { return (GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64() & 0x8) == 0 && Describe(hwnd) != null; }
        catch { return false; }
    }

    /// <summary>
    /// Кладёт окно выше остальных обычных, даже если Windows отказалась сделать его активным: ненадолго ставит и сразу снимает «поверх всех».
    /// Большие окна, которые мешают сверху, перед этим теряют такую пометку.
    /// </summary>
    public static void Raise(IntPtr hwnd)
    {
        TopGuard.Tick();
        if ((GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64() & 0x8) != 0) return; // оно и так сверху
        const uint Keep = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | 0x4000 /* SWP_ASYNCWINDOWPOS */;
        SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, Keep);
        SetWindowPos(hwnd, new IntPtr(-2), 0, 0, 0, 0, Keep);
        if (GetForegroundWindow() != hwnd) Log.Write("Окна: Windows не сделала окно активным, поднято без этого: " + ClassOf(hwnd) + "; активно " + ClassOf(GetForegroundWindow()));
    }
}

/// <summary>Список имён файлов и папок для быстрого поиска. Хранится в памяти, обновляется в фоне.</summary>
internal static class FileIndex
{
    private sealed class Snapshot
    {
        public readonly List<string> Dirs = new();
        public readonly List<string> Names = new();
        public readonly List<int> DirOf = new();
        public readonly List<bool> IsDir = new();
    }

    private const int MaxEntries = 500_000;
    private static volatile Snapshot _data = new();
    private static int _building;
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "AppData", "Windows", "Program Files", "Program Files (x86)", "ProgramData", "bin", "obj", "target",
        "__pycache__", "venv", "System Volume Information", "Recovery", "PerfLogs", "dist", "build", "cache", "Cache", "packages",
    };

    public static int Count => _data.Names.Count;

    public static void StartBackground()
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                Rebuild();
                await Task.Delay(TimeSpan.FromMinutes(15));
            }
        });
    }

    private static IEnumerable<(string path, int depth)> Roots()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Environment.SpecialFolder[] folders =
        {
            Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures,
            Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos,
        };
        foreach (var f in folders)
        {
            string p = Environment.GetFolderPath(f);
            if (p.Length > 0 && Directory.Exists(p) && seen.Add(p)) yield return (p, 9);
        }
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (Directory.Exists(downloads) && seen.Add(downloads)) yield return (downloads, 6);

        string systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); } catch { yield break; }
        foreach (DriveInfo d in drives)
        {
            bool ok;
            try { ok = d.DriveType == DriveType.Fixed && d.IsReady && d.DriveFormat == "NTFS" && !string.Equals(d.Name, systemRoot, StringComparison.OrdinalIgnoreCase); }
            catch { ok = false; }
            if (ok && seen.Add(d.Name)) yield return (d.Name, 7);
        }
    }

    private static void Rebuild()
    {
        if (Interlocked.Exchange(ref _building, 1) == 1) return;
        try
        {
            var sw = Stopwatch.StartNew();
            var snap = new Snapshot();
            foreach (var (root, depth) in Roots()) Walk(snap, root, depth);
            _data = snap;
            Log.Write($"Поиск: в списке {snap.Names.Count} имён, построен за {sw.ElapsedMilliseconds} мс");
        }
        catch (Exception ex) { Log.Write("Поиск, построение списка: " + ex.Message); }
        finally { Interlocked.Exchange(ref _building, 0); }
    }

    private static void Walk(Snapshot snap, string root, int maxDepth)
    {
        var stack = new Stack<(string path, int depth)>();
        stack.Push((root, 0));
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint };
        while (stack.Count > 0 && snap.Names.Count < MaxEntries)
        {
            var (dir, depth) = stack.Pop();
            int dirId = snap.Dirs.Count;
            snap.Dirs.Add(dir);
            try
            {
                foreach (string sub in Directory.EnumerateDirectories(dir, "*", options))
                {
                    string name = Path.GetFileName(sub);
                    if (name.Length == 0 || name[0] == '.' || name[0] == '$' || Skip.Contains(name)) continue;
                    snap.Names.Add(name);
                    snap.DirOf.Add(dirId);
                    snap.IsDir.Add(true);
                    if (depth < maxDepth) stack.Push((sub, depth + 1));
                }
                foreach (string file in Directory.EnumerateFiles(dir, "*", options))
                {
                    string name = Path.GetFileName(file);
                    if (name.Length == 0 || name[0] == '~') continue;
                    snap.Names.Add(name);
                    snap.DirOf.Add(dirId);
                    snap.IsDir.Add(false);
                    if (snap.Names.Count >= MaxEntries) break;
                }
            }
            catch { /* нет доступа к папке: пропускаем */ }
        }
    }

    /// <summary>Все файлы списка с данным расширением; диск, части пути и слова имени сужают выбор.</summary>
    public static List<string> ByExtension(string ext, string drive, List<string> folders, List<string> words)
    {
        Snapshot snap = _data;
        var list = new List<string>();
        string suffix = "." + ext;
        for (int i = 0; i < snap.Names.Count; i++)
        {
            if (snap.IsDir[i]) continue;
            string name = snap.Names[i];
            if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            if (words.Any(w => name.IndexOf(w, StringComparison.OrdinalIgnoreCase) < 0)) continue;
            string dir = snap.Dirs[snap.DirOf[i]];
            if (drive.Length > 0 && !dir.StartsWith(drive + ":", StringComparison.OrdinalIgnoreCase)) continue;
            if (folders.Any(f => (dir + "\\").IndexOf("\\" + f, StringComparison.OrdinalIgnoreCase) < 0)) continue;
            list.Add(Path.Combine(dir, name));
        }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    public static List<(string path, bool isDir, int score)> Search(string[] tokens, int max, CancellationToken cancel)
    {
        Snapshot snap = _data;
        var hits = new List<(int index, int score)>();
        int n = snap.Names.Count;
        for (int i = 0; i < n; i++)
        {
            if ((i & 0x3FFF) == 0 && cancel.IsCancellationRequested) return new();
            string name = snap.Names[i];
            bool all = true;
            foreach (string t in tokens)
                if (name.IndexOf(t, StringComparison.OrdinalIgnoreCase) < 0) { all = false; break; }
            if (!all) continue;
            int score = 10;
            if (name.StartsWith(tokens[0], StringComparison.OrdinalIgnoreCase)) score += 30;
            score -= Math.Min(20, name.Length / 4);
            if (name.Length == tokens[0].Length) score += 10;
            if (!snap.IsDir[i]) score += 3;
            hits.Add((i, score));
            if (hits.Count > 4000) break;
        }
        return hits.OrderByDescending(h => h.score).Take(max)
            .Select(h => (Path.Combine(snap.Dirs[snap.DirOf[h.index]], snap.Names[h.index]), snap.IsDir[h.index], h.score)).ToList();
    }
}

/// <summary>Одна строка в результатах поиска.</summary>
internal sealed class SearchResult
{
    public string Name = "";
    public string Detail = "";
    public string IconSource = "";
    public string? IconKey;
    public Action Open = () => { };
    public Action? Reveal;
    public Action? OpenWith;
    /// <summary>Действия по правой кнопке: значок, подпись, действие.</summary>
    public List<(string glyph, string title, Action run)>? Menu;
    /// <summary>Файл, который можно показать в предпросмотре (у папок и программ пусто).</summary>
    public string? PreviewPath;
    /// <summary>Не действие, а подсказка: по Enter этот текст подставляется в строку поиска.</summary>
    public string? Fill;
    /// <summary>Значок оболочки вместо значка файла.</summary>
    public string Glyph = "";
    /// <summary>Живая панель справа (погода, Wi-Fi, питание). Строки с одним ключом делят одну панель.</summary>
    public Func<bool, Pane>? Pane;
    public string PaneKey = "";
}

internal static class SearchService
{
    private static SearchResult FileResult(string path, bool isDir)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        bool ownIcon = isDir || ext is ".exe" or ".lnk" or ".ico" or "";
        return new SearchResult
        {
            Name = Path.GetFileName(path),
            Detail = (isDir ? L.T("Папка · ") : "") + (Path.GetDirectoryName(path) ?? ""),
            IconSource = path,
            IconKey = ownIcon ? null : "ext:" + ext,
            // Папки открываются в выбранном файловом менеджере, а не в Проводнике Windows.
            Open = () => { if (isDir) Launcher.OpenFolder(path); else Launcher.Open(path); },
            Reveal = () => Launcher.Reveal(path),
            OpenWith = isDir ? null : () => Launcher.Open("rundll32.exe", "shell32.dll,OpenAs_RunDLL " + path),
            Menu = FileMenu(path, isDir, ext),
            PreviewPath = isDir ? null : path,
        };
    }

    /// <summary>Действия по правой кнопке для найденного файла или папки.</summary>
    private static List<(string glyph, string title, Action run)> FileMenu(string path, bool isDir, string ext)
    {
        var menu = new List<(string, string, Action)>
        {
            ("\uE8E5", L.T("Открыть"), () => { if (isDir) Launcher.OpenFolder(path); else Launcher.Open(path); }),
        };
        if (!isDir && ext is ".exe" or ".lnk" or ".bat" or ".cmd" or ".msi" or ".ps1" or ".msc" or ".com")
            menu.Add(("\uE7EF", L.T("Запуск от имени администратора"), () => Launcher.OpenAsAdmin(path)));
        if (!isDir) menu.Add(("\uE7AC", L.T("Открыть с помощью…"), () => Launcher.Open("rundll32.exe", "shell32.dll,OpenAs_RunDLL " + path)));
        menu.Add(("\uE838", L.T("Открыть расположение"), () => Launcher.Reveal(path)));
        // Корень диска — отдельным пунктом, только когда это не та же папка, что и расположение.
        string folder = Path.GetDirectoryName(path) ?? "";
        string root = Path.GetPathRoot(path) ?? "";
        if (root.Length > 0 && !string.Equals(root.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            menu.Add(("\uEDA2", L.T("Открыть корневую папку") + " (" + root + ")", () => Launcher.OpenFolder(root)));
        if (!isDir && ext is ".exe" or ".lnk") menu.Add(("\uE718", L.T("Закрепить в «Пуске»"), () => Osd.Note(Path.GetFileNameWithoutExtension(path), StartPins.AddFile(path) ? L.T("закреплено") : L.T("уже закреплено"))));
        menu.Add(("\uE8C8", L.T("Копировать путь"), () => Launcher.CopyText(path)));
        menu.Add(("\uE946", L.T("Свойства"), () => Launcher.Properties(path)));
        return menu;
    }

    /// <summary>Файлы и папки: через Everything, если она запущена, иначе по собственному списку имён.</summary>
    private static List<SearchResult> Files(string text, string[] tokens, int max, CancellationToken cancel, out bool viaEverything)
    {
        var list = new List<SearchResult>();
        viaEverything = false;
        if (max <= 0) return list;
        // Корзину не показываем: запрос Everything сразу исключает её, и берём с запасом, чтобы было из чего выбрать лучшее.
        List<(string path, bool isDir)>? found = EverythingClient.Query(text + " !\"$Recycle.Bin\"", 200);
        if (found != null)
        {
            viaEverything = true;
            // Everything отдаёт по алфавиту; ближе к началу ставим имена, начинающиеся с запроса, и короткие пути.
            string first = tokens.Length > 0 ? tokens[0] : "";
            foreach (var (path, isDir) in found.Where(f => !f.path.Contains("$Recycle.Bin", StringComparison.OrdinalIgnoreCase))
                         .OrderByDescending(f => Path.GetFileName(f.path).StartsWith(first, StringComparison.OrdinalIgnoreCase))
                         .ThenBy(f => f.path.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase) || f.path.Contains(@"\$Recycle.Bin", StringComparison.OrdinalIgnoreCase) || f.path.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase))
                         .ThenBy(f => Path.GetFileName(f.path).Length).Take(max))
                list.Add(FileResult(path, isDir));
            return list;
        }
        foreach (var (path, isDir, _) in FileIndex.Search(tokens, max, cancel)) list.Add(FileResult(path, isDir));
        return list;
    }

    // ---------- поиск по расширению: «.pdf», «.pdf счёт», «d programs .pdf», «d.programs.pdf» ----------

    private sealed class ExtQuery
    {
        public string Ext = "";
        public string Drive = "";                       // буква диска или пусто
        public List<string> Folders = new();            // части пути
        public List<string> Words = new();              // слова из имени файла
    }

    private static bool IsExt(string token) =>
        token.Length is >= 2 and <= 9 && token[0] == '.' && token.Skip(1).All(char.IsLetterOrDigit) && token.Skip(1).Any(char.IsLetter);

    private static ExtQuery? ParseExt(string text)
    {
        string[] tokens = text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return null;
        var query = new ExtQuery();

        // Слитная запись: d.programs.pdf — диск, папки, расширение через точки.
        string head = tokens[0];
        string[] parts = head.Split('.');
        if (!head.StartsWith('.') && parts.Length >= 3 && parts[0].TrimEnd(':').Length == 1 && char.IsLetter(parts[0][0]) && IsExt("." + parts[^1]) && parts.All(p => p.Length > 0))
        {
            query.Drive = parts[0].Substring(0, 1);
            query.Folders.AddRange(parts.Skip(1).Take(parts.Length - 2));
            query.Ext = parts[^1];
            query.Words.AddRange(tokens.Skip(1));
            return query;
        }

        int at = Array.FindIndex(tokens, IsExt);
        if (at < 0) return null;
        query.Ext = tokens[at].Substring(1);
        // До расширения — где искать (диск и папки), после — слова из имени.
        foreach (string token in tokens.Take(at))
        {
            string t = token.Trim('\\', '/');
            if (query.Drive.Length == 0 && t.TrimEnd(':').Length == 1 && char.IsLetter(t[0])) { query.Drive = t.Substring(0, 1); continue; }
            if (t.Length >= 2 && t[1] == ':' && char.IsLetter(t[0]))
            {
                query.Drive = t.Substring(0, 1);
                t = t.Substring(2).Trim('\\', '/');
            }
            query.Folders.AddRange(t.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries));
        }
        query.Words.AddRange(tokens.Skip(at + 1));
        return query;
    }

    /// <summary>
    /// Страница результатов поиска по расширению. null — запрос не про расширение.
    /// total — сколько таких файлов всего.
    /// </summary>
    public static (List<SearchResult> items, int total)? ExtPage(string text, int offset, int count)
    {
        ExtQuery? query = ParseExt(text);
        if (query == null) return null;
        var items = new List<SearchResult>();

        var request = new StringBuilder("file: ext:" + query.Ext);
        if (query.Drive.Length > 0 && query.Folders.Count > 0) request.Append(" \"" + query.Drive + ":\\" + query.Folders[0] + "\"");
        else if (query.Drive.Length > 0) request.Append(" \"" + query.Drive + ":\\\"");
        foreach (string folder in query.Folders.Skip(query.Drive.Length > 0 ? 1 : 0)) request.Append(" \"\\" + folder + "\"");
        foreach (string word in query.Words) request.Append(" \"" + word.Replace("\"", "") + "\"");
        request.Append(" !\"$Recycle.Bin\"");

        List<(string path, bool isDir)>? found = EverythingClient.Query(request.ToString(), count, offset);
        if (found != null)
        {
            foreach (var (path, isDir) in found) if (!isDir) items.Add(FileResult(path, false));
            return (items, Math.Max(EverythingClient.LastTotal, offset + items.Count));
        }
        // Everything не запущен: по собственному списку оболочки (он короче — только обычные папки пользователя).
        var all = FileIndex.ByExtension(query.Ext, query.Drive, query.Folders, query.Words);
        foreach (string path in all.Skip(offset).Take(count)) items.Add(FileResult(path, false));
        return (items, all.Count);
    }

    public static List<SearchResult> Query(string text, int max, CancellationToken cancel)
    {
        var results = new List<SearchResult>();
        string trimmed = text.TrimStart();

        // «f » — только файлы. Одна буква «f» без пробела подсказывает этот режим: Enter подставит «f ».
        bool hint = trimmed.Equals("f", StringComparison.OrdinalIgnoreCase);
        if (hint || trimmed.StartsWith("f ", StringComparison.OrdinalIgnoreCase))
        {
            string query = hint ? "" : trimmed.Substring(2).Trim();
            if (query.Length == 0)
            {
                results.Add(new SearchResult
                {
                    Name = L.T("Поиск файлов"),
                    Detail = EverythingClient.Available ? L.T("f и название — ищет Everything") : L.T("f и название — по списку оболочки"),
                    Fill = "f ",
                });
                if (hint) results.AddRange(Query2(text, max - 1, cancel));
                return results;
            }
            string[] words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            results.AddRange(Files(query, words, max, cancel, out _));
            return results;
        }
        return Query2(text, max, cancel);
    }

    private static List<SearchResult> Query2(string text, int max, CancellationToken cancel)
    {
        var results = new List<SearchResult>();
        string[] tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return results;
        if (ShellCommands.Explicit(text)) return ShellCommands.Rows(text);
        List<SearchResult> exact = SearchPlugins.Before(text), bar = BarCommands.Rows(text, cancel);
        if (cancel.IsCancellationRequested) return results;
        if (bar.Count > 0 && exact.Count > 0 && exact[0].Pane == null) { exact[0].Pane = bar[0].Pane; exact[0].PaneKey = bar[0].PaneKey; } // «sleep» усыпляет сразу, но панель сна рядом
        results.AddRange(exact);
        results.AddRange(bar);
        max = Math.Max(max, results.Count + (bar.Count > 0 ? 3 : 1));

        // Затем программы.
        var apps = Apps.All
            .Where(a => tokens.All(t => a.Name.Contains(t, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(a => a.Name.StartsWith(tokens[0], StringComparison.OrdinalIgnoreCase))
            .ThenBy(a => a.Name.Length)
            .Take(Math.Min(4, max));
        foreach (AppEntry app in apps)
            results.Add(new SearchResult
            {
                Name = app.Name, Detail = L.T("Программа"), IconSource = app.Parsing, Open = () => Apps.Launch(app),
                Menu = new List<(string, string, Action)>
                {
                    ("\uE8E5", L.T("Открыть"), () => Apps.Launch(app)),
                    ("\uE7EF", L.T("Запуск от имени администратора"), () => Launcher.OpenAsAdmin(app.Parsing)),
                    ("\uE838", L.T("Открыть расположение"), () => { string? place = Apps.LocationOf(app); if (place != null) Launcher.Reveal(place); }),
                    ("\uE718", L.T("Закрепить в «Пуске»"), () => Osd.Note(app.Name, StartPins.AddApp(app) ? L.T("закреплено") : L.T("уже закреплено"))),
                    ("\uE8C8", L.T("Копировать путь"), () => { string? place = Apps.LocationOf(app); if (place != null) Launcher.CopyText(place); }),
                    ("\uE946", L.T("Свойства"), () => { string? place = Apps.LocationOf(app); if (place != null) Launcher.Properties(place); }),
                },
            });

        if (cancel.IsCancellationRequested) return results;
        List<SearchResult> tail = SearchPlugins.After(text);
        results.AddRange(Files(text.Trim(), tokens, Math.Max(1, max - results.Count - tail.Count), cancel, out _));
        results.AddRange(tail);
        return results;
    }
}
