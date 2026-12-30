using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace SpaceDesk;

/// <summary>
/// Звуки уведомлений и системы. Оболочка подставляет свои файлы в звуковую схему Windows (раздел AppEvents текущего пользователя),
/// поэтому их слышно во всех программах, которые пользуются системными звуками. Прежние значения запоминаются и возвращаются.
/// </summary>
internal static class Sounds
{
    public const string Windows = "", Silent = "silent";
    private const string Root = @"AppEvents\Schemes\Apps\";

    /// <summary>События: код (он же имя файла), название, значок и какие звуки Windows ему соответствуют.</summary>
    public static readonly (string id, string title, string glyph, string[] keys, string[] words)[] Events =
    {
        ("notify", "Уведомление", "\uEA8F", new[] { @".Default\Notification.Default", @".Default\Notification.Reminder", @".Default\SystemNotification" }, new[] { "notif", "glass", "bell", "ping" }),
        ("message", "Сообщение", "\uE8BD", new[] { @".Default\Notification.IM", @".Default\Notification.SMS" }, new[] { "instant", "message", "tink", "pop" }),
        ("mail", "Почта", "\uE715", new[] { @".Default\Notification.Mail", @".Default\MailBeep" }, new[] { "mail", "hero" }),
        ("info", "Сведения", "\uE946", new[] { @".Default\.Default", @".Default\SystemAsterisk" }, new[] { "info", "complete", "success", "asterisk", "bottle" }),
        ("question", "Вопрос", "\uE9CE", new[] { @".Default\SystemQuestion", @".Default\WindowsUAC" }, new[] { "question", "morse" }),
        ("warning", "Предупреждение", "\uE7BA", new[] { @".Default\SystemExclamation" }, new[] { "warning", "exclam", "funk" }),
        ("error", "Ошибка", "\uEA39", new[] { @".Default\SystemHand", @".Default\DeviceFail" }, new[] { "error", "critical", "basso", "sosumi" }),
        ("connect", "Устройство подключено", "\uE88E", new[] { @".Default\DeviceConnect" }, new[] { "added", "connect", "insert", "plug", "blow" }),
        ("disconnect", "Устройство отключено", "\uE8CD", new[] { @".Default\DeviceDisconnect" }, new[] { "disconnect", "remove", "unplug", "purr" }),
        ("battery", "Батарея садится", "\uE850", new[] { @".Default\LowBatteryAlarm", @".Default\CriticalBatteryAlarm" }, new[] { "battery", "submarine" }),
        ("trash", "Корзина очищена", "\uE74D", new[] { @"Explorer\EmptyRecycleBin" }, new[] { "trash", "recycle", "empty", "frog" }),
        // В Windows у снимка экрана звука нет: его играет сама оболочка, когда приходит уведомление «Ножниц». Без своего файла — звук уведомления.
        ("shot", "Снимок экрана", "\uE722", Array.Empty<string>(), new[] { "screenshot", "shot", "shutter", "camera", "capture" }),
    };

    /// <summary>Десять готовых наборов.</summary>
    public static readonly (string id, string title, string hint)[] Sets =
    {
        ("glass", "Стекло", "Чистый стеклянный звон, в духе macOS"), ("drops", "Капли", "Короткие капли воды"), ("wood", "Дерево", "Мягкая маримба"),
        ("strings", "Струны", "Щипок струны"), ("space", "Космос", "Долгие мягкие звуки с эхом"), ("neon", "Неон", "Синтезатор восьмидесятых"),
        ("pixel", "Пиксель", "Старая игровая приставка"), ("quiet", "Тихий", "Едва заметные щелчки"),
        ("ubuntu", "Ubuntu", "Звуки Linux: Yaru, автор Mads Rosendahl"), ("ocean", "KDE Ocean", "Звуки Linux: автор Guilherme Marçal Silva"),
    };

