using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Xaml;

namespace SpaceDesk;

public partial class App : Application
{
    public static readonly string VersionText = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "";

    private static Mutex? _mutex;
    private static DispatcherTimer? _tiles, _wall, _saver;
    public static Settings Settings { get; private set; } = new();
    public static TopBarWindow? TopBar { get; private set; }
    public static DockWindow? Dock { get; private set; }

    // Всплывающие панели создаются при первом обращении.
    private static UserPopup? _user;
    private static CaffeinePopup? _caffeine;
    private static ToastPopup? _toastMenu;
    private static CitiesPopup? _cities;
    private static SettingsPopup? _settings;
    private static AiPopup? _ai;
    private static StartPopup? _start;
    private static LaunchpadPopup? _launchpad;
    private static SpotlightPopup? _spotlight;
    private static QuickPopup? _quick;
    private static ClockPopup? _clock;
    private static LanguagePopup? _language;
    private static TrayPopup? _tray;
    private static StackPopup? _stack;
    internal static readonly List<DockWindow> ExtraDocks = new();

    /// <summary>Перерисовать доки после изменения закреплённых программ.</summary>
    internal static void ReloadDocks()
    {
        Dock?.ReloadPins();
        foreach (DockWindow dock in ExtraDocks) dock.ReloadPins();
    }
    private static SystemMenuPopup? _systemMenu;
    internal static SystemMenuPopup SystemMenu => _systemMenu ??= new();
    internal static bool SystemMenuOpen => _systemMenu?.IsOpen == true;
    private static MenuPopup? _menu;
    internal static MenuPopup Menu => _menu ??= new();
    internal static bool MenuOpen => _menu?.IsOpen == true;
    private static AltTabPopup? _altTab;
    internal static AltTabPopup AltTab => _altTab ??= new();
    private static PreviewPopup? _preview;
    internal static PreviewPopup Preview => _preview ??= new();
    internal static bool PreviewOpen => _preview?.IsOpen == true;
    internal static bool QuickOpen => _quick?.IsOpen == true;
    internal static QuickPopup QuickPopup => _quick ??= new();
    internal static ClockPopup ClockPopup => _clock ??= new();
    internal static LanguagePopup LanguagePopup => _language ??= new();
    internal static TrayPopup TrayPopup => _tray ??= new();
    internal static StackPopup StackPopup => _stack ??= new();
    internal static bool StackOpen => _stack?.IsOpen == true;
    internal static UserPopup UserPopup => _user ??= new();
    internal static CaffeinePopup CaffeinePopup => _caffeine ??= new();
    internal static ToastPopup ToastPopup => _toastMenu ??= new();
    internal static CitiesPopup CitiesPopup => _cities ??= new();
    internal static SettingsPopup SettingsPopup => _settings ??= new();
    internal static AiPopup AiPopup => _ai ??= new();
    internal static StartPopup StartPopup => _start ??= new();
    internal static LaunchpadPopup Launchpad => _launchpad ??= new();
    internal static SpotlightPopup Spotlight => _spotlight ??= new();

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => { Log.Write("Необработанная ошибка: " + e.Exception); e.Handled = true; };
    }

    internal static void LoadSettings() => Settings = Settings.Load();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        LoadSettings();
        string[] cmd = Environment.GetCommandLineArgs();

        // Аварийное возвращение панели задач: Space.desk.exe --restore
        if (cmd.Contains("--restore"))
        {
            Taskbar.Restore();
            Sounds.Restore();
            DeskColors.Restore();
            Exit();
            return;
        }

        // Проверка обновлений с настоящим GitHub при сборке: Space.desk.exe --update-check файл-отчёта
        int check = Array.IndexOf(cmd, "--update-check");
        if (check >= 0 && check + 1 < cmd.Length) { Environment.Exit(Updater.SelfCheck(cmd[check + 1])); return; }

        // Пункт меню «Закрепить в «Пуске» Space.desk»: Space.desk.exe --pin "путь"
        int pin = Array.IndexOf(cmd, "--pin");
        if (pin >= 0)
        {
            if (pin + 1 < cmd.Length) StartPins.Request(cmd[pin + 1]);
            Exit();
            return;
        }

        // Сторож: только следит за оболочкой и перезапускает её после сбоя.
        if (cmd.Contains("--guard"))
        {
            Guard.Run();
            return;
        }

        _mutex = new Mutex(true, "Space.desk.SingleInstance", out bool first);
        if (!first) { Exit(); return; }

        Log.Write("---- Space.desk " + VersionText + " запущен ----");
        EnsureSystemDispatcherQueue();
        GlassBackdrop.LogDiagnostics();

        FileIndex.StartBackground();
        _ = Apps.RefreshAsync();
        _ = Profile.LoadAsync();

        L.Apply();
        Autostart.Migrate();
        Autostart.Upgrade();
        TopBar = new TopBarWindow();
        Dock = new DockWindow();
        ApplySettings();
        TopBar.Activate();
        Dock.Activate();
        ApplySettings(); // повторно: после показа окна система могла изменить его размер
        DevTools.Start();

        // Плитки окон: проверяем, не появилось ли новое окно
        var tiles = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        tiles.Tick += (_, _) => { Alive.Do("окна поверх всех", TopGuard.Tick); Alive.Do("плитки", Tiler.Tick); };
        tiles.Start();
        _tiles = tiles;

        if (Settings.OwnTray) TrayHost.Start();
        Osd.Start();
        Notes.Load();
        WindowIcons.Changed += () => { Dock?.RefreshIcons(); foreach (DockWindow dock in ExtraDocks) dock.RefreshIcons(); };
        WindowIcons.Start();
        StartPins.Start();
        Toasts.Start();
        Alive.Start();
        Sensors.Start();
        AppIcon.Apply();
        Sounds.Start();
        Updater.Start();
        DeskColors.Apply();
        ClipHistory.Start();
        DeviceWatch.Start();
        Shelf.Start();

        // Обои по времени суток: проверяем раз в минуту
        // Окна оболочки нельзя сворачивать: если их свернула другая программа («свернуть все окна»,
        // управление экраном и т. п.), они сразу возвращаются на место.
        _unfold = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _unfold.Tick += (_, _) => Alive.Do("возврат свёрнутых панелей", Unfold);
        _unfold.Start();

        var wall = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        wall.Tick += (_, _) => { Wallpaper.Tick(); AppIcon.Apply(); }; // тему панели задач могли сменить

        // Заставка: раз в несколько секунд проверяем, сколько времени не было ввода
        var saver = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        saver.Tick += (_, _) => Alive.Do("заставка", Saver.Tick);
        saver.Start();
        _saver = saver;
        wall.Start();
        _wall = wall;
        Wallpaper.Tick();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions { public int dwSize; public int threadType; public int apartmentType; }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(DispatcherQueueOptions options, out IntPtr controller);

    /// <summary>Системная очередь сообщений нужна акрилу; создаём её один раз на основной поток.</summary>
    private static void EnsureSystemDispatcherQueue()
    {
        if (Windows.System.DispatcherQueue.GetForCurrentThread() != null) return;
        var options = new DispatcherQueueOptions { dwSize = Marshal.SizeOf<DispatcherQueueOptions>(), threadType = 2, apartmentType = 2 };
        CreateDispatcherQueueController(options, out _);
    }

    /// <summary>Применяет настройки ко всем панелям и сохраняет их.</summary>
    public static void ApplySettings()
    {
        Settings.Save();
        GlassBackdrop.RefreshAll();
        TopBar?.ApplySettings();
        Dock?.ApplySettings();
        SyncDocks();
        if (Settings.HideTaskbar) Taskbar.Hide(); else Taskbar.Restore();
        DeskColors.Apply();
    }

    /// <summary>Доки на остальных мониторах: нужны только в режиме «на всех мониторах».</summary>
    private static void SyncDocks()
    {
        if (Dock == null) return;
        var wanted = new List<IntPtr>();
        if (Settings.DockScreens == "all")
        {
            IntPtr primary = Native.MonitorFromPoint(new Native.POINT { X = 0, Y = 0 }, 1);
            wanted = Native.Monitors().Where(m => m != primary).ToList();
        }
        foreach (DockWindow old in ExtraDocks.Where(d => !wanted.Contains(d.MonitorHandle)).ToList())
        {
            old.Shutdown();
            old.Close();
            ExtraDocks.Remove(old);
        }
        foreach (IntPtr monitor in wanted.Where(m => ExtraDocks.All(d => d.MonitorHandle != m)))
        {
            var dock = new DockWindow(monitor);
            ExtraDocks.Add(dock);
            dock.ApplySettings();
            dock.Activate();
            dock.ApplySettings();
        }
        foreach (DockWindow dock in ExtraDocks) dock.ApplySettings();
    }

    private static DispatcherTimer? _unfold;
    private static DateTime _unfoldLogged = DateTime.MinValue;

    private static void Unfold()
    {
        try
        {
            foreach (var (name, window) in AllWindows().ToList())
            {
                IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
                if (hwnd == IntPtr.Zero || !SpaceDesk.Native.IsIconic(hwnd)) continue;
                SpaceDesk.Native.ShowWindow(hwnd, 4 /* SW_SHOWNOACTIVATE: вернуть прежние место и размер, не забирая ввод */);
                // Всплывающая панель, которая сейчас закрыта, остаётся спрятанной.
                if (window is GlassPopup popup && !popup.IsOpen) window.AppWindow.Hide();
                if ((DateTime.Now - _unfoldLogged).TotalSeconds > 5) { _unfoldLogged = DateTime.Now; Log.Write("Окна: «" + name + "» было свёрнуто другой программой — возвращено"); }
            }
        }
        catch (Exception ex) { Log.Write("Окна, возврат свёрнутых: " + ex.Message); }
    }

    /// <summary>Все окна оболочки с именами — для отладочных снимков.</summary>
    internal static IEnumerable<(string, Window)> AllWindows()
    {
        if (TopBar != null) yield return ("bar", TopBar);
        if (Dock != null) yield return ("dock", Dock);
        if (_user != null) yield return ("user", _user);
        if (_caffeine != null) yield return ("caffeine", _caffeine);
        if (_toastMenu != null) yield return ("toasts", _toastMenu);
        if (_cities != null) yield return ("cities", _cities);
        if (_menu != null) yield return ("menu", _menu);
        if (_settings != null) yield return ("settings", _settings);
        if (_ai != null) yield return ("ai", _ai);
        if (_start != null) yield return ("start", _start);
        if (_launchpad != null) yield return ("launchpad", _launchpad);
        if (_spotlight != null) yield return ("spotlight", _spotlight);
        if (_quick != null) yield return ("quick", _quick);
        if (_clock != null) yield return ("clock", _clock);
        if (_language != null) yield return ("language", _language);
        if (_tray != null) yield return ("tray", _tray);
        if (_stack != null) yield return ("stack", _stack);
        if (_preview != null) yield return ("preview", _preview);
        for (int i = 0; i < ExtraDocks.Count; i++) yield return ("dock" + (i + 2), ExtraDocks[i]);
        int note = 0;
        foreach (NoteWindow n in Notes.All) yield return ("note" + (++note), n);
    }

    internal static bool StartOpen => _start?.IsOpen == true;

    internal static void CloseAllPopups()
    {
        foreach (var (_, window) in AllWindows())
            if (window is GlassPopup popup) popup.HidePopup();
    }

    internal static void DebugType(string text)
    {
        if (_spotlight?.IsOpen == true) _spotlight.DebugType(text);
        else if (_start?.IsOpen == true) _start.DebugType(text);
        else if (_launchpad?.IsOpen == true) _launchpad.DebugType(text);
    }

    public static void Quit()
    {
        // Если выход почему-то застрял, через несколько секунд процесс всё равно завершается с кодом 0:
        // сторож тогда не поднимает оболочку заново и сам возвращает панель задач Windows.
        new System.Threading.Thread(() =>
        {
            System.Threading.Thread.Sleep(3000);
            Log.Write("Выход затянулся, процесс завершается принудительно");
            try { Taskbar.Restore(); } catch { }
            DeskColors.Restore();
            Environment.Exit(0);
        }) { IsBackground = true }.Start();
        try
        {
            Log.Write("Выход из оболочки");
            Caffeine.Set(0, false);
            TrayHost.Stop();
            Osd.Stop();
            Notes.SaveNow();
            TopBar?.Shutdown();
            Dock?.Shutdown();
            foreach (DockWindow dock in ExtraDocks) dock.Shutdown();
            Taskbar.Restore();
            DeskColors.Restore();
        }
        catch (Exception ex) { Log.Write("Ошибка при выходе: " + ex); }
        Current.Exit();
    }
}
