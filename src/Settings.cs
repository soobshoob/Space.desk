using System.Collections.Generic;
using System;
using System.IO;
using System.Text.Json;

namespace SpaceDesk;

/// <summary>Настройки оболочки. Файл: %LocalAppData%\Space.desk\settings.json</summary>
public sealed class Settings
{
    public string TopTheme { get; set; } = "match";   // auto (контраст с фоном) | match (как фон) | light | dark
    public string DockTheme { get; set; } = "auto";  // auto (контраст с фоном) | match (как фон) | light | dark
    public bool Compact { get; set; } = false;
    public string? SpotTheme { get; set; }            // поиск, уведомления: те же значения; null — как у дока (до версии 1.11)
    public string? ToastPlace { get; set; }            // где показывать уведомления: field — в центральном поле, cards — карточки справа; null — по виду поля
    [System.Text.Json.Serialization.JsonIgnore] public bool ToastsInField => ToastPlace == null ? IslandLook != "pill" : ToastPlace == "field";
    public bool AutostartTask { get; set; }            // автозапуск держится заданием планировщика (сразу после входа), а не записью в реестре
    public string ClipPlace { get; set; } = "field";   // где открывается буфер по Win + V: field — в центральном поле, cursor — окном у курсора
    public bool DeskFrame { get; set; }                // рамка выделения на рабочем столе в цвет оболочки (меняет два системных цвета, пока оболочка работает)
    public bool WinVClip { get; set; } = true;         // Win + V открывает историю буфера оболочки, а не Windows
    public int NotifyVolume { get; set; } = 100;       // громкость звуков уведомлений, в процентах
    public int DockZoom { get; set; } = 100;          // размер дока, в процентах (70–150)
    public int DockGap { get; set; } = 14;            // «оставлять место»: расстояние от окон до дока
    [System.Text.Json.Serialization.JsonIgnore] public string CenterTheme => SpotTheme ?? DockTheme;
    public List<TileSpec>? NotchTiles { get; set; }    // плитки «Главной»; null — набор по умолчанию
    public int NotchRows { get; set; } = 4;            // рядов клеток на «Главной» (4–6)
    public bool Colorful { get; set; }                 // цветные акценты в центральном поле: значки, цифры, графики
    public bool Lyrics { get; set; } = true;           // искать текст играющей песни в lrclib.net
    public string IslandLook { get; set; } = "notch";  // центральное поле: notch — чёрная «капля» от края экрана, pill — пилюля в цвет полосы
    public List<string> Shelf { get; set; } = new();   // полка: пути файлов и папок
    public string SpotKey { get; set; } = "Alt+Space"; // чем открывается быстрый поиск
    public Dictionary<string, string> CommandNames { get; set; } = new(); // свои названия команд поиска: команда → слова через пробел
    public string DockMode { get; set; } = "smart";  // smart | always | reserve | top
    public bool HideTaskbar { get; set; } = true;
    public int Version { get; set; } = 0;
    public int Transparency { get; set; } = 70;      // 0 — плотное стекло, 100 — почти прозрачное
    public int IslandMode { get; set; } = 0;         // 0 — система, 1 — сеть, 2 — музыка, 3 — погода, 4 — буфер, 5 — полка
    public bool PinnedImported { get; set; } = false;
    public System.Collections.Generic.List<string>? WindowsStartPins { get; set; } = null;   // что было закреплено в «Пуске» Windows; null — ещё не смотрели
    public string BatteryStyle { get; set; } = "inside";            // inside — число внутри значка, beside — рядом, icon — только значок
    public string ClockPlace { get; set; } = "right";               // right | center
    public string ClockFormat { get; set; } = "ddd d MMM  HH:mm";   // формат даты и времени в полосе
    public string Tiling { get; set; } = "off";      // off | auto | columns | rows | master | spiral
    public System.Collections.Generic.Dictionary<string, bool> WideApps { get; set; } = new(StringComparer.OrdinalIgnoreCase); // выбор «не делить экран» по программам
    public int TileGap { get; set; } = 4;
    public bool LiquidGlass { get; set; } = true;
    public bool WinKeyStart { get; set; } = true;
    public bool OwnTray { get; set; } = true;
    public bool OwnAltTab { get; set; } = true;
    public bool SaverOn { get; set; } = false;
    public string SaverFolder { get; set; } = "";
    public int SaverIdleMinutes { get; set; } = 5;
    public string SaverMotion { get; set; } = "zoom";       // static | zoom | pan
    public int SaverSeconds { get; set; } = 10;
    public string SaverTransition { get; set; } = "fade";   // fade | slide | none
    public bool SaverLock { get; set; } = false;
    public bool HideSystemOsd { get; set; } = true;
    public string WeatherCity { get; set; } = "";
    public string WeatherResolved { get; set; } = "";
    public string WeatherPlace { get; set; } = "";
    public double WeatherLatitude { get; set; } = 0;
    public double WeatherLongitude { get; set; } = 0;
    public System.Collections.Generic.List<WeatherPoint> WeatherPlaces { get; set; } = new(); // добавленные города
    public int WeatherShown { get; set; }                    // какой показан: 0 — основной
    public string Language { get; set; } = "uk";            // uk | en
    public bool BarLabels { get; set; } = true;             // кнопки слева в полосе: подписи или значки
    public double TextScale { get; set; } = 1.0;            // масштаб текста
    public int TrayIconSize { get; set; } = 16;             // размер значков трея
    public int DockIconSize { get; set; } = 36;             // размер значков дока
    public string DockScreens { get; set; } = "primary";   // primary | cursor | all
    public bool SpotlightEnglish { get; set; } = true;      // в быстром поиске сразу английская раскладка
    public bool SpotlightAtCursor { get; set; } = true;
    public bool UpdateNotify { get; set; } = true;     // сообщать о новой версии
    public DateTime UpdateAt { get; set; }             // когда снова спросить GitHub
    public DateTime UpdateLater { get; set; }          // до какого времени плашку не показывать («Позже»)
    public string UpdateNew { get; set; } = "";        // найденная новая версия: плашка появится и без сети
    public string UpdateTry { get; set; } = "";        // версия, на которую шло обновление: после перезапуска скажем, получилось ли
    public bool TelegramHinted { get; set; }           // подсказка про уведомления Telegram уже показана
    public string SoundSet { get; set; } = "";         // пусто — звуки Windows, silent — тишина, my:имя — набор пользователя, иначе готовый набор
    public System.Collections.Generic.Dictionary<string, string> SoundOwn { get; set; } = new();      // событие → свой файл; пусто — без звука
    public System.Collections.Generic.Dictionary<string, string?> SoundBackup { get; set; } = new();  // что было в Windows до оболочки
    public string ProgramIcon { get; set; } = "color"; // значок самой программы: color | mono
    public string ToastMode { get; set; } = "on";     // on — показывать, dnd — не беспокоить, off — выключены
    public DateTime? ToastUntil { get; set; }         // когда вернуть on; null — без срока
    public int ToastChoice { get; set; }              // выбранный срок, чтобы подсветить его в меню
    public bool ToastsHinted { get; set; } = false;   // подсказка про настройку Windows уже показана
    public bool SpotlightPreview { get; set; } = true;   // предпросмотр файла справа в быстром поиске
    public bool WallpaperAuto { get; set; } = false;
    public string WallpaperDay { get; set; } = "";
    public string WallpaperNight { get; set; } = "";
    public bool WallpaperBySun { get; set; } = true;
    public string WallpaperDayStart { get; set; } = "07:30";
    public string WallpaperNightStart { get; set; } = "17:30";
    public bool WallpaperHasPlace { get; set; } = false;
    public double WallpaperLatitude { get; set; } = 0;
    public double WallpaperLongitude { get; set; } = 0;
    public string WallpaperApplied { get; set; } = "";
    public bool ShowCaffeine { get; set; } = true;   // кнопка «Не засыпать» в верхней полосе
    public string FileManager { get; set; } = "";    // путь к файловому менеджеру; пусто — OneCommander, если установлен, иначе Проводник
    public string NotesStyle { get; set; } = "paper";   // paper | system
    public System.Collections.Generic.List<PinnedApp> Pinned { get; set; } = new();
    public bool CaffeineDisplay { get; set; } = true;
    public bool TaskbarHiddenByUs { get; set; } = false;
    public int TaskbarPrevState { get; set; } = 0;