    private static string Folder => Path.Combine(Settings.Folder, "Sounds");
    private static string BuiltIn => Path.Combine(Folder, "_builtin");
    private static string Single => Path.Combine(Folder, "_files");

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern bool PlaySoundW(string? file, IntPtr module, uint flags);

    // ---------- что сейчас выбрано ----------

    private static bool Active => App.Settings.NotifyVolume < 100 || (App.Settings.SoundSet != Windows || App.Settings.SoundOwn.Count > 0);

    /// <summary>Папки с наборами пользователя.</summary>
    public static List<string> Mine()
    {
        try { return Directory.Exists(Folder) ? Directory.GetDirectories(Folder).Select(d => Path.GetFileName(d)!).Where(n => !n.StartsWith('_')).OrderBy(n => n).ToList() : new(); }
        catch { return new(); }
    }

    private static string InSet(string set, string id) => Path.Combine(set.StartsWith("my:") ? Path.Combine(Folder, set.Substring(3)) : Path.Combine(BuiltIn, set), id + ".wav");

    /// <summary>Файл для события; пусто — тишина; null — остаётся звук Windows.</summary>
    public static string? PathOf(string id)
    {
        Settings s = App.Settings;
        if (s.SoundOwn.TryGetValue(id, out string? own)) return own;
        if (s.SoundSet == Windows) return null;
        if (s.SoundSet == Silent) return "";
        string file = InSet(s.SoundSet, id);
        return File.Exists(file) ? file : null;
    }