    public static string Folder
    {
        get
        {
            // Не «GlassShell»: так называется сторонняя программа, у неё могут быть свои данные в папке с этим именем.
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string dir = Path.Combine(local, "Space.desk");
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
                // Программа раньше называлась иначе: один раз забираем свои настройки из прежней папки.
                try
                {
                    string before = Path.Combine(local, "GlassShell-Own", "settings.json");
                    if (File.Exists(before)) File.Copy(before, Path.Combine(dir, "settings.json"), false);
                }
                catch { }
            }
            return dir;
        }
    }

    private static string FilePath => Path.Combine(Folder, "settings.json");

    /// <summary>Папка, куда писали версии до 1.0. Оттуда один раз забираем свои настройки и больше её не трогаем.</summary>
    public static string OldFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GlassShell");

    public static Settings Load()
    {
        try
        {
            string oldFile = Path.Combine(OldFolder, "settings.json");
            if (!File.Exists(FilePath) && File.Exists(oldFile))
            {
                string text = File.ReadAllText(oldFile);
                if (text.Contains("\"DockMode\"") && text.Contains("\"TopTheme\"")) File.WriteAllText(FilePath, text); // это наш файл
            }
            if (File.Exists(FilePath))
            {
                Settings s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
                if (s.Version < 1) { s.Version = 1; s.HideTaskbar = true; } // переход с версии 0.1
                if (s.Version < 2)
                {
                    // Верхняя полоса по умолчанию повторяет фон (на тёмном тёмная), док и поиск — контрастные.
                    s.Version = 2;
                    if (s.TopTheme == "auto") s.TopTheme = "match";
                }
                s.SpotTheme ??= s.DockTheme; // раньше у дока и поиска была одна настройка
                if (s.Version < 3) { s.Version = 3; s.WeatherPlace = ""; } // название города было в переводе: определим заново
                return s;
            }
        }
        catch (Exception ex) { Log.Write("Настройки не прочитаны: " + ex.Message); }
        return new Settings { Version = 3 };
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { Log.Write("Настройки не сохранены: " + ex.Message); }
    }
}

/// <summary>Программа, закреплённая в доке.</summary>
public sealed class PinnedApp
{
    public string Key { get; set; } = "";     // идентификатор приложения или путь к exe в нижнем регистре
    public string Name { get; set; } = "";
    public string Launch { get; set; } = "";  // что запускать: путь, ярлык или shell:AppsFolder\…
    public string Icon { get; set; } = "";    // откуда брать значок
    public bool StartOnly { get; set; } = false;   // только в «Пуске», в доке не показывать
    public string WindowsId { get; set; } = "";    // чем закреплено в «Пуске» Windows, если пришло оттуда
}

internal static class Log
{
    /// <summary>Папка журнала: рядом с проектом, если оболочка запущена из папки разработки, иначе в профиле пользователя.</summary>
    public static readonly string Folder = FindFolder();

    private static string FindFolder()
    {
        try
        {
            string project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
            if (File.Exists(Path.Combine(project, "dev.cmd")))
            {
                string logs = Path.Combine(project, "logs");
                Directory.CreateDirectory(logs);
                return logs;
            }
        }
        catch { }
        return Settings.Folder;
    }

    public static bool DevMode => !string.Equals(Folder, Settings.Folder, StringComparison.OrdinalIgnoreCase);

    private static readonly object Gate = new();

    public static void Write(string text)
    {
        try
        {
            lock (Gate)
                File.AppendAllText(Path.Combine(Folder, "log.txt"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}");
        }
        catch { /* журнал не должен ронять оболочку */ }
    }
}