    public static void Play(string id)
    {
        try
        {
            string? file = PathOf(id);
            if (file == null && Events.First(e => e.id == id).keys.Length == 0) { Play("notify"); return; } // своего события в Windows нет
            if (file == null)
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(Root + Events.First(e => e.id == id).keys[0] + @"\.Current");
                file = Environment.ExpandEnvironmentVariables(key?.GetValue("") as string ?? "");
            }
            if (IsNotify(id) && file.Length > 0) file = Quiet(file, id + "-play");
            PlaySoundW(null, IntPtr.Zero, 0);
            if (file.Length > 0) PlaySoundW(file, IntPtr.Zero, 0x20000 | 0x1 | 0x2 | 0x200000 /* файл, не ждать, без замены, громкость системных звуков */);
        }
        catch (Exception ex) { Log.Write("Звуки: " + ex.Message); }
    }

    // ---------- громкость уведомлений ----------
    // В Windows у уведомлений нет своей громкости, есть только общая у всех системных звуков. Поэтому тише делаются сами
    // файлы: для звуков уведомлений оболочка готовит копию с уменьшенной громкостью и подставляет её.

    private static bool IsNotify(string id) => id is "notify" or "message" or "mail" or "shot";

    /// <summary>Файл с громкостью из настроек: сам файл (100 %), пусто (0 %) или его тихая копия.</summary>
    private static string Quiet(string file, string key)
    {
        int volume = Math.Clamp(App.Settings.NotifyVolume, 0, 100);
        if (volume >= 100) return file;
        if (volume == 0) return "";
        try
        {
            string source = Environment.ExpandEnvironmentVariables(file);
            if (!Path.IsPathRooted(source)) source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", source);
            byte[] data = File.ReadAllBytes(source);
            if (data.Length < 44 || data[0] != 'R' || data[8] != 'W') return file;
            int format = 0, bits = 0, at = 12, start = -1, length = 0;
            while (at + 8 <= data.Length)
            {
                string id = System.Text.Encoding.ASCII.GetString(data, at, 4);
                int size = BitConverter.ToInt32(data, at + 4);
                if (id == "fmt ") { format = BitConverter.ToUInt16(data, at + 8); bits = BitConverter.ToUInt16(data, at + 22); if (format == 0xFFFE && size >= 26) format = BitConverter.ToUInt16(data, at + 32); }
                if (id == "data") { start = at + 8; length = Math.Min(size, data.Length - start); break; }
                at += 8 + size + (size & 1);
            }
            if (start < 0) return file;
            double gain = Math.Pow(volume / 100.0, 2); // на слух громкость меняется не по прямой
            if (format == 1 && bits == 16) for (int i = start; i + 1 < start + length; i += 2) BitConverter.GetBytes((short)(BitConverter.ToInt16(data, i) * gain)).CopyTo(data, i);
            else if (format == 1 && bits == 8) for (int i = start; i < start + length; i++) data[i] = (byte)(128 + (data[i] - 128) * gain);
            else if (format == 1 && bits == 24) for (int i = start; i + 2 < start + length; i += 3)
            {
                int v = (int)(((data[i] | data[i + 1] << 8 | (sbyte)data[i + 2] << 16)) * gain);
                data[i] = (byte)v; data[i + 1] = (byte)(v >> 8); data[i + 2] = (byte)(v >> 16);
            }
            else if (format == 3 && bits == 32) for (int i = start; i + 3 < start + length; i += 4) BitConverter.GetBytes((float)(BitConverter.ToSingle(data, i) * gain)).CopyTo(data, i);
            else return file;
            string folder = Path.Combine(Folder, "volume");
            Directory.CreateDirectory(folder);
            string target = Path.Combine(folder, key + ".wav");
            File.WriteAllBytes(target, data);
            return target;
        }
        catch (Exception ex) { Log.Write("Звуки, громкость: " + ex.Message); return file; }
    }

    /// <summary>Ползунок «Громкость уведомлений»: только их звуки, остальная система не меняется.</summary>
    public static FrameworkElement VolumeRow(bool dark)
    {
        Ui.Dark = dark;
        Settings s = App.Settings;
        var row = new Grid { ColumnSpacing = 10, MinHeight = 40, Margin = new Thickness(4, 2, 4, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var name = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        name.Children.Add(Ui.Icon("\uE767", 15));
        name.Children.Add(Ui.Text(L.T("Громкость уведомлений"), 13.5));
        row.Children.Add(name);
        TextBlock value = Ui.Text(s.NotifyVolume + " %", 12.5, false, 0.6);
        value.Width = 44;
        value.TextAlignment = TextAlignment.Right;
        var slider = new Slider { Minimum = 0, Maximum = 100, StepFrequency = 5, Value = s.NotifyVolume, VerticalAlignment = VerticalAlignment.Center };
        slider.ValueChanged += (_, e) => { s.NotifyVolume = (int)e.NewValue; value.Text = s.NotifyVolume + " %"; };
        // Применяем и даём послушать, когда ползунок отпустили.
        slider.PointerCaptureLost += (_, _) => { s.Save(); Apply(); Play("notify"); };
        slider.KeyUp += (_, _) => { s.Save(); Apply(); Play("notify"); };
        Grid.SetColumn(slider, 1);
        row.Children.Add(slider);
        Grid.SetColumn(value, 2);
        row.Children.Add(value);
        return row;
    }

    // ---------- реестр ----------

    public static void Start()
    {
        if (!Active) return;
        _ = Task.Run(() => { try { Unpack(); Apply(); } catch (Exception ex) { Log.Write("Звуки: " + ex.Message); } });
    }

    public static void Choose(string set)
    {
        App.Settings.SoundSet = set;
        App.Settings.SoundOwn.Clear(); // набор выбирают целиком; отдельные звуки меняются уже после
        App.Settings.Save();
        try { Unpack(); Apply(); } catch (Exception ex) { Log.Write("Звуки: " + ex.Message); }
        Log.Write("Звуки: набор «" + (set.Length == 0 ? "Windows" : set) + "»");
        Play("notify");
    }

    /// <summary>Свой звук для одного события: путь к файлу, "" — тишина, null — как в наборе.</summary>
    public static void SetOne(string id, string? file)
    {
        if (file == null) App.Settings.SoundOwn.Remove(id); else App.Settings.SoundOwn[id] = file;
        App.Settings.Save();
        try { Apply(); } catch (Exception ex) { Log.Write("Звуки: " + ex.Message); }
        if (file != "") Play(id);
    }

    /// <summary>Готовые наборы лежат в одном архиве рядом с программой; на диск они распаковываются при первом выборе и после обновления.</summary>
    private static void Unpack()
    {
        string archive = Path.Combine(AppContext.BaseDirectory, "data", "sounds.zip"), mark = Path.Combine(BuiltIn, "version.txt");
        if (!File.Exists(archive)) return;
        string version = new FileInfo(archive).Length.ToString();
        if (File.Exists(mark) && File.ReadAllText(mark) == version) return;
        Directory.CreateDirectory(BuiltIn);
        ZipFile.ExtractToDirectory(archive, BuiltIn, overwriteFiles: true);
        File.WriteAllText(mark, version);
    }

    public static void Apply()
    {
        if (!Active) { Restore(); return; }
        Settings s = App.Settings;
        if (s.SoundBackup.Count == 0)
        {
            foreach (var e in Events)
                foreach (string name in e.keys)
                {
                    using RegistryKey? key = Registry.CurrentUser.OpenSubKey(Root + name + @"\.Current");
                    string? value = key?.GetValue("", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                    if (value != null && value.StartsWith(Folder, StringComparison.OrdinalIgnoreCase))
                    {
                        // Настройки оболочки потерялись, а наш звук остался: берём звук Windows по умолчанию.
                        using RegistryKey? standard = Registry.CurrentUser.OpenSubKey(Root + name + @"\.Default");
                        value = standard?.GetValue("", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                    }
                    s.SoundBackup[name] = value;
                }
            s.Save();
        }
        foreach (var e in Events)
        {
            string? file = PathOf(e.id);
            // «Не беспокоить» относится и к звуку: иначе карточки нет, а сигнал слышен.
            if (!ToastMode.On && e.id is ("notify" or "message" or "mail")) file = "";
            int n = 0;
            foreach (string name in e.keys)
            {
                string? target = file ?? s.SoundBackup.GetValueOrDefault(name);
                if (IsNotify(e.id) && !string.IsNullOrEmpty(target)) target = Quiet(target, e.id + n++);
                Write(name, target);
            }
        }
    }

    /// <summary>Возвращает звуки, которые были до оболочки.</summary>
    public static void Restore()
    {
        Settings s = App.Settings;
        if (s.SoundBackup.Count == 0) return;
        try
        {
            foreach (var (name, value) in s.SoundBackup) Write(name, value);
            s.SoundBackup.Clear();
            s.Save();
        }
        catch (Exception ex) { Log.Write("Звуки, возврат: " + ex.Message); }
    }

    private static void Write(string name, string? value)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(Root + name + @"\.Current");
        if (value == null) key.DeleteValue("", throwOnMissingValue: false);
        else key.SetValue("", value, value.Contains('%') ? RegistryValueKind.ExpandString : RegistryValueKind.String);
    }

    // ---------- свои звуки ----------

    public static readonly string[] Extensions = { ".wav", ".mp3", ".m4a", ".aac", ".flac", ".wma", ".ogg", ".oga", ".aif", ".aiff", ".aifc" };

    public static async Task<string?> PickFileAsync(IntPtr owner)
    {
        try
        {
            var picker = new global::Windows.Storage.Pickers.FileOpenPicker { SuggestedStartLocation = global::Windows.Storage.Pickers.PickerLocationId.MusicLibrary };
            foreach (string ext in Extensions) picker.FileTypeFilter.Add(ext);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, owner);
            return (await picker.PickSingleFileAsync())?.Path;
        }
        catch (Exception ex) { Log.Write("Звуки, выбор файла: " + ex.Message); return null; }
    }

    /// <summary>Свой файл для одного события. Возвращает текст ошибки или пустую строку.</summary>
    public static async Task<string> UseFileAsync(string id, string file)
    {
        // Имя каждый раз новое: прежний файл в эту минуту может играть и быть занят.
        string target = Path.Combine(Single, id + "-" + DateTime.Now.ToString("HHmmss") + ".wav");
        if (!await ConvertAsync(file, target)) return L.T("этот файл открыть не удалось");
        string? before = App.Settings.SoundOwn.GetValueOrDefault(id);
        SetOne(id, target);
        try { if (before?.StartsWith(Single, StringComparison.OrdinalIgnoreCase) == true) File.Delete(before); } catch { }
        return "";
    }

    /// <summary>
    /// Папка со звуками становится набором. Файлы узнаются по именам (так называют их темы Linux и macOS, и так они названы у нас);
    /// если ни одно имя не знакомо, раздаём по порядку.
    /// </summary>
    public static async Task<string> ImportAsync(string source)
    {
        try
        {
            List<string> files = Directory.EnumerateFiles(source, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 3 })
                .Where(f => Extensions.Contains(Path.GetExtension(f).ToLowerInvariant())).OrderBy(f => Path.GetFileName(f)).Take(300).ToList();
            if (files.Count == 0) return L.T("в папке нет звуков");
            string name = string.Concat(Path.GetFileName(source.TrimEnd('\\', '/')).Split(Path.GetInvalidFileNameChars())).Trim(' ', '_', '.');
            if (name.Length == 0) name = "sounds";
            string target = Path.Combine(Folder, name);
            var chosen = Events.ToDictionary(e => e.id, e => Match(files, e.id, e.words));
            bool known = chosen.Values.Any(v => v != null);
            int done = 0;
            for (int i = 0; i < Events.Length; i++)
            {
                string? file = known ? chosen[Events[i].id] : files[i % files.Count];
                if (file != null && await ConvertAsync(file, Path.Combine(target, Events[i].id + ".wav"))) done++;
            }
            Log.Write($"Звуки: из папки взято {done} из {Events.Length}, файлов в ней {files.Count}");
            if (done == 0) return L.T("эти файлы открыть не удалось");
            Choose("my:" + name);
            return "";
        }
        catch (Exception ex) { Log.Write("Звуки, папка: " + ex.Message); return ex.Message; }
    }

    private static string? Match(List<string> files, string id, string[] words)
    {
        bool Gone(string n) => n.Contains("disconnect") || n.Contains("remov") || n.Contains("unplug");
        var names = files.Select(f => (file: f, name: Path.GetFileNameWithoutExtension(f).ToLowerInvariant())).Where(f => id != "connect" || !Gone(f.name)).ToList();
        foreach (string word in words.Prepend(id))
            foreach (bool exact in new[] { true, false })
                if (names.FirstOrDefault(f => exact ? f.name == word : f.name.Contains(word)).file is { } found) return found;
        return null;
    }

    /// <summary>Любой звук → WAV, единственный формат, который понимает звуковая схема. Длиннее восьми секунд обрезаем.</summary>
    private static async Task<bool> ConvertAsync(string source, string target)
    {
        try
        {
            source = Path.GetFullPath(source); // службы Windows понимают только полный путь с обратной чертой
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (Path.GetExtension(source).ToLowerInvariant() is ".aif" or ".aiff" or ".aifc")
            {
                byte[]? wave = await Task.Run(() => FromAiff(File.ReadAllBytes(source)));
                if (wave == null) return false;
                await File.WriteAllBytesAsync(target, wave);
                return true;
            }
            StorageFile from = await StorageFile.GetFileFromPathAsync(source);
            StorageFolder folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(target)!);
            StorageFile to = await folder.CreateFileAsync(Path.GetFileName(target), CreationCollisionOption.ReplaceExisting);
            var limit = TimeSpan.FromSeconds(8);
            var transcoder = new MediaTranscoder();
            if ((await from.Properties.GetMusicPropertiesAsync()).Duration > limit) transcoder.TrimStopTime = limit;
            var ready = await transcoder.PrepareFileTranscodeAsync(from, to, MediaEncodingProfile.CreateWav(AudioEncodingQuality.High));
            if (ready.CanTranscode) { await ready.TranscodeAsync(); return true; }
            Log.Write("Звуки: " + Path.GetFileName(source) + " не читается, " + ready.FailureReason);
            await to.DeleteAsync();
        }
        catch (Exception ex) { Log.Write("Звуки, " + Path.GetFileName(source) + ": " + ex.Message); }
        return false;
    }

    /// <summary>AIFF — формат звуков macOS, Windows его не открывает. Несжатый звук переписываем в WAV, 16 бит.</summary>
    private static byte[]? FromAiff(byte[] data)
    {
        if (data.Length < 12 || Encoding.ASCII.GetString(data, 0, 4) != "FORM") return null;
        int channels = 0, bits = 0, rate = 0, start = 0, size = 0;
        string packing = "NONE";
        for (int at = 12; at + 8 <= data.Length;)
        {
            string name = Encoding.ASCII.GetString(data, at, 4);
            int length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at + 4)), body = at + 8;
            if (length < 0) return null;
            if (name == "COMM")
            {
                channels = BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(body));
                bits = BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(body + 6));
                int power = (BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(body + 8)) & 0x7FFF) - 16383; // частота записана 80-битным числом
                rate = (int)Math.Round(BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(body + 10)) * Math.Pow(2, power - 63));
                if (length >= 22) packing = Encoding.ASCII.GetString(data, body + 18, 4);
            }
            else if (name == "SSND") { start = body + 8 + BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(body)); size = Math.Min(length - 8, data.Length - start); }
            at = body + length + (length & 1);
        }
        bool little = packing == "sowt", real = packing is "fl32" or "FL32";
        if (channels is < 1 or > 8 || rate is < 4000 or > 400000 || size <= 0 || (!real && bits is not (8 or 16 or 24 or 32)) || packing is not ("NONE" or "twos" or "sowt" or "in24" or "in32" or "fl32" or "FL32")) return null;
        int step = real ? 4 : bits / 8, count = Math.Min(size / step, rate * channels * 8) / channels * channels;
        using var memory = new MemoryStream();
        using var w = new BinaryWriter(memory);
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + count * 2); w.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16);
        w.Write((short)1); w.Write((short)channels); w.Write(rate); w.Write(rate * channels * 2); w.Write((short)(channels * 2)); w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data")); w.Write(count * 2);
        for (int i = 0; i < count; i++)
        {
            int p = start + i * step;
            short value = real ? (short)(Math.Clamp(BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(p)), -1f, 1f) * 32767)
                : step == 1 ? (short)((sbyte)data[p] << 8)
                : little ? (short)(data[p + step - 2] | data[p + step - 1] << 8) : (short)(data[p] << 8 | data[p + 1]);
            w.Write(value);
        }
        return memory.ToArray();
    }

    // ---------- раздел параметров ----------

    private static bool _details;

    public static UIElement Page(bool dark, Action rebuild, Action<string> status, string problem)
    {
        Settings s = App.Settings;
        var page = new StackPanel { Spacing = 12 };

        var choices = new List<(string id, string title, string hint)> { (Windows, "Windows", L.T("Звуки, которые были до оболочки")) };
        choices.AddRange(Sets.Select(x => (x.id, L.T(x.title), L.T(x.hint))));
        choices.AddRange(Mine().Select(n => ("my:" + n, n, L.T("Ваш набор"))));
        choices.Add((Silent, L.T("Без звуков"), L.T("Система молчит")));
        var grid = new Grid { ColumnSpacing = 6, RowSpacing = 6 };
        for (int i = 0; i < 3; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < choices.Count; i++)
        {
            if (i % 3 == 0) grid.RowDefinitions.Add(new RowDefinition());
            var (id, title, hint) = choices[i];
            bool on = s.SoundSet == id;
            Button pill = Ui.Pill(title, on, dark, () => { Choose(id); rebuild(); }, 36);
            pill.HorizontalAlignment = HorizontalAlignment.Stretch;
            pill.Padding = new Thickness(6, 0, 6, 0);
            ToolTipService.SetToolTip(pill, hint);
            Grid.SetColumn(pill, i % 3);
            Grid.SetRow(pill, i / 3);
            grid.Children.Add(pill);
        }
        page.Children.Add(grid);

        IntPtr Owner() => App.TopBar?.Hwnd ?? IntPtr.Zero;
        var own = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        own.Children.Add(Ui.Pill(L.T("Добавить свою папку…"), false, dark, async () =>
        {
            string? folder = await Saver.PickFolderAsync(Owner());
            if (folder != null) status(await ImportAsync(folder));
        }, 32));
        if (Mine().Count > 0) own.Children.Add(Ui.Pill(L.T("Мои наборы"), false, dark, () => { App.CloseAllPopups(); Launcher.OpenFolder(Folder); }, 32));
        page.Children.Add(own);
        TextBlock note = Ui.Text(problem.Length > 0 ? problem : L.T("Подходят WAV, MP3, M4A, FLAC и AIFF из macOS. Файлы узнаются по именам, остальное можно назначить ниже."), 12, problem.Length > 0, problem.Length > 0 ? 1 : 0.6);
        note.TextWrapping = TextWrapping.Wrap;
        page.Children.Add(note);

        page.Children.Add(VolumeRow(dark));
        page.Children.Add(Ui.Row("\uE8FD", L.T("Каждый звук отдельно"), _details ? "▴" : "▾", () => { _details = !_details; rebuild(); }));
        if (_details)
        {
            var rows = new StackPanel();
            foreach (var e in Events)
            {
                string id = e.id;
                bool changed = s.SoundOwn.TryGetValue(id, out string? file);
                var row = new Grid { ColumnSpacing = 10, MinHeight = 40 };
                foreach (GridLength width in new[] { new GridLength(20), new GridLength(1, GridUnitType.Star), GridLength.Auto }) row.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
                FontIcon icon = Ui.Icon(e.glyph, 15);
                icon.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(icon);
                TextBlock title = Ui.Text(L.T(e.title) + (changed ? "  ·  " + (file!.Length == 0 ? L.T("без звука") : L.T("свой файл")) : ""), 13.5);
                Grid.SetColumn(title, 1);
                row.Children.Add(title);
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                void Add(string glyph, string tip, Action click)
                {
                    Button b = Ui.Flat(Ui.Icon(glyph, 14), click, 10, 9, 7);
                    ToolTipService.SetToolTip(b, tip);
                    buttons.Children.Add(b);
                }
                if (changed) Add("\uE7A7", L.T("Вернуть как в наборе"), () => { SetOne(id, null); rebuild(); });
                Add("\uE74F", L.T("Без звука"), () => { SetOne(id, ""); rebuild(); });
                Add("\uE8E5", L.T("Выбрать файл…"), async () =>
                {
                    string? picked = await PickFileAsync(Owner());
                    if (picked != null) status(await UseFileAsync(id, picked));
                });
                Add("\uE768", L.T("Послушать"), () => Play(id));
                Grid.SetColumn(buttons, 2);
                row.Children.Add(buttons);
                rows.Children.Add(row);
            }
            page.Children.Add(new Border { Background = Ui.Press, CornerRadius = new CornerRadius(14), Padding = new Thickness(14, 4, 6, 4), Child = rows });
        }
        return new ScrollList(page, 600, dark, exact: false);
    }
}
